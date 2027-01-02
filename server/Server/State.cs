// Player state in SQLite, one account per player in the server's one database; a new account is seeded from the
// connect reply of the install. Every method that touches a player takes the account id; the Db it opens is scoped to it.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>State-backed replies; one pooled sqlite connection per call (handlers run on many threads).</summary>
public sealed partial class State
{
    public const string UPLOAD_PATH = "/upload/storage/v1/b/photos/o";  // object-storage upload shape the client uses
    public const string PHOTO_PREFIX = "/photos/";
    // Two short lines so that it fits the game's toast: a translation or a longer sentence is cut.
    public const string TOAST_TEXT = "Hunter Resurgence community server\nProgress is saved on the community server";
    public const long SHOT_EVIDENCE = 14;  // photo_type of the automatic shot screenshot
    /// <summary>The largest photo upload (<see cref="UPLOAD_PATH"/>, its route refuses a longer body unread): the game's pictures are the local trophy shots' (<see cref="ShotJpeg"/>), so the same as <see cref="ShotMaxBytes"/>.</summary>
    public const int PhotoMaxBytes = ShotMaxBytes;
    /// <summary>The uploads (a picture or a thumbnail) one account may store in a day and their bytes (in memory, <see cref="PhotoAdmit"/>): a hunt's trophy shots, camera photos and shot screenshots are a few hundred KB each.</summary>
    public const int PhotosPerDay = 2000;
    public const long PhotoBytesPerDay = 1L << 30;
    /// <summary>The photos (heartbeat event 4) one hunt may ask for: a hunt asks for a trophy shot a harvest, its automatic shot screenshots and the camera's photos. Past it the event gets no row and no link, but a photo discard (update 12).</summary>
    public const int PhotosPerHunt = 2000;
    // the client often exits without disconnect: an open expedition with no heartbeat for this long has ended
    // (the client sends heartbeats about every 20 s)
    public const int HEARTBEAT_TIMEOUT = 120;
    /// <summary>Seconds after its start a hunt that never had a heartbeat (`last_seen` null) is closed, at its start, with no distance (<see cref="CloseStale"/>): loading a reserve takes minutes on a slow PC, so this is far longer than <see cref="HEARTBEAT_TIMEOUT"/>; a first heartbeat after it reopens the hunt.</summary>
    public const int NoHeartbeatTimeout = 1800;
    /// <summary>Seconds between the client's heartbeats, about (the comment above); `admin traffic` calls a silence of three of them a gap (<see cref="Traffic.DefaultGapSeconds"/>).</summary>
    public const int HEARTBEAT_INTERVAL = 20;
    /// <summary>The time of the stale checks and heartbeats; a test sets it.</summary>
    public Func<double> Clock { get; set; } = Py.Now;
    /// <summary>The archive of profiles to claim, which a ban reads to hold the banned account's (<see cref="Holds.HoldForBan"/>); set by the server and the command line.</summary>
    public Archive? OldProfiles { get; set; }
    IpBans? ips;
    /// <summary>The addresses of the accounts and the bans of addresses: the state's own until the server or the command line sets the one with the settings' trusted proxies and Cloudflare rule (<see cref="IpBans.For"/>).</summary>
    public IpBans Ips { get => ips ??= new(Store, [], null, () => (long)Clock()); set => ips = value; }

    SessionGuard? guard;
    /// <summary>The rules against a copied cookie session (#1761): the server's own, with the settings' website peers and rule modes when the server has them.</summary>
    public SessionGuard Guard { get => guard ??= new(Store, () => (long)Clock()); set => guard = value; }

    public const long SYSTEM_SENDER = 1024;  // the id this server gives its notice sender (Chat inbox)
    public const long SERVICE = 45;  // item type of premium services (unlimited ammo/fuel); no item is delivered for them
    public const long LICENSE = 13;  // item type of the licenses (species, reserve); the facts file's `LICENSE` type
    public const long DefaultAvatar = 1000000;  // the picture of a new account: the first one of the avatar list
    /// <summary>Metadata keys of a placed item: the items table has no columns for them (see <see cref="Items"/>). The position
    /// is in millimetres, the direction x 1000 and the reserve is the web's number (from 1) of the hunt's reserve.
    /// <see cref="CLONE"/> marks a box the in-game page copied out of the lodge's unlimited ammunition (its value is the page's placeholder guid); neither the game nor a reply shows it.
    /// <see cref="HIDDEN"/> marks a lodge stack of an ammunition that has an older one in the lodge while unlimited ammunition is on (<see cref="RefillAmmo"/>): the row is kept, but no read
    /// of the game or the page lists it and no request moves or changes it (<see cref="Shown"/>).</summary>
    public const string POSITION = "__position", DIRECTION = "__direction", RESERVE = "__reserve", CLONE = "__clone", HIDDEN = "__hidden";
    /// <summary>SQL condition on an items row: not a hidden lodge stack (<see cref="HIDDEN"/>).</summary>
    const string Shown = $"NOT (slot = 0 AND json_extract(metadata, '$.{HIDDEN}') IS NOT NULL)";
    // Inventory/buy `wallet` → (wallet currency, catalogue price key); em$ pays `price`, gm$ the catalogue's `silver_price`; a sale of the operator may lower either (see Price)
    static readonly Dictionary<string, (string Currency, string Key)> WALLETS = new(StringComparer.OrdinalIgnoreCase) { ["GOLD"] = ("em", "price"), ["SILVER"] = ("gm", "silver_price") };
    public static readonly byte[] BUY_FAILED = "{\"success\": false}"u8.ToArray();  // not for sale or over the balance
    const int MaxBuyAmount = 1000;
    // connect keys that differ by launched reserve (locations and locations_descr are the
    // same for every reserve); taken from that reserve's connect (the facts file's)
    static readonly string[] RESERVE_KEYS = ["populations", "species_ammo"];
    const long COLOUR = 4294967040;

    /// <summary>The starting data of an account: items and wallet from src (a connect reply), skills from its levels. The one source an importer's rows replace (call inside the account's transaction).</summary>
    void Seed(Db con, JsonObject src)
    {
        var rows = src["inventory"]!["items"]!.AsArray();
        // never more of an item than a player may own (OwnLimit): the kit is the connect sample's
        var over = Excess<JsonNode?>(rows, i => Py.L(i!["item_id"]), i => Py.L(i!["slot"]) > 0 || i["position"] is not null, i => long.Parse(Py.Str(i!["guid"]))).ToHashSet();
        foreach (var i in rows.Where(r => !over.Contains(r)))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, ?, ?, ?)",
                     long.Parse(Py.Str(i!["guid"])), i["item_id"], i["slot"], Py.Dumps(i["metadata"]), i["units"]);
        SettleEquipped(con);  // a kit that puts an ammunition beside a weapon or barrel it does not fit (#1680) leaves it in the lodge
        foreach (var (currency, amount) in src["wallet"] as JsonObject ?? new JsonObject())
            con.Exec("INSERT INTO wallet (account_id, currency, amount) VALUES ($a, ?, ?)", currency, amount);
        var seeded = SeedSkills(Py.Truthy(src["skills"]) ? src["skills"]!.AsObject() : new JsonObject());
        foreach (var (kind, key, xp) in seeded.Where(r => r.Kind != "weapon"))
            con.Exec("INSERT OR IGNORE INTO skills (account_id, kind, key, xp) VALUES ($a, ?, ?, ?)", kind, key, xp);
        foreach (var (key, xp) in OneSkillPerWeaponType(seeded.Where(r => r.Kind == "weapon").Select(r => (r.Key, r.Xp))))
            con.Exec("INSERT OR IGNORE INTO skills (account_id, kind, key, xp) VALUES ($a, ?, ?, ?)", "weapon", key, xp);
        AddAddonSkills(con);  // the connect sample's lists end before them
        AddMissingLoadouts(con);  // one per unit of the loadout item
    }

    /// <summary>The tracking and spotting rows of the add-ons' species (facts `addons`) at a new player's XP, for the account of <paramref name="con"/> where it has the slot below and not this one:
    /// <see cref="SkillNumbers"/> builds its lists by position, so a list is extended only at its end. Writes nothing the second time.</summary>
    public void AddAddonSkills(Db con)
    {
        foreach (var species in facts.Addons.Values.Select(a => a.Species).Order())  // ascending: the second add-on's slot follows the first's
            con.Exec("INSERT OR IGNORE INTO skills (account_id, kind, key, xp) SELECT $a, kind, ?, ? FROM skills WHERE account_id = $a AND kind IN ('spotting', 'tracking') AND key = ?",
                     species, Skills.FRESH_XP, species - 1);
    }

    /// <summary><see cref="AddAddonSkills"/> for every account at once, for the server's start: one read, and when some account lacks a row, one transaction that writes the missing ones alone.</summary>
    void AddMissingAddonSkills()
    {
        var species = facts.Addons.Values.Select(a => a.Species).Order().ToList();
        if (species.Count == 0) return;
        using var all = Store.Open();
        if (all.UncheckedRows("SELECT 1 FROM skills s WHERE s.kind IN ('spotting', 'tracking') AND s.key = " + (species[0] - 1)
                + " AND (SELECT COUNT(*) FROM skills t WHERE t.account_id = s.account_id AND t.kind = s.kind AND t.key IN (" + string.Join(',', species) + ")) < " + species.Count + " LIMIT 1").Count == 0)
            return;
        all.Begin();
        foreach (var id in species)  // ascending, as AddAddonSkills
            all.Unchecked(string.Create(CultureInfo.InvariantCulture, $"INSERT OR IGNORE INTO skills (account_id, kind, key, xp) SELECT account_id, kind, {id}, {Skills.FRESH_XP} FROM skills WHERE kind IN ('spotting', 'tracking') AND key = {id - 1}"));
        all.Commit();
    }

    /// <summary>The longest a hunting tower takes to build or to come down, in real seconds. It must equal the build time of the tower in the signed content: the game sends the end it computed from that value, and content
    /// from before the change sends 24 hours.</summary>
    const long TowerSeconds = 4 * 60 * 60;

    /// <summary>The deployable hunting towers (`DEPLOYABLE_HUNTING_TOWER_01` and `_02`).</summary>
    static readonly long[] TowerItems = [357, 526];

    /// <summary>A start's pass: a stored tower that is building (`is_constructing` 1) or coming down (-1) and ends more than <see cref="TowerSeconds"/> from now ends then instead. Reports are cut to the same length, so only towers
    /// stored before that change; no end ever moves later.</summary>
    void ShortenTowerTimes()
    {
        var latest = (long)Clock() + TowerSeconds;
        var late = $"item_id IN ({string.Join(", ", TowerItems)}) AND json_extract(metadata, '$.is_constructing') IN (1, -1) AND json_extract(metadata, '$.deployable_timestamp') > ";
        List<long> accounts;
        using (var all = Store.Open())  // one read over every account (`Unchecked`: Db refuses a per-player table without `$a`; it takes no parameters), so only an account that has such a tower takes the write lock
            accounts = [.. all.UncheckedRows($"SELECT DISTINCT account_id FROM items WHERE {late}{latest.ToString(CultureInfo.InvariantCulture)}").Select(r => (long)r[0])];
        var shortened = 0;
        foreach (var id in accounts)
        {
            using var con = Store.Open(id);
            shortened += con.Exec($"UPDATE items SET metadata = json_set(metadata, '$.deployable_timestamp', ?1) WHERE account_id = $a AND {late}?1", latest);
        }
        if (shortened > 0)
            Console.WriteLine($"hunting towers: {shortened} end time(s) shortened");
    }

    /// <summary>The next id of a table keyed (account_id, id): ids are per account, and restored rows keep the zip's.
    /// Call inside a transaction.</summary>
    static long NextId(Db con, string table, string column) =>
        (long)con.Scalar($"SELECT COALESCE(MAX({column}), 0) + 1 FROM {table} WHERE account_id = $a")!;

    /// <summary>Rows in the connect reply's inventory.items shape (guid as a string). A placed item keeps its
    /// `position` and `direction` in the metadata under <see cref="POSITION"/> and <see cref="DIRECTION"/>; they leave it
    /// here as the row's own members. The row has no reserve: <see cref="RESERVE"/> is dropped. A hidden lodge stack (<see cref="HIDDEN"/>) is left out unless <paramref name="all"/>.
    /// A feeder's shown fields are those of the time <paramref name="now"/> (<see cref="Feeders.Refresh"/>).
    /// The game reads a `guid` sent as a number, and an integer field or metadata value sent as a float or string, as 0, so keep the JSON types. Rows of all maps are sent: the game skips those outside the loaded one.
    /// Metadata it needs on a placed item, all integers (other classes have none), so a restore or an edit must keep it: tree stand `tree_shape_key`, `tree_shape_position_x/y/z`; rifle rest `erect_stance`;
    /// tower `deployable_timestamp`, `is_constructing`; feeder `bait_amount`, `bait_attractiveness`, `penalty_remaining`, `reserve`.</summary>
    public static JsonArray Items(Db con, double now, bool all = false) => new(con.Rows($"SELECT guid, item_id, slot, metadata, units FROM items WHERE account_id = $a AND {(all ? "1" : Shown)} ORDER BY guid").Select(r =>
    {
        var metadata = JsonNode.Parse((string)r[3])!.AsObject();
        Feeders.Refresh(metadata, now);
        var row = new JsonObject { ["item_id"] = Py.FromSql(r[1]), ["slot"] = Py.FromSql(r[2]), ["guid"] = Py.Str(Py.FromSql(r[0])) };
        metadata.Remove(RESERVE);
        metadata.Remove(CLONE);
        metadata.Remove(HIDDEN);
        foreach (var (key, member) in new[] { (POSITION, "position"), (DIRECTION, "direction") })
            if (metadata.TryGetPropertyValue(key, out var value))
            {
                metadata.Remove(key);
                row[member] = value;
            }
        row["metadata"] = metadata;
        row["units"] = Py.FromSql(r[4]);
        return (JsonNode?)row;
    }).ToArray());

    /// <summary>Add amount (negative: spend) to a wallet currency (call inside a transaction); return the new balance, or
    /// null when the currency is missing or the balance would drop below 0. A change is logged (`wallet_log`, the wallet history) with its
    /// summary and the item ids it bought, its `base` (baseAmount: what it would have been without a bonus; default amount) and the bonus event
    /// (an events_log id; default none). A reward under a bonus passes both: the harvest, mission, daily and community rewards do.</summary>
    public static JsonNode? AddCurrency(Db con, string currency, object amount, string summary, IReadOnlyCollection<long>? itemIds = null,
                                        double? baseAmount = null, long? bonusEvent = null)
    {
        if (con.Exec("UPDATE wallet SET amount = amount + ?1 WHERE account_id = $a AND currency = ?2 AND amount + ?1 >= 0", amount, currency) == 0)
            return null;
        var balance = Py.FromSql(con.Rows("SELECT amount FROM wallet WHERE account_id = $a AND currency = ?", currency)[0][0]);
        con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base, bonus_event, bundle) VALUES ($a, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                 (long)Py.Now(), currency, Convert.ToDouble(amount), Py.D(balance), summary, Py.Dumps(new JsonArray([.. (itemIds ?? []).Select(i => (JsonNode?)i)])),
                 baseAmount ?? Convert.ToDouble(amount), bonusEvent, summary == PAYMENT ? 0L : null);  // every payment says it names its bundle: 0, none (PriceRefunds.cs)
        return balance;
    }

    /// <summary>Add a slot-0 row with a full stack per item id and queue their update 10 (call inside a transaction).
    /// info(item_id) is the definition sent along; units as in every inventory row: null unless the definition has a
    /// stack size. Returns the new rows' guids, in order of the item ids; a purchase left for a guid is dropped (<see cref="Charge"/> records its own after).</summary>
    public static long[] Deliver(Db con, IEnumerable<long> itemIds, Func<long, JsonObject?> info)
    {
        var rows = new JsonArray();
        var infos = new OrderedDictionary<long, JsonObject?>();
        var guids = new List<long>();
        foreach (var itemId in itemIds)
        {
            infos[itemId] = info(itemId);
            var units = infos[itemId]!["units"];
            units = units is null || Is(units, -2) ? null : units;
            var guid = NextId(con, "items", "guid");
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', ?)", guid, itemId, units);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);  // a guid is reused once its row is gone: the old copy's price is not this one's
            guids.Add(guid);
            if (itemId == LoadoutItem)
                AddLoadout(con);
            rows.Add(new JsonObject
            {
                ["item_id"] = itemId, ["slot"] = 0, ["guid"] = guid.ToString(), ["metadata"] = new JsonObject(), ["units"] = C(units),
            });
        }
        con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject
        {
            ["items"] = new JsonObject { ["items"] = rows, ["infos"] = new JsonArray(infos.Values.Select(C).ToArray()) },
            ["update"] = 10,
        }));
        return [.. guids];
    }

    /// <summary>skills rows from the connect's integer `skills` levels: the start XP of each level, at least a fresh skill's.</summary>
    public static List<(string Kind, long Key, double Xp)> SeedSkills(JsonObject levels)
    {
        static (string, long, double) Row(string kind, long key, JsonNode? level) => (kind, key, Math.Max(Skills.Threshold(Py.L(level)), Skills.FRESH_XP));
        var rows = new List<(string, long, double)>();
        foreach (var kind in new[] { "spotting", "tracking" })
        {
            var lv = G(levels, kind, new JsonArray())!.AsArray();
            for (var i = 0; i < lv.Count; i++)
                rows.Add(Row(kind, i, lv[i]));
        }
        if (Py.Truthy(levels["weapon"]))
            foreach (var (w, level) in levels["weapon"]!.AsObject())
                rows.Add(Row("weapon", long.Parse(w), level));
        return rows;
    }

    /// <summary>Store heartbeat events in one transaction; return this heartbeat's updates.
    ///
    /// Updates queued by earlier heartbeats come first. A harvest (event 3) gets its trophy score (update 6) in the
    /// *next* heartbeat and its gold (update 15, new balance) in this one; a photo request (event 4) gets its upload URL
    /// (update 11) right away. An item consumed (event 6) loses `quantity` units (a negative quantity
    /// refills); at 0 (a consumable or an ammunition never goes below it: -1 is an unlimited stack to the game) a stack moves to slot 0 like the client's record and stays until the next connect: the game's own report of it with quantity 0 deletes it when <paramref name="dropsWhenUsedUp"/> names it, or it is a spare ammunition box (<see cref="DropUsedUp"/>).
    /// uploadUrl(photo_id, part) builds the local upload URL. harvestPage(con, event3, spawn_event7, expedition_id,
    /// reserve_id, score, score_type) builds the /game/user/harvest/&lt;kill_id&gt; reply stored for the kill, in the
    /// latest expedition. trophy(event3, spawn_event7, event22, last_hit) returns (score, score_type, css).
    /// ammoCheck(hit, species, coat, hunt event) returns (toast update, notice message, why) for a non-permitted hit, else null: the toast comes
    /// with the next heartbeat, the message lands in the inbox, and a kill with any such hit is disqualified. The species and coat are the animal's sighting's, the hunt event the hunt's (<see cref="HuntEvent"/>).
    /// skillUpdates(con, event, sighting) applies a spot's, clue's or hit's skill XP and returns its level-up toasts,
    /// which also come with the next heartbeat. An item metadata event (23) merges its keys into the item's (dog XP and
    /// stamina; a feeder's `bait_amount` is a refill, <see cref="Feeders.Refill"/>; `bear_baited` on a placed feeder of the account starts its penalty, <see cref="Feeders"/>, and saves nothing) and pays the SILVER `rewards` of the connect's `dog_skills` rows its experience newly crosses (update 15). Item
    /// placement and units: an item placed (event 25 position and direction, then event 8 slot 23), picked up (event 8 with
    /// another slot) and units moved between stacks (event 33); see <see cref="MoveUnits"/>. mission(con, event, updates) runs after each event
    /// (<see cref="MissionEvent"/>): it finishes the objectives the event meets, and the update 15 of a finished mission goes into `updates`.
    /// gmMultiplier (the multiplier of <see cref="GmAt"/>) multiplies a harvest's css before it is sent (update 6, which the game shows as the reward) and paid.
    /// standingAt (<see cref="Position"/>) is where the player stands; the hunt adds the walk from its last position (<see cref="Walk"/>).
    /// credit (<see cref="TryCredit"/>) is asked for each harvest (event 3) with the connection and the event's stored row: true when the harvest is not this account's (the shooter's, written in this transaction, or a second one of the animal) and is dropped here;
    /// false (also when the shooter's write failed and was undone) leaves it the account's. isFeeder(item id) is true for a feeder, the items whose event 23 `bait_amount` is a refill.
    /// A photo request (event 4) past the <see cref="PhotosPerHunt"/> the account made since its latest hunt's first event (<see cref="HuntPhotoRequests"/>) gets no row and no link but the photo discard (update 12, with the request's hash), which the game
    /// answers by dropping the pending photo; photosRefused gets the cap's text. A move (event 8) that `fits(item, slot)` refuses (a weapon, <see cref="SlotFits"/>) puts the item in the lodge, not back where it was,
    /// which a later move may take.</summary>
    public static JsonArray Heartbeat(Db con, double now, JsonArray events, Func<long, string, string> uploadUrl,
                                      Func<Db, JsonObject, JsonObject, JsonNode?, JsonNode?, JsonNode?, string?, JsonObject> harvestPage,
                                      Func<JsonObject, JsonObject, JsonObject, JsonObject?, (JsonNode? Score, string? Type, double Css)> trophy,
                                      Func<JsonObject, JsonNode?, JsonNode?, HuntRule, (JsonObject Toast, string Message, Unethical Why)?> ammoCheck,
                                      Func<Db, JsonObject, JsonObject?, (List<JsonObject> Toasts, double? HitXp)> skillUpdates, JsonNode? dogSkills, Func<long, bool> isDog,
                                      Action<Db, JsonObject, JsonArray> mission, Func<JsonObject, bool, (double Score, string Text)> pickupScore, Func<long, long?> box, Func<long, bool> dropsWhenUsedUp, Func<long, bool> isAmmo,
                                      double gmMultiplier = 1, (double X, double Z)? standingAt = null, long? gmEvent = null,
                                      Func<Db, JsonObject, long, JsonArray, bool>? credit = null, Func<long, bool>? isFeeder = null, Action<Db>? parkMisfits = null,
                                      Action<string>? photosRefused = null, Action<Db, HitJudged>? recordHit = null, KillRecorder? recordKill = null, string? settings = null,
                                      HarvestCheck? checkHarvest = null, Action<Db, JsonObject, long>? checkPickup = null, Action<Db>? beforeCommit = null, Func<bool>? otherRunMayHold = null,
                                      Func<long, long, bool>? fits = null)
    {
        // a harvest's kill id reads all the account's restored photos and payments (NextKillId): read them once before the lock, so the disk reads are not made while the
        // heartbeats of every player wait for it (#1159); the transaction reads them again, from memory
        if (events.OfType<JsonObject>().Any(e => Is(e["event"], 3)))
            NextKillId(con);
        con.Begin();
        // a late heartbeat reopens the hunt a stale close ended (SilentClose; every other close ends elsewhere);
        // its statistics are counted again when it closes, and its distance is the walk measured up to then, which goes on
        // held_reported: a hunt an older server stored (NULL) goes on under this one, so it may get its hunt line (HoldReport.cs)
        con.Exec("UPDATE expeditions SET end_ts = NULL, stats = NULL, distance = NULL, held_reported = COALESCE(held_reported, 0) WHERE account_id = $a AND " + SilentClose
                 + " AND id = (SELECT MAX(id) FROM expeditions WHERE account_id = $a)");
        if (standingAt is { } at)
            Walk(con, now, at);
        // `max_gap`: the longest silence between two of the hunt's heartbeats so far (#1613); the right side of a SET reads the row as it was, so last_seen is the previous heartbeat's
        con.Exec("UPDATE expeditions SET max_gap = MAX(COALESCE(max_gap, 0), ?1 - COALESCE(last_seen, ?1)), last_seen = ?1 WHERE account_id = $a AND end_ts IS NULL", now);
        var updates = new JsonArray(con.Rows("SELECT id, body FROM pending WHERE account_id = $a ORDER BY id").Select(r => JsonNode.Parse((string)r[1])).ToArray());
        con.Exec("DELETE FROM pending WHERE account_id = $a");
        var huntEvent = HuntEvent(con);  // the heartbeat's events are the latest hunt's
        long? asked = null;  // the hunt's photo requests so far: counted once, then on through the batch (each event is stored as it comes)
        var equippedMoved = false;  // an item moved in or out of an equipped slot: one line for the heartbeat (#932)
        var parked = new Dictionary<long, (long Slot, long Item)>();  // by guid: the weapons a move named a slot they do not fit
        var bodies = new string[events.Count];  // as stored
        for (var i = 0; i < bodies.Length; i++)
            bodies[i] = Py.Dumps(events[i]);
        var repeated = MarkEvents(con, events, bodies);  // the first events, stored by the heartbeat before: its answer was lost (#2375)
        var (index, again) = (-1, 0);  // `again`: the scores given once more, which go before the queued updates, whose harvests are newer
        foreach (var node in events)
        {
            index++;
            if (node is not JsonObject e) continue;
            // a pickup is counted once a hunt anyway, and the game waits for its update 7
            if (index < repeated && !Is(e["event"], 24) && !Is(e["event"], 36))
            {
                if (Is(e["event"], 4))
                    updates.Add(PhotoAgain(con, e, uploadUrl));
                else if (Is(e["event"], 3) && ScoreAgain(con, e, bodies[index], updates) is { } scored)
                    updates.Insert(again++, scored);
                continue;
            }
            JsonNode? species = null;
            long? killed = null;  // the kill this event made: its missions are recorded in its context (CountedBy)
            var eventId = con.Insert("INSERT INTO events (account_id, event, body, ts) VALUES ($a, ?, ?, ?)", e["event"], bodies[index], now);
            // a picked-up carcass, or a spot or clue of one seen in this hunt: on the hunt page, and counted nowhere
            // a spot or a clue is a carcass's only when no living animal with its number was sighted before it in the hunt
            var carcass = Is(e["event"], 3) ? Facts.IsCarcass(e)
                : (Is(e["event"], 11) || Is(e["event"], 12)) && Facts.IsCarcassSighting(SpawnBefore(con, e["individual"], eventId));
            if (Is(e["event"], 3) && !carcass && credit?.Invoke(con, e, eventId, updates) == true)
            {
                con.Exec("DELETE FROM events WHERE account_id = $a AND id = ?", eventId);  // not this account's harvest: nothing of it stays here
                continue;
            }
            if (Is(e["event"], 1) || Is(e["event"], 11) || Is(e["event"], 12))
            {
                var seen = LatestSighting(con, e["individual"], eventId);
                var sighting = seen?.Body;
                species = sighting?["species"];
                var (toasts, hitXp) = carcass ? ([], null) : skillUpdates(con, e, sighting);
                foreach (var toast in toasts)
                    con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(toast));
                var warning = Is(e["event"], 1) ? ammoCheck(e, species, sighting?["texture"], huntEvent) : null;
                if (warning is { } w)
                {
                    con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(w.Toast));
                    con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, ?, ?)", SYSTEM_SENDER, w.Message, (long)Py.Now());
                }
                if (Is(e["event"], 1))
                    recordHit?.Invoke(con, new(e, eventId, seen, huntEvent, warning?.Why, hitXp));
            }
            else if (Is(e["event"], 21))
                recordHit?.Invoke(con, new(e, eventId, null, huntEvent, null, null));
            if (Is(e["event"], 6) && Py.IsDigit(Py.Str(G(e, "item", ""))))  // quantity 0: the game's report of a row it was sent with 0 units, once per connect and row (it lists the rows the server still has at 0)
            {
                var guid = long.Parse(Py.Str(e["item"]));
                if (Py.Truthy(G(e, "quantity", 0)))
                {
                    // a negative quantity refills, up to the catalogue's stack size and never lowering a larger stack; an item without a stack size is not refilled
                    var cap = con.Scalar("SELECT item_id FROM items WHERE account_id = $a AND guid = ?", guid) is long itemId ? box(itemId) ?? 0 : 0;
                    con.Exec("UPDATE items SET units = CASE WHEN units - ?1 > units THEN MAX(units, MIN(units - ?1, ?3)) ELSE units - ?1 END, slot = CASE WHEN units - ?1 <= 0 THEN 0 ELSE slot END"
                             + $" WHERE account_id = $a AND guid = ?2 AND units IS NOT NULL AND {Shown}", G(e, "quantity", 0), guid, cap);
                    // a spent consumable or ammunition box stops at 0 (the game reports exactly 0 at a connect, not a negative count); the row and its guid stay until then
                    if (con.Scalar("SELECT item_id FROM items WHERE account_id = $a AND guid = ? AND units < 0", guid) is long spent && (dropsWhenUsedUp(spent) || isAmmo(spent)))
                        con.Exec("UPDATE items SET units = 0 WHERE account_id = $a AND guid = ?", guid);
                }
                else if (Py.IsNum(e["quantity"]))
                    DropUsedUp(con, guid, dropsWhenUsedUp, isAmmo, otherRunMayHold);  // the game's explicit 0: it holds no units of this row, its guid can go (a missing or null quantity is no report)
            }
            else if (Is(e["event"], 23) && Py.IsDigit(Py.Str(G(e, "item", ""))) && e["metadata"] is JsonObject hit && hit.ContainsKey("bear_baited"))
            {
                // The game checks the feeder's range itself before sending it and the value does not matter, so neither is checked here. Open: whether a host's game can name another player's feeder; ignored for now.
                // a hit on an animal a feeder is baiting: the game reports it on the feeder and the penalty starts now (the metadata is not saved); on any other item nothing happens
                var guid = long.Parse(Py.Str(e["item"]));
                if (con.Scalar($"SELECT item_id FROM items WHERE account_id = $a AND guid = ? AND slot = {PLACED_SLOT} AND {Shown}", guid) is long feederId && isFeeder?.Invoke(feederId) == true)
                    con.Exec($"UPDATE items SET metadata = json_patch(metadata, ?) WHERE account_id = $a AND guid = ? AND {Shown}",
                             Py.Dumps(new JsonObject { ["shot_ts"] = (long)now }), guid);
            }
            else if (Is(e["event"], 23) && Py.IsDigit(Py.Str(G(e, "item", ""))) && e["metadata"] is JsonObject metadata)
            {
                var dog = con.Rows("SELECT item_id, json_extract(metadata, '$.experience') FROM items WHERE account_id = $a AND guid = ?", long.Parse(Py.Str(e["item"]))).FirstOrDefault();
                if (dog is not null && TowerItems.Contains(Convert.ToInt64(dog[0]))
                    && metadata["is_constructing"] is { } constructing && Py.IsNum(constructing) && Py.L(constructing) is 1 or -1
                    && metadata["deployable_timestamp"] is { } end && Py.IsNum(end) && Py.D(end) > (long)now + TowerSeconds)
                {
                    metadata = metadata.DeepClone().AsObject();
                    metadata["deployable_timestamp"] = (long)now + TowerSeconds;
                }
                if (dog is not null && isDog(Convert.ToInt64(dog[0])) && metadata.ContainsKey("experience"))
                {
                    metadata = metadata.DeepClone().AsObject();
                    if (metadata["experience"] is not { } xp || !Py.IsNum(xp)) metadata.Remove("experience");  // null or text would erase the stored value
                    else
                    {
                        // Only gm$: the ribbon trophy and skills are not stored, the game and website show them from the experience (adding them as rewards would give them twice).
                        // a dog's levels pay once: the stored experience only grows, and each level with a SILVER reward crossed is paid
                        var old = dog[1] is long or double ? Convert.ToDouble(dog[1]) : 0;
                        var paid = Arr(dogSkills).OfType<JsonObject>().Where(r => Py.IsNum(r["xp"]) && Py.D(r["xp"]) > old && Py.D(r["xp"]) <= Py.D(xp))
                            .SelectMany(r => Arr(r["unlocks"]).OfType<JsonObject>().Where(u => (string?)u["type"] == "rewards"))
                            .SelectMany(u => Arr(u["data"]).OfType<JsonObject>().Where(x => (string?)x["type"] == "SILVER" && Py.IsNum(x["amount"])))
                            .Sum(x => Py.L(x["amount"]));
                        if (paid > 0 && AddCurrency(con, "gm", paid, "Dog level reward.") is { } balance)
                            updates.Add(new JsonObject { ["amount"] = balance, ["type"] = "gm", ["update"] = 15 });
                        if (Py.D(xp) < old) metadata["experience"] = old;
                    }
                }
                if (metadata.ContainsKey("bait_amount")
                    && con.Rows($"SELECT item_id, metadata FROM items WHERE account_id = $a AND guid = ? AND {Shown}", long.Parse(Py.Str(e["item"]))).FirstOrDefault() is { } feeder
                    && isFeeder?.Invoke((long)feeder[0]) == true)
                {
                    // a feeder (its catalogue row has `bait_item`): bait added restarts its timers (Feeders.Refill); the game also sends the amount when it is eaten, which changes nothing; the shown fields come from the model at reply time
                    metadata = metadata.DeepClone().AsObject();
                    var added = metadata["bait_amount"];
                    metadata.Remove("bait_amount");
                    if (Py.IsNum(added) && Feeders.Refill(Parse(feeder[1]), Math.Clamp(Py.L(added), 0, Feeders.MaxAmount), now) is { } fields)
                        foreach (var (key, value) in fields)
                            metadata[key] = value!.DeepClone();
                }
                con.Exec($"UPDATE items SET metadata = json_patch(metadata, ?) WHERE account_id = $a AND guid = ? AND {Shown}",
                         Py.Dumps(metadata), long.Parse(Py.Str(e["item"])));
            }
            else if (Is(e["event"], 25) && ItemGuid(e["item"]) is { } placed && Vec(e, "position") is { } position)
            {
                // the placement waits for event 8 (slot 23); the reserve is the hunt's. A missing direction removes the old one
                var reserve = con.Rows("SELECT reserve FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1").FirstOrDefault()?[0];
                con.Exec($"UPDATE items SET metadata = json_patch(metadata, ?) WHERE account_id = $a AND guid = ? AND {Shown}", Py.Dumps(new JsonObject
                {
                    [POSITION] = position, [DIRECTION] = Vec(e, "direction"), [RESERVE] = Py.FromSql(reserve),
                }), placed);
            }
            else if (Is(e["event"], 8) && ItemGuid(e["item"]) is { } moved && Py.IsInt(e["slot"]))
            {
                var row = con.Rows($"SELECT slot, item_id FROM items WHERE account_id = $a AND guid = ? AND {Shown}", moved).FirstOrDefault();
                var slot = Py.L(e["slot"]);
                if (row is not null && fits?.Invoke(Convert.ToInt64(row[1]), slot) == false)
                {
                    parked.TryAdd(moved, (slot, Convert.ToInt64(row[1])));
                    slot = 0;
                }
                // (without the removal a picked-up item would be placed again at the next connect)
                // a slot other than 23 is a pick-up: the item keeps no placement
                con.Exec("UPDATE items SET slot = ?1, metadata = CASE WHEN ?1 = 23 THEN metadata"
                         + $" ELSE json_remove(metadata, '$.__position', '$.__direction', '$.__reserve') END WHERE account_id = $a AND guid = ?2 AND {Shown}",
                         slot, moved);
                equippedMoved |= row?[0] is long before && (Equips(before) || Equips(slot));
            }
            else if (Is(e["event"], 33))
                MoveUnits(con, e);
            else if (Is(e["event"], 32) && Py.IsInt(e["hash"]))
                NoteUploadDone(con, e);
            else if (Is(e["event"], 3))
                killed = Py.L(StoreHarvest(con, e, trophy, ammoCheck, harvestPage, gmMultiplier, gmEvent, gold => updates.Add(gold), record: recordKill, settings: settings, check: carcass ? null : checkHarvest)["kill_id"]);
            // the hunt's photos are all asked for (this request is already counted)
            else if (Is(e["event"], 4) && (asked = asked is { } prior ? prior + 1 : HuntPhotoRequests(con)) > PhotosPerHunt)
            {
                updates.Add(new JsonObject { ["hash"] = C(e["hash"]), ["update"] = 12 });
                photosRefused?.Invoke($"{PhotosPerHunt} photos a hunt");
            }
            else if (Is(e["event"], 4))
            {
                // a trophy shot of an animal whose harvest went to the member who shot it (TryCredit, harvest_links) is that member's kill's photo: its row is his, and this account's game uploads it (UploadReply).
                // The link is used up by that first trophy shot: any later one is this account's own
                var link = Is(e["photo_type"], TrophyShot)
                    ? con.Rows("SELECT id, owner, kill_id FROM harvest_links WHERE account_id = $a AND individual = ?1"
                               + " AND spawn IS (SELECT MAX(id) FROM events WHERE account_id = $a AND event = 7 AND individual = ?1) ORDER BY id DESC LIMIT 1", e["individual"]).FirstOrDefault()
                    : null;
                if (link is not null)
                    con.Exec("DELETE FROM harvest_links WHERE account_id = $a AND id = ?", link[0]);
                var newId = NextPhotoId(con);
                // `spawn` is the latest sighting of either kind: SightingId's living-animal-over-carcass rule does not apply to photos (on purpose).
                var photoId = link is null
                    ? con.Insert($"INSERT INTO photos (id, account_id, hash, photo_type, shot_id, individual, spawn, ts)"
                                 + $" VALUES ({newId}, $a, ?, ?, ?, ?, (SELECT MAX(id) FROM events WHERE account_id = $a AND event = 7 AND individual = ?5), ?6)",
                                 e["hash"], e["photo_type"], e["shot_id"], e["individual"], e["individual"], now)
                    : con.Sharing((long)link[1]).Insert($"INSERT INTO photos (id, account_id, hash, photo_type, shot_id, individual, kill_id, taker, ts) VALUES ({newId}, $a, ?, ?, ?, ?, ?, ?, ?)",
                                                         e["hash"], e["photo_type"], e["shot_id"], e["individual"], link[2], con.Account, now);
                updates.Add(PhotoLink(e, photoId, uploadUrl));
            }
            else if (Is(e["event"], 24) || Is(e["event"], 36))  // a pickup or shed antler: the game asks every second until update 7 answers it
            {
                // a pickup in a hunt that already closed (a heartbeat after its close): its statistics are counted again
                con.Exec("UPDATE expeditions SET stats = NULL WHERE account_id = $a AND end_ts IS NOT NULL"
                         + " AND id = (SELECT MAX(id) FROM expeditions WHERE account_id = $a)");
                // the score goes with the stored event, for the hunt's statistics; the game shows update 7's `score` text as it is (a present's is its reward, see PresentEvent)
                var (score, text) = pickupScore(e, Is(e["event"], 36));
                con.Exec("UPDATE events SET body = json_set(body, '$.score', ?) WHERE account_id = $a AND id = ?", score, eventId);
                updates.Add(new JsonObject { ["collectable_id"] = C(e["collectable_id"]), ["score"] = text, ["update"] = 7 });
                checkPickup?.Invoke(con, e, eventId);
            }
            if (carcass)
            {
                // no mission, daily mission, challenge or community goal hears of it, its spot and clues included; the flag keeps it out of a rolled-back server's missions and boards too
                FlagCarcass(con, eventId, killed, now);
                continue;
            }
            if (killed is { } kill)
                CountedBy(con, kill, () => mission(con, e, updates));
            else
                mission(con, e, updates);
        }
        if (equippedMoved)
        {
            parkMisfits?.Invoke(con);  // an ammunition the move left beside a weapon or barrel it does not fit (#1680) goes to the lodge
            LogEquipped(con, "move");
        }
        beforeCommit?.Invoke(con);
        con.Commit();
        LogWeaponsParked(con, parked);
        return updates;
    }

    /// <summary>The photo requests (event 4) the account made since its latest hunt's first event, the heartbeat's own so far included. Every request counts, whoever's row its photo is on (a harvester's trophy shot is the shooter's)
    /// and whether the photo is still there. The index `events_individual` is (account, event, individual, id): the account's event 4 entries are read from it alone, never the rows, and the hunt's are those with an id above `first_event` (the filter is on the entries, not a bound of the range), so the work grows with the account's photo requests of all its hunts, not with its other events.</summary>
    static long HuntPhotoRequests(Db con) =>
        (long)con.Scalar("SELECT COUNT(*) FROM events INDEXED BY events_individual WHERE account_id = $a AND event = 4"
                         + " AND id > COALESCE((SELECT first_event FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1), 0)")!;

    /// <summary>The id of the account's next kill: above its kills, every restored harvest id, every animal of a restored lodge, every kill a gm$ payment row (`CSS Reward (Animal Id: n)`) or a restored picture names (a harvest
    /// moved to another player, <see cref="MoveMpHarvests"/>, leaves its payment behind: its id is not given again). ponytail: kills that already exist, and kills made before a later restore, are not renumbered.</summary>
    static long NextKillId(Db con) => new[]
    {
        NextId(con, "kills", "kill_id"),
        (long)con.Scalar("SELECT COALESCE(MAX(CAST(id AS INTEGER)), 0) + 1 FROM trophies WHERE account_id = $a AND source IN ('/game/user/trophies', '/game/user/harvest')")!,
        (long)con.Scalar("SELECT COALESCE(MAX(CAST(json_extract(s.value, '$.trophy_id') AS INTEGER)), 0) + 1 FROM lodges l, json_each(l.node, '$.animal_slots') s WHERE l.account_id = $a")!,
        (long)con.Scalar("SELECT COALESCE(MAX(CAST(substr(summary, 24) AS INTEGER)), 0) + 1 FROM wallet_log WHERE account_id = $a AND summary LIKE 'CSS Reward (Animal Id: %'")!,
        (long)con.Scalar("SELECT COALESCE(MAX(CAST(json_extract(saved, '$.kill_id') AS INTEGER)), 0) + 1 FROM photos WHERE account_id = $a AND saved IS NOT NULL")!,
    }.Max();

    /// <summary>A harvest (event 3, already stored as the account's last event) is scored and its kill, page, update 6 (into `pending`, unless not `queue`; returned) and gm$ are written; `gold` gets the update 15 of the gm$ paid.
    /// `spawn` stands in for the animal's spawn event when the account's own events have none. `check` (the harvest checks) flags it before it counts; a refused one pays no gm$.</summary>
    static JsonObject StoreHarvest(Db con, JsonObject e, Func<JsonObject, JsonObject, JsonObject, JsonObject?, (JsonNode? Score, string? Type, double Css)> trophy,
                             Func<JsonObject, JsonNode?, JsonNode?, HuntRule, (JsonObject Toast, string Message, Unethical Why)?> ammoCheck,
                             Func<Db, JsonObject, JsonObject, JsonNode?, JsonNode?, JsonNode?, string?, JsonObject> harvestPage, double gmMultiplier, long? gmEvent, Action<JsonObject> gold, JsonObject? spawn = null, bool queue = true,
                             KillRecorder? record = null, string? settings = null, long? spawnRow = null, HarvestCheck? check = null)
    {
        var harvest = Py.Dumps(e);
        var killId = NextKillId(con);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)",
                 killId, e["individual"], e["extended_species"], harvest);
        KillInputs? inputs = null;
        var (e7, disqualified, score, scoreType, css, why) = ScoreKill(con, e, harvest, trophy, ammoCheck, spawn, i => inputs = i, spawnRow);
        var baseCss = css;  // what the harvest pays without the bonus
        css = Py.Round(css * gmMultiplier, 1);  // the confirm-kill screen's "Reward" is round(css): the bonus shows there as it is paid
        var expedition = con.Rows("SELECT id, reserve, launcher, client_version FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1").FirstOrDefault();
        var page = harvestPage(con, e, e7, Py.FromSql(expedition?[0]), Py.FromSql(expedition?[1]), score, scoreType);
        var refused = check?.Invoke(con, e, killId, page, inputs!) == true;
        if (refused)
            css = baseCss = 0;  // refused: it pays nothing, and its flag keeps it off every board and mission
        con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", killId, Py.Dumps(page));
        Aggregates.OnHarvest(con, killId);
        // a harvest in a hunt that already closed (a heartbeat after its close): its statistics are counted again
        con.Exec("UPDATE expeditions SET stats = NULL WHERE account_id = $a AND id = ? AND end_ts IS NOT NULL", Py.FromSql(expedition?[0]));
        var update = new JsonObject
        {
            ["individual"] = C(e["individual"]),
            ["trophy_shot"] = disqualified ? 0 : 1,
            ["score_text"] = disqualified ? "Disqualified " : Py.Truthy(score) ? $"Score: {Py.Fixed(Py.D(score), 4)}" : "No score",
            ["update"] = 6,
            ["score_type"] = scoreType,
            ["score"] = disqualified ? (JsonNode)(-1) : Py.Truthy(score) ? C(score) : 0,
            ["kill_id"] = killId,
            ["css"] = css,
        };
        if (queue)
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(update));
        long? wallet = null;
        long credited = 0;  // the gm$ the wallet took: none when the amount is not above 0 (a score below the minimum) or the wallet refused it
        if (Py.RoundInt(css) > 0)
        {
            // The row's amount can differ by one gm$ from base x multiplier: the CSS is rounded to one decimal before it is paid.
            var balance = AddCurrency(con, "gm", Py.RoundInt(css), $"CSS Reward (Animal Id: {killId})", null,
                                      gmMultiplier == 1 ? null : Py.RoundInt(Py.Round(baseCss, 1)), gmMultiplier == 1 ? null : gmEvent);
            if (balance is not null)
                (wallet, credited) = ((long)con.Scalar("SELECT last_insert_rowid()")!, Py.RoundInt(css));  // the wallet_log row AddCurrency has just inserted
            gold(new JsonObject { ["amount"] = balance, ["type"] = "gm", ["update"] = 15 });
        }
        else if (refused)
            AddCurrency(con, "gm", 0, $"CSS Reward (Animal Id: {killId})");  // a 0 row, so that `rescore` and `ethics` do not pay it later
        record?.Invoke(con, e, killId, new(inputs!, disqualified, why, score, scoreType, (string)update["score_text"]!, css, gmMultiplier, gmMultiplier == 1 ? null : gmEvent,
                                           Py.RoundInt(Py.Round(baseCss, 1)), Py.RoundInt(css), credited, wallet, expedition?[2] as string, expedition?[3] as string, settings));
        return update;
    }

    /// <summary>The guid of an item event's `item` (a string of digits), else null.</summary>
    static long? ItemGuid(JsonNode? item) => Py.IsDigit(Py.Str(item)) && long.TryParse(Py.Str(item), out var guid) ? guid : null;

    /// <summary>`{prefix}_x/y/z` of an event as {x, y, z} whole numbers (millimetres or x 1000, as the client sends them), null
    /// unless the three are numbers within the restore's limit, 2,000,000 metres, in millimetres: 2,000,000,000.</summary>
    static JsonObject? Vec(JsonObject e, string prefix)
    {
        var v = new JsonObject();
        foreach (var axis in "xyz")
        {
            var n = e[$"{prefix}_{axis}"];
            if (!Py.IsNum(n) || Math.Abs(Py.D(n)) > 2_000_000_000) return null;
            v[axis.ToString()] = (long)Math.Round(Py.D(n), MidpointRounding.AwayFromZero);
        }
        return v;
    }

    /// <summary>Event 33 `{item_from, quantity, item_to?}`: `quantity` units leave a stack and join `item_to`, another stack of the
    /// same item. Nothing moves when a stack is not the account's, has no units, holds fewer than `quantity`, the two are one, or
    /// `item_to` is missing (ponytail: how the client splits a stack into a new one is not known, no stack is made up). A source left with 0 units moves to slot 0 and stays: its guid is the game's until the next connect (<see cref="DropUsedUp"/>).</summary>
    static void MoveUnits(Db con, JsonObject e)
    {
        var quantity = Py.IsNum(e["quantity"]) ? (long)Py.D(e["quantity"]) : 0;
        if (ItemGuid(e["item_from"]) is not { } fromGuid || ItemGuid(e["item_to"]) is not { } to || to == fromGuid || quantity <= 0
            || con.Rows($"SELECT item_id FROM items WHERE account_id = $a AND guid = ? AND units >= ? AND {Shown}", fromGuid, quantity).FirstOrDefault() is not { } source
            || con.Exec($"UPDATE items SET units = units + ? WHERE account_id = $a AND guid = ? AND item_id = ? AND units IS NOT NULL AND {Shown}", quantity, to, source[0]) == 0)
            return;
        con.Exec("UPDATE items SET units = units - ?1, slot = CASE WHEN units - ?1 <= 0 THEN 0 ELSE slot END WHERE account_id = $a AND guid = ?2", quantity, fromGuid);
    }

    /// <summary>An `items` row with no units that may go while the account keeps another row of the item: one with units (or unlimited), or else one with a lower guid; a row bought here goes only for another
    /// row bought here, and any row goes for a bought one. So one empty row bought here stays when there is one, and of several empty rows without a full one exactly the oldest stays,
    /// whatever order they go in. The last ammunition row of a kind is the proof that the account owns it (unlimited ammunition, the start kit).</summary>
    const string SpareRow = "EXISTS (SELECT 1 FROM items o WHERE o.account_id = $a AND o.item_id = items.item_id AND (" + BoughtO + " > " + BoughtRow
        + " OR " + BoughtO + " = " + BoughtRow + " AND (o.units IS NULL OR o.units > 0 OR o.guid < items.guid)))";

    /// <summary>1 for a row bought in the store here: the copies a restore or a claim puts back (RestoreKeep), so the box that stays as proof is one of them when there is one.</summary>
    const string BoughtO = "EXISTS (SELECT 1 FROM purchases p WHERE p.account_id = $a AND p.guid = o.guid AND p.item_id = o.item_id AND p.restored = 0)",
        BoughtRow = "EXISTS (SELECT 1 FROM purchases p WHERE p.account_id = $a AND p.guid = items.guid AND p.item_id = items.item_id AND p.restored = 0)";

    /// <summary>Deletes the account's row <paramref name="guid"/> when it has 0 units or fewer (event 6 can take more than the stack holds) and <paramref name="dropsWhenUsedUp"/> names its item (<see cref="DropsWhenUsedUp"/>), or it is
    /// ammunition (<paramref name="isAmmo"/>, #1746) and a <see cref="SpareRow"/>: the one place a used-up stack goes, for the game's own event 6 report with quantity 0 and the feeders' refill outside a hunt (#1802).
    /// Never for a use in a running hunt (event 6 with a quantity, event 33, a refill during a hunt): the game still holds the stack's units, and the guid (the account's MAX(guid) + 1) would go to
    /// the next item delivered, which the game's next use of the old stack would then spend. A row with units, with null units or of a kept item is never touched.</summary>
    internal static void DropUsedUp(Db con, long guid, Func<long, bool> dropsWhenUsedUp, Func<long, bool>? isAmmo = null, Func<bool>? otherRunMayHold = null)
    {
        if (con.Scalar("SELECT item_id FROM items WHERE account_id = $a AND guid = ? AND units <= 0", guid) is long itemId
            && (dropsWhenUsedUp(itemId) || isAmmo?.Invoke(itemId) == true && con.Scalar($"SELECT 1 FROM items WHERE account_id = $a AND guid = ? AND {SpareRow}", guid) is not null
                && otherRunMayHold?.Invoke() != true))
        {
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", guid);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);  // as a sale does: a reused guid must not look bought
        }
    }

    /// <summary>Whether a stack of this item is deleted when its last unit goes (#1802): an item with a stack size that is not ammunition (an ammunition box goes only as a <see cref="SpareRow"/>, see <see cref="DropUsedUp"/>
    /// (#1746)), and not a free item (<see cref="Facts.FreeItems"/>: its oldest row is the one the launch refills, so deleting a used-up one would make the launch refill a bought copy). The original removed used-up
    /// consumables too (docs/server.md, "Placed items and stacks").</summary>
    // The original kept non-stack rows at 0 on event 6's quantity-0 alone: deleting a used-up consumable on that report is this server's choice.
    bool DropsWhenUsedUp(long itemId) => Box(itemId) is not null && !IsAmmo(itemId) && !facts.FreeItems().Contains(itemId);

    /// <summary>Hit events (event 1) on the animal of a kill since its latest spawn (individual ids are reused across
    /// sessions). harvest is the kill's stored event 3 JSON, identical to its events row; it is found through `events_individual` (the kill's individual is its event 3's),
    /// so a lookup costs the animal's own events, not a scan of the account's. A carcass's pick-up has none: nobody shot it, and the shots under its number are another animal's.</summary>
    public static List<JsonObject> KillHits(Db con, JsonNode? individual, string harvest) => con.Rows(KillHitsSql, individual, harvest).Select(r => Parse(r[1])).ToList();

    /// <summary><see cref="KillHits"/> with each hit's event row id.</summary>
    public static List<(long Id, JsonObject Body)> KillHitRows(Db con, JsonNode? individual, string harvest) => con.Rows(KillHitsSql, individual, harvest).Select(r => ((long)r[0], Parse(r[1]))).ToList();

    static readonly string KillHitsSql = HitsSince(SightingId("?1", "k.id")) + $" AND {Facts.NotCarcass("?2")} ORDER BY events.id";

    /// <summary>SQL of the hits on the individual `?1` before its harvest (the event 3 whose body is `?2`) since the row <paramref name="sighting"/>.</summary>
    static string HitsSince(string sighting) =>
        "WITH k AS (SELECT MAX(id) AS id FROM events WHERE account_id = $a AND event = 3 AND individual = ?1 AND body = ?2)"
        + " SELECT events.id, body FROM events, k WHERE account_id = $a AND event = 1 AND individual = ?1 AND events.id < k.id"
        + $" AND events.id > COALESCE({sighting}, 0)";

    /// <summary>The harvest scoring step: the kill's spawn (event 7), whether a hit disqualifies it (the rule of its animal, <see cref="KindOf"/>: its spawn's species and coat, its hunt's event as the
    /// fallback) and why (the first such hit), and (score, score_type, css) from its events and hits. The heartbeat, the missions, <see cref="Rescore"/>, <see cref="MoveMpHarvests"/> and <see cref="JudgeKills"/> use it.
    /// The animal is the account's own sighting, else <paramref name="spawn"/> (the harvester's, at the harvest of a credited kill), else the one the stored kill's page was made from (<see cref="StoredSpawn"/>),
    /// so a credited harvest has one verdict on every path; only the own sighting or <paramref name="spawn"/> feeds the score.</summary>
    public static (JsonObject E7, bool Disqualified, JsonNode? Score, string? Type, double Css, Unethical? Why) ScoreKill(
        Db con, JsonObject e3, string harvest, Func<JsonObject, JsonObject, JsonObject, JsonObject?, (JsonNode? Score, string? Type, double Css)> trophy,
        Func<JsonObject, JsonNode?, JsonNode?, HuntRule, (JsonObject Toast, string Message, Unethical Why)?> ammoCheck, JsonObject? spawn = null, Action<KillInputs>? judged = null, long? spawnRow = null, HuntRule? huntRule = null)
    {
        var ((sightingId, e7), (trophyId, e22)) = KillEventRows(con, e3["individual"], harvest);
        string? fallback = null;
        if (e7.Count == 0 && spawn is not null)
            (e7, fallback) = (spawn, spawn.Count > 0 ? "harvester" : null);  // a harvest moved to its shooter, whose own events have no spawn of the animal: the harvester's (<see cref="CreditHarvest"/>)
        var seen = e7;
        if (e7.Count == 0 && StoredSpawn(con, harvest) is { } stored)
            (seen, fallback) = (stored, stored.Count > 0 ? "stored" : null);
        var carcass = Facts.IsCarcass(e3);  // nobody shot it: no hit is its own, and it scores and pays nothing
        var hits = KillHitRows(con, e3["individual"], harvest);
        var hunt = huntRule ?? HarvestEvent(con, harvest);
        Unethical? why = null;
        long? decidedBy = null;
        foreach (var (id, hit) in hits)
            if (ammoCheck(hit, seen["species"], seen["texture"], hunt)?.Why is { } found)
            {
                (why, decidedBy) = (found, id);
                break;
            }
        judged?.Invoke(new(sightingId > 0 ? sightingId : null, trophyId > 0 ? trophyId : null, seen, hits, hunt, decidedBy, fallback, fallback == "harvester" ? spawnRow : null));
        var (score, type, css) = why is not null ? (null, null, 0.0) : carcass ? (0, null, 0.0) : trophy(e3, e7, e22, hits.Count > 0 ? hits[^1].Body : null);
        return (e7, why is not null, score, type, css, why);
    }

    /// <summary>What <see cref="ScoreKill"/> judged a kill by (<see cref="RecordKill"/>): the row ids of the animal's own sighting and trophy measurement (null: none; a spawn that stands in for the sighting,
    /// <see cref="CreditHarvest"/>, has no row of this account), the spawn it judged by, the hits (event rows) it judged, the hunt's event rule, and the hit that disqualified the kill (the first hit outside the permitted list; null: none).</summary>
    public sealed record KillInputs(long? Sighting, long? Trophy, JsonObject Seen, List<(long Id, JsonObject Body)> Hits, HuntRule Hunt, long? DecidedBy, string? Fallback = null, long? FallbackRow = null);

    /// <summary>The sighting (event 7) a hit, a spot or a clue of this individual before the event is about: the latest of the account. When that matches a carcass's rule, the one of this hunt (<see cref="SpawnRowBefore"/>),
    /// and null when the hunt has none: a carcass of an earlier hunt says nothing of what has its number now.</summary>
    static (long Id, JsonObject Body)? LatestSighting(Db con, JsonNode? individual, long eventId)
    {
        if (con.Rows("SELECT id, body FROM events WHERE account_id = $a AND event = 7 AND individual = ? AND id < ? ORDER BY id DESC LIMIT 1", individual, eventId).FirstOrDefault() is not { } row
            || Parse(row[1]) is not JsonObject latest)
            return null;
        return Facts.IsCarcassSighting(latest) ? SpawnRowBefore(con, individual, eventId) : ((long)row[0], latest);
    }

    /// <summary>(event 7, event 22) of a kill: the latest spawn of its individual before its event 3, and the latest event 22 after that spawn
    /// (individual ids are reused across hunts, and a female deer sends no event 22: an older animal's measurements are not hers); {} when missing.
    /// The spawn of a living animal's harvest is <see cref="SightingId"/>'s. A carcass's pick-up takes a carcass's sighting when it has one, and no event 22: any under its number is another animal's.</summary>
    public static (JsonObject E7, JsonObject E22) KillEvents(Db con, JsonNode? individual, string harvest)
    {
        var (e7, e22) = KillEventRows(con, individual, harvest);
        return (e7.Body, e22.Body);
    }

    /// <summary>SQL of one of the individual `?1`'s rows of kind `?3` before its harvest (the event 3 whose body is `?2`), picked by <paramref name="filter"/> and <paramref name="order"/>. CROSS JOIN fixes the join
    /// order: the harvest is found once and the rows are read before it. Turned round (the planner does, for a filter on the row id), the harvest is searched again for every later row of the animal number.
    /// The harvest is looked for under its own number only, taken from `?2` by the expression of the column `individual`, so the index narrows the search and it finds the same row: not `?1`, which
    /// is a stored kill's number with the column's INTEGER affinity (a body's "5" is 5 there).</summary>
    internal static string KillRowSql(string filter, string order) =>
        "WITH k AS (SELECT MAX(id) AS id FROM events WHERE account_id = $a AND event = 3 AND individual IS json_extract(?2, '$.individual') AND body = ?2)"
        + " SELECT events.id, body FROM k CROSS JOIN events WHERE account_id = $a AND event = ?3 AND individual = ?1 AND events.id < k.id"
        + filter + $" ORDER BY {order} LIMIT 1";

    /// <summary><see cref="KillEvents"/> with each event's row id (0 when the event is missing).</summary>
    public static ((long Id, JsonObject Body) E7, (long Id, JsonObject Body) E22) KillEventRows(Db con, JsonNode? individual, string harvest)
    {
        var pickUp = con.Scalar($"SELECT NOT ({Facts.NotCarcass("?1")})", harvest) is 1L;
        // `filter` and `order` pick the row among the individual's before the harvest; `after` is the `?4` of a filter that has one
        (long, JsonObject) Latest(long ev, string filter, string order = "events.id DESC", long? after = null)
        {
            var row = con.Rows(KillRowSql(filter, order), after is null ? [individual, harvest, ev] : [individual, harvest, ev, after]).FirstOrDefault();
            return row is null ? (0, new JsonObject()) : ((long)row[0], Parse(row[1]));
        }
        // a carcass's sighting before a living animal's (`+`: after a comma, a bare `events.id` reads as a table to Db's account check)
        if (pickUp)
            return (Latest(7, "", $"({Facts.AnimalSighting}), +events.id DESC"), (0, new JsonObject()));
        // the sighting is looked up once per kill, and the event 22 then follows its row: tested against each of the individual's rows, it was looked up for each of them
        var sighting = Latest(7, $" AND events.id = {SightingId("?1", "k.id")}");
        return (sighting, Latest(22, " AND events.id > ?4", after: sighting.Item1));
    }

    /// <summary>The metres of the hunt's measured walk (<see cref="Walk"/>) as a whole distance: what a hunt closed with no disconnect has; NULL when no heartbeat position came.</summary>
    const string WalkedMetres = "CAST(ROUND(walked) AS INTEGER)";

    /// <summary>The fastest anyone walks or drives, in m/s: a step between two heartbeats beyond it over the time between them is a fast travel (a lodge or tent), not a walk.
    /// ponytail: one speed for every vehicle and no look at the map; lower it if a fast travel of a short gap still counts.</summary>
    const double MaxSpeed = 25;

    /// <summary>The horizontal position (x and z, metres) of a heartbeat body; null when it has none: a coordinate that is no number, or all three 0 (before the game knows where the player is).</summary>
    static (double X, double Z)? Position(JsonObject root)
    {
        if (!(Py.IsNum(root["xpos"]) && Py.IsNum(root["ypos"]) && Py.IsNum(root["zpos"])))
            return null;
        double x = Py.D(root["xpos"]), y = Py.D(root["ypos"]), z = Py.D(root["zpos"]);
        return double.IsFinite(x) && double.IsFinite(z) && (x != 0 || y != 0 || z != 0) ? (x, z) : null;
    }

    /// <summary>Add the step from the open hunt's last heartbeat position to <paramref name="at"/> to its `walked`, and keep <paramref name="at"/> as its last position (call inside the heartbeat's transaction,
    /// before last_seen moves). The first position of a hunt, one after a gap longer than HEARTBEAT_TIMEOUT (the hunt had closed) and a step faster than <see cref="MaxSpeed"/> over the gap add nothing.</summary>
    // A straight line between heartbeats: a cut corner makes the distance a little short, accepted.
    static void Walk(Db con, double now, (double X, double Z) at)
    {
        if (con.Rows("SELECT id, last_x, last_z, last_seen FROM expeditions WHERE account_id = $a AND end_ts IS NULL ORDER BY id DESC LIMIT 1").FirstOrDefault() is not { } hunt)
            return;
        var gap = hunt[3] is DBNull ? 0 : now - Convert.ToDouble(hunt[3]);
        var step = hunt[1] is DBNull || hunt[2] is DBNull || gap <= 0 || gap > HEARTBEAT_TIMEOUT
            ? 0 : Math.Sqrt(Math.Pow(at.X - Convert.ToDouble(hunt[1]), 2) + Math.Pow(at.Z - Convert.ToDouble(hunt[2]), 2));
        con.Exec("UPDATE expeditions SET last_x = ?, last_z = ?, walked = COALESCE(walked, 0) + ? WHERE account_id = $a AND id = ?",
                 at.X, at.Z, step <= gap * MaxSpeed ? step : 0, hunt[0]);
    }

    double? readyAt;
    /// <summary>The server is up and serving: the time its own downtime stops counting as a hunt's silence (#2114, <see cref="SilenceCut"/>). Called by <c>ServerApp.Build</c> (so by the in-process HTTP tests); a test that builds a <c>State</c> by hand and does not call it keeps the last heartbeat alone.</summary>
    public void MarkReady() => readyAt = Clock();
    /// <summary>The time a heartbeat (or start) must reach not to be silent for <paramref name="timeout"/> seconds at <paramref name="now"/>: silence is measured from the later of the heartbeat and <see cref="MarkReady"/>, so a hunt gets a full timeout after a start; until then nothing is silent (MinValue). Every reader of the stale rule takes its cut-off here (the stale close, the "in a hunt" checks behind the rename refusal, `online`, the store's sell refusal, the inventory's sell offers and the refill barrel, all via HuntAlive, and the daily missions).</summary>
    double SilenceCut(double now, int timeout) => now - timeout is var cut && readyAt is { } ready && cut <= ready ? double.MinValue : cut;

    /// <summary>Whether another game run of the account may still hold an ammunition box that the request's run (the launch of <paramref name="under"/>) reports as empty: one used the game in the last <see cref="HEARTBEAT_TIMEOUT"/>,
    /// or the server has not been up that long and cannot tell. The box then stays; a later connect reports it again (#1746).</summary>
    // Known limit of the 120 s: a run silent for longer (menu, pause, cut off) is not seen; its late use or put-back of a deleted box is lost (up to its rounds) or charged to the item that took the box's number.
    bool OtherRunMayHold(long account, Store.Credential? under) =>
        readyAt is { } ready && Clock() - ready < HEARTBEAT_TIMEOUT || Guard.OtherRunLive(account, Store.LaunchOf(under), HEARTBEAT_TIMEOUT);

    /// <summary>End the open expedition at its last heartbeat if none came for HEARTBEAT_TIMEOUT before <paramref name="now"/>, with the walk measured as its distance; one that never had a heartbeat, started
    /// <see cref="NoHeartbeatTimeout"/> ago, ends at its start with distance 0 (an empty hunt, #1861)
    /// (call inside a transaction); true when it closed one (credit the hunterscore after the commit). A daily streak that started in it has it judged (<see cref="DailyHuntEnded"/>).</summary>
    public bool CloseStale(Db con, double now)
    {
        var closed = con.Exec($"UPDATE expeditions SET end_ts = last_seen, distance = COALESCE(distance, {WalkedMetres}) WHERE account_id = $a AND end_ts IS NULL AND last_seen < ?", SilenceCut(now, HEARTBEAT_TIMEOUT)) > 0;
        closed |= con.Exec("UPDATE expeditions SET end_ts = start_ts, distance = 0 WHERE account_id = $a AND end_ts IS NULL AND last_seen IS NULL AND start_ts < ?", SilenceCut(now, NoHeartbeatTimeout)) > 0;
        if (closed)
            DailyHuntEnded(con);
        return closed;
    }

    /// <summary>Close and credit the stale hunts of every account (the timer's work: the game often leaves without a disconnect).</summary>
    public void CloseStaleHunts()
    {
        Store.ForgetRangeLaunches();
        List<long> ids;
        using (var all = Store.Open())
            ids = all.Rows("SELECT id FROM accounts").Select(r => (long)r[0]).ToList();
        foreach (var id in ids)  // ponytail: one cheap UPDATE per account a tick; select only accounts with an open hunt if they reach the tens of thousands
        {
            using var con = Con(id);
            con.Begin();
            var stale = CloseStale(con, Clock());
            con.Commit();
            if (stale)
                UpdateHunterscore(con, id);
        }
    }

    public static long LastEvent(Db con) => (long)con.Scalar("SELECT COALESCE(MAX(id), 0) FROM events WHERE account_id = $a")!;

    /// <summary>The pickups (event 24) and shed antlers (event 36, type 2000 + species) of the hunt whose events lie after
    /// firstEvent up to untilEvent, one per collectable_id (the game repeats an event until its update 7 arrives), with the event's row id and time.</summary>
    public static List<(JsonObject Body, long Type, bool Antler, long Id, long Ts)> Pickups(Db con, JsonNode? firstEvent, long untilEvent)
    {
        var seen = new HashSet<string>();
        var list = new List<(JsonObject, long, bool, long, long)>();
        foreach (var r in con.Rows("SELECT event, body, id, ts FROM events WHERE account_id = $a AND id > ? AND id <= ? AND event IN (24, 36) ORDER BY id",
                                   firstEvent, untilEvent))
        {
            var (antler, e) = (Is(Py.FromSql(r[0]), 36), Parse(r[1]));
            if (PickupType(e, antler) is not { } type || !seen.Add(Py.Dumps(e["collectable_id"]))) continue;
            list.Add((e, type, antler, (long)r[2], (long)Convert.ToDouble(r[3])));
        }
        return list;
    }

    /// <summary>The collectable type of a pickup: its `type`, or 2000 + species for a shed antler (a variant, species 100 and up, is its species'
    /// type); null for a type that is no 64-bit whole number.</summary>
    static long? PickupType(JsonObject e, bool antler) =>
        TryKey(antler ? e["species_id"] : e["type"], out var key) ? antler ? 2000 + key % 100 : key : null;

    /// <summary>Collectable definitions by type id (`cat` and `score: {min, max}`) that take the place of the facts file's `collectables`; the server sets none. A type with neither scores 0.</summary>
    public IReadOnlyDictionary<long, JsonObject> Collectables { get; init; } = new Dictionary<long, JsonObject>();

    /// <summary>A pickup's score and the text of update 7, which the HunterMate shows as is. The score is min + (max - min) * f in the
    /// type's range, f the share the game drew for this pickup: `scale` / 100 (event 24) or `antlers_score_percentage` (event 36). The
    /// original servers' scores of restored hunts spread over the range as the game's scale does. The text follows the site's
    /// collectableScore: grams for a mushroom, millimetres for a feather, years for an artifact or fossil, points for event items.</summary>
    // The game draws `scale` as half-normal: small shares are common and large ones rare, so many low scores are no fault.
    public (double Score, string Text) PickupScore(JsonObject e, bool antler)
    {
        var type = PickupType(e, antler);
        var def = type is { } t ? Collectables.GetValueOrDefault(t) : null;
        var fallback = type is { } t2 ? facts.Collectables.GetValueOrDefault(t2) : null;
        var range = def?["score"] as JsonObject ?? fallback?["score"] as JsonObject ?? [];
        var (min, max) = (Py.D(G(range, "min", 0)), Py.D(G(range, "max", 0)));
        var f = antler ? (Py.IsNum(e["antlers_score_percentage"]) ? Py.D(e["antlers_score_percentage"]) : 0) : (Py.IsNum(e["scale"]) ? Py.D(e["scale"]) / 100 : 0);
        var score = Math.Round(min + (max - min) * Math.Clamp(f, 0, 1), 3);
        var n = Math.Round(score, MidpointRounding.AwayFromZero);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return (score, ((string?)def?["cat"] ?? (string?)fallback?["cat"]) switch
        {
            "MUSHROOM" => string.Create(inv, $"{n}g / {score * 0.0352739619:0.00}oz"),
            "FEATHER" => string.Create(inv, $"{n}mm / {score * 0.0393701:0.00}in"),
            "ARTIFACT" or "RECENT_FOSSIL" => string.Create(inv, $"{n}y"),
            "OLD_FOSSIL" => string.Create(inv, $"{n}m.y"),
            "ANTLER" => score.ToString("0.##", inv),
            "EASTER_EGG" or "PUMPKIN" or "SKULL" or "PRESENT" => n == 1 ? "1 point" : string.Create(inv, $"{n} points"),
            _ => n.ToString(inv),
        });
    }

    /// <summary>Public_user/expedition `stats` (the Statistics/total shape the site's formatStats/formatAnimals read), as
    /// the site sends for a finished hunt: `data` holds `achievements` first, then `weapon` and
    /// `animal` only when not empty, and each counter only when not 0, in Statistics/total's key order.
    ///
    /// kills: [(species, hits, ethical)] of the expedition. Events after first_event up to untilEvent (the next expedition's
    /// first_event): 1 = hit, 21 = miss (matches the client's disconnect totals); 11 = spot and 12 = track clue, counted as
    /// distinct animals per species (Statistics/total `spots`/`tracks`; event 13, the identified track, does not count).
    /// `collectables.<type>` holds the hunt's pickups (<see cref="Pickups"/>): `collected`, `max` and `sum` of their scores.</summary>
    public static JsonObject HuntStats(Db con, JsonNode? firstEvent, long untilEvent, List<(JsonNode? Sp, List<JsonObject> Hits, bool Ethical)> kills,
                                       long duration, JsonNode? distance)
    {
        var weapon = new JsonObject();
        var animal = new JsonObject();
        var seen = new HashSet<string>();

        JsonObject Ammo(JsonObject e) => SetDefault(SetDefault(weapon, Py.Str(e["weapon_id"]), () => new JsonObject()),
            Py.Str(e["ammunition_id"]), () => new JsonObject { ["hits"] = 0, ["misses"] = 0, ["kills"] = 0, ["ethical_kills"] = 0, ["distance"] = 0 });

        JsonObject Species(JsonNode? sp) =>
            SetDefault(animal, Py.Str(sp), () => new JsonObject { ["spots"] = 0, ["tracks"] = 0, ["kills"] = 0, ["ethical_kills"] = 0 });

        foreach (var r in con.Rows("SELECT id, event, body FROM events WHERE account_id = $a AND id > ? AND id <= ? AND event IN (1, 11, 12, 21)"
                                   + " ORDER BY id", firstEvent, untilEvent))
        {
            var (eventId, ev, e) = ((long)r[0], Py.FromSql(r[1]), Parse(r[2]));
            if (Is(ev, 1))
            {
                var s = Ammo(e);
                Inc(s, "hits");
                var d = Times10(G(e, "distance_cms", 0));
                if (Py.D(d) > Py.D(s["distance"])) s["distance"] = d;
            }
            else if (Is(ev, 21))
                Inc(Ammo(e), "misses");
            else
            {
                // one spot and one track of a number a hunt; a carcass, which counts nowhere and has no sighting here, does not use the number up
                var key = Py.Str(ev) + "\n" + Py.Dumps(e["individual"]);
                if (!seen.Contains(key) && LatestSighting(con, e["individual"], eventId) is { } sighting && !Facts.IsCarcassSighting(sighting.Body))
                {
                    seen.Add(key);
                    Inc(Species(sighting.Body["species"]), Is(ev, 11) ? "spots" : "tracks");
                }
            }
        }
        // per type, as the original servers: the count, the best score and the scores' sum (a text there, three decimals)
        var collectables = new JsonObject();
        foreach (var (body, type, _, _, _) in Pickups(con, firstEvent, untilEvent))
        {
            var c = SetDefault(collectables, type.ToString(), () => new JsonObject { ["collected"] = 0, ["max"] = 0, ["sum"] = "0" });
            var score = Py.IsNum(body["score"]) ? Py.D(body["score"]) : 0;  // a pickup stored before scores were kept counts 0
            Inc(c, "collected");
            c["max"] = Math.Max(Py.D(c["max"]), score);
            c["sum"] = (double.Parse((string)c["sum"]!, System.Globalization.CultureInfo.InvariantCulture) + score).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
        foreach (var (sp, hits, ethical) in kills)
            foreach (var s in hits.Count > 0 ? new[] { Species(sp), Ammo(hits[^1]) } : [Species(sp)])
            {
                Inc(s, "kills");
                s["ethical_kills"] = Py.L(s["ethical_kills"]) + (ethical ? 1 : 0);
            }
        static JsonObject NonZero(JsonObject counters, params string[] order)
        {
            var o = new JsonObject();
            foreach (var k in order)
                if (Py.D(counters[k]) != 0)
                    o[k] = counters[k]!.DeepClone();
            return o;
        }
        var data = new JsonObject { ["achievements"] = new JsonArray() };
        if (collectables.Count > 0) data["collectables"] = collectables;
        var weaponOut = new JsonObject();
        foreach (var (w, ammo) in weapon)
        {
            var byAmmo = new JsonObject();
            foreach (var (a, c) in ammo!.AsObject())
                byAmmo[a] = NonZero(c!.AsObject(), "ethical_kills", "hits", "misses", "kills", "distance");
            weaponOut[w] = byAmmo;
        }
        if (weaponOut.Count > 0) data["weapon"] = weaponOut;
        var animalOut = new JsonObject();
        foreach (var (sp, c) in animal)
            animalOut[sp] = NonZero(c!.AsObject(), "ethical_kills", "tracks", "spots", "kills");
        if (animalOut.Count > 0) data["animal"] = animalOut;
        return new JsonObject { ["duration"] = duration, ["distance"] = distance, ["data"] = data };
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<long, object> photoLocks = new();

    /// <summary>The lock of one account's pictures: every write and delete of them (<see cref="SavePhoto"/>, <see cref="DeletePhoto"/>, the avatar writes and deletes, <see cref="Attach"/>, and the account's deletion, which takes it around its picture passes)
    /// runs its check, store call and link (or its delete) under it, as the database's write lock made them one step before the store calls left it. So two uploads of one part, a picture and its thumbnail, two avatar adoptions
    /// and an upload and a delete never overlap in this process, and a writer that gets the lock after an account's deletion finds the account gone and writes nothing.
    /// An account's delete (<see cref="Uploads.Delete"/>) and a restore's unpack and move (<see cref="RestoredPictures"/>) take it too, so a writer that waited on it finds no account, or the rows of the restore, afterwards.
    /// Order of locks: the delete's `decide` -> <see cref="ShotLock"/> -> this -> a SQLite write transaction -> <see cref="DiskRoom"/> -> the caps' lock (<see cref="PhotoAdmit"/>). Never wait for this lock while holding a write transaction (it is held over store calls,
    /// and a writer waiting for the database behind it would wait for a lock held by one that waits for the database); holding it and then beginning a transaction is the order (reads never wait: WAL).
    /// It is held over store calls, so a slow store delays that account's own pictures only. The account is the owner of the folder written, also for a trophy shot another member's game took of his kill.</summary>
    // ponytail: one lock object per account ever seen, never pruned; a few thousand objects
    internal object PhotoLock(long account) => photoLocks.GetOrAdd(account, _ => new());

    /// <summary>How long a game's photo upload is held open while the account's pictures are locked, before it is answered `429`.</summary>
    // Held instead of refused at once so a picture taken in a hunt is not lost meanwhile.
    public TimeSpan UploadWait { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>The uploads held open for that now, by account: each holds its body in memory, so there are only so many, and only a few of one account.</summary>
    readonly Dictionary<long, int> heldUploads = [];

    /// <summary>A place to hold an upload of the account open in; false when the account or the server has no more.</summary>
    internal bool HoldUpload(long account)
    {
        lock (heldUploads)
        {
            var mine = heldUploads.GetValueOrDefault(account);
            if (mine >= 3 || heldUploads.Values.Sum() >= 16) return false;
            heldUploads[account] = mine + 1;
            return true;
        }
    }

    bool UploadHeld(long account)
    {
        lock (heldUploads)
            return heldUploads.ContainsKey(account);
    }

    internal void ReleaseUpload(long account)
    {
        lock (heldUploads)
            if (--heldUploads[account] == 0) heldUploads.Remove(account);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<long, AccountGate> restoreLocks = new();

    /// <summary>Held, for the whole of it, by whatever restores, revokes or deletes an account (#1863): one of them at a time for one account, while other accounts go on. A restore takes it for the account and for the user id it restores,
    /// the lower number first. Taken before <see cref="PhotoLock"/> and before the decision locks of <see cref="Uploads"/> and <see cref="Claims"/>, which are never held over a call of the picture store or of a picture link.
    /// Only the operator's commands wait for it: a request of a player never does (<see cref="PlayerHold"/>).</summary>
    internal AccountGate RestoreLock(long account) => restoreLocks.GetOrAdd(account, _ => new());

    /// <summary>A restore, revoke or delete of the account is at work (on another thread).</summary>
    internal bool Restoring(long account) => RestoreLock(account).Held;

    /// <summary>A lock of the account that a restore or delete can hold (the picture lock, the shot lock), for a request of a player: null, at once, while one is at work, so that no request waits for it.
    /// Another writer's short hold is waited out, looking again for a restore meanwhile.</summary>
    internal Hold? PlayerHold(long account, object gate)
    {
        if (Restoring(account) || !TryLockPictures(account, gate))
            return null;
        if (!Restoring(account))
            return new Hold(gate);
        Monitor.Exit(gate);  // one began between the look and the lock
        return null;
    }

    /// <summary>The requests that wait for another writer of an account's pictures now: each waits on a server thread, so only a few of one account do, and the next is turned away at once.</summary>
    readonly Dictionary<long, int> waitingRequests = [];

    /// <summary>Take the lock for a request of a player: false when a restore or delete of the account holds it, or too many of the account's requests wait for it already.</summary>
    internal bool TryLockPictures(long account, object gate)
    {
        if (Monitor.TryEnter(gate)) return true;
        lock (waitingRequests)
        {
            var waiting = waitingRequests.GetValueOrDefault(account);
            if (waiting >= 2) return false;
            waitingRequests[account] = waiting + 1;
        }
        try
        {
            while (!Monitor.TryEnter(gate, 20))  // short: a restore leaves only a gap between two pictures (OfPictures)
                if (Restoring(account))
                    return false;
            return true;
        }
        finally
        {
            lock (waitingRequests)
                if (--waitingRequests[account] == 0) waitingRequests.Remove(account);
        }
    }

    internal readonly struct Hold(object gate) : IDisposable
    {
        public void Dispose() => Monitor.Exit(gate);
    }

    /// <summary>Store an upload in <see cref="Photos"/> as <see cref="PhotoName"/>, once; return the file name, null if the id is unknown, the part (the picture or its thumbnail) is stored already with other bytes, or `admit` says no.
    /// All under <see cref="PhotoLock"/> of the photo's owner: the row is read, a part stored already with these very bytes (the game's retry of an upload whose reply it lost, or the upload of the same part that got there first) returns its name,
    /// without writing or asking `admit`, and a main picture the row was never linked to (the object was written, the link was not) is linked then and there. Otherwise `admit(thumbnailFirst)` charges the upload
    /// (and, on the local disk, checks the volume's room: <see cref="PhotoAdmit"/>) and returns how to give that charge back, null to refuse; `thumbnailFirst` is a thumbnail whose picture is not linked yet, which also reserves the room of its picture.
    /// On the local disk the check and the write are one step for every writer (<see cref="DiskRoom"/>). The part is written with `overwrite: false` (a writer of another process cannot replace it), then the exact row is read again and linked
    /// in a short transaction of its own: no store call is made inside a transaction. A failed write throws (a server error) with nothing linked, and the charge goes back.
    /// The row is gone after the write (the account's deletion removes rows first; a photo deleted by another process): the object is deleted again, the charge goes back, and nothing is linked, so a name that was deleted never serves other bytes.
    /// The reservation of a thumbnail goes when its picture is linked. A main part links `file` only while it is empty. A link that fails after the write leaves an unlinked object, which the game's retry links without a second charge.</summary>
    public string? SavePhoto(Db con, long photoId, byte[] data, Func<bool, Action?> admit, string part = "")
    {
        var account = con.Account!.Value;
        lock (PhotoLock(account))
        {
            var row = con.Rows("SELECT photo_type, file FROM photos WHERE account_id = $a AND id = ?", photoId).FirstOrDefault();
            if (row is null || row[0] is string)  // photo_type comes from the heartbeat: a string could carry a path
                return null;
            var name = PhotoName(account, photoId, Py.Str(Py.FromSql(row[0])), part);
            var stored = Photos.Read(account, name);
            Action? undo = null;
            var wrote = false;
            if (stored is null)
            {
                lock (DiskRoom)
                {
                    if ((undo = admit(part != "" && row[1] is DBNull)) is null)
                        return null;
                    try { wrote = Photos.Write(account, name, data, overwrite: false); }
                    catch
                    {
                        undo();
                        throw;
                    }
                }
                if (!wrote)  // a writer of another process stored this part in between: the bytes decide, and this upload is not charged
                {
                    undo();
                    if ((stored = Photos.Read(account, name)) is null)
                        return null;
                }
            }
            if (stored is not null && !stored.AsSpan().SequenceEqual(data))
                return null;
            var now = con.Rows("SELECT file FROM photos WHERE account_id = $a AND id = ?", photoId).FirstOrDefault();  // the exact row, after the write and before the link
            if (now is null)
            {
                if (wrote)
                {
                    undo!();
                    Photos.Delete(account, name);  // a store that cannot delete fails the upload: nothing written for a gone photo or account stays unnoticed
                }
                return null;
            }
            if (part == "")
            {
                if (now[0] is DBNull)
                {
                    con.Begin();
                    con.Exec("UPDATE photos SET file = ?, upload_failed = NULL WHERE account_id = $a AND id = ? AND file IS NULL", name, photoId);
                    con.Commit();
                }
                PhotoRelease(photoId);  // a thumbnail admitted before, with the picture not linked yet, holds nothing for it now
            }
            return name;
        }
    }

    /// <summary>Apply an Inventory/move_multiple2 call in one transaction.
    ///
    /// cloned: [{"item_guid": "new_item_&lt;ms&gt;", "item_id": N}] creates a stack of one full box for each placeholder (the page's name for a copy it made of the lodge's unlimited ammunition); the reply maps each placeholder
    /// created by THIS call to the new integer guid, or is null when none was created. The page gives the copy that guid and only then tells the game about the stack, so the guid must be a number the game can hold and never reused.
    /// A placeholder the account already has a box for (a tab change and a close overlap, the page asks twice) creates nothing and is not in the reply: the page replaced the placeholder when it got the first answer, and a key it no longer
    /// knows stops it before it updates the game. `box(item)` is the stack size of an item that may be copied, null for any other: an entry for it creates nothing; so does an item the account does not own yet.
    /// An item the account has <see cref="MaxAmmoRows"/> rows of gets no new row: its oldest hidden lodge stack (<see cref="HIDDEN"/>) becomes the box instead (shown again, full, the placeholder's copy) and its guid is the answer;
    /// with none hidden nothing is created. A placeholder left without a number would reach the game's loadout as a text, and the inventory page never resumes the game.
    /// mapping: [{"item_guid": guid or placeholder, "slot_id": N}] sets slots; unknown guids are ignored. An item that `fits(item, slot)` refuses (a weapon, <see cref="SlotFits"/>; a slot that is no whole number is judged as -1) goes to the lodge (slot 0)
    /// instead, not back to its old slot, which another entry of a swap may take. parkMisfits runs last in the transaction: an ammunition the save leaves beside a weapon or barrel it does not fit goes to the lodge (#1680).
    /// The account's copies and row counts are read once, and only when the request has a placeholder; its items once, only with `fits` and an entry that names one. So a request of any size costs a fixed number of scans under the write lock.</summary>
    public static JsonObject? MoveMultiple2(Db con, JsonArray mapping, JsonArray cloned, Func<long, long?> box, Action<Db>? parkMisfits = null, Func<long, long, bool>? fits = null)
    {
        var fresh = new JsonObject();
        var known = new Lazy<Dictionary<string, long>>(() =>
        {
            var copies = new Dictionary<string, long>();
            foreach (var r in con.Rows($"SELECT json_extract(metadata, '$.{CLONE}'), guid FROM items WHERE account_id = $a AND json_extract(metadata, '$.{CLONE}') IS NOT NULL"))
                copies[(string)r[0]] = Convert.ToInt64(r[1]);
            return copies;
        });
        var counts = new Lazy<Dictionary<long, long>>(() => con.Rows("SELECT item_id, COUNT(*) FROM items WHERE account_id = $a GROUP BY item_id").ToDictionary(r => Convert.ToInt64(r[0]), r => Convert.ToInt64(r[1])));
        long next = 0;
        con.Begin();
        foreach (var node in cloned)
        {
            if (node is not JsonObject c || !IsPlaceholder(c["item_guid"], out var placeholder) || !TryKey(c["item_id"], out var id) || known.Value.ContainsKey(placeholder)
                || counts.Value.GetValueOrDefault(id) <= 0 || box(id) is not { } units)
                continue;
            if (counts.Value[id] >= MaxAmmoRows)
            {
                if (con.Scalar($"SELECT guid FROM items WHERE account_id = $a AND item_id = ? AND slot = 0 AND json_extract(metadata, '$.{HIDDEN}') IS NOT NULL ORDER BY guid LIMIT 1", id) is not { } spare)
                    continue;
                con.Exec("UPDATE items SET metadata = ?, units = ? WHERE account_id = $a AND guid = ?", Py.Dumps(new JsonObject { [CLONE] = placeholder }), units, spare);
                fresh[placeholder] = known.Value[placeholder] = Convert.ToInt64(spare);
                continue;
            }
            if (next == 0)
                next = NextId(con, "items", "guid");
            if (next > int.MaxValue)  // the game's guid is a 32-bit number
                continue;
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, ?, ?)", next, id, Py.Dumps(new JsonObject { [CLONE] = placeholder }), units);  // a full box, whatever the request says
            fresh[placeholder] = known.Value[placeholder] = next++;
            counts.Value[id]++;
        }
        var held = new Lazy<Dictionary<long, long>>(() => con.Rows("SELECT guid, item_id FROM items WHERE account_id = $a").ToDictionary(r => Convert.ToInt64(r[0]), r => Convert.ToInt64(r[1])));
        var parked = new Dictionary<long, (long Slot, long Item)>();  // by guid
        foreach (var node in mapping)
        {
            var m = node!.AsObject();
            var name = Py.Str(m["item_guid"]);
            long? row = null;
            if (Py.IsDigit(name))
                row = long.TryParse(name, out var number) ? number : null;
            else if (IsPlaceholder(m["item_guid"], out var placeholder) && known.Value.TryGetValue(placeholder, out var copy))
                row = copy;
            if (row is not { } guid)
                continue;
            object? slot = m["slot_id"];
            if (fits is not null && held.Value.TryGetValue(guid, out var item))
            {
                var named = long.TryParse(Py.Str(m["slot_id"]), out var n) ? n : -1;
                if (!fits(item, named))
                {
                    slot = 0L;
                    parked.TryAdd(guid, (named, item));
                    // a lodge item is not placed: with a position it could not be sold back and the game would get one
                    con.Exec($"UPDATE items SET metadata = json_remove(metadata, '$.{POSITION}', '$.{DIRECTION}', '$.{RESERVE}') WHERE account_id = $a AND guid = ? AND {Shown}", guid);
                }
            }
            con.Exec($"UPDATE items SET slot = ? WHERE account_id = $a AND guid = ? AND {Shown}", slot, guid);  // a hidden lodge stack is no guid the game or the page knows
        }
        parkMisfits?.Invoke(con);
        con.Commit();
        LogWeaponsParked(con, parked);
        return fresh.Count == 0 ? null : fresh;
    }

    /// <summary>One console line for a request whose moves named weapons slots they do not fit (<see cref="SlotFits"/>): how many weapons, and the first one's slot and item.</summary>
    static void LogWeaponsParked(Db con, Dictionary<long, (long Slot, long Item)> parked)
    {
        if (parked.Count == 0) return;
        var (slot, item) = parked.Values.First();
        Console.WriteLine($"weapons parked in the lodge: account {con.Account} count {parked.Count} first slot {slot} item {item}");
    }

    /// <summary>The page's name for a copy it has not had a guid for yet: `new_item_` and the time in milliseconds.</summary>
    static bool IsPlaceholder(JsonNode? n, out string placeholder)
    {
        placeholder = n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        return placeholder.StartsWith("new_item_", StringComparison.Ordinal) && placeholder.Length <= 30 && Py.IsDigit(placeholder[9..]);
    }

    readonly string baseUrl, iconUrl, avatarBase;
    /// <summary>The data folder (where the database is): the local trophy shots' `shots/` and the volume whose free space gates them are there.</summary>
    readonly string dataFolder;
    /// <summary>Where the players' pictures are stored (#1843); the local `photos` folder unless the caller sets another store.</summary>
    public IPhotoStore Photos
    {
        get => photos;
        init
        {
            photos = value;
            (value as KnownNamesPhotoStore)?.Bind(Store);  // its changes are counted in this database, where the other processes' are looked for
        }
    }

    IPhotoStore photos = null!;

    readonly JsonObject application;
    readonly JsonArray avatars;  // the `avatars.json` list (Avatar/getAvatars): [{id, url, ...}]
    readonly bool offline;
    /// <summary>A community server: every request needs a token, and the sign-in, start page and issued tokens are on.</summary>
    public bool Online => !offline;
    /// <summary>The server's database: accounts, tokens and every player's rows.</summary>
    public readonly Store Store;
    /// <summary>The account of the install's connect sample: the one account of a local server, and the one a request that no
    /// token resolves gets while offline.</summary>
    public readonly long LocalAccount;
    // installItems: the install's items the store catalogue does not list (a restored inventory may still hold one), for their definitions only
    readonly Dictionary<long, JsonObject> species = new(), installItems = new(), infos = new(), ballistics = new();
    readonly Dictionary<long, long[]> installFit = new();  // weapon id -> the ids its install definition lists as attachments (the ammunition among them)
    readonly Dictionary<long, string?> reserves = new();
    readonly Dictionary<long, JsonNode?> locations = new();
    readonly JsonObject locale, connect, start;
    readonly Dictionary<long, string> textures;
    readonly Dictionary<int, JsonObject> reserveData = new();
    /// <summary>Admin spawner entries (spawn.json), added to the connect reply.</summary>
    public readonly Spawner Spawns;
    readonly JsonArray ethicalAmmo;  // the facts file's permitted ammo by species id (Facts.AmmoTable), the connect's `ethical`
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, bool> unruled = new();  // species without a `species_rules` row that were logged
    /// <summary>The seasonal event the operator set (settings.json `event`); null: none. <see cref="SetSeasonal"/> changes it.</summary>
    public SeasonalEvent? Seasonal => eventInForce.Event;
    /// <summary>settings.json `all_licenses`: every species is licensed on connect and every license item of the catalogue is owned without end
    /// (<see cref="UnlimitedLicenses"/>); it cannot be bought. Off: licenses are items like any other.</summary>
    public bool AllLicenses { get; set; }
    /// <summary>settings.json `unlimited_ammo`: the connect carries the game's unlimited-ammo service, every hunt starts with every owned ammunition stack full
    /// (<see cref="RefillAmmo"/>), and no ammunition is sold (<see cref="OverOwnLimit"/>). Off: ammunition is an item like any other.</summary>
    public bool UnlimitedAmmo { get; set; }
    /// <summary>A bonus period: harvests (or, for `mission_reward_bonus`, mission completions) made from `From` (Unix seconds, included) until `Until` (excluded) pay `Multiplier` times their gm$ (a mission's gm$ and em$). `Name` null: `Harvest gm$ x` (`Mission rewards x`) and the multiplier. `Community`: the event's community missions are multiplied too; `DailiesOnly`: only the daily missions are (a mission bonus only).</summary>
    public sealed record GmBonus(double Multiplier, double From, double Until, string? Name = null, bool Community = false, bool DailiesOnly = false, IReadOnlyDictionary<string, string>? Names = null);

    sealed record ScheduledBonus(GmBonus Bonus, long? Event);

    /// <summary>settings.json `harvest_gm_bonus`, periods that do not overlap. Setting them (at the start, and again by <see cref="GmBonusWatch"/> when the file changes) records each one that has not ended
    /// in the events log (<see cref="RewardEvents"/>) as soon as it is known, a coming one too, once per distinct bonus, so the payments made under it name it. The list is swapped whole.
    /// Returns a line per row of the log it corrected (<see cref="CorrectsBonusRows"/>).</summary>
    public List<string> SetHarvestGmBonuses(IEnumerable<GmBonus> bonuses, string? text = null) =>
        Schedule(bonuses, "Harvest gm$", RewardEvents.GmBonus, RewardEvents.HarvestGm, endedToo: false, scheduled.Loaded ? scheduled.Items : null, items =>
        {
            var version = text ?? string.Join(';', items.Select(s => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{s.Bonus.Multiplier}/{s.Bonus.From}/{s.Bonus.Until}/{s.Bonus.Name}/{s.Bonus.Community}/{s.Bonus.DailiesOnly}")));
            scheduled = new(items, version, Stamp(settingsStart, version), Loaded: true);
        });

    /// <summary>Set for the state that serves (<see cref="Replay.LoadState"/>): putting bonus settings in force then also corrects the rows of the events log that stand for no period of them
    /// (<see cref="RewardEvents.Correct"/>). Never for an admin command, which may read another settings file than the server's.</summary>
    public bool CorrectsBonusRows { get; set; }

    /// <summary>Records the periods and hands them to `publish`. `endedToo`: a period already over is recorded too, unless it has no `from` and so no known start (a mission completion confirmed at a start pays by the time of its harvest, which may lie in a period that ended before the start).
    /// `was`: the periods in force until now, null at the start.</summary>
    List<string> Schedule(IEnumerable<GmBonus> bonuses, string namePrefix, string kind, string appliesTo, bool endedToo, ScheduledBonus[]? was, Action<ScheduledBonus[]> publish)
    {
        GmBonus[] periods = [.. bonuses.Where(b => b.From < b.Until)];
        var lines = new List<string>();
        var correct = CorrectsBonusRows;
        if (correct) Monitor.Enter(harvestGate);  // a harvest decides its bonus before its transaction: none is between the two while a row goes
        try
        {
            using var con = Store.Open();
            if (correct) con.Begin();
            var now = (long)Clock();
            if (correct)
                RewardEvents.Correct(con, kind, appliesTo, periods, (was ?? []).Select(s => s.Event).OfType<long>().ToHashSet(), now, lines);
            publish([.. bonuses.Select(b => new ScheduledBonus(b, b.Multiplier != 1 && b.From < b.Until && (endedToo || b.Until > Clock()) ? RecordPeriod(b) : null))]);  // before the commit: a payment that waits for the lock reads the new periods
            if (correct) con.Commit();

            long RecordPeriod(GmBonus b)
            {
                var from = (long)b.From;
                // a running period that gets a new row starts where it came into force, so it does not overlap the row it replaces: now at a reload; at the start, after the end of a corrected one
                if (correct && from <= now && now < (long)b.Until)
                    from = was is not null ? now
                        : con.Scalar("SELECT MAX(end_ts) FROM events_log WHERE kind = ? AND applies_to = ? AND multiplier IS NOT NULL AND end_ts > ? AND end_ts <= ?", kind, appliesTo, from, now) as long? ?? from;
                var id = RewardEvents.Record(con, Named(b, namePrefix), kind, from, (long)b.Until, b.Multiplier, appliesTo);
                if (correct) con.Exec("UPDATE events_log SET start_ts = ? WHERE id = ? AND start_ts > ?", from, id, now);  // a coming period whose start was moved
                if (correct && (long)b.From <= now && now < (long)b.Until) RewardEvents.StartAtPeriod(con, id, (long)b.From, lines);
                return id;
            }
        }
        finally
        {
            if (correct) Monitor.Exit(harvestGate);
        }
        return lines;
    }

    /// <summary>The name of a bonus: the setting's `name`, else `Harvest gm$ x` and the multiplier; what a sale's `event` calls it.</summary>
    static string BonusName(GmBonus b) => Named(b, "Harvest gm$");

    static string Named(GmBonus b, string prefix) => b.Name ?? $"{prefix} x{b.Multiplier.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>The harvest gm$ bonuses in force with the settings text they were read from, one value: a decision reads the bonus and the version of the settings that gave it from the same snapshot (<see cref="GmAt"/>).</summary>
    sealed record Bonuses(ScheduledBonus[] Items, string Text, string? Stamp, bool Loaded);

    volatile Bonuses scheduled = new([], "", null, Loaded: false);

    string settingsStart = "";

    /// <summary>The settings in force as the file's text (<see cref="Settings.Raw"/>), the part of a kill's settings version beside the bonuses: set when the server starts to serve (empty for a state made by a test) and again by
    /// <see cref="GmBonusWatch"/> after each applied edit, with the start's values of the keys only a restart applies (the values in force, not the file's). Setting it makes the version of the bonuses in force again.</summary>
    public string SettingsStart
    {
        get => settingsStart;
        set
        {
            settingsStart = value;
            var now = scheduled;
            scheduled = now with { Stamp = Stamp(value, now.Text) };
        }
    }

    /// <summary>The first 8 hex digits of the SHA-256 of the start settings and the harvest gm$ bonuses in force (their settings text): what a kill records as the settings its decision was made under; null when there is nothing to hash. Made when the bonuses are published, not at each decision.</summary>
    static string? Stamp(string start, string bonuses) =>
        start == "" && bonuses == "" ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(start + "\n" + bonuses)))[..8];

    /// <summary>settings.json `game_direct`: GET /stats/game announces `game_direct_host` (docs/server.md#the-game-without-the-player-kit). Set at the start and again by <see cref="GmBonusWatch"/>.</summary>
    // The switch and the minimum only decide what GET /stats/game announces: requests to the direct host are answered anyway, so a game started directly keeps working. Do not add a guard: it would end running hunts.
    public volatile bool GameDirect;

    /// <summary>settings.json `game_direct_min_launcher`: GET /stats/game announces `game_direct_host` only to a launcher of at least this version; null: to every requester. Set at the start and again by <see cref="GmBonusWatch"/>.</summary>
    public volatile Version? GameDirectMinLauncher;

    /// <summary>settings.json `min_launcher`: <c>POST /auth/launch</c> refuses a launcher below this version, or one that names none (docs/server.md#the-minimum-launcher); null: every launcher may start a hunt. Set at the start and again by <see cref="GmBonusWatch"/>.</summary>
    // Only the start of a hunt: sign-in, store, news and website ignore it on purpose so an old launcher's player can read the news and get the Setup. A local `dotnet build` reports 0.0.0-dev and any minimum refuses it.
    public volatile Version? MinLauncher;

    /// <summary>settings.json `donate_*` (<see cref="Donate"/>): what GET /account/donate answers from. Replaced whole, never changed in place; set at the start and again by <see cref="GmBonusWatch"/>.</summary>
    public volatile JsonObject Donation = Donate.Of([]);

    /// <summary>settings.json `game_compression`: false makes GET /stats/game answer `"compression": false`, which turns the launcher's decompression patch off. Set at the start and again by <see cref="GmBonusWatch"/>.</summary>
    // The emergency switch for that patch, for everyone without a launcher release; the launcher reads it at game start.
    public volatile bool GameCompression = true;

    public const int DefaultRenameCooldownDays = 30;

    /// <summary>settings.json `rename_cooldown_days`: the days between two renames of a player's own, and for which the handle he left stays reserved for him (<see cref="Store.Rename"/>); 0: neither. Set at the start and again by <see cref="GmBonusWatch"/>.</summary>
    public volatile int RenameCooldownDays = DefaultRenameCooldownDays;

    /// <summary>Sets the bonuses from the settings' `harvest_gm_bonus` (Settings.cs); a period with no `from` starts now.</summary>
    public List<string> LoadHarvestGmBonuses(JsonNode? cfg) => SetHarvestGmBonuses(Periods(cfg), cfg?.ToJsonString() ?? "");

    GmBonus[] Periods(JsonNode? cfg) =>
        [.. (cfg as JsonArray ?? []).Select(n => new GmBonus(Py.D(n!["multiplier"]), n["from"] is { } start ? Py.D(start) : Clock(), Py.D(n["until"]), (string?)n["name"], (bool?)n["community"] ?? false, (bool?)n["dailies_only"] ?? false,
            (n["names"] as JsonObject)?.ToDictionary(p => p.Key, p => (string)p.Value!)))];

    /// <summary>The harvest gm$ bonus at `now`, from ONE lookup: the multiplier of the bonus whose period holds it (1 when none) and that bonus's events_log id (null when none, or one that multiplies by 1).
    /// A harvest takes `now` once and all the values from <see cref="GmDecision"/>, so a boundary or a reload between two lookups cannot pay one bonus and log another, or record the settings of another.</summary>
    public (double Multiplier, long? Event) GmAt(double now)
    {
        var (multiplier, bonus, _) = GmDecision(now);
        return (multiplier, bonus);
    }

    /// <summary><see cref="GmAt"/> with the version of the settings the decision is made under (<see cref="Stamp"/>, kept in the same snapshot as the bonus; null for a state with no settings): what a harvest's kill records.</summary>
    public (double Multiplier, long? Event, string? Settings) GmDecision(double now)
    {
        var snapshot = scheduled;
        var running = Running(snapshot, now);
        return (running?.Bonus.Multiplier ?? 1, running?.Event, snapshot.Stamp);
    }

    static ScheduledBonus? Running(Bonuses snapshot, double now) => Array.Find(snapshot.Items, s => s.Bonus.From <= now && now < s.Bonus.Until);

    ScheduledBonus? Running(double now) => Running(scheduled, now);

    /// <summary>The harvest gm$ bonus running at `now` that multiplies (a multiplier other than 1), for the confirm-kill page's bonus line (#1441): its multiplier and the setting's name in the language (its `names`, else `name`; null when it has none); null when none runs.</summary>
    public (double Multiplier, string? Name)? BonusAt(double now, string? lang = null) =>
        Running(now) is { Bonus: { Multiplier: not 1 } b } ? (b.Multiplier, MissionTexts.Code(lang) is { } code && b.Names?.GetValueOrDefault(code) is { } name ? name : b.Name) : null;

    /// <summary>The original's default backpack capacity in grams is 10000; this community server gives everyone 20000.</summary>
    public const long DefaultInventoryCapacity = 20000;
    /// <summary>The Increased Capacity item: each owned row adds its 10000 g to the capacity, so the connect sends one.</summary>
    // The game takes an item's capacity from its inventory row, not from the connect's boost entry.
    const long BackpackItem = 92;
    /// <summary>The five duck callers the game hangs on the Duck Caller Lanyard, at slots 35 to 39.</summary>
    static readonly long[] LanyardCallers = [779, 234, 549, 235, 569];
    /// <summary>settings.json `default_inventory_capacity`, in grams: what every account carries; the Increased Capacity item adds 10000 more.</summary>
    public long InventoryCapacity { get; set; } = DefaultInventoryCapacity;
    /// <summary>The weapon families: every weapon item of the catalogue is in exactly one, its weapon type (docs/server.md, "Weapon families"). A weapon type has one shooting skill.</summary>
    public WeaponFamilies Weapons { get; }
    /// <summary>An item's name as the mission reader compares names: lower case, no accents or apostrophes, `12GA` as `12 GA`.</summary>
    internal static string NameWords(string name) => Reader.Words(name);
    readonly Dictionary<string, long> speciesIds = new(), itemIds = new();  // species and item ids by define (achievement paths)
    readonly Facts facts;

    /// <summary>How many species there are (facts `animals`): the length of an account's tracking and spotting lists.</summary>
    public int SpeciesCount => facts.Animals.Length;

    /// <summary>baseUrl: scheme+host this server answers on; upload and photo URLs point there.
    /// iconUrl: image shown in the toast queued on connect and in skill level-up toasts.
    /// application: the Application/application reply (`catalogue.json`, else the install's: species, items, reserves, locations);
    /// locale: the English locale strings ({key: text}); textures: {texture id: name} (ScorePage);
    /// sampleInfos: item definitions of the
    /// json_inventory.json sample (`infos`); reserveConnects: {reserve id: connect body of that reserve (the facts file's)},
    /// the source of that reserve's RESERVE_KEYS; itemDefs: the py_data item.json, whose `parent` chain groups weapon variants into the family
    /// that shares one weapon skill. offline: a request no token resolves is the local account's (a local server);
    /// false: it is refused (a community server). connectBody is the neutral connect (Install.Connect) every new account
    /// starts from. facts: the facts file (its rank table scores the hunterscore).
    /// seasonal: the event the connect reply announces while its window runs, to the players who play events. missionRules: the operator's `mission_rules.json` (ReadMissionRules),
    /// which replaces the rules of single objectives; a bad entry throws. missionAreas: the operator's `mission_areas.json` (ReadMissionAreas), the shapes of the game's places; a bad entry throws. spawnNamedAnimals: settings.json `spawn_named_animals`, the hunt's reply places the animals named objectives ask for
    /// (<see cref="PlaceNamedAnimals"/>); off, the 1000 m guess meets them.</summary>
    public State(string dbPath, byte[] connectBody, string baseUrl, string iconUrl, JsonObject application, JsonObject locale,
                 Dictionary<long, string> textures, JsonArray? sampleInfos = null,
                 Dictionary<int, byte[]>? reserveConnects = null, JsonArray? itemDefs = null, bool offline = true,
                 Facts? facts = null, JsonArray? avatars = null, JsonArray? challenges = null, SeasonalEvent? seasonal = null, JsonObject? missionRules = null, bool spawnNamedAnimals = false, bool writeNamedAnimals = true, bool upkeep = true,
                 bool recount = true, bool migrate = true, JsonArray? missionAreas = null, StartLog? startLog = null)
    {
        this.facts = facts ?? Facts.Default;
        eventInForce = new(seasonal, []);
        this.avatars = avatars ?? [];
        this.offline = offline;
        Spawns = new Spawner(Path.Combine(Path.GetDirectoryName(dbPath) ?? "", "spawn.json"));
        dataFolder = Path.GetDirectoryName(dbPath) ?? "";
        Photos = new DiskPhotoStore(Path.Combine(dataFolder, "photos"));
        this.baseUrl = baseUrl;
        this.iconUrl = iconUrl;
        this.application = application;
        ItemTexts.NameSubcategories(application);
        foreach (var s in Arr(G(application, "species", null)))
        {
            species[Py.L(s!["id"])] = s.AsObject();
            if (Py.IsStr(s["define"]))
                speciesIds[(string)s["define"]!] = Py.L(s["id"]);
        }
        var read = new Dictionary<long, JsonObject>();
        foreach (var i in Arr(G(application, "items", null)))
            read[Py.L(i!["id"])] = i.AsObject();
        catalogueShelf = inForce = CatalogueStore(read);
        foreach (var r in Arr(G(application, "reserves", null)))
            reserves[Py.L(r!["id"])] = (string?)r["name"];
        foreach (var loc in Arr(G(application, "locations", null)))
            locations[Py.L(loc!["id"])] = loc["pos"];
        foreach (var i in this.facts.ApplicationItems(itemDefs ?? []))
            if (!items.ContainsKey(Py.L(i!["id"])))
                installItems[Py.L(i["id"])] = i.AsObject();
        Weapons = WeaponFamilies.Build(items.Values.Concat(installItems.Values), itemDefs);  // before the missions: an objective that names a weapon accepts its family
        if (!offline)
        {
            MissionTexts.FixTitles(application);
            LoadMissions();
            OverrideMissionRules(missionRules);
            LoadMissionAreas(missionAreas);
            placesNamedAnimals = spawnNamedAnimals;
            if (spawnNamedAnimals)
                PlaceNamedAnimals(Path.Combine(Path.GetDirectoryName(dbPath) ?? "", "named_animals.json"), writeNamedAnimals);
            LoadChallenges(challenges);
        }
        this.locale = locale;
        this.textures = textures;
        connect = JsonNode.Parse(connectBody)!.AsObject();
        start = connect;
        foreach (var (r, body) in reserveConnects ?? [])
        {
            var data = new JsonObject();
            foreach (var (k, v) in JsonNode.Parse(body)!.AsObject())
                if (RESERVE_KEYS.Contains(k))
                    data[k] = C(v);
            reserveData[r] = data;
        }
        var connectInfos = connect["inventory"]!["infos"]!.AsArray();
        foreach (var i in Arr(sampleInfos).Concat(connectInfos))
            infos[Py.L(i!["item_id"])] = i.AsObject();
        // The sample's definitions are older than the catalogue: an ammunition or scope names the weapons of its day, and the game's inventory offers it beside a weapon only when its own
        // `fitItems` names that weapon (a newer finish of a weapon, #1242). Every item the catalogue's `fit` of the definition lists (the weapons an ammunition or scope fits, the ammunition
        // and scopes a weapon takes) that `fitItems` lacks is added after it.
        foreach (var (id, info) in infos)
            if (info["fitItems"] is JsonArray listed && (items.GetValueOrDefault(id) ?? installItems.GetValueOrDefault(id))?["fit"] is JsonObject catalogued)
                foreach (var weapon in catalogued.SelectMany(g => Arr(g.Value)).Select(w => w!["id"]).Where(w => !listed.Any(l => Py.Eq(l, w))).ToList())
                    listed.Add(C(weapon));
        // permitted ammo per species id, all species (species_ammo is the reserve's subset): the facts file's, whatever the sample lists or lacks
        ethicalAmmo = this.facts.AmmoTable();
        // an add-on's species: only the connect of a hunt that has it lists it (AddAddonSpecies), wherever its id stands
        var told = (JsonArray)ethicalAmmo.DeepClone();
        foreach (var addon in this.facts.Addons.Values.Where(a => a.Species < told.Count))
            told[addon.Species] = new JsonArray();
        while (told.Count > 0 && !this.facts.HasSpecies(told.Count - 1, [])) told.RemoveAt(told.Count - 1);
        connect["ethical"] = told;
        // a species of the catalogue the facts file has no row for is named now, not at its first kill
        foreach (var id in species.Keys.Order())
            HasAmmoRow(this.facts.Folded(id) % 100);
        var avatarUrl = Py.Str(G(AccountTemplate(), "avatar_url", ""));
        var (scheme, netloc) = SchemeNetloc(avatarUrl);
        // the sample account's picture is `<base>/256/<id>.png`: where an uploaded avatar is fetched from when `avatar_uploads` is unset (AvatarFetchUrl); every picture this server hands out is on its own host (MediaUrl)
        avatarBase = avatarUrl.IndexOf("/256/", StringComparison.Ordinal) is var cut and > 0 ? avatarUrl[..cut] : $"{scheme}://{netloc}";
        if (this.avatars.Count > 0)  // the list sold avatars lack: a store avatar of the facts file whose item the catalogue has, locked until the account owns the item
            foreach (var a in this.facts.StoreAvatars.Where(a => items.ContainsKey(a.Item) && !AvatarIds.Contains(a.Id)))
                this.avatars.Add(JsonNode.Parse(new JsonObject  // parsed, like the entries of the file: every reader of the list takes a number as it comes from a file
                {
                    ["unlock_item_id"] = a.Item, ["name"] = a.Name, ["unlocked"] = false, ["url"] = $"{avatarBase}/256/{a.Id}.png",
                    ["gender"] = a.Gender, ["id"] = a.Id, ["define"] = items[a.Item]["define"]?.DeepClone(),
                }.ToJsonString()));
        foreach (var d in Arr(itemDefs))
            itemIds[(string)d!["define"]!] = Py.L(d["id"]);
        foreach (var d in Arr(itemDefs))
        {
            if (d["extra"]?["ammo"] is JsonObject ammo)
                ballistics[Py.L(d["id"])] = ammo;
            if (d["extra"]?["weapon"]?["attachments"] is JsonArray att)
                installFit[Py.L(d["id"])] = [.. att.Where(Py.IsStr).Select(a => (string)a!).Where(itemIds.ContainsKey).Select(a => itemIds[a])];
        }
        // The game looks an item's name up in `items_locale` when it creates a placed item and closes when the id is missing: a placed
        // event tent closes the game on entering its reserve. The sample (and a sample from before an event) lists no item newer than itself, so every catalogue item is added.
        if (connect["items_locale"] is JsonArray names)
        {
            var named = names.OfType<JsonObject>().Select(n => Py.L(n["item_id"])).ToHashSet();
            foreach (var i in items.Values.Concat(installItems.Values))
                if (named.Add(Py.L(i["id"])))
                    names.Add(new JsonObject { ["define"] = C(i["define"]), ["item_id"] = C(i["id"]), ["name"] = C(i["name"]), ["variationName"] = C(i["variationname"]) });
        }
        startLog?.Step("items and facts");
        Store = new Store(dbPath, this, upkeep, migrate, startLog);  // the aggregates of its connections, and the fill of the schema step, judge the campaign's harvests by this state's ammunition rule (EventCountsTable)
        games.Hidden = Store.HiddenAmong;
        games.Solo = Solo;
        if (upkeep)  // what has expired is deleted by the purges after the ports open (ServerApp.Build): every read tests expiry itself
        {
            if (Store.RetireLegacyRefresh() is var (gone, live) && gone > 0)  // #1764, once: an older server's 30-day refresh tokens
                Console.WriteLine($"tokens: {gone} refresh tokens of older launches deleted, {live} live refresh tokens kept");
        }
        var local = connect["account"] as JsonObject ?? new JsonObject();
        LocalAccount = Py.L(G(local, "user_id", 1));
        Boards = new(Store, LocalAccount);
        if (migrate && !Store.AccountExists(LocalAccount))  // `migrate` false (a command that must not write, #1337): the local account is not seeded
            Store.CreateAccount(LocalAccount, Py.Str(G(local, "handle", "")), (JsonObject)local.DeepClone(), seed: con => Seed(con, connect), startKit: this.facts.StartVersion());
        // an account whose kit is older than the facts file's (0: from before the start kit, schema 22) gets the start items it lacks, once (not a banned one: it gets them at
        // its first start after the ban is lifted). A version of `start.one_more` gives it one more copy of its items instead, and nothing it lacks: a start item used up is not given again
        // `upkeep` false (an admin command, #1199): the passes of the server's start that write (this one, the old refresh tokens above, the hunterscores below, the store's data passes) are left to `serve`, which
        // holds the write lock a player's request waits for only in short transactions; the command opens the database and writes only what it was asked to
        var kit = this.facts.StartVersion();  // the field: the parameter may be null
        using (var all = Store.Open())
        {
            foreach (var id in upkeep ? all.Rows("SELECT id FROM accounts WHERE start_kit < ? AND banned = 0 ORDER BY id", kit).Select(r => (long)r[0]).ToList() : [])
                using (var con = Store.Open(id))
                {
                    con.Begin();
                    UpgradeStartKit(con, id);
                    con.Commit();
                }
        }
        if (upkeep)  // accounts older than an add-on have no skill row for its species
            AddMissingAddonSkills();
        if (upkeep)
            MarkHardDaysPaidByHand();
        if (upkeep)
            ShortenTowerTimes();
        // `recount` false (the serving start, which runs it after it listens, or not at all while nothing it reads changed: <see cref="StartPasses"/>): the hunterscores are left as stored
        if (upkeep && recount)
            RecountHunterscores();
        startLog?.Step("accounts: tokens, start items, add-on skills");
    }

    /// <summary>Every closed hunt has its statistics, and the stored hunterscores follow the rank table and the counts of today, also after a server update: each account in a transaction of its own (a start pass, <see cref="StartPasses"/>).</summary>
    public void RecountHunterscores()
    {
        foreach (var id in Store.AccountIds())
            StartPasses.Retry(() => RecountHunterscore(id));
    }

    /// <summary>Tests' hooks of <see cref="RecountHunterscore"/>: after an account is read and worked out, with no lock held, and before its writes, under the write lock.</summary>
    internal Action<long>? AfterScoreRead, BeforeScoreWrite;

    /// <summary>One account of the start's recount, beside players: read and worked out without the write lock; the lock is held to check that everything read still reads the same, and to write. After three
    /// changes in between, the account is done under the lock as a heartbeat does it, so that it is finished and nothing older is ever written over anything newer.</summary>
    // Under the lock for the whole of it, the pass held the lock nearly all the time and heartbeats gave up waiting (#2080).
    void RecountHunterscore(long id)
    {
        using var con = Store.Open(id);
        var yield = TimeSpan.FromSeconds(0.5);  // for the account, over all its tries: under writers that never stop, the pass still ends
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Action<Db> write = null!;
            con.BeginRead();
            var reads = con.Note(() => write = ReadHunterscore(con, id, closing: true));
            con.Commit();
            AfterScoreRead?.Invoke(id);
            yield -= con.YieldToWriters(yield);
            con.Begin();
            if (con.Unchanged(reads))
            {
                BeforeScoreWrite?.Invoke(id);
                write(con);
                con.Commit();
                return;
            }
            con.Rollback();
        }
        con.YieldToWriters(yield);
        UpdateHunterscore(con, id);
    }

    /// <summary>The start's `account`: the template of every new account. Never the sample's.</summary>
    JsonObject AccountTemplate() => G(start, "account", null) as JsonObject ?? new JsonObject();

    /// <summary>The connect reply's `account` object of this account.</summary>
    JsonObject Account(long account) => Store.AccountJson(account);

    /// <summary>The connect `account` object of a new account: the start's shape (never the sample's) with this user id and
    /// handle, and no other value of any real player (name of their page, pictures, score, ids).</summary>
    public JsonObject NewAccount(long id, string handle)
    {
        var account = (JsonObject)AccountTemplate().DeepClone();
        account["user_id"] = id;
        account["handle"] = handle;
        foreach (var (key, value) in new (string, JsonNode)[]
                 {
                     ("account_id", id), ("hostname", handle.ToLowerInvariant()), ("avatar_url", ListedAvatarUrl(DefaultAvatar)),
                     ("avatar", DefaultAvatar), ("avatar_id", DefaultAvatar), ("face", DefaultAvatar), ("fullbody_avatar", 0),
                     ("gender", AvatarGender(DefaultAvatar) ?? 0), ("membership", 0), ("hunterscore", 0),
                 })
            if (account.ContainsKey(key))
                account[key] = value;
        return account;
    }

    /// <summary>The inventory rows a new account starts with (connect reply shape).</summary>
    public JsonArray StartItems() => start["inventory"]!["items"]!.AsArray();

    /// <summary>Gives the account what the start kit's versions since its own owe it and stores the current version, inside the caller's transaction on the account's Db: the server's start, and a restore of an
    /// account the start has not reached (a banned one, or before the first start of this version), which would otherwise give it the kit's items and the next start one more. A current account gets nothing.</summary>
    internal void UpgradeStartKit(Db con, long id)
    {
        var kit = facts.StartVersion();
        var has = (long)con.Scalar("SELECT start_kit FROM accounts WHERE id = ?", id)!;  // read here: a revoke in another process may have reset the account since it was listed
        if (has >= kit)
            return;
        var versions = facts.StartOneMore().Where(v => v.Key > has && v.Key <= kit).ToList();
        long[] extra = [.. versions.SelectMany(v => v.Value)];
        var copies = extra.Select(item => StartItems().FirstOrDefault(k => Py.L(k!["item_id"]) == item)).OfType<JsonNode>().ToList();  // of the start items alone: a connect without one gives none of it
        // a version since the account's that is not one of `one_more` added items to the kit (the one-more items are not among them: it gets those below)
        if (kit - has > versions.Count)
        {
            var last = (long)con.Scalar("SELECT COALESCE(MAX(guid), 0) FROM items WHERE account_id = $a")!;
            var added = PlayerRows.AddMissingStart(con, StartItems(), con.Rows("SELECT item_id, slot FROM items WHERE account_id = $a").Select(r => (Convert.ToInt64(r[0]), Convert.ToInt64(r[1])))
                                                   .Concat(extra.Select(item => (item, 0L))), last);
            // after a restore that kept what was got here no kit copy is taken off again (KitCopies): a kit item a later version adds is marked, so it is not taken for one got here
            if (added > 0 && con.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND report LIKE ?", $"%{GotHerePutBack}%") is not null)
                foreach (var r in con.Rows("SELECT guid, item_id FROM items WHERE account_id = $a AND guid > ?", last))
                    PlayerRows.MarkRestored(con, (long)r[0], (long)r[1]);
            if (added > 0 && SettleEquipped(con) is var moved and > 0)
                Console.WriteLine($"start kit of account {id}: {added} item(s) added, {moved} equipped item(s) that did not fit put in the lodge");
        }
        if (copies.Count > 0)
            GiveOneMore(con, copies);
        con.Exec("UPDATE accounts SET start_kit = ? WHERE id = ?", kit, id);
    }

    /// <summary>One more copy of each of these start item rows into the lodge, a loadout item with its loadout, inside the caller's transaction. Silent: the next connect carries them. They are recorded as a
    /// grant (<see cref="GrantSummary"/>, no `purchases` row), so a restore and an archive claim keep them, also those of an older server after a rollback.</summary>
    void GiveOneMore(Db con, IReadOnlyList<JsonNode> kit)
    {
        long[] itemIds = [.. kit.Select(k => Py.L(k["item_id"]))];
        foreach (var (id, units) in itemIds.Zip(kit.Select(k => k["units"])))
        {
            var guid = NextId(con, "items", "guid");
            PlayerRows.AddItem(con, guid, id, 0, units is null ? null : Py.L(units), []);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);  // a guid is reused once its row is gone
            if (id == LoadoutItem)
                AddLoadout(con);
        }
        con.Exec("INSERT OR IGNORE INTO wallet (account_id, currency, amount) VALUES ($a, 'gm', 0)");  // an account without a gm$ wallet gets one of 0, or there is no row
        AddCurrency(con, "gm", 0, GrantSummary, itemIds);
    }

    /// <summary>The version of the start kit a new account gets (`accounts.start_kit`).</summary>
    public long KitVersion => facts.StartVersion();

    /// <summary>A new account with the server's starting data (the neutral start). id is the game's user id; throws when the
    /// id, the handle or the Steam id is taken.</summary>
    public void CreateAccount(long id, string handle, string? steamId64 = null) =>
        Store.CreateAccount(id, handle, NewAccount(id, handle), steamId64, con => Seed(con, start), facts.StartVersion());

    /// <summary>Give the account back a new account's profile, inside the caller's transaction on the account's own Db (an operator's revoke of a restore): the profile rows go as before a restore
    /// (<see cref="PlayerRows.ClearModel"/>), the start kit, wallet and skills are written as <see cref="CreateAccount"/> writes them, and its `account` object is a new account's under `handle`.
    /// keepWallet: the wallet stays as it is (an archive claim never replaced it), and so do the `event_prizes` rows that paid into it. Hunts, kills, harvests, photos taken here, messages and tokens stay.</summary>
    public void ResetToStart(Db con, long id, string handle, bool keepWallet)
    {
        var wallet = keepWallet ? con.Rows("SELECT currency, amount FROM wallet WHERE account_id = $a").Select(r => ((string)r[0], Convert.ToDouble(r[1], CultureInfo.InvariantCulture))).ToList() : [];
        PlayerRows.ClearModel(con, keepPrizes: keepWallet);
        con.Exec("INSERT OR REPLACE INTO restore_repairs (account_id, payment, ts, given) VALUES ($a, 0, ?, 0)", Store.Now());  // what was given before this is taken for good (State.RevokedAt)
        con.Exec("UPDATE accounts SET handle = ?, account = ?, start_kit = ? WHERE id = ?", handle, Py.Dumps(NewAccount(id, handle)), facts.StartVersion(), id);  // before the seed: it names loadouts after the handle
        Seed(con, start);
        foreach (var (currency, amount) in wallet) PlayerRows.SetWallet(con, currency, amount);
    }

    /// <summary>The item catalogue a restore reads units by (the Application/application reply); null without one.</summary>
    public Restore.IItemCatalogue? Catalogue => items.Count == 0 ? null : new ItemCatalogue(items, avatars);

    sealed class ItemCatalogue(Dictionary<long, JsonObject> items, JsonArray avatars) : Restore.IItemCatalogue
    {
        public bool HasAvatars => avatars.Count > 0;

        public bool HasUnits(int itemId) => items.TryGetValue(itemId, out var item) && item["units"] is JsonObject;

        static string? PathOf(string? url) =>
            Uri.TryCreate(url?.StartsWith("//") == true ? "https:" + url : url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.AbsolutePath : null;

        // the list's paths, read once per catalogue: a pass over every account's picture asks for them again and again
        (string Path, JsonObject Avatar)[]? listed;

        /// <summary>The id of the listed avatar whose picture <paramref name="address"/> names: its path ends with the list's path (an account names it on the web host,
        /// under a longer path, `…/media/avatar/256/&lt;id&gt;.png`, where the list has `…/256/&lt;id&gt;.png`); null for none.</summary>
        public int? AvatarId(string? address)
        {
            var path = PathOf(address);
            if (path is null) return null;
            listed ??= [.. avatars.OfType<JsonObject>().Select(a => (Path: a["url"] is JsonValue v && v.TryGetValue<string>(out var s) ? PathOf(s) : null, Avatar: a)).Where(a => a.Path is not null).Select(a => (a.Path!, a.Avatar))];
            foreach (var (end, avatar) in listed)
                if (path.EndsWith(end, StringComparison.Ordinal))
                    return avatar["id"] is JsonValue id && id.TryGetValue<int>(out var n) ? n : null;
            return null;
        }
    }

    /// <summary>The account of a request: the first of its tokens that resolves. None does: the local account on a local
    /// server, null (refuse) on a community server. From a banned <paramref name="ip"/> no token resolves, as a banned account's does not (<see cref="IpBans"/>).</summary>
    public long? Authenticate(IEnumerable<string> tokens, string? ip) => AuthenticateUnder(tokens, ip)?.Account;

    /// <summary><see cref="Authenticate"/> with the token that won: the credential a game token made for the request is issued under (<see cref="Store.AddTokenUnder"/>); offline, none.</summary>
    public (long Account, Store.Credential? Under)? AuthenticateUnder(IEnumerable<string> tokens, string? ip)
    {
        if (!Ips.Banned(ip))
            foreach (var token in tokens)
                if (Store.ResolveTokenWithLaunch(token) is var (account, launch))
                {
                    Guard.GameUse(account, launch);  // 🎮: two launches of the account in use at once
                    return (account, Store.Credential.OfToken(token));
                }
        return offline ? (LocalAccount, null) : null;
    }

    string? SpeciesName(JsonNode? sp)
    {
        // ponytail: the antler-type suffix is dropped ("Mule Deer (Typical)" → "Mule Deer"); only checked for mule deer
        var name = Lookup(species, sp)?["name"];
        var s = (Py.Truthy(name) ? (string)name! : "").Split(" (")[0];
        return s == "" ? null : s;
    }

    /// <summary>Why a hit makes its kill unethical (#582): the reason (<see cref="SilverOnNormal"/>, <see cref="NotSilverOnPossessed"/> or <see cref="NotPermitted"/>), the hit's ammunition and
    /// how the animal's kind was decided (<see cref="KindOf"/>: "coat", "species", "hunt" or "undecided").</summary>
    public sealed record Unethical(string Reason, long? Ammo, string Basis);

    /// <summary>The reasons of <see cref="Unethical"/>: a normal animal hit with an event's silver; a possessed animal hit with an ammunition its event does not permit; any other ammunition outside the
    /// list (a creature's, and the list of an undecided kill, included).</summary>
    public const string SilverOnNormal = "silver_on_normal", NotSilverOnPossessed = "not_silver_on_possessed", NotPermitted = "not_permitted";

    /// <summary>What a hunt gives the kills whose coat proves nothing (<see cref="KindOf"/>): its event (`expeditions.event`, null for none) and, for a hunt the schema-41 step could not decide, the
    /// event it may have had (`expeditions.event_undecided`).</summary>
    public readonly record struct HuntRule(string? Event, string? Undecided = null);

    /// <summary>The kind of a kill's animal (#582): the seasonal event whose possessed animal it is (null: a normal animal or a creature) and how that was decided. "species": one of the event's
    /// creatures, or a species no event has a possessed version of; "coat": its sighting's coat is in the species' possessed or normal list
    /// (<see cref="Facts.Proves"/>); "hunt": the coat proves nothing, so it is possessed when the hunt it was killed in has an event (<paramref name="hunt"/>, <see cref="HuntEvent"/>) whose list names the species;
    /// "undecided": the coat proves nothing and the hunt is one the schema-41 step could not decide: the event is the one the hunt may have had, and the kill keeps the verdict it was made under (<see cref="AmmoCheck"/>).</summary>
    (string? Event, string Basis) KindOf(JsonNode? sp, JsonNode? coat, HuntRule hunt) =>
        facts.Proves(sp, coat, out var creature) is { } proof ? creature ? (null, "species") : (proof == "" ? null : proof, "coat")
        : facts.Possessing(sp) is null ? (null, "species")
        : hunt.Event is not null && facts.Possessing(sp, hunt.Event) is not null ? (hunt.Event, "hunt")
        : hunt.Event is null && hunt.Undecided is not null && facts.Possessing(sp, hunt.Undecided) is not null ? (hunt.Undecided, "undecided")
        : (null, "hunt");

    /// <summary>The permitted ammo of a species by its id (a non-typical id uses the typical one's list): the event's list for an animal that event possesses (<paramref name="possessedBy"/>, <see cref="KindOf"/>,
    /// <see cref="Facts.EventEthical"/>), else the facts file's list of the species. Null if the species has none by design (`no_rule`: the dogs, ...): the ammunition is not judged. Empty if the file has no row for it (<see cref="HasAmmoRow"/>): nothing is permitted.</summary>
    JsonArray? Allowed(JsonNode? sp, string? possessedBy)
    {
        if (sp is null) return null;
        if (possessedBy is not null && facts.EventEthical(possessedBy) is { } ev) return ev.Ammo;
        var id = Mod100(sp);
        if (!HasAmmoRow(id)) return [];  // a gap in the file refuses, it never permits everything
        return ethicalAmmo[(int)id] is JsonArray { Count: > 0 } a ? a : null;
    }

    /// <summary>Whether the facts file has a `species_rules` row for the species; one it lacks is logged, once, to stderr (a command's stdout is its JSON). No ammunition is permitted on it (<see cref="Allowed"/>).</summary>
    bool HasAmmoRow(long id)
    {
        if (facts.SpeciesAmmo.ContainsKey((int)id)) return true;
        if (unruled.TryAdd(id, true))
            Console.Error.WriteLine($"harvest rule: species {id} {SpeciesName(JsonValue.Create(id))} has no row in the facts file (species_rules): no ammunition is permitted on it");
        return false;
    }

    /// <summary>Whether <paramref name="ammo"/> is in <paramref name="allowed"/>. The one rule the kills are judged by and the store shows.</summary>
    static bool Permits(JsonArray allowed, JsonNode? ammo) => allowed.Any(a => Py.Eq(a, ammo));

    /// <summary>(toast update, notice message, why) for a hit with ammo outside the permitted list of its animal (<see cref="KindOf"/>: the species and coat of its sighting, <paramref name="hunt"/> the hunt's):
    /// a possessed animal's event list, a normal animal's species list, and for an undecided kill the list it was made under (its species' list and the event's silver); null if permitted or the species has
    /// no list. The one place every reader of a kill's ethics goes through.</summary>
    public (JsonObject Toast, string Message, Unethical Why)? AmmoCheck(JsonObject hit, JsonNode? sp, JsonNode? coat, HuntRule hunt) => AmmoCheck(hit, sp, coat, hunt, null);

    /// <summary>As above, the toast and the inbox message in the language `lang` (the account's launch language; English without one).</summary>
    (JsonObject Toast, string Message, Unethical Why)? AmmoCheck(JsonObject hit, JsonNode? sp, JsonNode? coat, HuntRule hunt, string? lang)
    {
        var (ev, basis, allowed) = Permitted(sp, coat, hunt);
        if (allowed is null || Permits(allowed, hit["ammunition_id"]))
            return null;
        var possessedBy = basis == "undecided" ? null : ev;
        var reason = possessedBy is not null ? NotSilverOnPossessed : facts.EventAmmo(hit["ammunition_id"]) ? SilverOnNormal : NotPermitted;
        var name = SpeciesName(sp) ?? "None";
        var item = Lookup(items, hit["ammunition_id"]) as JsonObject;
        var ammo = Py.Str(item?["name"]);
        var toast = new JsonObject
        {
            // the names as the level-up notice has them: the species' without its antler-type suffix
            ["text"] = MissionTexts.ForToast(l => MissionTexts.WrongAmmunition(l,
                item?["name"] is null ? ammo : MissionTexts.ToastName(Py.Str(ItemTexts.Name(l, item)!), ammo),
                SpeciesName(sp) is { } english ? MissionTexts.ToastName(ItemTexts.Species(l, Py.L(sp), english).Split(" (")[0], name) : name), lang),
            ["colour"] = COLOUR, ["destination"] = MediaUrl("doc_64.jpg"), ["update"] = 3, ["timer"] = -1, ["type"] = 100,
        };
        // ponytail: one message template for every species
        var names = string.Join(", ", allowed.Select(i => Lookup(items, i) is JsonObject permitted ? Py.Str(ItemTexts.Name(lang, permitted) ?? "") : ""));
        var message = InboxTexts.Say(lang, "ammo", SpeciesName(sp) is { } species ? ItemTexts.Species(lang, Py.L(sp), species).Split(" (")[0] : name, names.Length > 0 ? names : "-");  // "-": a species nothing is permitted on
        return (toast, message, new(reason, Py.IsInt(hit["ammunition_id"]) ? Py.L(hit["ammunition_id"]) : null, basis));
    }

    /// <summary>The kind of an animal (<see cref="KindOf"/>) and the list its hits are judged by (<see cref="AmmoCheck"/>: a possessed animal's event list, a normal animal's species list, for an undecided kill both); the list is null when
    /// the species has none (no rule). The one place the list is made: <see cref="AmmoCheck"/> judges by it and <see cref="AnimalContext"/> records it.</summary>
    (string? Event, string Basis, JsonArray? Allowed) Permitted(JsonNode? sp, JsonNode? coat, HuntRule hunt)
    {
        var (ev, basis) = KindOf(sp, coat, hunt);
        if (Allowed(sp, basis == "undecided" ? null : ev) is not { } allowed)
            return (ev, basis, null);
        if (basis == "undecided" && facts.EventEthical(ev!) is { } either)
            allowed = [.. allowed.Concat(either.Ammo).Select(a => a?.DeepClone())];
        return (ev, basis, allowed);
    }

    /// <summary>Whether no hit of a kill is outside the permitted list of its animal (<see cref="AmmoCheck"/>).</summary>
    public bool Ethical(JsonNode? sp, JsonNode? coat, List<JsonObject> hits, HuntRule hunt) => !hits.Any(h => AmmoCheck(h, sp, coat, hunt) is not null);

    /// <summary>What a hunt's kills fall back on when an animal's coat proves nothing (<see cref="KindOf"/>): `expeditions.event` (decided by the hunt's first connect, <see cref="ConnectReply"/>, or for a hunt from
    /// before that by the schema-41 step, <see cref="Store"/>) and `expeditions.event_undecided`, of the hunt the event row <paramref name="eventId"/> belongs to, else of the latest hunt; no event (also '') and
    /// nothing undecided for an event row after a tutorial started (`event_until`, <see cref="NoteTutorial"/>).</summary>
    public static HuntRule HuntEvent(Db con, long eventId = long.MaxValue) =>
        con.Rows("SELECT CASE WHEN ?1 <= COALESCE(event_until, ?1) THEN NULLIF(event, '') END, CASE WHEN ?1 <= COALESCE(event_until, ?1) THEN event_undecided END"
                 + " FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < ?1 ORDER BY id DESC LIMIT 1", eventId).FirstOrDefault() is { } r
            ? new(r[0] as string, r[1] as string) : default;

    /// <summary>The event that ran for the hunt the event row <paramref name="eventId"/> belongs to, as its first connect recorded it (`event_sent`, else `event`: the event's name, '' for none), with `event_until` applied as
    /// <see cref="HuntEvent"/> does (none for a row after a tutorial started); null when the hunt has no record (no connect yet) or there is no hunt.</summary>
    public static string? HuntEventSent(Db con, long eventId) =>
        con.Scalar("SELECT CASE WHEN event IS NULL THEN NULL WHEN ?1 <= COALESCE(event_until, ?1) THEN COALESCE(event_sent, event) ELSE '' END"
                   + " FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < ?1 ORDER BY id DESC LIMIT 1", eventId) as string;

    /// <summary>What the hunt <paramref name="expeditionId"/> recorded of its event decision (#1964): <c>null</c> when there is no such hunt; otherwise <c>Event</c> null while the hunt has no decision recorded ("no record": no connect
    /// decided it, which an interrupted connect can leave even after the hunt's connection was stored),
    /// else the decision (`event`, '' for none; `Sent` as stored, null for a hunt decided before `event_sent` existed, which proves nothing about what was sent, also on a backfilled hunt; `Undecided`, the event a backfilled hunt may have had), the <c>Source</c> that made it
    /// (`connect`, `host`) and its <c>At</c> time (unix seconds). A hunt decided by the schema-41 step has no stored source (the step runs once, before these columns): it reads `backfill` (`event_backfilled` or `event_undecided`) with
    /// the time of the step (`schema_marks`, version 41); any other hunt decided before the columns reads both null (unknown). Unlike <see cref="HuntEvent"/>, `event_until` is not applied: this is what was decided, not what judges a row.</summary>
    public static HuntDecision? HuntDecisionOf(Db con, long expeditionId) =>
        con.Rows("SELECT event, event_sent, event_undecided,"
                 + " COALESCE(event_source, CASE WHEN event_backfilled = 1 OR event_undecided IS NOT NULL THEN 'backfill' END),"
                 + " COALESCE(event_at, CASE WHEN event_source IS NULL AND (event_backfilled = 1 OR event_undecided IS NOT NULL) THEN (SELECT ts FROM schema_marks WHERE version = 41) END)"
                 + " FROM expeditions WHERE account_id = $a AND id = ?", expeditionId).FirstOrDefault() is { } r
            ? new(r[0] as string, r[1] as string, r[2] as string, r[3] as string, r[4] is long or double ? Convert.ToDouble(r[4]) : null) : null;

    /// <summary>A hunt's recorded event decision (<see cref="HuntDecisionOf"/>).</summary>
    public readonly record struct HuntDecision(string? Event, string? Sent, string? Undecided, string? Source, double? At);

    /// <summary>The <see cref="HuntEvent"/> of a harvest by its stored event 3 JSON (the latest row of it); none when it has none. The row's `individual` is its body's, so the lookup names it: one
    /// `events_individual` range, not a walk back through every event of the account since the harvest (#1159).</summary>
    public static HuntRule HarvestEvent(Db con, string harvest) =>
        con.Scalar("SELECT MAX(id) FROM events WHERE account_id = $a AND event = 3 AND individual IS json_extract(?1, '$.individual') AND body = ?1", harvest) is long harvested ? HuntEvent(con, harvested) : default;

    /// <summary>The spawn a harvest page was made from, as far as the page holds it (<see cref="HarvestPage"/>): species, coat, gender and weight.</summary>
    static JsonObject PageSpawn(JsonObject page) => new()
    {
        ["species"] = C(page["species"]), ["texture"] = C(page["texture_id"]), ["gender"] = C(page["gender"]), ["weight_grams"] = C(page["weight"]),
    };

    /// <summary>The spawn of the stored kill whose harvest is <paramref name="harvest"/> (its page's, <see cref="PageSpawn"/>): the animal a harvest credited to a shooter who never saw it was judged by at its
    /// harvest (the harvester's sighting); null before the kill is stored.</summary>
    public static JsonObject? StoredSpawn(Db con, string harvest) =>
        con.Scalar("SELECT h.body FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id WHERE k.account_id = $a AND k.harvest = ? ORDER BY k.kill_id DESC LIMIT 1", harvest) is string page
            ? PageSpawn(Parse(page)) : null;

    /// <summary>Skill XP of a spot (event 11), a track clue (event 12) or a permitted hit (event 1), applied inside the
    /// heartbeat's transaction; the level-up toast if the species or the fired weapon gained a level (sent with the next
    /// heartbeat).</summary>
    public (List<JsonObject> Toasts, double? HitXp) SkillUpdates(Db con, JsonObject e, JsonObject? sighting)
    {
        var sp = sighting?["species"];
        string kind;
        double gain;
        if (Is(e["event"], 11) && sp is not null)
            (kind, gain) = ("spotting", Skills.SPOT_XP);
        else if (Is(e["event"], 12) && sp is not null)
        {
            // the n-th clue on this animal since the latest hunt's first event (this one is already stored)
            var n = (long)con.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a AND event = 12 AND individual = ?"
                                     + " AND id > COALESCE((SELECT first_event FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1), 0)",
                                     e["individual"])!;
            (kind, gain) = ("tracking", Skills.TrackXp(n));
        }
        else if (Is(e["event"], 1) && AmmoCheck(e, sp, sighting?["texture"], HuntEvent(con)) is null)
        {
            if (!TryKey(e["weapon_id"], out var weapon))
                return ([], null);
            // one skill per weapon type: the hit adds to the highest value any item of the family holds, kept once under the representative
            var held = $"account_id = $a AND kind = 'weapon' AND key IN ({string.Join(",", Weapons.Of(weapon)?.Members ?? [weapon])})";
            var was = con.Scalar($"SELECT MAX(xp) FROM skills WHERE {held}") is { } top and not DBNull ? Convert.ToDouble(top) : Skills.FRESH_XP;
            gain = Skills.HitXp(sp is null ? -1 : Py.L(sp), e["animal_state"]);
            con.Exec($"DELETE FROM skills WHERE {held}");
            con.Exec("INSERT INTO skills (account_id, kind, key, xp) VALUES ($a, 'weapon', ?, ROUND(? + ?, 1))", SkillKey(weapon), was, gain);
            var item = Lookup(items, e["weapon_id"]) as JsonObject;
            return (LevelUp(LanguageOf(con), "weapon", lang => item?["name"] is null ? null : MissionTexts.ToastName(Py.Str(ItemTexts.Name(lang, item)!), Py.Str(item["name"])), was, gain), gain);
        }
        else
            return ([], null);
        var row = con.Rows("SELECT xp FROM skills WHERE account_id = $a AND kind = ? AND key = ?", kind, sp).FirstOrDefault();
        if (row is null)  // a species outside the skill slots
            return ([], null);
        con.Exec("UPDATE skills SET xp = ROUND(xp + ?, 1) WHERE account_id = $a AND kind = ? AND key = ?", gain, kind, sp);
        return (LevelUp(LanguageOf(con), kind, lang => SpeciesName(sp) is { } english ? MissionTexts.ToastName(ItemTexts.Species(lang, Py.L(sp), english).Split(" (")[0], english.Split(" (")[0]) : null, Convert.ToDouble(row[0]), gain), null);
    }

    /// <summary>The level-up toast of a skill that went from <paramref name="xp"/> to <paramref name="xp"/> + <paramref name="gain"/>, none when the level stays.</summary>
    List<JsonObject> LevelUp(string? lang, string kind, Func<string?, string?> name, double xp, double gain)
    {
        var level = Py.L(Skills.Value(xp + gain));
        if (level <= Py.L(Skills.Value(xp)))
            return [];
        return [new JsonObject
        {
            ["text"] = MissionTexts.ForToast(l => Skills.LevelUpText(kind, name(l), level, l), lang), ["colour"] = COLOUR, ["destination"] = iconUrl,
            ["update"] = 3, ["timer"] = 1000, ["type"] = 100,
        }];
    }

    /// <summary>The skills key of a weapon item: its family's representative, so a weapon type keeps one row; an item of no family (not in the catalogue) is its own key.</summary>
    // XP is kept once per weapon type, not copied to each member (copies drifted as soon as a member had no row). Achievements, `weapon.<define>` counters, hunt weapon rows and rank weapons stay per variant.
    long SkillKey(long item) => Weapons.Of(item)?.Representative ?? item;

    /// <summary>One (key, xp) per weapon type from weapon skill rows (item id, xp): the highest xp any item of the family holds, under the representative, ascending by key.
    /// Rows saved per item (before the family rule, or a restore, or a seed) fold to that, so a player's skill is never lowered.</summary>
    public List<(long Key, double Xp)> OneSkillPerWeaponType(IEnumerable<(long Item, double Xp)> rows) =>
        [.. rows.GroupBy(r => SkillKey(r.Item), r => r.Xp).Select(g => (g.Key, g.Max())).OrderBy(r => r.Key)];

    /// <summary>`admin weapon-skills` (#1068): puts every account's weapon skill rows in the one-per-weapon-type form (<see cref="OneSkillPerWeaponType"/>): a family's rows become one row under its representative with the highest xp
    /// any of them holds (a skill is never lowered). One line per account and family that changes (before and after, ascending by account, then family), one line per family (accounts that change, accounts where a row rises and how many of those on an item the Skills tab shows, the
    /// largest and the total rise in xp), then a total. With `apply` each account is one transaction; a second run changes nothing; without `apply` nothing is written. Hits and restores already leave the one-row form.</summary>
    public IEnumerable<string> MergeWeaponSkills(bool apply, long? only = null)
    {
        static string Show(long key, double xp) => $"{key}={xp.ToString("0.0", CultureInfo.InvariantCulture)} xp (number {Py.Dumps(Skills.Value(xp))})";
        var (families, accounts) = (new SortedDictionary<long, (int Accounts, int Raised, int RaisedShown, double Largest, double Total)>(), 0);
        var lines = new List<string>();
        foreach (var account in (only is { } one ? [one] : Store.AccountIds()).Order())
        {
            using var con = Con(account);
            if (apply)
                con.Begin();
            var held = con.Rows("SELECT key, xp FROM skills WHERE account_id = $a AND kind = 'weapon' ORDER BY key").Select(r => (Item: Convert.ToInt64(r[0]), Xp: Convert.ToDouble(r[1]))).ToList();
            var owned = con.Rows("SELECT DISTINCT item_id FROM items WHERE account_id = $a").Select(r => Convert.ToInt64(r[0])).ToHashSet();
            var changed = false;
            lines.Clear();
            foreach (var g in held.GroupBy(r => SkillKey(r.Item)).OrderBy(g => g.Key).Where(g => g.Count() > 1 || g.First().Item != g.Key))
            {
                var (top, rise) = (g.Max(r => r.Xp), g.Max(r => r.Xp) - g.Min(r => r.Xp));
                lines.Add($"account {account} family {g.Key} ({ItemName(g.Key)}): before {string.Join(", ", g.Select(r => Show(r.Item, r.Xp)))}; after {Show(g.Key, top)}");
                var f = families.GetValueOrDefault(g.Key);
                var shownRise = g.Any(r => r.Xp < top && (items.ContainsKey(r.Item) || owned.Contains(r.Item)));  // a rise the Skills tab shows (PublicSkills lists only catalogue and owned items)
                families[g.Key] = (f.Accounts + 1, f.Raised + (rise > 0 ? 1 : 0), f.RaisedShown + (shownRise ? 1 : 0), Math.Max(f.Largest, rise), f.Total + rise);
                changed = true;
                if (apply)
                {
                    foreach (var r in g)
                        con.Exec("DELETE FROM skills WHERE account_id = $a AND kind = 'weapon' AND key = ?", r.Item);
                    PlayerRows.SetSkill(con, "weapon", g.Key, top);
                }
            }
            if (apply)
                con.Commit();
            accounts += changed ? 1 : 0;
            foreach (var line in lines)  // each account's lines leave as it commits, so an interrupted apply still shows where it stopped
                yield return line;
        }
        foreach (var (key, f) in families)
            yield return $"family {key} ({ItemName(key)}): {f.Accounts} account(s) change, {f.Raised} with a row that rises, {f.RaisedShown} of them on an item the Skills tab shows, largest rise {f.Largest.ToString("0.0", CultureInfo.InvariantCulture)} xp, total {f.Total.ToString("0.0", CultureInfo.InvariantCulture)} xp";
        yield return $"{accounts} account(s) {(apply ? "changed" : "to change")}, {families.Count} family(ies){(apply ? "" : ": dry run, nothing written; add --apply to write")}";
    }

    /// <summary>{weapon: {id: n}, tracking: [n], spotting: [n]} with n = number(xp): the shape of Skill/list
    /// (Skills.Value) and of the connect's `skills` (levels). A weapon type's number is on every item of its family, and every catalogue weapon item is listed (no row: the fresh value).</summary>
    JsonObject SkillNumbers(long account, Func<double, JsonNode> number)
    {
        List<object[]> rows;
        using (var con = Con(account))
            rows = con.Rows("SELECT kind, key, xp FROM skills WHERE account_id = $a ORDER BY kind, key");
        var weapon = new JsonObject();
        foreach (var (item, xp) in WeaponTypes(rows.Where(r => (string)r[0] == "weapon").Select(r => (Convert.ToInt64(r[1]), Convert.ToDouble(r[2])))).SelectMany(w => (Weapons.Of(w.Key)?.Members ?? [w.Key]).Select(m => (Item: m, w.Xp))).OrderBy(w => w.Item))
            weapon[item.ToString()] = number(xp);
        JsonArray Of(string kind) => new(rows.Where(r => (string)r[0] == kind).Select(r => (JsonNode?)number(Convert.ToDouble(r[2]))).ToArray());
        return new JsonObject { ["weapon"] = weapon, ["tracking"] = Of("tracking"), ["spotting"] = Of("spotting") };
    }

    /// <summary>The weapon types of an account (<see cref="OneSkillPerWeaponType"/> of its rows) and, at <see cref="Skills.FRESH_XP"/>, every catalogue family it has no row in: a missing row is a skill never earned, as on the original server (1.007 on every weapon item of every archived list).</summary>
    List<(long Key, double Xp)> WeaponTypes(IEnumerable<(long Item, double Xp)> rows)
    {
        var types = OneSkillPerWeaponType(rows);
        var held = types.Select(t => t.Key).ToHashSet();
        types.AddRange(Weapons.All.Where(f => !held.Contains(f.Representative) && f.Members.Any(items.ContainsKey)).Select(f => (f.Representative, Skills.FRESH_XP)));
        return [.. types.OrderBy(t => t.Key)];
    }

    /// <summary>Skill/list for the user_id: the player's own, and on a community server another account's the player may see
    /// (<see cref="SeenAccount"/>); null for anyone else (a local server has no answer, a community
    /// server sends the empty one).</summary>
    public byte[]? SkillListReply(long account, byte[] formBody)
    {
        var userId = Form1(Py.ParseQs(Encoding.UTF8.GetString(formBody)), "user_id");
        if (userId != Py.Str(Account(account)["user_id"]))
            return Online && long.TryParse(userId, out var id) && SeenAccount(account, id) is { } other ? Py.DumpBytes(OfferedSkills(other)) : null;
        return Py.DumpBytes(OfferedSkills(account));

        JsonObject OfferedSkills(long of)
        {
            var numbers = SkillNumbers(of, Skills.Value);
            TrimAddonSkills(numbers, OfferedAddons);
            return numbers;
        }
    }

    /// <summary>What a profile page's skills tab shows of an account: `species` [{name, image, spotting, tracking}] (the numbers of
    /// Skill/list, one per species of the connect's list; `image` is the species' define in lower case, null without one; the dog species
    /// and species 56 are left out, as the original website did, and species 31, the prank creature the catalogue also names Werewolf, which would be a second Werewolf card with no picture) and `weapons` [{id, name, variation, group, value, finishes}], one per weapon type: the representative's id, name, variation name and
    /// sub-category's name (null without one), the type's skill number and the other items of its family as `finishes`, one text each: the finish's name, or its name and finish when the name is not the representative's.</summary>
    public JsonObject PublicSkills(long account)
    {
        var n = SkillNumbers(account, Skills.Value);
        List<(long Item, double Xp, List<long> Finishes)> weapons;
        using (var con = Con(account))
            weapons = ShownWeaponSkills(con);
        var spotting = n["spotting"]!.AsArray();
        var tracking = n["tracking"]!.AsArray();
        return new JsonObject
        {
            ["species"] = new JsonArray([.. species.OrderBy(s => s.Key).Where(s => s.Key < spotting.Count && s.Key is not (31 or 56) && facts.HasSpecies(s.Key, OfferedAddons) && !(Py.IsStr(s.Value["define"]) && (string)s.Value["define"]! is "DOG" or "DOG_02" or "DOG_03")).Select(s => (JsonNode?)new JsonObject
                { ["name"] = C(s.Value["name"]), ["image"] = Py.IsStr(s.Value["define"]) ? ((string)s.Value["define"]!).ToLowerInvariant() : null, ["spotting"] = C(spotting[(int)s.Key]), ["tracking"] = s.Key < tracking.Count ? C(tracking[(int)s.Key]) : null })]),
            ["weapons"] = new JsonArray([.. weapons.Select(w =>
            {
                JsonObject? Item(long id) => items.GetValueOrDefault(id) ?? installItems.GetValueOrDefault(id);
                var item = Item(w.Item);
                var finishes = w.Finishes.Select(m => FinishText(item, Item(m), m));
                return (JsonNode?)new JsonObject
                {
                    ["id"] = w.Item, ["name"] = (item is null ? null : ItemTexts.Name(null, item)) ?? "#" + w.Item, ["variation"] = item is null ? null : ItemTexts.Variant(null, item), ["group"] = C(item?["subcat"]?["name"]),
                    ["value"] = Skills.Value(w.Xp), ["finishes"] = new JsonArray([.. finishes.Select(f => (JsonNode?)f)]),
                };
            })]),
        };
    }

    /// <summary>The weapon types the Skills tab lists for the account, ascending by representative: the item that names the row (the representative, else the first shown member), the type's XP (a type with no row: <see cref="Skills.FRESH_XP"/>) and its other shown items.
    /// A weapon item is shown when the store catalogue lists it or the account owns it (an item row in its inventory); an item that only the game's install data defines and nobody owns is shown nowhere and never names a row.
    /// A type is listed when one of its members is shown, with a stored row or without, wherever the row is stored (per item before the merge, under the representative after it): the visibility rule decides, the storage form does not.</summary>
    List<(long Item, double Xp, List<long> Finishes)> ShownWeaponSkills(Db con)
    {
        var owned = con.Rows("SELECT DISTINCT item_id FROM items WHERE account_id = $a").Select(r => Convert.ToInt64(r[0])).ToHashSet();
        bool Shown(long id) => items.ContainsKey(id) || owned.Contains(id);
        var rows = con.Rows("SELECT key, xp FROM skills WHERE account_id = $a AND kind = 'weapon'").Select(r => (Item: Convert.ToInt64(r[0]), Xp: Convert.ToDouble(r[1])));
        var listed = new List<(long, double, List<long>)>();
        foreach (var (key, xp) in WeaponTypes(rows))
        {
            var shown = (Weapons.Of(key)?.Members ?? [key]).Where(Shown).ToList();
            if (shown.Count > 0)
                listed.Add((shown[0], xp, shown[1..]));
        }
        return listed;
    }

    /// <summary>What the Skills tab lists under a weapon type for one of its other items: the finish alone when the item has the representative's name, else its name and its finish in parentheses.</summary>
    string FinishText(JsonObject? representative, JsonObject? item, long id)
    {
        var (name, finish) = (ItemTexts.ShownName(item) ?? "#" + id, ItemTexts.ShownVariant(item));
        var same = ItemTexts.ShownName(representative) is { } r && NameWords(r) == NameWords(name);
        return same ? finish ?? name : finish is null ? name : $"{name} ({finish})";
    }

    const long DogCategory = 12, DogType = 25;  // the catalogue's DOGS category and DOG type (the collars, vests and treats are other types)

    static string Words(string define, string prefix) =>
        string.Join(' ', (define.StartsWith(prefix) ? define[prefix.Length..] : define).Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));

    const string DogSkillPrefix = "DOG_SKILL_";
    static readonly string[] DogLoyalty = ["LOYALTY_STAMINA", "LOYALTY_FOLLOW_OWNER", "LOYALTY_CMD", "LOYALTY_FOLLOW_STANCE", "LOYALTY_FOCUS", "LOYALTY_STOICISM"];

    /// <summary>The dog items of a breed group, as the original website grouped them by item id, with the group's unlock type and skills.</summary>
    static readonly (long[] Items, string Type, string[] Skills)[] DogGroups =
    [
        ([501, 502, 503, 504, 505, 506, 469, 470, 473, 474], "retrieving", ["RETRIEVE_RABBIT", "RETRIEVE_WATERFOWL", "RETRIEVE_BLIND", "RETRIEVE_SOFT_MOUTH", "RETRIEVE_MARK_BIRD", "RETRIEVE_HONORING"]),
        ([622, 623, 624, 625], "scent", ["TRACK_BLOOD", "TRACK_HEELING", "TRACK_FOOTPRINT", "TRACK_FOCUS", "TRACK_SPEED", "TRACK_DISTANCE"]),
        ([842, 843, 844, 845, 887, 888], "pointing", ["DETECTION", "AWARENESS", "DETECTION_RANGE", "DETECTION_RECOVERY", "CRITICAL_POSITION", "DETECTION_ACCURACY"]),
    ];

    /// <summary>What a profile page's dogs tab shows of an account: `dogs` [{id, name, type, variation, level, percent, skills: [{skill, title, type, level}], ribbons}], one per
    /// owned dog (an inventory row of the dog category and type): `id` is the item's, the name and the experience are its metadata's. The connect's `dog_skills` rows
    /// (cumulative `xp`, `lvl`, `unlocks`) the experience has reached give the level (the last one's `lvl`, 0 without any), the skills and the `ribbons` (the RIBBON trophy
    /// unlocks); `percent` is the way to the next row (100 at the last, 0 without a table). A dog of a breed group (<see cref="DogGroups"/>) lists the six loyalty skills and its
    /// group's six, each at 1 and one more per unlock reached, as the original website did; any other dog lists the skills it has unlocked, at the number of unlocks.</summary>
    public JsonObject PublicDogs(long account)
    {
        var table = Arr(G(connect, "dog_skills", null)).OfType<JsonObject>().Where(r => Py.IsNum(r["xp"]) && Py.IsNum(r["lvl"])).OrderBy(r => Py.D(r["xp"])).ToList();
        using var con = Con(account);
        var dogs = new JsonArray();
        foreach (var row in Items(con, Clock()).OfType<JsonObject>())
        {
            var item = items.GetValueOrDefault(Py.L(row["item_id"]));
            if (item is null || !Is(G(item, "cat", null), DogCategory) || !Is(G(item, "type", null), DogType)) continue;
            var metadata = row["metadata"]!.AsObject();
            var experience = G(metadata, "experience", null) is { } e && Py.IsNum(e) ? Math.Max(Py.D(e), 0) : 0;
            var reached = table.Where(r => Py.D(r["xp"]) <= experience).ToList();
            var level = reached.Count > 0 ? Py.L(reached[^1]["lvl"]) : 0;
            var from = reached.Count > 0 ? Py.D(reached[^1]["xp"]) : 0;
            var percent = reached.Count < table.Count ? (int)Math.Floor((experience - from) / (Py.D(table[reached.Count]["xp"]) - from) * 100) : table.Count > 0 ? 100 : 0;
            var unlocks = reached.SelectMany(r => Arr(r["unlocks"]).OfType<JsonObject>()).ToList();
            var ribbons = unlocks.Count(u => (string?)u["type"] == "trophy" && (string?)u["define"] == "RIBBON");
            var group = DogGroups.FirstOrDefault(g => g.Items.Contains(Py.L(row["item_id"])));
            List<(string Type, string Skill, int Level)> listed = group.Items is null ? []
                : [.. DogLoyalty.Select(s => ("loyalty", s, 1)), .. group.Skills.Select(s => (group.Type, s, 1))];
            foreach (var u in unlocks.Where(u => u["skill"] is not null))
            {
                var type = (string?)u["type"] ?? "";
                var skill = (string)u["skill"]!;
                skill = skill.StartsWith(DogSkillPrefix) ? skill[DogSkillPrefix.Length..] : skill;
                var at = listed.FindIndex(x => x.Type == type && x.Skill == skill);
                if (at < 0 && group.Items is null) { listed.Add((type, skill, 0)); at = listed.Count - 1; }
                if (at >= 0) listed[at] = listed[at] with { Level = listed[at].Level + 1 };
            }
            var skills = new JsonArray([.. listed.Select(x => (JsonNode?)new JsonObject { ["skill"] = x.Skill, ["title"] = Words(x.Skill, ""), ["type"] = x.Type, ["level"] = x.Level })]);
            dogs.Add(new JsonObject
            {
                ["id"] = Py.L(row["item_id"]), ["name"] = C(G(metadata, "dog_name", null)) ?? "", ["type"] = ItemTexts.Name(null, item), ["variation"] = ItemTexts.Variant(null, item),
                ["level"] = level, ["percent"] = percent, ["skills"] = skills, ["ribbons"] = ribbons,
            });
        }
        return new JsonObject { ["dogs"] = dogs };
    }

    /// <summary>Statistics/total for a user_id: the restored statistics plus the server hunts (the open one so far). On a community server that is
    /// the account of one the player may see (<see cref="SeenAccount"/>; a new account's base is empty), null for anyone else; on a
    /// local server only the player's own with a restored profile, else null.</summary>
    public byte[]? StatisticsReply(long account, byte[] formBody) => PublicReply(account, formBody, (con, own) => StatisticsSeen(con, con.Account!.Value, own));

    /// <summary>The reply of a per-user_id read of the restored rows: on a community server the account's of one the player may see (<see cref="SeenAccount"/>; null for anyone else), else the player's own.</summary>
    byte[]? PublicReply(long account, byte[] formBody, Func<Db, bool, JsonNode> read)
    {
        var userId = Form1(Py.ParseQs(Encoding.UTF8.GetString(formBody)), "user_id");
        if (!Online || userId == Py.Str(Account(account)["user_id"]))
            return RestoredReply(account, formBody, con => read(con, true));
        if (!long.TryParse(userId, out var id) || SeenAccount(account, id) is not { } other)
            return null;
        using var con = Con(other);
        return Py.DumpBytes(read(con, other == account));
    }

    /// <summary>Achievement/stats for a user_id: the restored achievements with the times this server stored (<see cref="ReadHunterscore"/>).
    /// On a community server the account's of one the player may see (<see cref="SeenAccount"/>), null for anyone else; otherwise as <see cref="StatisticsReply"/>.</summary>
    public byte[]? AchievementReply(long account, byte[] formBody) => PublicReply(account, formBody, (con, _) => RestoredReads.AchievementStats(con));

    const int RecentAchievements = 10;
    const long MaxEarnTime = 253402300799;  // 9999-12-31: a restored time past it (milliseconds) shows as that day

    /// <summary>What a profile page's achievements tab shows of an account: `categories` [{name, level, done, total}] (a category's
    /// `category_title`; `total` the thresholds of its connect definitions, `done` those with an earn time, `level` the definitions with every
    /// threshold earned), `unlocked` all earned thresholds and `recent` the last <see cref="RecentAchievements"/> by earn time, newest first,
    /// [{title, description, date}] (the definition's texts with `%d` the threshold; `date` the UTC day).</summary>
    public JsonObject PublicAchievements(long account)
    {
        using var con = Con(account);
        var times = con.Rows("SELECT id, triggers FROM achievements WHERE account_id = $a").ToDictionary(r => Convert.ToInt64(r[0]), r => Parse(r[1]));
        var categories = new SortedDictionary<long, (string Name, int Level, int Done, int Total)>();
        var earned = new List<(double Time, long Id, double Threshold, string Title, string Text)>();
        foreach (var def in Arr(G(connect, "achievements", null)).OfType<JsonObject>())
        {
            if (!TryKey(def["id"], out var id))
                continue;
            var category = TryKey(def["category"], out var c) ? c : 0;
            var row = categories.GetValueOrDefault(category, (Py.IsStr(def["category_title"]) ? (string)def["category_title"]! : category.ToString(), 0, 0, 0));
            var done = 0;
            var thresholds = Arr(def["triggers"]).Where(Py.IsNum).ToList();
            foreach (var t in thresholds)
                if (times.GetValueOrDefault(id)?[Py.Str(t)] is { } time && Py.IsNum(time) && Py.D(time) > 0)
                {
                    done++;
                    earned.Add((Py.D(time), id, Py.D(t), Texted(def["title"], t), Texted(def["description"], t)));
                }
            categories[category] = (row.Item1, row.Item2 + (thresholds.Count > 0 && done == thresholds.Count ? 1 : 0), row.Item3 + done, row.Item4 + thresholds.Count);
        }
        return new JsonObject
        {
            ["categories"] = new JsonArray(categories.Values.Where(v => v.Total > 0)
                .Select(v => (JsonNode?)new JsonObject { ["name"] = v.Name, ["level"] = v.Level, ["done"] = v.Done, ["total"] = v.Total }).ToArray()),
            ["unlocked"] = earned.Count,
            ["recent"] = new JsonArray(earned.OrderByDescending(e => e.Time).ThenBy(e => e.Id).ThenByDescending(e => e.Threshold).Take(RecentAchievements)
                .Select(e => (JsonNode?)new JsonObject
                {
                    ["title"] = e.Title, ["description"] = e.Text, ["date"] = DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(e.Time, MaxEarnTime)).UtcDateTime.ToString("yyyy-MM-dd"),
                }).ToArray()),
        };
    }

    /// <summary>An achievement text with its `%d` the threshold ("" for a text that is none).</summary>
    static string Texted(JsonNode? text, JsonNode? threshold) => Py.IsStr(text) ? ((string)text!).Replace("%d", Py.Str(threshold)) : "";

    byte[]? RestoredReply(long account, byte[] formBody, Func<Db, JsonNode> read)
    {
        var userId = Form1(Py.ParseQs(Encoding.UTF8.GetString(formBody)), "user_id");
        if (userId != Py.Str(Account(account)["user_id"]))
            return null;
        using var con = Con(account);
        return Online || RestoredReads.Has(con) ? Py.DumpBytes(read(con)) : null;
    }

    /// <summary>Me/me of an account with a restored profile: its stored reply, with every key the base reply has and the
    /// profile lacks empty (a zip without its own Me/me); null for any other account. On a community server every account
    /// has one (a new account's is <see cref="MeOf"/>), and `baseReply` is the endpoint's empty shape. On a community server
    /// `rank` is the account's rank by hunterscore (<see cref="Store.Rank"/>) among the players, not counting the sample
    /// account (<see cref="LocalAccount"/>, which keeps the sample's hunterscore); a local server keeps the restored one.</summary>
    public JsonObject? MeReply(long account, JsonObject baseReply)
    {
        using var con = Con(account);
        var me = Online ? MeOf(con, account) : RestoredReads.Me(con);
        if (me is null)
            return null;
        if (Online)
        {
            me["rank"] = Store.Rank(account, LocalAccount, account);  // the rank among this server's players, never a backup's
            OwnedResumeCards(con, me);
        }
        if (PageLanguageOf(account) is { } launched)
            me["locale"] = launched;  // the in-game pages (Me/me) take the profile's language over the game's own: it is the game's (#1320)
        return RestoredReads.FillMissing(me, baseReply);
    }

    /// <summary>What the website's message calls take for the notice conversation (`handle` of `GET /account/messages/thread`, `POST /account/messages/read`): no handle can be it (a handle starts with a letter or a digit). The handles `Doc` and `Server` (the name before #1608) still open the notices while no listed player has that name.</summary>
    public const string NoticeKey = "@notice";

    /// <summary>The notice sender's name: the handle of its conversation, and what launchers before <see cref="NoticeKey"/> still ask for.</summary>
    const string NoticeHandle = "Doc";

    /// <summary>The names the notices were asked for by: `Doc`, and `Server`, the sender's name before #1608 (links and launchers released before keep them).</summary>
    static bool IsNoticeName(string handle) => string.Equals(handle, NoticeHandle, StringComparison.OrdinalIgnoreCase) || string.Equals(handle, "Server", StringComparison.OrdinalIgnoreCase);

    JsonObject Sender() => new() { ["handle"] = NoticeHandle, ["user_id"] = SYSTEM_SENDER, ["avatar"] = MediaUrl($"256/{SenderAvatar}.png") };

    /// <summary>The unread messages of the account: the notice sender's and the private ones (`Me/poll`'s `unread_messages`, the status bar's dot).</summary>
    public long Unread(long account)
    {
        using var con = Con(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM messages WHERE account_id = $a AND read = 0")! + PrivateUnread(account);
    }

    /// <summary>The conversations of Chat/conversations (<see cref="Inbox"/>), owner-only.</summary>
    JsonArray Conversations(long account) => new([.. Inbox(account).Select(c => (JsonNode?)c.Game)]);

    public byte[] ConversationsReply(long account) => Py.DumpBytes(Conversations(account));

    // the thread of a conversation (`Chat/conversation`): PrivateMessages.cs

    static string Plain(JsonNode? n) => n is JsonValue v ? v.ToString() : "";
    static long Time(JsonNode? n) => Py.IsNum(n) ? Py.L(n) : 0;

    /// <summary>`GET /account/messages`: `{conversations: [{handle, key, preview, ts, unread, avatar, profile[, blocked]}]}`, the notice sender's first, then the others (<see cref="Inbox"/>); `avatar` is the partner's
    /// (<see cref="ConversationAvatar"/>, on `site`). Only the notice thread and a partner with messages sent here can be `unread`, as the game's `unread_messages` counts only them: a restored
    /// conversation saved unread can never be marked read, so it is sent as read. `key` is what the other calls take for the conversation: the handle, but <see cref="NoticeKey"/> for the notice thread (no handle can be that, while a player may have the notice sender's name). `profile` is whether the partner has a profile to link to (every one but the notice sender), `blocked` is present (true) for a partner the player blocked.</summary>
    public JsonObject WebConversations(long account, string site)
    {
        var blocked = Online ? BlockedBy(account) : [];
        return new()
        {
            ["conversations"] = new JsonArray([.. Inbox(account).Select(c =>
            {
                var o = new JsonObject
                {
                    ["handle"] = Plain(c.Game["handle"]), ["key"] = c.Partner == SYSTEM_SENDER ? NoticeKey : Plain(c.Game["handle"]), ["preview"] = Plain(c.Game["preview"]), ["ts"] = Time(c.Game["ts"]), ["unread"] = c.Unread,
                    ["avatar"] = ConversationAvatar(c.Game, site), ["profile"] = c.Partner != SYSTEM_SENDER,
                };
                if (blocked.Contains(c.Partner)) o["blocked"] = true;
                return (JsonNode?)o;
            })])
        };
    }

    /// <summary>The picture a page draws for a conversation: the notice sender's own, else the partner's (their picture as `GET /hunters/&lt;handle&gt;` has it, null for the page's default): a listed partner is always a player here.</summary>
    string? ConversationAvatar(JsonNode? c, string site) =>
        !long.TryParse(Plain(c?["user_id"]), out var partner) ? null
        : partner == SYSTEM_SENDER ? $"{site}/images/avatars/256/{SenderAvatar}.png"
        : AvatarUrl(partner, site);

    /// <summary>`GET /account/messages/thread?handle=`: `{messages: [{mine, content, ts[, id]}]}` newest first, read only; `POST /account/messages/read` (<paramref name="markRead"/>) marks the notice
    /// thread and the messages received here read, as the game's read does (a restored one stays as saved). `id` is there for a message received here, the one `POST /account/messages/report` takes. Null for a handle
    /// that is none of the <see cref="Inbox"/> (a hidden restored conversation too). A message is the player's own when its author's user id is not the partner's.</summary>
    public JsonObject? WebThread(long account, string handle, bool markRead = false)
    {
        Conv? Find(bool notice) => Inbox(account, notice ? -1 : PublicAccount(handle) ?? -1).FirstOrDefault(c => notice ? c.Partner == SYSTEM_SENDER : c.Partner != SYSTEM_SENDER && string.Equals(Plain(c.Game["handle"]), handle, StringComparison.OrdinalIgnoreCase));
        // released launchers and old links ask for the notices by the handle `Server` (now `Doc`): it is the notice thread unless a listed player has that name
        if ((handle == NoticeKey ? Find(true) : Find(false) ?? (IsNoticeName(handle) ? Find(true) : null)) is not { } c) return null;
        var partner = c.Partner.ToString();
        var messages = ThreadOf(account, partner, markRead, c)["messages"] as JsonArray ?? [];
        return new()
        {
            ["messages"] = new JsonArray([.. messages.Select(m =>
            {
                var o = new JsonObject { ["mine"] = m?["user_id"] is { } author && Plain(author) != partner, ["content"] = Plain(m?["content"]), ["ts"] = Time(m?["ts"]) };
                if (m?["id"] is { } id) o["id"] = id.DeepClone();
                return (JsonNode?)o;
            })])
        };
    }

    Db Con(long account) => Store.Open(account);

    /// <summary>(x, y, z) of a start location: its Application/application `pos`, else the connect sample's.</summary>
    (JsonNode? X, JsonNode? Y, JsonNode? Z) StartPosition(JsonNode? locationId)
    {
        var pos = Lookup(locations, locationId);
        var spawn = connect["expedition"]!.AsObject();
        return Py.Truthy(pos)
            ? (Py.D(pos!["x"]), Py.D(pos["y"]), Py.D(pos["z"]))
            : (C(G(spawn, "x", 0)), C(G(spawn, "y", 0)), C(G(spawn, "z", 0)));
    }

    /// <summary>The start of a tent start: <paramref name="at"/> the tent's position (millimetres), sent as the game reads it: metres, in front of the tent
    /// (<see cref="TentStartSpot"/>) along the facing the reply sends (the tent's own direction, else the connect sample's), with the tent's height.</summary>
    (JsonNode? X, JsonNode? Y, JsonNode? Z) TentStart(JsonObject at, JsonObject? facing)
    {
        var (x, y, z) = (Py.D(at["x"]) / 1000, Py.D(at["y"]) / 1000, Py.D(at["z"]) / 1000);
        var spawn = connect["expedition"]!.AsObject();
        var (startX, startZ) = facing is null
            ? TentStartSpot(x, z, Py.D(G(spawn, "dir_x", 0)), Py.D(G(spawn, "dir_z", 0)))
            : TentStartSpot(x, z, Py.D(facing["x"]), Py.D(facing["z"]));
        return (startX, y, startZ);
    }

    /// <summary>Where a hunt that starts at a tent begins, in whole metres (the game reads `x` and `z` as integers, and takes a pose only when both are not 0, so no
    /// point has a zero coordinate). The game pushes a hunter standing within 2 m of the tent's centre 6 m forward a few seconds after the tent appears, which ends outside
    /// the 5 m of its inventory area; about 4.5 m in front of the tent he stays put, clear of every tent model and inside that area. Every point taken is 3.0 to 4.95 m from
    /// the tent's centre and clear of its walls (the heated tents reach 3.5 m ahead and 1.6 m aside, the hunter is 0.4 m wide): at least 3.95 m in front of it or at least 2.1 m
    /// to its side. Of these whole-metre points the one 4.0 to 4.8 m in front along (<paramref name="dirX"/>, <paramref name="dirZ"/>) and within 0.5 m of its line; where
    /// whole metres allow no such point, the one with the least sideways offset that strays least from that range. Only the 3.0 to 4.95 m and the clearance are guaranteed: in
    /// practice a tent away from the axes starts 3.95 to 4.95 m in front and within 0.75 m of its line, a tent near an axis may start well to its side. No horizontal direction: north.</summary>
    internal static (double X, double Z) TentStartSpot(double x, double z, double dirX, double dirZ)
    {
        var length = Math.Sqrt(dirX * dirX + dirZ * dirZ);
        if (length < 1e-9) (dirX, dirZ, length) = (0, 1, 1);
        var (fx, fz) = (dirX / length, dirZ / length);
        var (cx, cz) = ((long)Math.Round(x + 4.5 * fx), (long)Math.Round(z + 4.5 * fz));
        var best = (from dx in Enumerable.Range(-3, 7)
                    from dz in Enumerable.Range(-3, 7)
                    let px = cx + dx
                    let pz = cz + dz
                    where px != 0 && pz != 0
                    let ahead = (px - x) * fx + (pz - z) * fz
                    let side = Math.Abs((pz - z) * fx - (px - x) * fz)
                    let away = Math.Sqrt((px - x) * (px - x) + (pz - z) * (pz - z))
                    let usable = away is >= 3.0 and <= 4.95 && (ahead >= 3.95 || side >= 2.1)
                    select (px, pz, key: (usable ? 0 : 1, Math.Max(side, 0.5) + 10 * Math.Max(0, 4.0 - ahead) + 2 * Math.Max(0, ahead - 4.8) + 10 * Math.Max(0, ahead - 5.0), Math.Abs(ahead - 4.5)))).MinBy(c => c.key);
        return (best.px, best.pz);
    }

    /// <summary>Connect: the sample's reply with the current inventory and the open expedition (opened here if no
    /// Launch/start came first, e.g. a direct launch), starting at its location. `session` is the token the game connects with and `ip` the address it came from:
    /// the token of a multiplayer session (<see cref="Games"/>) gets that session's `network`, any other a single-player one. `connection` is how the game reached the server, `direct` or `kit` (null: not recorded): it is logged and
    /// kept on the open hunt (`expeditions.connection`, #1489). `country` and `asn` are the request's (<see cref="Req.Country"/>, <see cref="Req.Asn"/>); they and `ip` are kept on the open hunt too (`expeditions.country`, `ip`, `asn`, #1613): the game's own connection, over what the launch
    /// recorded, a null one leaves the launch's.</summary>
    public byte[] ConnectReply(long account, string? session = null, string? ip = null, string? connection = null, string? country = null, string? asn = null, string? clientVersion = null, bool range = false)
    {
        if (range)  // the launch of the request's token is a range session (Store.InRange): it opens no hunt and writes nothing (RangeSession.cs)
            return RangeConnectReply(account);
        if (connection is not null) Console.WriteLine($"connect account {account} via {connection}");
        var shop = GameShop(account, session);
        var tutorial = session is not null && Store.TutorialOf(session) is { } started ? Tutorial(started) : null;
        var inventory = connect["inventory"]!.AsObject();
        JsonArray rows;
        JsonNode? expeditionId, locationId, reserve, startTime = null;
        JsonObject? tent = null;  // the metadata of the placed tent the hunt starts at
        using (var con = Con(account))
        {
            con.Begin();  // items read and their pending update 10 dropped atomically: a buy in between is not lost
            rows = EnsureFuel(con, Items(con, Clock()));
            if (AllLicenses)
                UnlimitedLicenses(rows);
            // Only the reply moves it: the stored row, which the website and the operator's view show, keeps slot 35 to 39. Also without the lanyard, which is harmless as only it uses those slots.
            // a game starting with a caller already on the lanyard cannot equip it; from the backpack it hangs them there itself (#1752)
            foreach (var held in rows)
                if (Py.L(held!["slot"]) is >= 35 and <= 39 && LanyardCallers.Contains(Py.L(held["item_id"]))) held["slot"] = 1;
            // the game adds the capacity of every owned Increased Capacity row, so a second copy would add 10 more: it gets one
            var seenBackpack = false;
            foreach (var bag in rows.ToList())
                if (Py.L(bag!["item_id"]) == BackpackItem && seenBackpack) rows.Remove(bag);
                else if (Py.L(bag!["item_id"]) == BackpackItem) seenBackpack = true;
            // Send one definition per distinct owned item id, in order of first appearance, as the game's server does; a list longer than
            // the items stops the game after connect, so never the whole catalogue
            // An owned item with no definition is left out of the infos and the game then closes after the connect: every path that gives an item needs a definition.
            var infosOut = new JsonArray(rows.Select(r => Py.L(r!["item_id"])).Distinct()
                .Select(ItemInfo).Where(i => Py.Truthy(i)).Select(i => C(i)).ToArray());
            var inv = (JsonObject)inventory.DeepClone();
            inv["items"] = rows;
            inv["infos"] = infosOut;
            if (UnlimitedAmmo || UnlimitedFuel)  // exactly 1 switches a game mode on; the other services stay as the sample has them
            {
                var services = inv["active_services"] as JsonObject ?? [];
                if (UnlimitedAmmo) services["UNLIMITED_AMMO"] = 1;
                if (UnlimitedFuel) services["UNLIMITED_FUEL"] = 1;
                inv["active_services"] = services;
            }
            rows = new JsonArray();  // moved into inv
            inventory = inv;
            string Welcome(string? lang) => Py.Dumps(new JsonObject
            {
                ["text"] = MissionTexts.ForToast(l => MissionTexts.Notice(l).Welcome, lang), ["colour"] = COLOUR, ["destination"] = iconUrl, ["update"] = 3, ["timer"] = -1, ["type"] = 100,
            });
            // delete first: a login that connects twice still shows one toast, whatever language the one before was in
            foreach (var lang in MissionTexts.Languages.Append(null))
                con.Exec("DELETE FROM pending WHERE account_id = $a AND body = ?", Welcome(lang));
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Welcome(LanguageOf(con)));
            var closed = CloseStale(con, Clock());
            // the hunt the launch selected, closed at its start because the game's connect came more than NoHeartbeatTimeout after it (a slow start; the timer may have done it): this connect is its own, so it is taken
            // back as the open hunt it was before #1861, with its reserve and start. One that had connected before (`connection` set) was a game that died while loading: the connect is a new start
            if (tutorial is null)  // a tutorial opens no hunt: the timed-out one stays closed at its start
                con.Exec("UPDATE expeditions SET end_ts = NULL, stats = NULL, distance = NULL, held_reported = COALESCE(held_reported, 0) WHERE account_id = $a AND last_seen IS NULL AND end_ts = start_ts AND connection IS NULL"
                         + " AND id = (SELECT MAX(id) FROM expeditions WHERE account_id = $a)");
            // bought or granted between hunts: this reply carries the items; the balance (update 15) still comes
            // with the first heartbeat
            con.Exec("DELETE FROM pending WHERE account_id = $a AND json_extract(body, '$.update') = 10");
            var row = con.Rows("SELECT id, location_id, reserve, start_time, tent FROM expeditions WHERE account_id = $a AND end_ts IS NULL"
                               + " ORDER BY id DESC LIMIT 1").FirstOrDefault();
            if (tutorial is not null)  // a tutorial opens no expedition
                (expeditionId, locationId, reserve) = (0L, (Py.L(tutorial["reserve_id"]) - 1) * 100, C(tutorial["reserve_id"]));
            else if (row is not null)
                (expeditionId, locationId, reserve, startTime) = (Py.FromSql(row[0]), Py.FromSql(row[1]), Py.FromSql(row[2]), Py.FromSql(row[3]));
            else
            {
                var lodge = connect["expedition"]!["lodge"];
                expeditionId = con.Insert("INSERT INTO expeditions (account_id, location_id, start_ts, first_event, held_reported) VALUES ($a, ?, ?, ?, 0)",
                                          lodge, Clock(), LastEvent(con));
                (locationId, reserve) = (C(lodge), null);
            }
            if (tutorial is null && connection is not null)
                con.Exec("UPDATE expeditions SET connection = ?, country = COALESCE(?, country), ip = COALESCE(?, ip), asn = COALESCE(?, asn) WHERE account_id = $a AND id = ?", connection, country, ip, asn, Py.L(expeditionId));
            if (tutorial is null && clientVersion is not null)
                con.Exec("UPDATE expeditions SET client_version = ? WHERE account_id = $a AND id = ?", clientVersion, Py.L(expeditionId));  // the game's own version of the hunt, kept in its kills' context (#1965)
            // a tent picked up since the launch is no start any more: the hunt then starts at its location
            if (tutorial is null && row?[4] is long tentGuid)
                tent = con.Rows($"SELECT metadata FROM items WHERE account_id = $a AND guid = ? AND slot = {PLACED_SLOT}", tentGuid).FirstOrDefault() is { } placed ? Parse(placed[0]) : null;
            con.Commit();
            if (closed)
                UpdateHunterscore(con, account);
        }
        // a joiner who started at a tent of the game's host: the tent's place is the host's item (the expedition has no tent of the joiner's own); a tent the host picked up is no start any more
        if (tutorial is null && tent is null && games.SnapshotOf(account) is { } joined && joined.Host != account && joined.Members.Find(m => m.Account == account)?.HostTent is { } hostGuid)
        {
            using var host = Con(joined.Host);
            tent = host.Rows($"SELECT metadata FROM items WHERE account_id = $a AND guid = ? AND slot = {PLACED_SLOT}", hostGuid).FirstOrDefault() is { } theirs ? Parse(theirs[0]) : null;
        }
        // the game reads its reserve as lodge / 100 and gets the animals of `reserve`: no start, one the catalogue does not list or one of another reserve (a hunt opened before #1706,
        // whose pair crashed the game while it placed them) starts at the reserve's first location; a reserve with no data of its own gets the sample's animals and keeps its lodge
        var inReserve = tutorial is null && tent is null && TryKey(reserve, out var hunted) && hunted is > 0 and <= int.MaxValue && reserveData.ContainsKey((int)hunted) ? hunted : (long?)null;
        if (inReserve is { } rv && !(TryKey(locationId, out var listed) && locations.ContainsKey(listed) && listed / 100 == rv - 1))
            locationId = (rv - 1) * 100;
        var (x, y, z) = tent?[POSITION] is JsonObject at ? TentStart(at, tent[DIRECTION] as JsonObject) : StartPosition(locationId);
        // a tent's `lodge` is its reserve's first location number: the game reads its reserve as lodge / 100
        var lodgeOut = tent is not null || inReserve is not null || TryKey(locationId, out var lid) && locations.ContainsKey(lid) ? C(locationId) : C(connect["expedition"]!["lodge"]);
        // ponytail: dir_x/dir_z stay the sample lodge's; not in `locations`. A tent gives its own.
        var expedition = (JsonObject)connect["expedition"]!.DeepClone();
        expedition["expedition_id"] = expeditionId;
        expedition["x"] = x;
        expedition["y"] = y;
        expedition["z"] = z;
        expedition["lodge"] = lodgeOut;
        if (startTime is not null)
            expedition["start_time"] = startTime;
        if (tent?[DIRECTION] is JsonObject facing)
            (expedition["dir_x"], expedition["dir_y"], expedition["dir_z"]) = (C(facing["x"]), C(facing["y"]), C(facing["z"]));  // x 1000 stored, per mille sent
        if (tutorial is not null)
        {
            expedition["mode"] = 1;
            expedition["tutorial"] = C(tutorial["id"]);
            expedition["tutorial_data"] = C(G(application, "tutorials", null));
            (expedition["lodge"], expedition["x"], expedition["y"], expedition["z"]) = (locationId, C(tutorial["x"]), C(tutorial["y"]), C(tutorial["z"]));
            (expedition["dir_x"], expedition["dir_y"], expedition["dir_z"], expedition["start_time"], expedition["weather"], expedition["end_time"], expedition["disruptive"]) =
                (1000, 0, 0, 720, 0.1, 0, 0);
        }
        // direct launch (no Launch/start, so no reserve): the facts file's reserve data
        var reply = (JsonObject)connect.DeepClone();
        if (TryKey(reserve, out var r) && reserveData.TryGetValue((int)r, out var data))
            foreach (var (k, v) in data)
                reply[k] = C(v);
        PlayerReply(reply, account, inventory, expedition);
        // a player of a multiplayer session: who the host is and how to reach it
        var mpSession = Online && session is not null ? games.Connect(Clock(), session, ip) : null;
        if (mpSession is { } mp)
            reply["network"] = Network(mp.Game, mp.Me, Store.HandleOf(mp.Me.Account), Store.HandleOf(mp.Game.Host));
        var clientReserve = (int)(Py.L(expedition["lodge"]) / 100);  // the game's own reserve number, as it reads it
        // the hunt's event decision (EventDecision), made once by its first connect and kept to the hunt's end: every later connect of the hunt (the game started again inside it, a guest's after the session ended or
        // the server restarted, the host's after the window closed or he changed his setting) sends what it says, the event itself and its content, and never the setting, the window or the session. A first
        // connect of a joiner takes his host's decision (HostDecision), whatever the joiner's own setting is; any other first connect decides by the player's own.
        // The decision's `Event` is the hunt's event, the fallback of its kills whose coat proves nothing (KindOf, HuntEvent): this reply's `ethical` carries that event's list (silver) for the species it names, its possessed
        // versions and its creatures, until a tutorial ends the hunt's judging by it; a species the event does not name (a roe deer) keeps its normal list, and without the event no species but the creatures
        // gets silver. So the game's hints agree with the fallback of its animals for the whole hunt
        SeasonalEvent? sent = null;  // the event the hunt sent
        var thisLaunch = session is null ? null : Store.LaunchOf(session);
        var hasContent = HasSpeciesContent(account, thisLaunch);  // the launcher reported the game: it has the event's content (ClientSpecies.cs)
        var gameContent = LaunchReport(account, thisLaunch);  // and what it reported for the add-ons (Addons.cs)
        var version = VersionShown(gameContent.Version, hasContent);  // its content version: what of the event's content it shows (facts `min_content_version`)
        string[] addons = [];  // the hunt's add-ons; a tutorial has none
        var guestHunt = false;  // its set is its host's, whatever the guest's game was started with
        if (tutorial is null)
        {
            using var con = Con(account);
            long? host = mpSession is { } game && game.Game.Host != account ? game.Game.Host : null;  // a guest's first connect takes his host's decision
            // what decides first (the hunt's own record, the host's, the player's or the host's setting), then one clock reading: the event's window is checked at the instant `event_at` records, which for a guest
            // adopting his host's decision is his own adoption time, never before the host's
            var recordedRow = con.Rows("SELECT event, event_sent, addons, event_source FROM expeditions WHERE account_id = $a AND id = ?", expeditionId).FirstOrDefault();
            var recorded = EventDecision.Of(recordedRow, huntBlocks.GetValueOrDefault((account, Py.L(expeditionId))));
            var hostRecorded = recorded is null && host is { } h ? HostRecorded(h) : null;
            var configured = Seasonal;  // read once: whether the player plays it and what is decided are about the same event
            var plays = recorded is null && hostRecorded is null && PlaysEvent(configured, host ?? account);
            if (host is { } capping)  // a guest is sent no newer event content than its host's game has: the hunt's, pinned at his first connect
                version = Math.Min(version, mpSession is { Game.ContentPinned: true } pinnedGame ? pinnedGame.Game.HostVersion : NewestContentVersion(capping));
            var decidedAt = Clock();
            var decision = recorded ?? hostRecorded ?? Decide(configured, plays, host is { } h2 ? AccountHasSpeciesContent(h2) : hasContent || LaunchPredatesReports(account, session), clientReserve, decidedAt);
            sent = EventOf(decision);  // the event as it was when the hunt decided: an edit of settings.json since reaches new hunts only
            if (sent is not null) huntBlocks.TryAdd((account, Py.L(expeditionId)), sent);  // pinned at the first connect of this run that sends one: after a restart, the block in force then
            // the hunt's add-ons, decided with its event and kept like it (`expeditions.addons`): a guest's are his host's, whatever his own switches say; a hunt that sends an event whose game cannot show them has none
            var hidden = HidesAddons(decision.Sent);
            guestHunt = host is not null || recordedRow?[3] as string == "host";
            addons = hidden ? [] : recorded is not null ? AddonIds(recordedRow![2] as string)
                : host is not { } owner ? AddonsFor(gameContent, clientReserve)
                : mpSession is { Game.ContentPinned: true } hosted ? hosted.Game.Addons : HostAddons(owner, clientReserve, decidedAt);
            if (mpSession is { } hosting && hosting.Game.Host == account && session is not null)  // the host's first connect pins the game's mode, plain included: later connects are served the same
            {
                var pinned = games.Pin(account, session, hasContent && SendsContent(sent, clientReserve, version), addons, Math.Max(VersionFor(addons), hasContent ? EventVersion(sent, clientReserve, version) : 0), hasContent ? version : 0);
                (hasContent, addons) = (pinned.Content, hidden ? [] : pinned.Addons);
            }
            if (sent is not null)
                AddSeasonal(reply, sent, clientReserve, hasContent);
            if (sent is { } presents && facts.PresentsOf(presents.Name)?.On(presents, clientReserve) == true && presents.Running(decidedAt))  // the event's presents (#1977): by the event the hunt sent, as its animals are, and only while the event runs (a pickup after its end pays nothing)
                PlacePresents(con, reply, presents, Py.L(expeditionId));
            con.Exec("UPDATE expeditions SET event = ?, event_sent = ?, event_source = ?, event_at = ?, addons = ? WHERE account_id = $a AND id = ? AND event IS NULL",
                     decision.Event, decision.Sent, host is null ? "connect" : "host", decidedAt, string.Join(',', addons), expeditionId);
            if (con.Scalar("SELECT event FROM expeditions WHERE account_id = $a AND id = ? AND event_until IS NULL", expeditionId) is string huntEvent && facts.EventEthical(huntEvent) is { } list
                && reply["ethical"] is JsonArray ethical)
                foreach (var sp in list.Species)
                {
                    while (ethical.Count <= sp) ethical.Add(new JsonArray());
                    ethical[(int)sp] = list.Ammo.DeepClone();
                }
        }
        // a game is never sent an animal it cannot load: the hunt keeps its set, a game with older content, or one started again without an add-on (its own hunt), is sent less
        var startedWith = AddonIds(gameContent.Addons);
        addons = [.. addons.Where(id => CanLoad(id, gameContent.Version) && (guestHunt || startedWith.Contains(id)))];
        DropAddonRows(reply, addons);
        TrimAddonSkills(reply["skills"], addons);
        AddAddonSpecies(reply, addons);
        // 1 (licensed) is what stops the game's "need license" notice and its refusal of a kill.
        if (AllLicenses && reply["spawn_licenses"] is JsonArray licensed)  // 2 (not available) stays; 0 and 1 are licensed
            for (var i = 0; i < licensed.Count; i++)
                if (Py.L(licensed[i]) != 2)
                    licensed[i] = 1;
        if (tutorial is null)
            AddNamedAnimals(account, clientReserve + 1L, reply, version);
        Spawns.Apply(account, reply, TryKey(reserve, out var launched) && reserve is not null ? launched : null,
                     animal => facts.Addons.Values.All(a => facts.Animals[a.Species] != animal || addons.Contains(a.Id)));
        if (sent is not null && hasContent)  // only a game whose launcher reported the content (the connect of any other is the one without it)
            AddClientSpecies(reply, sent, clientReserve, version);
        if (reply["ingame_store"] is JsonArray)
            reply["ingame_store"] = shop;
        return Py.DumpBytes(reply, utf8: true);  // the game draws item, lodge and location names from it, and reads a \uXXXX escape as nothing (#1395); the original sent UTF-8
    }

    /// <summary>What every connect reply says of its player, hunt or not: the inventory and expedition given, the game's language, the account, wallet, boosts, skills and statistics; no seasonal event
    /// (the reserve's permitted ammunition is the ethical list's) and no event's creature from the sample. Reads only.</summary>
    void PlayerReply(JsonObject reply, long account, JsonObject inventory, JsonObject expedition)
    {
        reply["inventory"] = inventory;
        reply["expedition"] = expedition;
        if (reply["localization"]?["languages"] is JsonArray languages)  // the game finds its language in this list by the launch URL's spelling (#2173)
            foreach (var language in languages)
                if (language?["name"] is { } name) language["name"] = GameTokens.Spelled(Py.Str(name));
        var gameLanguage = LaunchLanguageOf(account);  // the item texts the game shows in its inventory and when it places an item, in the language it started in
        ItemTexts.ApplyInfos(reply["items_locale"], gameLanguage);
        ItemTexts.ApplyInfos(inventory["infos"], gameLanguage);
        ItemTexts.ApplyPlaces(reply["locations_descr"], gameLanguage);
        var own = Store.AccountJson(account);
        // The game reads its own gender, face and avatar_url from this block only: a website change shows at its next start (another player's game once the owner restarted); the website at the next page load.
        own["use_imperial"] = Store.UsesImperial(account) ? 1 : 0;  // the game converts yards and pounds when it is non-zero
        if (AvatarSite is { } site && AvatarUrl(account, site) is { } shared) own["avatar_url"] = shared;  // the other players' Teams page draws this link: one every PC reaches
        reply["account"] = own;
        reply["wallet"] = Wallet(account);
        // a boost is on when the account owns its item (any slot) or its hunterscore reaches the item's level
        var owned = inventory["items"]!.AsArray().Select(r => Py.L(r!["item_id"])).ToHashSet();
        var score = Py.IsNum(reply["account"]!["hunterscore"]) ? Py.L(reply["account"]!["hunterscore"]) : 0;
        foreach (var o in (reply["boost"]?["boost"] as JsonArray ?? []).OfType<JsonObject>())
            o["own"] = o["item"] is JsonObject boosted && (owned.Contains(Py.L(boosted["id"])) || Py.IsNum(boosted["hunterscoreGiveLevel"]) && score >= Py.L(boosted["hunterscoreGiveLevel"]));
        if (reply["boost"] is JsonObject boostBlock)
            boostBlock["default_inventory_capacity"] = InventoryCapacity;
        reply["skills"] = SkillNumbers(account, xp => Py.L(Skills.Value(xp)));
        using (var con = Con(account))
        {
            // a restored account has its own stats and login data, not the sample player's; on a community server so has every
            // other account (a new one has empty statistics), and none shows the sample player's address
            var me = Online ? MeOf(con, account) : RestoredReads.Me(con);
            if (me is not null)
            {
                RestoredReads.Connect(con, reply, me, Store.SteamId64(account));
                if (PageLanguageOf(account) is { } started && reply["account_info"] is JsonObject info)
                    info["locale"] = started;  // the game's language, not the profile's: the in-game pages take the profile's over it (#1320)
                if (Online && reply["network"] is JsonObject network)
                    network["ip"] = null;  // single player sends none
            }
        }
        // no seasonal event unless one runs for this player, whatever the sample carries: the reserve's ammo is the ethical list's, an event's only below
        reply["ingame_event"] = null;
        if (reply["species_ammo"] is JsonArray ammo)
            foreach (var row in ammo.OfType<JsonObject>())
                if (long.TryParse(Py.Str(row["species_id"]), out var sid) && sid >= 0 && sid < ethicalAmmo.Count)
                    row["ammo"] = C(ethicalAmmo[(int)sid]);
        var clientReserve = (int)(Py.L(expedition["lodge"]) / 100);  // the game's own reserve number, as it reads it
        if (reply["populations"] is JsonArray present)  // a sample may carry an event's creatures
            foreach (var (index, animal) in facts.EventRows(clientReserve))
                for (var i = present.Count - 1; i >= 0; i--)
                    if (present[i] is JsonObject row && Py.L(row["index"]) == index && Py.Str(row["animal"]) == animal)
                        present.RemoveAt(i);
    }

    /// <summary>The event's `ingame_event` and, on the reserves it covers, what the facts file has for it there: its populations (their window the event's) and, as the ammo
    /// every species of the reserve lists, the event's. The game reads the event once per start, so nothing of it changes a hunt that is running. <paramref name="hasContent"/>: the launcher reported the game has the event's content
    /// (<see cref="HasSpeciesContent"/>); an event with content (<see cref="Facts.NeedsContent"/>) adds no population of its own to any other game.</summary>
    // The game reads `ingame_event` once per start, so an event beginning or ending never changes a running hunt. Its `species_ammo` and `ethical` lists are only for the game's hints and counters: the server alone judges a kill.
    // By itself (not from here), on reading the Halloween event the game freezes the clock at night (1.25 h; 4.7 h on game reserve 8), worsens the weather (severity 1.25; Whiterime Ridge has its own block), decorates the lodges,
    // changes the ambient sounds, and the event's own animal files give coats and behaviour.
    void AddSeasonal(JsonObject reply, SeasonalEvent seasonal, int reserve, bool hasContent)
    {
        reply["ingame_event"] = seasonal.Json();
        // an event with start hours starts its reserves' hunts at one of them: any other (an older launcher's day hour) becomes the first
        if (seasonal.StartHours is { } hours && seasonal.Covers(reserve) && reply["expedition"] is JsonObject expedition
            && !(Py.IsNum(expedition["start_time"]) && hours.Contains((int)(Py.L(expedition["start_time"]) / 60 % 24))))
            expedition["start_time"] = hours[0] * 60;
        if (ContentOf(seasonal, reserve) is not { } content)
            return;
        if (!hasContent && facts.NeedsContent(seasonal.Name))
            content = (content.Ammo, []);  // its animals would be drawn without their coats: the game keeps the reserve's own
        static string At(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        if (reply["populations"] is JsonArray populations)
            foreach (var row in content.Populations)
            {
                (row["active_start"], row["active_end"]) = (At(seasonal.Start), At(seasonal.End));
                populations.Add(row);
            }
        if (content.Ammo.Length > 0 && reply["species_ammo"] is JsonArray species)
            foreach (var row in species.OfType<JsonObject>())
                row["ammo"] = new JsonArray([.. content.Ammo.Select(a => (JsonNode?)a)]);
    }

    /// <summary>The configured event has no opt-out (<see cref="SeasonalEvent.OptOut"/> false): every account plays it, and the player's own setting is kept but not read.</summary>
    public bool Locked => Seasonal is { OptOut: false };

    /// <summary>Whether the account plays the configured event: always while it is <see cref="Locked"/>, else what the player chose (on unless he opted out).</summary>
    public bool PlaysEvent(long account) => PlaysEvent(Seasonal, account);

    /// <summary><see cref="PlaysEvent(long)"/> for the event <paramref name="e"/> the caller read once: its opt-out is that event's, also when the settings change meanwhile.</summary>
    bool PlaysEvent(SeasonalEvent? e, long account) => e is { OptOut: false } || Store.PlaysEvents(account);

    /// <summary>The player's seasonal events setting and the event that runs now: `{play, locked, event}` (`play`: the player's own choice, kept while the event is locked; `locked`: the setting cannot be changed now;
    /// event: `ingame_event`'s object, or null outside the window or with no event set).</summary>
    // A launcher from before the lock reads only `play: false` for an opted-out player: it shows normal pictures and hours although his game gets the event.
    public JsonObject EventStatus(long account)
    {
        var configured = Seasonal;  // read once: `locked` and `event` are of the same event
        return new()
        {
            ["play"] = Store.PlaysEvents(account),
            ["locked"] = configured is { OptOut: false },
            ["event"] = configured is { } e && e.Running(Clock()) ? WithDrawn(WithHours(e.Json(), e), e) : null,
        };
    }

    // the reserves beside the event's own where one of its animals is: a client species drawn there, or an animal the event window names there (`events.<name>.animals`, a normal species with the event's coat too; none listed: every reserve).
    // The launch map's star and the event window's "Where" list them too; the start hours stay on `reserves`, and the games list keeps the client-species rule (EventReserve).
    JsonObject WithDrawn(JsonObject status, SeasonalEvent e)
    {
        var animals = Arr(facts.EventOf(e.Name)?["animals"]).Select(a => Arr(a!["reserves"])).ToArray();
        var drawn = facts.Reserves.Select(id => id - 1).Where(r => !e.Covers(r) && (EventReserve(e, r, int.MaxValue) || animals.Any(on => on.Count == 0 || on.Any(x => Py.L(x) == r)))).Order().ToArray();
        if (drawn.Length > 0) status["drawn_reserves"] = new JsonArray([.. drawn.Select(r => (JsonNode?)r)]);
        return status;
    }

    // the launcher's time list on the event's reserves (the connect's `ingame_event` has no such key)
    static JsonObject WithHours(JsonObject status, SeasonalEvent e)
    {
        if (e.StartHours is { } hours) status["start_hours"] = new JsonArray([.. hours.Select(h => (JsonNode?)h)]);
        return status;
    }

    /// <summary>Whether a hunt started now on the launch map's reserve <paramref name="reserve"/> starts in the running event's start hours (the player plays events): its game must not end the day at 19:00 (`day_end: false` in the launch reply).</summary>
    // `day_end` is made before the launcher reports the game's content, so it follows the player's setting even when the hunt then turns out plain (known limit).
    public bool EventHoursOn(long account, long reserve) => Seasonal is { StartHours: not null } e && e.Running(Clock()) && reserve is > 0 and <= 100 && e.Covers((int)reserve - 1) && PlaysEvent(e, account);

    /// <summary>update 10 definition: the connect sample's, else the install sample's, else built from the
    /// Application/application record (or, for an item that record lacks, the install's item definitions); null for an unknown item.</summary>
    // The install's fallback covers restored inventories with items the store no longer sells.
    public JsonObject? ItemInfo(long itemId)
    {
        if (infos.TryGetValue(itemId, out var info))
            return info;
        if (!(items.TryGetValue(itemId, out var a) || installItems.TryGetValue(itemId, out a)) || a.Count == 0)
            return null;
        // ponytail: built definitions lack usesCombinationSlots (the catalogue has none; the samples hold the combination guns). The combination slots of an ammunition a combination gun takes
        // are copied from its sibling (CombinationSlots). arm_type comes from the catalogue's extra: a top with 1 is bare-armed and the game then adds the arms.
        // An ammo needs its ballistics (velocity_falloff, wounding_factor, ...) to get past connect: they come from the install's item definitions.
        // The other fields match the known definitions except a few fitItems lists
        var inv = a["inventory"]!;
        var fit = new List<JsonNode?>();
        foreach (var (_, f) in a["fit"]!.AsObject())
            foreach (var x in f!.AsArray())
                fit.Add(x!["id"]);
        // The inventory page lists a dog item (group 18) under "Dog Equipment" (Dog tab) when its fitItems is not empty and under "Dogs" (Equipment tab) when it is empty: the original
        // gave its collars, GPS, vests and backpacks (client types 26, 29, 27, 30) the dogs they fit, and its treats (28) none.
        if (fit.Count == 0 && a["client_type"] is { } ct && Py.IsNum(ct) && Py.L(ct) is 26 or 27 or 29 or 30)
            fit.AddRange(items.Values.Where(i => Is(G(i, "type", null), DogType)).Select(i => i["id"]));
        var built = new JsonObject
        {
            ["item_id"] = itemId, ["name"] = C(a["name"]), ["description"] = C(a["description"]), ["define"] = C(a["define"]),
            ["type"] = C(a["type"]), ["group"] = C(a["group"]), ["cat"] = C(a["cat"]), ["client_type"] = C(a["client_type"]),
            ["weight"] = C(inv["weight"]), ["capacity"] = C(inv["capacity"]),
            ["allowedSlots"] = C(inv["slots"]), ["allowedCombinationSlots"] = CombinationSlots(itemId),
            ["fitItems"] = new JsonArray(fit.OrderBy(Py.D).Select(C).ToArray()), ["image"] = C(a["image"]),
            ["variationName"] = C(a["variationname"]), ["units"] = C(G(a["units"] as JsonObject ?? new JsonObject(), "count", -2)),
        };
        if (a["extra"] is JsonObject extra && Py.IsNum(extra["arm_type"]))
            built["arm_type"] = C(extra["arm_type"]);
        if (ballistics.TryGetValue(itemId, out var ammo))
            foreach (var (k, v) in ammo)
                built[k] = C(v);
        return built;
    }

    /// <summary>The catalogue prices its items at 1 em$ = 17 gm$: 958 of the 962 items sold in both currencies have `silver_price` = 17 × `price`, in every category (checked 2026-11-27 against the catalogue);
    /// only the taxidermy services (10 em$ = 2,000 gm$, 12 em$ = 2,200 gm$) differ, and they keep their own prices (they have a `silver_price`).</summary>
    public const long GmPerEm = 17;

    /// <summary>The item's list price in a currency before any sale (of the items in force, `store_items`' prices included): its `price` (em$); for gm$ its `silver_price` when it is at least 1, else <see cref="GmPerEm"/> × the em$ price when that is at least 1 (not for a service or an item that is `notbuyable`), else 0 (not sold in gm$).</summary>
    static long Listed(JsonObject item, string key)
    {
        var listed = Whole(G(item, key, null));
        return key == "silver_price" && listed < 1 && !Py.Truthy(G(item, "notbuyable", null)) && !Is(G(item, "type", null), SERVICE) ? GmPerEm * Math.Max(0, Whole(G(item, "price", null))) : listed;
    }

    /// <summary>An Application/application reply whose items carry <see cref="Listed"/> as `silver_price` where the catalogue has none (below 1), so the game's store offers gm$ for an item the catalogue sold only in em$; every other price, an item with neither price and anything that is no JSON object stays as it is (a reply that needs no change is returned as it came).</summary>
    public static byte[] WithGmPrices(byte[] body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject { } reply)
            {
                var changed = false;
                foreach (var i in Arr(G(reply, "items", null)))
                    if (i is JsonObject item && Whole(G(item, "silver_price", null)) < 1 && Listed(item, "silver_price") is > 0 and var gm)
                        (item["silver_price"], changed) = (gm, true);
                return changed ? Py.DumpBytes(reply) : body;
            }
        }
        catch (System.Text.Json.JsonException) { }
        return body;
    }

    /// <summary>What the store charges for the item in a currency (<c>price</c> em$, <c>silver_price</c> gm$): its price in force (<see cref="Listed"/>), or the sale price while a sale of the operator
    /// (settings.json `store_sales`, StoreSales.cs) applies to that currency, the larger discount when two do (<see cref="Discounted"/>). The original's Application/discounts is not read.</summary>
    long Price(JsonObject item, string key)
    {
        var full = Listed(item, key);
        return SaleOn(item, key, Clock()) is { } sale ? Discounted(full, sale.Percent) : full;
    }

    /// <summary>The store as the website shows it (GET /catalog/store): categories by their address key (a top-level one by its default
    /// sub-category, as the store's links; one without items, the store's link to its bundles, is left out), the items that are not hidden with
    /// today's prices (<see cref="Price"/>; <c>was</c> and <c>gwas</c> the prices before a sale, <c>sale</c> the one that applies) and the bundles. A catalogue from the
    /// install has no categories or bundles: empty lists. No game data is made up: every name is the catalogue's and every price the catalogue's or the operator's (`store_items`); what belongs to one item
    /// (the inventory weight, what fits it) is <see cref="StoreItemPage"/>'s.</summary>
    // An item page's details are a call of their own (StoreItemPage): in this list they would make it ten times larger.
    public JsonObject StoreCatalogue(string? lang = null)
    {
        lang = MissionTexts.Code(lang);  // the request's language, read once: each text asks for it again
        var items = new JsonArray();
        var keys = new HashSet<string>();
        var names = new Dictionary<long, JsonNode?>();
        var takenOut = new Dictionary<long, JsonObject>();  // hidden by `store_items` alone: a bundle still says what one is worth
        foreach (var item in Shop.Rows)
        {
            names[Py.L(item["id"])] = ItemTexts.Name(lang, item);  // a bundle may list an item the store does not show
            if (Py.Truthy(G(item, "hidden", null)))
            {
                if (StillExists(Py.L(item["id"]))) takenOut[Py.L(item["id"])] = item;
                continue;
            }
            var (full, gfull, now) = (Whole(G(item, "price", null)), Listed(item, "silver_price"), Clock());
            SaleHit? emSale = SaleOn(item, "price", now), gmSale = SaleOn(item, "silver_price", now);
            long ems = emSale is null ? full : Discounted(full, emSale.Percent), gms = gmSale is null ? gfull : Discounted(gfull, gmSale.Percent);
            var (emOn, gmOn) = (ems < full ? emSale : null, gms < gfull ? gmSale : null);
            var sale = emOn is not null && (gmOn is null || emOn.Percent >= gmOn.Percent) ? emOn : gmOn;
            var key = item["subcat"] is JsonObject sub && sub["id"] is { } id ? Py.Str(id) : "";
            keys.Add(key);
            items.Add(new JsonObject
            {
                ["id"] = C(item["id"]), ["name"] = ItemTexts.Name(lang, item), ["variant"] = ItemTexts.Variant(lang, item) ?? "",
                ["description"] = ItemTexts.Description(lang, item) ?? "", ["category"] = key,
                ["ems"] = ems, ["was"] = ems < full ? full : null,
                ["gms"] = gms, ["gwas"] = gms < gfull ? gfull : null,
                // a whole number (StoreSales.Pct): the website and launcher read it as an int, and 30.0 failed the whole store
                ["sale"] = sale is null ? null : new JsonObject { ["name"] = sale.Sale.Name, ["percent"] = (int)sale.Percent, ["until"] = RewardEvents.Iso(sale.Until) },
                ["buyable"] = Buyable(item),
                ["unlimited"] = IsUnlimitedAmmo(item), ["fuel"] = IsUnlimitedFuel(Py.L(item["id"])), ["limit"] = LimitOf(item) ?? 0,
            });
        }
        var categories = new JsonArray();
        foreach (var c in Arr(G(application, "categories", null)))
        {
            var children = Arr(c!["subcategories"]).Select(s => (JsonNode?)new JsonObject { ["key"] = Py.Str(s!["id"]), ["name"] = C(s["title"]) }).ToArray();
            var key = Py.Str(c["default"]);
            if (key != "all" && !children.Any(s => keys.Contains((string)s!["key"]!))) continue;
            categories.Add(new JsonObject { ["key"] = key, ["name"] = C(c["title"]), ["children"] = new JsonArray(children) });
        }
        var bundles = new JsonArray();
        foreach (var b in Shop.Bundles.Where(x => !LeftOut(x)))
        {
            var (list, price, glist, gprice) = (Whole(b["price"]), BundlePrice(b), BundleGmList(b), BundlePrice(b, true));
            SaleHit? emOn = price < list ? BundleSaleOn(b, Clock()) : null, gmOn = gprice < glist ? BundleSaleOn(b, Clock(), "silver_price") : null;
            var sale = emOn is not null && (gmOn is null || emOn.Percent >= gmOn.Percent) ? emOn : gmOn;  // the larger discount, as for an item
            bundles.Add(new JsonObject
            {
                ["id"] = C(b["id"]), ["name"] = ItemTexts.BundleName(lang, b.AsObject()), ["description"] = ItemTexts.BundleDescription(lang, b.AsObject()) ?? "",
                ["price"] = price, ["was"] = price < list ? list : null, ["gms"] = gprice, ["gwas"] = gprice < glist ? glist : null, ["buyable"] = BundleSale(b) is not null,
                ["sale"] = sale is null ? null : new JsonObject { ["name"] = sale.Sale.Name, ["percent"] = (int)sale.Percent, ["until"] = RewardEvents.Iso(sale.Until) },
                ["items"] = new JsonArray([.. Arr(b["items"]).Select(id =>
                {
                    var line = new JsonObject { ["id"] = C(id), ["name"] = names.TryGetValue(Py.L(id), out var n) ? C(n) : "" };
                    if (takenOut.TryGetValue(Py.L(id), out var item))
                        (line["ems"], line["variant"], line["limit"]) = (Whole(G(item, "price", null)), ItemTexts.Variant(lang, item) ?? "", LimitOf(item) ?? 0);
                    return (JsonNode?)line;
                })]),
            });
        }
        return new JsonObject { ["categories"] = categories, ["items"] = items, ["bundles"] = bundles };
    }

    /// <summary>The species that have a permitted-ammunition list and the list, by the rule the kills are judged by (<see cref="Allowed"/>, <see cref="KindOf"/>): the normal animals' (<paramref name="eventName"/> null; no creature) or, for an event, the
    /// animals <see cref="Facts.Possessing"/> names, each by its own rule. A species with no list (the dogs) is left out. The store's item pages and the permitted-ammunition page read it.</summary>
    IEnumerable<(JsonNode Species, JsonArray Allowed)> Allowances(string? eventName)
    {
        foreach (var sp in Arr(G(application, "species", null)))
        {
            facts.Proves(sp!["id"], null, out var creature);
            if (eventName is null ? creature : facts.Possessing(sp["id"], eventName) is null) continue;
            if (!facts.HasSpecies(Py.L(sp["id"]) % 100, OfferedAddons)) continue;  // an add-on that is not on offer is on no page
            if (Allowed(sp["id"], KindOf(sp["id"], null, new HuntRule(eventName)).Event) is { Count: > 0 } allowed)
                yield return (sp, allowed);
        }
    }

    /// <summary>What an item's page shows beyond the list (GET /catalog/item/{id}): `capacity` (the catalogue's inventory weight divided by 1000, the number the store shows as the capacity cost, which has no unit; 0 for none), `contents` (`{count, name}` of an item the catalogue gives units, else null),
    /// `fits` (`[{title, key, items: [{id, name, variant}]}]`: what fits it, the catalogue's `fit` lists by group under the title and store key of the group's category, the items the store shows), `ethics`
    /// (`{ammo: [{id, name, variant}], species: [{id, name, permitted: [bool]}]}` for a weapon, over the ammunition that fits it, and for an ammunition, over itself; else null) and `eventEthics` (the same for the event's animals). A species row
    /// says whether the ammo is permitted by <see cref="Permits"/>, the rule the kills are judged by; a species with no list (the dogs) has no row. `ethics` is the normal animals' (the species' own list, no creature), `eventEthics` the animals
    /// <see cref="Facts.Possessing"/> names, each by its own rule (<see cref="KindOf"/>: a possessed animal the event's list, a creature its own); it is null when no event runs and none owns the item (`events.<name>.items`).
    /// Neither depends on the player (#1205). Null for an item the store does not show.</summary>
    // Known limit of the event table: a hunt on a reserve the event does not cover, or decided before it began, still permits normal ammunition on those species.
    public JsonObject? StoreItemPage(long id, string? lang = null)
    {
        lang = MissionTexts.Code(lang);
        if (!items.TryGetValue(id, out var item) || Py.Truthy(G(item, "hidden", null))) return null;
        var categories = new Dictionary<string, JsonNode>();
        foreach (var c in Arr(G(application, "categories", null)))
            categories[Py.Str(c!["id"])] = c;
        var fit = item["fit"] as JsonObject ?? [];
        // the catalogue's own entry of each fitting item, so a hidden one is left out and the names are the store's
        JsonObject[] Fitting(JsonNode? list) => [.. Arr(list).Select(f => items.GetValueOrDefault(Py.L(f!["id"]))).OfType<JsonObject>().Where(i => !Py.Truthy(G(i, "hidden", null)))];
        var fits = new JsonArray();
        foreach (var (group, list) in fit)
            if (Fitting(list) is { Length: > 0 } shown)
                fits.Add(new JsonObject
                {
                    ["title"] = C(categories.GetValueOrDefault(group)?["title"]) ?? "",
                    ["key"] = categories.GetValueOrDefault(group)?["default"] is { } key ? Py.Str(key) : "",  // the store's key of the category, as `GET /catalog/store` names it
                    ["items"] = new JsonArray([.. shown.Select(i => (JsonNode?)new JsonObject { ["id"] = C(i["id"]), ["name"] = ItemTexts.Name(lang, i), ["variant"] = ItemTexts.Variant(lang, i) ?? "" })]),
                });
        // category 1 is the weapons, 3 the ammunition (the groups of `fit` are the categories'): a weapon lists its ammunition (group 3)
        JsonObject[] ammo = Is(item["cat"], 1) ? Fitting(fit["3"]) : Is(item["cat"], 3) ? [item] : [];
        JsonArray Table(string? eventName) => ammo.Length == 0 ? [] : new JsonArray([.. Allowances(eventName).Select(a =>
            (JsonNode?)new JsonObject { ["id"] = C(a.Species["id"]), ["name"] = C(a.Species["name"]), ["permitted"] = new JsonArray([.. ammo.Select(x => (JsonNode?)Permits(a.Allowed, x["id"]))]) })]);
        JsonObject? Matrix(JsonArray rows) =>
            rows.Count > 0 ? new JsonObject { ["ammo"] = new JsonArray([.. ammo.Select(a => (JsonNode?)new JsonObject { ["id"] = C(a["id"]), ["name"] = ItemTexts.Name(lang, a), ["variant"] = ItemTexts.Variant(lang, a) ?? "" })]), ["species"] = rows } : null;
        // the event whose animals the second table lists: the one running, else the one that owns the item
        var eventName = Seasonal is { } now && now.Running(Clock()) ? now.Name : facts.EventNames.FirstOrDefault(n => Arr(facts.EventOf(n)?["items"]).Any(i => Py.L(i) == id));
        var weight = (item["inventory"] as JsonObject)?["weight"];
        return new JsonObject
        {
            ["capacity"] = Py.IsNum(weight) ? Math.Round(Py.D(weight) / 1000, 3) : 0,
            ["contents"] = item["units"] is JsonObject { } u && Py.Truthy(u["count"]) ? new JsonObject { ["count"] = C(u["count"]), ["name"] = C(u["name"]) ?? "" } : null,
            ["fits"] = fits,
            ["ethics"] = Matrix(Table(null)),
            ["eventEthics"] = eventName is null ? null : Matrix(Table(eventName)),
        };
    }

    /// <summary>The signed-in player's own items, `GET /account/inventory`: `{items: [{guid, id, name, variant, category, categoryName, units, slot, equipped, expires, sell}]}`, a row per owned copy oldest first, then (guid 0, no sale) a row per lodge of a lodge item that has no item row.
    /// Name, variant and category (the store's sub-category key and title) are the catalogue's, "" for an item it lacks; `units` is null for an item that is not counted; `equipped` is a slot above 0;
    /// `sell` is null, or `{currency, refund}` when <see cref="WebSell"/> would sell the copy now (never during a hunt: `hunting` is true then, so the page can say why no copy offers a sale).
    /// An event item of a known kind also has `kindCategory` and `kindCategoryName`, the sub-category of its kind (<see cref="EventKinds"/>); both are left out otherwise.
    /// The account's rack weapons, purchases and wallet are read once for all rows (<see cref="SellReads"/>), not once per row (#1290).</summary>
    // `hunting` stays: without it a player opening the page during a hunt took the missing Sell buttons for a bug (#1100).
    public JsonObject WebInventory(long account, string? lang = null)
    {
        lang = MissionTexts.Code(lang);
        var titles = new Dictionary<string, JsonNode?>();
        foreach (var c in Arr(G(application, "categories", null)))
            foreach (var s in Arr(c!["subcategories"]))
                titles[Py.Str(s!["id"])] = C(s["title"]);
        using var con = Con(account);
        var hunting = HuntAlive(con);
        var reads = new SellReads(this, con, all: true);
        // Nothing here writes `expires` (a purchase stores empty metadata): null is normal.
        var rows = con.Rows("SELECT item_id, slot, units, json_extract(metadata, '$.expires'), guid, metadata FROM items WHERE account_id = $a ORDER BY guid")
            .Select(r => (Id: (long)r[0], Slot: (long)r[1], Units: Py.FromSql(r[2]), Expires: r[3] is long or double ? (JsonNode)(long)Math.Floor(Convert.ToDouble(r[3])) : null, Item: items.GetValueOrDefault((long)r[0]),
                          Guid: (long)r[4], Meta: (string)r[5], Raw: (object?)r[2]));
        if (AllLicenses)  // owned without end: the account's own license rows give way to one row of each
            rows = rows.Where(r => !IsLicense(r.Item ?? installItems.GetValueOrDefault(r.Id)))
                       .Concat(Licenses.Select(l => (Id: Py.L(l["id"]), Slot: 0L, Units: (JsonNode?)null, Expires: (JsonNode?)0L, Item: (JsonObject?)l, Guid: 0L, Meta: "{}", Raw: (object?)null)));
        // a restore brings the lodges, not their items: a lodge with no item behind it is one more row of its item (guid 0: never sold), so the store counts it as owned (#1362); nothing is stored
        var held = rows.ToList();
        rows = held.Concat(LodgeTypeCounts(con).Where(t => facts.LodgeOfItem(t.Key) is not null).SelectMany(t => Enumerable.Repeat(
            (Id: t.Key, Slot: 0L, Units: (JsonNode?)null, Expires: (JsonNode?)null, Item: items.GetValueOrDefault(t.Key), Guid: 0L, Meta: "{}", Raw: (object?)null), Math.Max(0, t.Value - held.Count(r => r.Id == t.Key)))));
        var kinds = EventKinds;
        return new JsonObject
        {
            ["hunting"] = hunting,
            ["items"] = new JsonArray([.. rows.Select(r =>
            {
                var key = r.Item?["subcat"] is JsonObject sub && sub["id"] is { } id ? Py.Str(id) : "";
                var offer = r.Guid > 0 ? SellCheck(con, reads, r.Guid, r.Id, r.Slot, r.Meta, r.Raw, hunting).Offer : null;
                var row = new JsonObject
                {
                    ["guid"] = r.Guid, ["id"] = r.Id, ["name"] = (r.Item is null ? null : ItemTexts.Name(lang, r.Item)) ?? "", ["variant"] = (r.Item is null ? null : ItemTexts.Variant(lang, r.Item)) ?? "",
                    ["category"] = key, ["categoryName"] = C(titles.GetValueOrDefault(key)) ?? "", ["units"] = r.Units, ["slot"] = r.Slot, ["equipped"] = r.Slot > 0, ["expires"] = r.Expires,
                    ["sell"] = offer is null ? null : new JsonObject { ["currency"] = offer.Currency, ["refund"] = offer.Refund },
                };
                if (kinds.GetValueOrDefault(r.Id) is { } kind)
                {
                    row["kindCategory"] = kind;
                    row["kindCategoryName"] = C(titles.GetValueOrDefault(kind)) ?? "";
                }
                return (JsonNode?)row;
            })]),
        };
    }

    Lazy<Dictionary<long, string>>? eventKinds;

    /// <summary>The sub-category of the kind of each catalogue event item (one of the store's category "Event Items", default 57) that has one, so the inventory page can list an event rifle with the rifles (#1581). The first of these that gives one:
    /// the standard finish's (the items of the same name outside the event sub-categories, when they agree); for ammunition, that of the other ammunition its weapons take (when they agree); the sub-category that at least three in four of the standard items of its type are in.
    /// Built once, from the catalogue in memory.</summary>
    Dictionary<long, string> EventKinds => LazyInitializer.EnsureInitialized(ref eventKinds, () => new(() =>
    {
        var events = Arr(G(application, "categories", null)).Where(c => c!["default"] is { } d && Py.Str(d) == "57")
            .SelectMany(c => Arr(c!["subcategories"])).Select(s => Py.Str(s!["id"])).ToHashSet();
        var subs = items.Where(i => i.Value["subcat"] is JsonObject s && s["id"] is not null).ToDictionary(i => i.Key, i => Py.Str(i.Value["subcat"]!["id"]));
        var standard = items.Where(i => subs.TryGetValue(i.Key, out var s) && !events.Contains(s)).ToList();
        var byName = standard.ToLookup(i => ItemName(i.Key), i => subs[i.Key]);
        var byType = standard.Where(i => i.Value["type"] is not null).ToLookup(i => Py.Str(i.Value["type"]), i => subs[i.Key]);
        static string? Agreed(IEnumerable<string> of) => of.Distinct().ToArray() is [var one] ? one : null;
        static string? Most(IReadOnlyCollection<string> of) => of.GroupBy(s => s).MaxBy(g => g.Count()) is { } top && top.Count() * 4 >= of.Count * 3 ? top.Key : null;
        long[] Ammo(JsonObject weapon) => [.. Arr((weapon["fit"] as JsonObject)?["3"]).Select(f => Py.L(f!["id"]))];
        var weapons = items.Values.Where(i => Is(i["cat"], WeaponCategory)).Select(Ammo).ToList();
        string? Kind(long id, JsonObject item) =>
            Agreed(byName[ItemName(id)])
            ?? (Is(item["cat"], AmmoCategory) ? Agreed(weapons.Where(a => a.Contains(id)).SelectMany(a => a).Where(a => subs.TryGetValue(a, out var s) && !events.Contains(s)).Select(a => subs[a])) : null)
            ?? (item["type"] is { } type ? Most([.. byType[Py.Str(type)]]) : null);
        var kinds = new Dictionary<long, string>();
        foreach (var (id, item) in items)
            if (subs.TryGetValue(id, out var sub) && events.Contains(sub) && Kind(id, item) is { } kind)
                kinds[id] = kind;
        return kinds;
    })).Value;

    /// <summary>Whether the catalogue item is a license (type <see cref="LICENSE"/>).</summary>
    static bool IsLicense(JsonObject? item) => item is not null && Is(item["type"], LICENSE);

    JsonObject[]? licenses;
    /// <summary>The license items of the catalogue, then of the install's definitions the catalogue lacks.</summary>
    JsonObject[] Licenses => licenses ??= [.. items.Values.Concat(installItems.Values).Where(IsLicense)];

    /// <summary>With `all_licenses`: the rows of a connect's inventory without the account's own license rows, then one slot-0 row (no units, no end) of every license item.</summary>
    void UnlimitedLicenses(JsonArray rows)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
            if (IsLicense(items.GetValueOrDefault(Py.L(rows[i]!["item_id"])) ?? installItems.GetValueOrDefault(Py.L(rows[i]!["item_id"]))))
                rows.RemoveAt(i);
        foreach (var l in Licenses)  // ponytail: a guid far above the table's, so none collides; a move of such a row finds no row
            rows.Add(new JsonObject { ["item_id"] = Py.L(l["id"]), ["slot"] = 0, ["guid"] = (LicenseGuid + Py.L(l["id"])).ToString(), ["metadata"] = new JsonObject(), ["units"] = null });
    }
    const long LicenseGuid = 1L << 40;

    // ponytail: services (connect active_services with an expiry) are not sold
    static bool Sellable(JsonObject item, string key) => (item[key] is not null || key == "silver_price" && Listed(item, key) > 0) && !Py.Truthy(item["notbuyable"]) && !Is(item["type"], SERVICE);

    /// <summary>A catalogue price rounded half up to a whole number; 0 for none.</summary>
    static long Whole(JsonNode? price) => Py.IsNum(price) ? (long)Math.Floor(Py.D(price) + 0.5) : 0;

    /// <summary>What the website's store sells of the items for a price (<c>price</c> for em$, <c>silver_price</c> for gm$): shown, with that price of at least 1, and sellable.</summary>
    static bool StoreSells(JsonObject item, string key) => !Py.Truthy(G(item, "hidden", null)) && Listed(item, key) > 0 && Sellable(item, key);

    /// <summary>Whether the store offers the item for sale: not an unlimited ammunition or fuel, and sold for em$ or gm$.</summary>
    bool Buyable(JsonObject item) => !IsUnlimitedAmmo(item) && !IsUnlimitedFuel(Py.L(item["id"])) && (StoreSells(item, "price") || StoreSells(item, "silver_price"));

    /// <summary>The items a bundle gives, or null when the store does not sell it: a price of at least 1 and only items of the catalogue,
    /// none of them a license while `all_licenses` is on (every player owns it) or an ammunition while `unlimited_ammo` is on.</summary>
    long[]? BundleSale(JsonNode b)
    {
        long[] ids = [.. Arr(b["items"]).Select(x => Py.L(x))];
        return Whole(b["price"]) > 0 && !Py.Truthy(b["hidden"]) && ids.Length > 0 && ids.All(items.ContainsKey) && !(AllLicenses && ids.Any(i => IsLicense(items[i]))) && !ids.Any(i => IsUnlimitedAmmo(items[i])) && !ids.Any(IsUnlimitedFuel) ? ids : null;
    }

    /// <summary>The catalogue's ammunition (category 3), the item type <see cref="UnlimitedAmmo"/> makes unlimited.</summary>
    bool IsAmmo(long itemId) => (items.GetValueOrDefault(itemId) ?? installItems.GetValueOrDefault(itemId)) is { } item && Is(G(item, "cat", null), AmmoCategory);

    bool IsUnlimitedAmmo(JsonObject item) => UnlimitedAmmo && Is(G(item, "cat", null), AmmoCategory);

    /// <summary>The item's stack size, the catalogue's `units` of one box; null when it has none.</summary>
    long? Box(long itemId) => ItemInfo(itemId)?["units"] is { } u && Py.IsNum(u) && Py.L(u) > 0 ? Py.L(u) : null;

    /// <summary>Whether unlimited ammunition is on: the setting, or a connect template that has the service (as the sample may).</summary>
    bool UnlimitedService => UnlimitedAmmo || Py.Truthy(connect["inventory"]?["active_services"]?["UNLIMITED_AMMO"]);

    /// <summary>Most rows of one ammunition an account may own, copies of the lodge's stack included: a crafted request cannot grow the table without end (a backpack holds far fewer boxes).</summary>
    const long MaxAmmoRows = 100;

    /// <summary>The stack size of an item a cloned entry may create: with unlimited ammunition on, a catalogue ammunition (<see cref="MoveMultiple2"/> also asks that the account owns it, and at <see cref="MaxAmmoRows"/> rows of it reuses a hidden lodge stack); null for any other item.</summary>
    long? CloneBox(long itemId) => UnlimitedService && IsAmmo(itemId) ? Box(itemId) : null;

    /// <summary>Takes price from the currency and delivers the items in one transaction: the items (update 10) and the new balance
    /// (update 15) come with the next heartbeat, also mid-hunt. The new balance, or null (nothing changed) when it would drop below 0
    /// or the player would own more of an item than its limit (<see cref="OverOwnLimit"/>). For a <paramref name="bundle"/> the price and the items are the server's own offer for this account
    /// (<see cref="Offer"/>), inside the transaction: <paramref name="price"/> and <paramref name="itemIds"/> are not read. A price above <paramref name="shown"/> (what the page showed) is not
    /// charged: null with <c>Rose</c>.</summary>
    (JsonNode? Balance, bool Rose) Charge(long account, string currency, long price, IEnumerable<long> itemIds, JsonNode? bundle = null, long? shown = null)
    {
        long[] ids = [.. itemIds];
        using var con = Con(account);
        con.Begin();
        if (bundle is not null)
        {
            if (Offer(con, bundle) is not { Give.Length: > 0 } offer)
                return default;
            (price, ids) = (currency == "gm" ? offer.GmPrice : offer.Price, offer.Give);
        }
        if (price > shown)
            return (null, true);
        if (ids.Contains(MissionResetItem) && ids.Length != 1)  // one reset per purchase, never inside a bundle
            return default;
        if (ids.GroupBy(i => i).Any(g => OverOwnLimit(con, g.Key, g.Count())))
            return default;
        var balance = AddCurrency(con, currency, -price, PAYMENT, ids);
        if (balance is null)
            return default;
        var payment = (long)con.Scalar("SELECT last_insert_rowid()")!;
        var shares = Shares(ids, currency, price);  // each copy is tied to what it cost (SellBack.cs): a bundle's price split over its items by their own prices
        if (bundle is not null)  // which bundle it was and its shares: a lowered price of it is refunded by them (PriceRefunds.cs)
            con.Exec("UPDATE wallet_log SET bundle = ?, shares = ? WHERE account_id = $a AND n = ?", Py.L(bundle["id"]), Py.Dumps(new JsonArray([.. shares.Select(x => (JsonNode?)x)])), payment);
        if (ids is [MissionResetItem])  // a service done at once: no copy is delivered (nothing to use, nothing to sell back)
            ResetMissions(con);
        else
        {
            var guids = Give(con, ids);
            for (var k = 0; k < guids.Length; k++)
                PlayerRows.MarkBought(con, guids[k], ids[k], currency, shares[k], (long)Py.Now(), payment);
        }
        con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = currency, ["update"] = 15 }));
        con.Commit();
        return (balance, false);
    }

    /// <summary>Whether n more copies of the item put the player over its limit (<see cref="OwnLimit(long)"/>: the facts file's `own_limits`, the catalogue's `ownLimit` and `ownMultiple`):
    /// the website's store refuses the same. A copy is one inventory row. With `all_licenses` a license is always over the limit: every player owns it already; so is an ammunition
    /// while `unlimited_ammo` is on and a fuel while `unlimited_fuel` is: nothing of them is sold.</summary>
    bool OverOwnLimit(Db con, long itemId, int n)
    {
        if (IsUnlimitedFuel(itemId))
            return true;
        if (items.GetValueOrDefault(itemId) is not { } item)
            return false;
        return AllLicenses && IsLicense(item) || IsUnlimitedAmmo(item) || n > Room(con, itemId);
    }

    /// <summary>Inventory/buy item_id, wallet and amount: charge now, see <see cref="Charge"/>. The website sends `GOLD`/`SILVER` and an amount; the game sends `gold`/`silver`, no amount (one)
    /// and `add_to_backpack` flags, which are ignored. The request names no price: an item dearer than in the store the account's game started with is refused (<see cref="DearerThanShown"/>).</summary>
    // The game uses this for the salesman's pose packs and the contextual help's offers. Unlike POST /account/buy it also sells a hidden item.
    public byte[] BuyReply(long account, byte[] formBody, string? launch = null)
    {
        using var pin = PinNow();
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody), keepBlank: true);
        var (itemId, amount, wallet) = (Form1(form, "item_id"), form.ContainsKey("amount") ? Form1(form, "amount") : "1", Form1(form, "wallet"));
        var item = Py.IsDigit(itemId) ? items.GetValueOrDefault(long.Parse(itemId)) : null;
        var (currency, key) = WALLETS.TryGetValue(wallet, out var w) ? w : (null!, null!);
        // an item without a gm$ price is not given away: only an em$ price may be 0 (the free ammunition licence)
        if (!(Py.Truthy(item) && currency is not null && Sellable(item!, key) && (key == "price" || Listed(item!, key) > 0)
              && int.TryParse(amount, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxBuyAmount)
            || DearerThanShown(account, launch, Py.L(item!["id"]), key))
            return BUY_FAILED;
        var price = Price(item!, key) * n;
        return Charge(account, currency, price, Enumerable.Repeat(Py.L(item!["id"]), n)).Balance is null
            ? BUY_FAILED
            : Py.DumpBytes(new JsonObject { ["price"] = (double)price, ["success"] = true });
    }

    /// <summary>The website's store (POST /account/buy): count of an item the store sells (<see cref="StoreSells"/>) at today's em$ price, or
    /// at its gm$ price (<paramref name="gms"/>), or one bundle it sells (<see cref="BundleSale"/>) at the em$ or gm$ price <see cref="Offer"/> works out for this account, with the items it gives.
    /// The new balance of the currency paid, or null (nothing changed) for something not for sale, a balance too low or an own limit reached.</summary>
    public JsonNode? WebBuy(long account, long id, bool bundle, int count, bool gms = false) => WebBuy(account, id, bundle, count, gms, null).Balance;

    /// <summary><see cref="WebBuy(long, long, bool, int, bool)"/> for a page that says the price it showed, for all of it (<paramref name="shown"/>): one that costs more now is not charged (<c>Rose</c>), one that costs less is.</summary>
    public (JsonNode? Balance, bool Rose) WebBuy(long account, long id, bool bundle, int count, bool gms, long? shown)
    {
        using var pin = PinNow();
        var (currency, key) = WALLETS[gms ? "SILVER" : "GOLD"];
        if (bundle)
            return count == 1 && Shop.Bundles.FirstOrDefault(x => Py.Eq(x["id"], id)) is { } b
                ? Charge(account, currency, 0, [], b, shown)
                : default;
        return items.GetValueOrDefault(id) is { } item && StoreSells(item, key) && count is >= 1 and <= MaxBuyAmount
            ? Charge(account, currency, Price(item, key) * count, Enumerable.Repeat(id, count), shown: shown)
            : default;
    }

    /// <summary>The `wallet_log` reason of the items of an admin grant.</summary>
    public const string GrantSummary = "Given by the operator.";

    /// <summary>Admin: add count items; a running hunt gets them with its next heartbeat (update 10), else the next
    /// connect carries them. A wallet row of 0 gm$ (<see cref="GrantSummary"/>) lists them. False for an item without a definition, or when the account would own more of it than its limit (nothing is granted).</summary>
    public bool GrantItems(long account, long itemId, long count = 1)
    {
        if (!Py.Truthy(ItemInfo(itemId)))
            return false;
        using var con = Con(account);
        con.Begin();
        if (count > Room(con, itemId))
            return false;
        List<long> ids = [.. Enumerable.Repeat(itemId, (int)count)];
        Give(con, ids);
        con.Exec("INSERT OR IGNORE INTO wallet (account_id, currency, amount) VALUES ($a, 'gm', 0)");  // an account without a gm$ wallet gets one of 0, or there is no row
        AddCurrency(con, "gm", 0, GrantSummary, ids);  // the record an archive claim keeps the copies by (#2206)
        con.Commit();
        return true;
    }

    /// <summary>One harvest <see cref="Rescore"/> changed (or would): its stored score before and after, and the gm$ its kill was paid before (the reward is not taken back). Context: what the kill stored when it was made
    /// (<see cref="StoredKillContext"/>, its `score` is the score it was paid by; null for a kill from before #1965). HuntStored: the hunt row had no event decision, so the kill was judged by the hunt its context stored
    /// (<see cref="AdminHunt"/>): it is listed, with what it would change or pay, and never written or paid, and is in no count of the account's line.</summary>
    public sealed record RescoredHarvest(long Kill, long Species, double OldScore, double NewScore, long GmsPaid, JsonObject? Context = null, bool HuntStored = false);

    /// <summary>One species and gender of <see cref="BoundsReport"/>: its scored harvests, how many scored outside the species' min_score to max_score, and the lowest and highest score.</summary>
    public sealed record BoundsRow(long Species, long Gender, int Harvests, int Outside, double Min, double Max, double Lowest, double Highest);

    /// <summary>The species and genders (in that order) with a scored harvest outside their `Scoring.Variants` bounds; a species with no row is skipped.</summary>
    // The only check of the five scoring females with no recorded sheet (pheasant, wild boar, Dall sheep, water buffalo, roebit): after a rescore, look for them here.
    // A female of a scored species a little under min_score is expected, not a scoring fault.
    public static IEnumerable<BoundsRow> BoundsReport(IEnumerable<(long Species, long Gender, double Score)> scores) =>
        scores.GroupBy(s => (s.Species, s.Gender)).OrderBy(g => g.Key.Species).ThenBy(g => g.Key.Gender)
              .Where(g => Scoring.Variants.ContainsKey((int)g.Key.Species))
              .Select(g => (g, b: Scoring.Variants[(int)g.Key.Species]))
              .Select(x => new BoundsRow(x.g.Key.Species, x.g.Key.Gender, x.g.Count(), x.g.Count(s => s.Score < x.b.Lo || s.Score > x.b.Hi), x.b.Lo, x.b.Hi, x.g.Min(s => s.Score), x.g.Max(s => s.Score)))
              .Where(r => r.Outside > 0);

    /// <summary>Admin: score the stored harvests again with today's rules. A harvest whose score differs gets its stored page updated (a scorable one that
    /// now scores nothing too: its old score goes to 0); its round(css) gm$ is paid when no wallet row for `CSS Reward (Animal Id: kill)` exists, and a
    /// reward already paid stays. Disqualified harvests stay as they are. One transaction per account; dry run writes nothing; an account with a changed score has its aggregates
    /// (the boards' `bests`) made again in that transaction. onlyKill (with `only`: kill ids are per account) rescores that kill alone. (accountId, rescored, paid, gms, the rescored harvests) per account.
    /// `scores` collects (species, gender, new score) of every scored harvest walked, for <see cref="BoundsReport"/>.</summary>
    public List<(long Account, int Rescored, int Paid, long Gms, List<RescoredHarvest> Harvests)> Rescore(long? only, bool dryRun, long? onlyKill = null, List<(long Species, long Gender, double Score)>? scores = null)
    {
        List<long> ids;
        using (var all = Store.Open())
            ids = only is { } one ? [one] : all.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0]).ToList();
        var result = new List<(long, int, int, long, List<RescoredHarvest>)>();
        foreach (var id in ids)
        {
            using var con = Con(id);
            con.Begin(!dryRun);  // a dry run only reads: it never holds the write lock (#1199)
            int paid = 0;
            long gms = 0;
            var changed = new List<RescoredHarvest>();
            foreach (var k in con.Rows("SELECT k.kill_id, k.harvest, h.body FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                                       + " WHERE k.account_id = $a AND (?1 IS NULL OR k.kill_id = ?1) ORDER BY k.kill_id", onlyKill))
            {
                var killId = (long)k[0];
                var (hunt, context, huntStored) = AdminHunt(con, (string)k[1], killId);
                var (e7, disqualified, score, type, css, _) = ScoreKill(con, Parse(k[1]), (string)k[1], Trophy, AmmoCheck, huntRule: hunt);
                var page = Parse(k[2]);
                var scored = Py.Truthy(score);
                if (disqualified || !scored && Num(page["score"]) <= 0)
                    continue;
                if (scored && !huntStored)  // the bounds report is of what a rescore writes
                    scores?.Add((Py.L(page["species"]), Py.L(G(e7, "gender", 0)), Num(score)));
                var reward = $"CSS Reward (Animal Id: {killId})";
                var differs = !Py.Eq(page["score"], scored ? score : 0) || !Py.Eq(page["score_type"], type ?? "");
                var amount = Py.RoundInt(css);
                var unpaid = amount > 0 && con.Scalar("SELECT 1 FROM wallet_log WHERE account_id = $a AND summary = ?", reward) is null;
                if (differs || huntStored && unpaid)  // a fallback kill is listed for a payment too, so what its hunt would change is all visible
                    changed.Add(new(killId, Py.L(page["species"]), Num(page["score"]), scored ? Num(score) : 0,
                                    Convert.ToInt64(con.Scalar("SELECT COALESCE(SUM(amount), 0) FROM wallet_log WHERE account_id = $a AND summary = ?", reward)), context, huntStored));
                if (huntStored)
                    continue;  // reported, never written or paid: the rest of the server judges this kill by its hunt row
                if (differs)
                {
                    page["score"] = scored ? C(score) : 0;
                    page["score_type"] = type ?? "";
                    if (!dryRun)
                        con.Exec("UPDATE harvests SET body = ? WHERE account_id = $a AND kill_id = ?", Py.Dumps(page), killId);
                }
                if (!unpaid)
                    continue;
                if (!dryRun)
                {
                    if (AddCurrency(con, "gm", amount, reward) is not { } balance)
                        continue;
                    con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = "gm", ["update"] = 15 }));
                }
                paid++;
                gms += Convert.ToInt64(amount);
            }
            var rescored = changed.Count(c => !c.HuntStored);
            if (!dryRun && rescored > 0)
            {
                Aggregates.Rebuild(con, id);
                Store.RotateCardToken(con);  // the share link's card shows the kill's score: no copy of the old one is asked for from this commit on
            }
            con.Commit();
            if (!dryRun && rescored > 0 && TrySweepCards(id) is { } sweepFailure)
                Console.Error.WriteLine(sweepFailure);  // the rescore is committed and its cards invalid: the run goes on
            result.Add((id, rescored, paid, gms, changed));
        }
        return result;
    }

    /// <summary>Admin: add amount (negative: take) to a wallet currency, sent as update 15; the new balance, or null
    /// (unchanged) when the currency is missing or would drop below 0.</summary>
    public JsonNode? Give(long account, string currency, double amount)
    {
        using var con = Con(account);
        con.Begin();
        var balance = AddCurrency(con, currency, amount, "Adjustment by the operator.");
        if (balance is not null)
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = currency, ["update"] = 15 }));
        con.Commit();
        return balance;
    }

    /// <summary>The account whose game a wake-up for `account` acts on: the host of the multiplayer game it is in, else itself.</summary>
    public long WakeTarget(long account) => games.SnapshotOf(account)?.Host ?? account;

    /// <summary>Heartbeat update 5: the running client activates a dormant population group (`group` = its 1-based
    /// record index). In a multiplayer game it goes to the host: a guest's game builds every group active from the host's
    /// population message, so the update does nothing there, and it never shows the animals of a group that slept at the start.</summary>
    // The game does not check the group number and reads past its list: send only a pair GET /admin/spawn lists for the account.
    public void WakeGroup(long account, long populationId, int group)
    {
        using var con = Con(WakeTarget(account));
        con.Begin();
        con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)",
                 Py.Dumps(new JsonObject { ["update"] = 5, ["population_id"] = populationId, ["group"] = group }));
        con.Commit();
    }

    /// <summary>Inventory rows in the connect reply's `inventory.items` shape, hidden lodge stacks too (the operator's view).</summary>
    public JsonArray Inventory(long account)
    {
        using var con = Con(account);
        return Items(con, Clock(), all: true);
    }

    public JsonObject Wallet(long account)
    {
        using var con = Con(account);
        var wallet = new JsonObject();
        foreach (var r in con.Rows("SELECT currency, amount FROM wallet WHERE account_id = $a"))
            wallet[(string)r[0]] = Py.FromSql(r[1]);
        return wallet;
    }

    /// <summary>Server `features` of a harvest (Scoring.Features); null when they can't be built.</summary>
    JsonNode? Features(JsonObject e3, JsonObject e7, JsonObject e22)
    {
        var sp = G(e3, "extended_species", -1);
        var list = Py.Truthy(connect["species"]) ? connect["species"]!.AsArray() : new JsonArray();
        var m = Mod100(sp);
        if (m >= list.Count && facts.SpeciesLike.TryGetValue((int)m, out var like))
            m = like;
        if (!(0 <= m && m < list.Count))
            return null;
        return Scoring.Features((int)Py.L(sp), e7, e22, list[(int)m]!["scale_factor"]);
    }

    /// <summary>(score, score_type, css) of a harvest; (null, null, 0.0) when its features can't be built.</summary>
    (JsonNode? Score, string? Type, double Css) Trophy(JsonObject e3, JsonObject e7, JsonObject e22, JsonObject? lastHit)
    {
        var f = Features(e3, e7, e22);
        if (f is null)
            return (null, null, 0.0);
        var sp = (int)Py.L(e3["extended_species"]);
        var (s, ty) = Scoring.Score(sp, f, G(e7, "weight_grams", 0), lastHit?["animal_state"]);
        return (s, ty, Scoring.Css(sp, s));
    }

    /// <summary>The launcher saw the game exit that it started for the launch of <paramref name="session"/> (#1970): end the account's open hunt now, with the stale close (the same close, credit and daily judgement; the multiplayer game is left as the timer leaves it).
    /// Only while that launch is still the account's latest: a quick restart's new launch is never ended by the old game's late call. False: no hunt was ended.</summary>
    // The launcher calls it because the game leaves without a disconnect on a menu quit or closed window; after a disconnect the hunt is already closed and nothing happens (`none`).
    public bool EndHunt(long account, string session)
    {
        using var con = Con(account);
        con.Begin();  // the launch check and the close in one transaction. A solo or join start writes its hunt just before its launch token exists, so a call in that gap can still close it; the first connect reopens it
        // every open hunt counts as stale: the timer's own rule closes it. The exit of a range game closes none: it played no hunt
        var closed = Store.IsLatestLaunch(con, account, session) && !Store.IsRangeLaunch(con, session) && CloseStale(con, double.PositiveInfinity);
        con.Commit();
        if (closed)
            UpdateHunterscore(con, account);
        return closed;
    }

    /// <summary>The client's disconnect call: close the open expedition; its body carries distance_travelled, the hunt's distance (the measured one, <see cref="Walk"/>, when the body has none).</summary>
    public void Disconnect(long account, byte[] body)
    {
        JsonNode? distance;
        try
        {
            distance = (JsonNode.Parse(body) as JsonObject)?["distance_travelled"];
        }
        catch (JsonException)
        {
            distance = null;
        }
        games.Leave(Clock(), account);  // the host leaving ends the session for all
        using var con = Con(account);
        con.Begin();
        var closed = con.Exec($"UPDATE expeditions SET end_ts = ?, distance = COALESCE(?, {WalkedMetres}) WHERE account_id = $a AND end_ts IS NULL", Clock(), distance) > 0;
        if (closed)
            DailyHuntEnded(con);
        con.Commit();
        if (closed)
            UpdateHunterscore(con, account);
    }

    // What tells a tutorial's game is the mark on its start's token (Store.SetTutorial), which a restart keeps. This one, in memory, is only for a request whose token names no launch, so no start's mark can be matched to it: a
    // token made for no launch, and on a local server, which needs no sign-in, one the server never issued. For those a restart forgets it, and a running tutorial's next inventory save reaches the account's items.
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, bool> latestTutorial = new();

    /// <summary>Whether the game that sent <paramref name="under"/> is a tutorial's: its items are the tutorial's own, whose numbers overlap the account's, so nothing it moves may be written.</summary>
    bool OfTutorial(long account, Store.Credential? under) => Store.InTutorial(under) ?? latestTutorial.ContainsKey(account);

    /// <summary>The catalogue's tutorial with this id, else null.</summary>
    public JsonObject? Tutorial(long id) => Arr(G(application, "tutorials", null)).OfType<JsonObject>().FirstOrDefault(t => TryKey(t["id"], out var k) && k == id);

    /// <summary>The catalogue's start types the launcher shows, with the word a start without its own `name` is called by (and its number in the reserve).</summary>
    static readonly Dictionary<string, (string Kind, string Word)> StartKinds = new()
    {
        ["LODGE"] = ("lodge", "Lodge"), ["CAMPSITE"] = ("campsite", "Campsite"), ["HUNTING_TOWER"] = ("tower", "Tower"), ["INTEREST"] = ("interest", "Point of interest"),
        ["POWERLINE"] = ("powerline", "Power line"), ["WIND_TURBINE"] = ("windturbine", "Wind turbine"),
    };

    Dictionary<long, string>? placeTexts;

    /// <summary>A start's own name: the catalogue's `name`, else the game's text for it (`locations_descr` of the connect, which the game's own screens read by location id); null with neither.</summary>
    string? PlaceName(JsonObject l) => CataloguePlaceName(l) is { } name ? ItemTexts.Shown("l", Py.L(l["id"]), "name", name) : null;

    string? CataloguePlaceName(JsonObject l)
    {
        if (Py.IsStr(l["name"]) && ((string)l["name"]!).Length > 0)
            return (string)l["name"]!;
        // built whole before it is shared: a request on another thread never reads a half-filled table
        placeTexts ??= Arr(G(connect, "locations_descr", null)).OfType<JsonObject>().Where(d => TryKey(d["id"], out _) && Py.IsStr(d["name"]) && ((string)d["name"]!).Length > 0)
            .GroupBy(d => Py.L(d["id"])).ToDictionary(g => g.Key, g => (string)g.Last()["name"]!);
        return placeTexts.GetValueOrDefault(Py.L(l["id"]));
    }

    /// <summary>The catalogue's start locations (<see cref="StartKinds"/>, with a position) by reserve, ascending by id.</summary>
    Dictionary<long, List<JsonObject>> StartLocations() => Arr(G(application, "locations", null)).OfType<JsonObject>()
        .Where(l => TryKey(l["id"], out _) && TryKey(l["reserve"], out _) && Py.IsStr(l["type"]) && StartKinds.ContainsKey((string)l["type"]!)
                    && l["pos"] is JsonObject p && Py.IsNum(p["x"]) && Py.IsNum(p["z"]))
        .GroupBy(l => Py.L(l["reserve"])).ToDictionary(g => g.Key, g => g.OrderBy(l => Py.L(l["id"])).ToList());

    /// <summary>The world box (left, top, right, bottom: x and z) of a reserve's map picture: the facts file's `reserves[].map`; a reserve without one is the square around its starts
    /// with 10% left free on each side.</summary>
    // The picture is not cut to that square, so there the starts are right only relative to each other: add a `map` box to the facts file.
    (double Left, double Top, double Right, double Bottom) MapBox(long reserve, List<JsonObject> starts)
    {
        if (facts.Map(reserve) is [var l0, var t0, var r0, var b0])
            return (l0, t0, r0, b0);
        if (starts.Count == 0)
            return (0, 0, 1, 1);
        var (xs, zs) = (starts.Select(l => Py.D(l["pos"]!["x"])).ToList(), starts.Select(l => Py.D(l["pos"]!["z"])).ToList());
        var spread = Math.Max(xs.Max() - xs.Min(), zs.Max() - zs.Min());
        var side = spread > 0 ? spread / .8 : 1;
        var (left, top) = ((xs.Min() + xs.Max() - side) / 2, (zs.Min() + zs.Max() - side) / 2);
        return (left, top, left + side, top + side);
    }

    static double Percent(double world, double from, double to) => Math.Round((world - from) / (to - from) * 100, 2);

    /// <summary>`GET /catalog/reserves`: the catalogue's reserves, each with its starts of <see cref="StartKinds"/> by id, then the places only the maps draw (<see cref="Facts.MapOnlyLocations"/>), and its tutorials. A start's `x` and `y` are percent
    /// (two decimals) of the reserve's map picture, world x to the right and z down (<see cref="MapBox"/>). A lodge's start also has its `description`, the catalogue's text with its `&lt;br/&gt;` and `&lt;b&gt;` markup (none when the catalogue has none).
    /// A place with its own symbol (<see cref="Facts.LocationSymbols"/>) keeps its kind, so an older launcher shows it as before, and names the symbol as `variant`.</summary>
    public JsonObject LaunchCatalogue()
    {
        var starts = StartLocations();
        var mapOnly = facts.MapOnlyLocations().OfType<JsonObject>().ToLookup(l => Py.L(l["reserve"]));
        var symbols = facts.LocationSymbols();
        JsonArray Starts(long reserve)
        {
            var list = starts.GetValueOrDefault(reserve) ?? [];
            var (left, top, right, bottom) = MapBox(reserve, list);
            var seen = new Dictionary<string, int>();
            return new(list.Concat(mapOnly[reserve]).Select(l =>
            {
                var (kind, word) = StartKinds[(string)l["type"]!];
                seen[kind] = seen.GetValueOrDefault(kind) + 1;
                var start = new JsonObject
                {
                    ["id"] = Py.L(l["id"]), ["kind"] = kind, ["name"] = PlaceName(l) ?? $"{word} {seen[kind]}",
                    ["x"] = Percent(Py.D(l["pos"]!["x"]), left, right), ["y"] = Percent(Py.D(l["pos"]!["z"]), top, bottom),
                };
                if (kind == "lodge" && Py.IsStr(l["description"]) && ((string)l["description"]!).Length > 0)
                    start["description"] = ItemTexts.Shown("l", Py.L(l["id"]), "desc", (string)l["description"]!);
                if (symbols.TryGetValue(Py.L(l["id"]), out var symbol))
                    start["variant"] = symbol;
                return (JsonNode?)start;
            }).ToArray());
        }
        var catalogue = new JsonObject
        {
            ["reserves"] = new JsonArray([.. Arr(G(application, "reserves", null)).OfType<JsonObject>().Where(r => TryKey(r["id"], out _))
                .Select(r => (JsonNode?)new JsonObject { ["id"] = Py.L(r["id"]), ["name"] = Py.IsStr(r["name"]) ? (string)r["name"]! : "", ["starts"] = Starts(Py.L(r["id"])) })]),
            ["tutorials"] = new JsonArray([.. Arr(G(application, "tutorials", null)).OfType<JsonObject>().Where(t => TryKey(t["id"], out _) && TryKey(t["reserve_id"], out _))
                .Select(t => (JsonNode?)new JsonObject { ["id"] = Py.L(t["id"]), ["name"] = Py.IsStr(t["name"]) ? (string)t["name"]! : "", ["reserve"] = Py.L(t["reserve_id"]) })]),
        };
        if (RangeOffered)  // a key of its own, not a row of `tutorials`: a launcher that does not know it shows nothing (#2574)
            catalogue["range"] = new JsonObject { ["reserve"] = Py.L(facts.Range!["location"]) / 100 + 1 };
        return catalogue;
    }

    /// <summary>A tent's catalogue `define`: `TENT` and digits (`TENT06`). It is also the `loctype` a hunt at a placed tent is started with.</summary>
    static readonly System.Text.RegularExpressions.Regex TentDefine = new(@"^TENT\d*$");

    /// <summary>The placed items the launcher's map shows, by catalogue define (the first pattern that matches): the word a placed item with no catalogue name is called by. The bait sites are not here: <see cref="PlacedKind"/> takes them by their row's `bait_item`.</summary>
    static readonly (string Kind, string Word, System.Text.RegularExpressions.Regex Rx)[] PlacedKinds =
    [
        ("tent", "Tent", TentDefine), ("caller", "Caller", new("ELECTRONIC_CALLER")), ("waterfowlblind", "Blind", new("WATERFOWL_BLIND")), ("groundblind", "Blind", new("GROUND_BLIND")),
        ("treestand", "Stand", new("TREE_STAND")), ("tripod", "Tripod", new("TRIPOD_STAND")), ("deployabletower", "Tower", new("DEPLOYABLE_HUNTING_TOWER")),
        ("climbing", "Rope", new("CLIMBING_GEAR")), ("decoy", "Decoy", new("_DECOY")),
        ("tripodrest", "Rifle rest", new("^TRIPOD_REST")), ("target", "Target", new("DEPLOYABLE_TARGET")), ("shootingmat", "Shooting mat", new("SHOOTING_MAT")),
        ("flag", "Flag", new(@"^MARKER_FLAG")),  // not a distance marker, which the original's map had no symbol for, nor a goose flag, which is a caller
    ];

    /// <summary>The placed items with a map picture of their own within their kind, by catalogue define (the first pattern of the kind that matches): the item's `variant`. A spinning decoy is its bird, and the wood grouse has
    /// the turkey's picture, the nearest shape. The heated tents are the nine the catalogue names so. An item of no pattern has no variant; a tower's is told by its state (<see cref="PlacedItems"/>).</summary>
    static readonly (string Kind, string Variant, System.Text.RegularExpressions.Regex Rx)[] Variants =
    [
        ("tent", "heated", new(@"^TENT(09|10|11|16|17|21|22|25|27)$")), ("treestand", "dual", new("^DUAL_")), ("tripod", "dual", new("^DUAL_")), ("feeder", "mineral", new("MINERAL_FEEDER")),
        ("decoy", "duck", new("MALLARD|PINTAIL|BLACK_DUCK|GADWALL")), ("decoy", "goose", new("GOOSE")), ("decoy", "turkey", new("TURKEY|WOOD_GROUSE")),
        ("decoy", "motion-1", new("MOTION_PREDATOR_DECOY_1")), ("decoy", "motion-2", new("MOTION_PREDATOR_DECOY_2")),
        ("flag", "red", new("_01$")), ("flag", "blue", new("_02$")), ("flag", "black", new("_03$")), ("flag", "orange", new("_04$")), ("flag", "yellow", new("_05$")), ("flag", "white", new("_06$")),
    ];

    /// <summary>The map kind of a catalogue item (or an install definition), or null for an item the map does not show.</summary>
    (string Kind, string Word, string Define)? PlacedKind(long itemId)
    {
        if ((items.GetValueOrDefault(itemId) ?? installItems.GetValueOrDefault(itemId)) is not { } item || item["define"] is not { } define || !Py.IsStr(define))
            return null;
        if (Py.IsStr(item["bait_item"]))  // a bait site, as Feeders tells one: the barrel has a picture of its own, the other feeders share one
            return ((string)define!).Contains("BAIT_BARREL") ? ("bait", "Bait barrel", (string)define!) : ("feeder", "Feeder", (string)define!);
        foreach (var (kind, word, rx) in PlacedKinds)
            if (rx.IsMatch((string)define!))
                return (kind, word, (string)define!);
        return null;
    }

    /// <summary>`GET /account/placed`: the player's own placed tents, callers, blinds, stands, tripods, towers, climbing ropes, bait sites (barrels and feeders), decoys, rifle rests, targets, shooting mats and marker flags that have a position and a reserve, `{items: [{id, reserve, kind, name, x, y, variant?, left?}]}`: `id` the
    /// item's guid, `reserve` the web's number, `kind` one of <see cref="PlacedKinds"/>, `bait` (a bait barrel) or `feeder` (another bait site), `name` the catalogue's (else the kind's word), `x` and `y` percent of the reserve's
    /// map picture as in <see cref="LaunchCatalogue"/>, `variant` which one of its kind it is (<see cref="Variants"/>; a tower `building` or `removing`, with `left` the seconds until its stored end, 0 for one already taken down,
    /// and no variant for one already built). With `onlyReserve` (the web's number) the items of that reserve only.</summary>
    public JsonObject PlacedItems(long account, long? onlyReserve = null)
    {
        List<object[]> rows;
        using (var con = Con(account))
            rows = con.Rows($"SELECT guid, item_id, metadata FROM items WHERE account_id = $a AND slot = {PLACED_SLOT} ORDER BY guid");
        var (starts, boxes, placed) = (StartLocations(), new Dictionary<long, (double Left, double Top, double Right, double Bottom)>(), new JsonArray());
        foreach (var r in rows)
        {
            var metadata = Parse(r[2]);
            if (PlacedKind((long)r[1]) is not { } shown || metadata[POSITION] is not JsonObject at || !TryKey(metadata[RESERVE], out var reserve))
                continue;  // not shown on a map, or placed with no position or reserve
            if (onlyReserve is { } only && only != reserve)
                continue;
            if (!boxes.TryGetValue(reserve, out var box))
                boxes[reserve] = box = MapBox(reserve, starts.GetValueOrDefault(reserve) ?? []);
            var name = ItemTexts.ShownName(items.GetValueOrDefault((long)r[1]) ?? installItems.GetValueOrDefault((long)r[1]));
            var row = new JsonObject
            {
                ["id"] = (long)r[0], ["reserve"] = reserve, ["kind"] = shown.Kind, ["name"] = name is { Length: > 0 } ? name : shown.Word,
                ["x"] = Percent(Py.D(at["x"]) / 1000, box.Left, box.Right), ["y"] = Percent(Py.D(at["z"]) / 1000, box.Top, box.Bottom),  // millimetres stored
            };
            if (Variants.FirstOrDefault(v => v.Kind == shown.Kind && v.Rx.IsMatch(shown.Define)).Variant is { } variant)
                row["variant"] = variant;  // a field of its own: an older launcher reads the kind
            else if (shown.Kind == "deployabletower" && metadata["is_constructing"] is { } state && Py.IsNum(state) && Py.L(state) is 1 or -1
                     && metadata["deployable_timestamp"] is { } end && Py.IsNum(end))
            {
                var left = Math.Max(0, (long)(Py.D(end) - Clock()));
                if (left > 0 || Py.L(state) == -1)  // a tower whose building time is over is a plain tower
                    (row["variant"], row["left"]) = (Py.L(state) == 1 ? "building" : "removing", left);
            }
            placed.Add(row);
        }
        return new JsonObject { ["items"] = placed };
    }

    /// <summary>Whether `guid` is a tent of the account's placed in `reserve` (the web's number): the only kind of item a hunt starts at.</summary>
    bool TentAt(Db con, long guid, long reserve) =>
        con.Rows($"SELECT item_id FROM items WHERE account_id = $a AND guid = ? AND slot = {PLACED_SLOT} AND json_extract(metadata, '$.{RESERVE}') = ?", guid, reserve)
            .FirstOrDefault() is { } row && PlacedKind((long)row[0])?.Kind == "tent";

    public bool IsPlacedTent(long account, long guid, long reserve)
    {
        using var con = Con(account);
        return TentAt(con, guid, reserve);
    }

    /// <summary>start_tutorial: the session opens that tutorial, marked on its token for as long as the token lasts.</summary>
    public void NoteTutorial(long account, string session, long tutorialId)
    {
        games.Leave(Clock(), account);
        Store.SetTutorial(session, tutorialId);
        latestTutorial[account] = true;
        // a tutorial opens no hunt, so its events follow the latest hunt's: that hunt's event judges none of them (HuntEvent)
        using var con = Con(account);
        con.Exec("UPDATE expeditions SET event_until = COALESCE(event_until, ?) WHERE account_id = $a AND id = (SELECT MAX(id) FROM expeditions WHERE account_id = $a)", LastEvent(con));
    }

    public byte[] MoveMultiple2Reply(long account, byte[] formBody, Store.Credential? under = null)
    {
        if (OfTutorial(account, under))
            return "null"u8.ToArray();  // the tutorial's own item numbers are not the account's
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody));
        var mapping = JsonNode.Parse(form.TryGetValue("mapping", out var m) ? m[0] : "[]")!.AsArray();
        using var con = Con(account);
        var cloned = JsonNode.Parse(form.TryGetValue("clonedItems", out var c) ? c[0] : "[]")!.AsArray();
        var fresh = MoveMultiple2(con, mapping, cloned, CloneBox, ParkMisfits, SlotFits);
        if (mapping.Count > 0)
            LogEquipped(con, "inventory-save");
        if (fresh is not null)
            Console.WriteLine($"inventory of account {account}: ammunition boxes cloned, guids {string.Join(", ", fresh.Select(kv => $"{kv.Key} -> {kv.Value}"))}");
        return Py.DumpBytes(fresh);
    }

    /// <summary>An equipped slot: not the lodge (0) and not a placed item (<see cref="PLACED_SLOT"/>).</summary>
    static bool Equips(long slot) => slot != 0 && slot != PLACED_SLOT;

    /// <summary>The items the account has equipped, inside its transaction.</summary>
    internal static long EquippedCount(Db con) => Convert.ToInt64(con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND slot NOT IN (0, ?)", PLACED_SLOT));

    /// <summary>One line for a write of the equipped slots that is not a launch's loadout (#932): the account, where the write came from (`inventory-save`, `move`, `restore`) and how many items are equipped after it. No item, no handle.</summary>
    // With `loadout applied at start`, these lines trace a report of equipment that changed by itself to the save, the game's move or the restore.
    internal static void LogEquipped(Db con, string source) =>
        Console.WriteLine($"equipped set changed: account {con.Account} source {source} items {EquippedCount(con)}");

    /// <summary>The heartbeat events a hunt's statistics are made of: hit, harvest, spot, track, miss, pickup, shed antler.</summary>
    static readonly long[] HuntEvents = [1, 3, 11, 12, 21, 24, 36];

    // the notice of an announced downtime (<see cref="Maintenance"/>) each account was last sent: the time it was for and the nearest of 30, 10, 5 and 1 minute before it
    // ponytail: in memory: a restart forgets it, and the restart is the downtime itself
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, (long At, int Level)> maintenanceSent = new();

    /// <summary>The `update 3` toast of a planned downtime the account's heartbeat has not been told of yet: one at 30, 10, 5 and 1 minute before it, and one at once for a heartbeat that comes inside the 30 minutes
    /// (the first of a player who connects late, or of everyone when it is announced late), in the account's launch language (<see cref="PageLanguageOf"/>). Null when none is announced, it is further off than 30 minutes or this notice was sent.</summary>
    JsonObject? MaintenanceToast(Db con, long account)
    {
        var now = (long)Clock();
        if (Maintenance.Planned(con, now) is not { } plan || Maintenance.NoticeLevel(plan.At, now) is not { } level) return null;
        if (maintenanceSent.TryGetValue(account, out var sent) && sent.At == plan.At && sent.Level <= level) return null;
        maintenanceSent[account] = (plan.At, level);
        return new JsonObject
        {
            ["text"] = MissionTexts.ForToast(lang => Maintenance.ToastText(lang, plan.At, now), PageLanguageOf(account)), ["colour"] = COLOUR, ["destination"] = iconUrl, ["update"] = 3, ["timer"] = -1, ["type"] = 100,
        };
    }

    /// <summary>The anti-cheat service, when the settings turn it on (null: off).</summary>
    public Seam? Seam { get; set; }

    /// <summary>The keys of the service's values, set while its decisions are stored (observe or enforce with an address); null: no row is added to `brought_harvests`.</summary>
    public SeamRefs? DecisionRefs { get; set; }

    /// <summary><paramref name="from"/> and <paramref name="under"/>: the game's request and the token it came with, for the facts the anti-cheat service gets after the commit.</summary>
    public byte[] HeartbeatReply(long account, byte[] body, Req? from = null, Store.Credential? under = null)
    {
        var seam = from is null ? null : Seam;
        var beat = seam is null ? null : new SeamBeat(body, from!);  // the body's digest before anything parses it
        JsonArray events;
        JsonNode? positions = null;
        (double X, double Z)? position = null;
        try
        {
            var root = JsonNode.Parse(body, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject ?? throw new JsonException("not a dict"); // a duplicate key (at any depth) is a JsonException here, not an ArgumentException at the first read
            events = root["events"] as JsonArray ?? new JsonArray();
            positions = root["player_positions"];
            position = Position(root);
        }
        catch (JsonException)
        {
            events = new JsonArray();
        }
        beat?.Note(events);
        facts.FoldEvents(events);  // a client-side species is stored as its base species: nothing below scores, credits or counts one, nor does any copy of an event for a game's other members (a harvest event keeps the id as sent under `client_species`, for the harvest page's `content` record)
        static bool Moves(JsonNode? e) => e is JsonObject o && Is(o["event"], 8);
        if (events.Any(Moves) && OfTutorial(account, under))
            events.RemoveAll(Moves);  // as at MoveMultiple2Reply
        NoteNetwork(account, events, positions);
        using var con = Con(account);
        var harvesting = events.OfType<JsonObject>().Any(e => Is(e["event"], 3));
        if (harvesting)
            Monitor.Enter(harvestGate);  // a harvest's owner is read from the players' stored events: two harvests of one animal at once must not both miss the other
        JsonArray updates;
        List<long> shooters = [];
        var (harvested, creditedTo) = (false, (long?)null);  // the latest harvest counts for its shooter (his account): noted once the heartbeat is committed
        string? photoCap = null;  // alerted once the heartbeat is committed
        try
        {
            var now = Clock();
            var gm = GmDecision(now);
            var session = new Lazy<Games.Game?>(() => games.SnapshotOf(account));  // the account's game, read at most once for the whole heartbeat, for the context of every hit and miss (never for a credit: each harvest reads its own)
            (bool Read, Games.Game? Game) harvest = default;  // the session the latest harvest's credit decision read (<see cref="TryCredit"/>): the context of its kill is of that one
            bool? held = null;  // asked once, and only when a spare box would be deleted
            updates = Heartbeat(con, now, events, UploadUrl, HarvestPage, Trophy, (hit, sp, coat, hunt) => AmmoCheck(hit, sp, coat, hunt, LanguageOf(con)), SkillUpdates, G(connect, "dog_skills", null),
                                id => items.GetValueOrDefault(id) is { } item && Is(G(item, "cat", null), DogCategory) && Is(G(item, "type", null), DogType),
                                (c, e, u) => { PresentEvent(c, e, u); MissionEvent(c, e, u, () => (Is(e["event"], 3) && harvest.Read ? harvest.Game : session.Value) is not null); ChallengeEvent(c, e); },  // a harvest's session is the one its credit decision read, as its kill's context
                                PickupScore, Box, DropsWhenUsedUp, IsAmmo, gm.Multiplier, position, gm.Event,
                                (c, e, id, u) => TryCredit(c, e, id, u, shooters, x => (harvested, creditedTo) = (true, x), g => harvest = (true, g)), id => items.GetValueOrDefault(id)?["bait_item"] is not null, ParkMisfits,
                                limit => photoCap = limit, recordHit: (c, j) => RecordHit(c, j, session.Value), recordKill: (c, e, id, o) => RecordKill(c, e, id, o, harvest.Read ? harvest.Game : session.Value), settings: gm.Settings,
                                checkHarvest: CheckHarvest, checkPickup: CheckPickup, beforeCommit: beat is null ? null : c => beat.Read(c, account, under),
                                otherRunMayHold: () => held ??= OtherRunMayHold(account, under), fits: SlotFits);
            if (harvested)
                NoteHarvestScreen(account, creditedTo);
        }
        finally
        {
            if (harvesting)
                Monitor.Exit(harvestGate);
        }
        if (beat is not null)
            seam!.Queue(beat);
        if (photoCap is not null)
            Refused(account, photoCap);
        foreach (var shooter in shooters.Distinct())
            using (var theirs = Con(shooter))  // the shooter's hunterscore follows its harvest (the rows are committed with this heartbeat)
                UpdateHunterscore(theirs, shooter, closing: theirs.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND " + ClosedUnstored + " LIMIT 1") is not null);
        if (MaintenanceToast(con, account) is { } notice) updates.Add(notice);
        CommunityPay(con, updates);
        PresentPrizes(con, updates);
        if (con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND " + ClosedUnstored + " LIMIT 1") is not null)
            UpdateHunterscore(con, account);
        else if (events.OfType<JsonObject>().Any(e => HuntEvents.Any(k => Is(e["event"], k))))  // the open hunt's counts so far: the hunterscore and the profile's statistics follow each heartbeat
            UpdateHunterscore(con, account, closing: false);
        foreach (var bought in updates.OfType<JsonObject>().Where(u => Is(u["update"], 10)))
            ItemTexts.ApplyInfos(bought["items"]?["infos"], null);  // stored with the catalogue's texts, shown with the corrected English
        return Py.DumpBytes(new JsonObject { ["updates"] = updates, ["err"] = 0 }, utf8: true);  // the toasts' letters as they are: the game reads a \uXXXX escape as nothing (#1395)
    }

    /// <summary>Launch/start: close any open expedition and open a new one at form `start` (location) in `reserve`. With a tent's define (<see cref="TentDefine"/>) as `loctype` `start` is the guid of
    /// one of the account's placed tents in that reserve: the hunt records the tent, and its location is the reserve's first location number (the game's `lodge`, of which it
    /// reads the reserve as `lodge / 100`); a `start` that is no such tent opens the hunt with no location.</summary>
    public void NoteLaunch(long account, byte[] formBody, Req? from = null, Store.Credential? under = null)
    {
        games.Leave(Clock(), account);  // a hunt of one's own ends the session one was in
        NoteLaunch(account, Py.ParseQs(Encoding.UTF8.GetString(formBody)), from: from, under: under);
    }

    /// <summary>`hostTent`: the start is a tent of the game's host (checked by <see cref="Games.Join"/>), not of this account: the hunt is recorded at the reserve's first location with no tent but `host_tent` 1 (the hunt history reads it as a tent start), and the connect finds the tent's place in the host's items.</summary>
    void NoteLaunch(long account, OrderedDictionary<string, List<string>> form, bool hostTent = false, Req? from = null, Store.Credential? under = null)
    {
        Store.EndTutorial(under);  // a start made with a game's token shares its launch: the launch's latest start says whether it is a tutorial's
        latestTutorial.TryRemove(account, out _);
        var time = Form1(form, "time");
        var (reserve, start) = (Form1(form, "reserve"), Form1(form, "start") is { Length: > 0 } s ? s : Form1(form, "lodge_id"));  // the current build calls the lodge `lodge_id`
        var launcher = Form1(form, "launcher") is { } l && StatsApi.LauncherVersion.IsMatch(l) ? l : null;  // set by POST /auth/launch from the User-Agent; a game's own form has none
        var why = Form1(form, "connection_why") is { } w && StatsApi.ConnectionWhy.IsMatch(w) ? w : null;  // set by POST /auth/launch from the launcher's own form field (#1489)
        var tentStart = TentDefine.IsMatch(Form1(form, "loctype"));  // a placed tent's loctype is its define: TENT, TENT06 ...
        using var con = Con(account);
        con.Begin();
        var now = Clock();  // the hunt starts by the same clock the stale close reads (#1861)
        var closed = con.Exec($"UPDATE expeditions SET end_ts = COALESCE(last_seen, start_ts), distance = COALESCE(distance, {WalkedMetres}) WHERE account_id = $a AND end_ts IS NULL") > 0;  // no heartbeat: an empty hunt, not one that lasted until now (#1861)
        var tent = !hostTent && tentStart && Py.IsDigit(start) && long.TryParse(start, out var guid) && Py.IsDigit(reserve) && long.TryParse(reserve, out var web) && TentAt(con, guid, web) ? guid : (long?)null;
        long? location = null;
        if (tent is not null || hostTent)
            location = (long.Parse(reserve) - 1) * 100;
        else if (!tentStart && Py.IsDigit(start) && long.TryParse(start, out var lodge))
            // the game loads the reserve of lodge / 100 and gets the animals of `reserve`: a lodge of another reserve (a launcher's start sent before its map had the new reserve's
            // lodges) crashes the game while it places them (#1706), so the hunt starts at the reserve's first location, as a tent's does
            location = Py.IsDigit(reserve) && long.TryParse(reserve, out var inReserve) && inReserve > 0 && lodge / 100 != inReserve - 1 ? (inReserve - 1) * 100 : lodge;
        var inSession = games.SnapshotOf(account) is not null;  // a hunt that opens a session or joins one (#2000: no `Start at` objective of a single-player mission)
        // held_reported = 0: a hunt of this server may get a hunt line of a held account (HoldReport.cs); a row without it (an older server) never does
        con.Exec("INSERT INTO expeditions (account_id, reserve, location_id, start_ts, first_event, start_time, tent, host_tent, launcher, connection_why, country, ip, asn, hand, held_reported) VALUES ($a, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0)",
                 Py.IsDigit(reserve) ? long.Parse(reserve) : null, location, now, LastEvent(con),
                 Py.IsDigit(time) && long.TryParse(time, out var minutes) && minutes < 24 * 60 ? minutes : null, tent, hostTent ? 1 : null, launcher, why, from?.Country, from?.Ip, from?.Asn, inSession ? 1 : 0);  // out of one day: the recorded time stays; the request's country and address (#1613: the launcher's or the game's, the connect's replaces them)
        MissionLaunch(con, tent is null && !hostTent ? location : null, inSession);  // a tent is no lodge: no `Start at` objective
        // the previous launch's hidden marks go first: the loadout takes any row, and RefillAmmo decides again which lodge stacks the game is shown
        con.Exec($"UPDATE items SET metadata = json_remove(metadata, '$.{HIDDEN}') WHERE account_id = $a AND json_extract(metadata, '$.{HIDDEN}') IS NOT NULL");
        var applied = ApplyLoadout(con, Form1(form, "loadout_id"));
        RefillAmmo(con);
        RefillFreeItems(con);
        var equipped = EquippedCount(con);  // after the ammunition the launch puts in the weapons' ammunition slots
        con.Commit();
        Console.WriteLine($"loadout applied at start: account {account} loadout {applied?.ToString() ?? "none"} items {equipped} launcher {launcher ?? "none"}");
        if (closed)
            UpdateHunterscore(con, account);
    }

    /// <summary>At every hunt's start: the free copy of each free item (<see cref="Facts.FreeItems"/>, the water bottle) is filled to a full stack, the item's stack size (a fuller one is not lowered);
    /// an account with no copy gets one in the lodge. The free copy is the account's oldest (the start kit's, or a restored account's first, the one the original refilled); the others (bought) are left as they are.</summary>
    // The one non-ammunition refill, because the store text promises it: "All players get 3 bottles free, every hunt."
    void RefillFreeItems(Db con)
    {
        foreach (var id in facts.FreeItems())
        {
            if (Box(id) is not { } box)
                continue;
            if (con.Scalar("SELECT MIN(guid) FROM items WHERE account_id = $a AND item_id = ?", id) is long guid)
                con.Exec("UPDATE items SET units = MAX(COALESCE(units, 0), ?) WHERE account_id = $a AND guid = ?", box, guid);
            else
                con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', ?)", NextId(con, "items", "guid"), id, box);
        }
    }

    /// <summary>At every hunt's start: the free ammunition (<see cref="Facts.FreeAmmo"/>) is topped up to its full boxes, a box being the item's stack size. A stack the player has used is filled
    /// first, then new full stacks are added; a stock of more than the boxes (bought) is never lowered. With <see cref="UnlimitedAmmo"/> the game is shown only the oldest lodge stack of each ammunition
    /// (the others are kept and marked <see cref="HIDDEN"/>; every launch decides again, so with it off they are shown again), the free ammunition is one box, every other ammunition stack the player owns
    /// is then filled to a full box too (a larger stack stays), and <see cref="ArmWeapons"/> runs. The rows are in the connect that follows.</summary>
    void RefillAmmo(Db con)
    {
        if (UnlimitedService)  // a box the page copied out of the lodge and put back is redundant: the oldest stack in the lodge is the unlimited one
            con.Exec($"DELETE FROM items WHERE account_id = $a AND slot = 0 AND json_extract(metadata, '$.{CLONE}') IS NOT NULL AND EXISTS (SELECT 1 FROM items o WHERE o.account_id = $a AND o.item_id = items.item_id AND o.slot = 0 AND o.guid < items.guid)");
        var (ammo, boxes) = facts.FreeAmmo();
        if (UnlimitedAmmo)  // the lodge shows one stack of each ammunition as the unlimited one, and the page copies a stack only when it is the only one in the lodge: more boxes would only stop the copying
        {
            boxes = 1;
            // more lodge stacks of one ammunition (older free boxes, a restore) are the same unlimited stack: the oldest is shown, the others are kept but hidden from the game and the page
            foreach (var id in con.Rows("SELECT item_id FROM items WHERE account_id = $a AND slot = 0 AND units IS NOT NULL GROUP BY item_id HAVING COUNT(*) > 1").Select(r => Convert.ToInt64(r[0])).Where(IsAmmo).ToList())
                con.Exec($"UPDATE items SET metadata = json_set(metadata, '$.{HIDDEN}', 1) WHERE account_id = $a AND item_id = ?1 AND slot = 0 AND units IS NOT NULL AND guid > (SELECT MIN(guid) FROM items WHERE account_id = $a AND item_id = ?1 AND slot = 0 AND units IS NOT NULL)", id);
        }
        foreach (var id in ammo)
        {
            if (Box(id) is not { } box)
                continue;
            // the boxes the hunter carries first, those in an ammunition slot before all: the loadout may have put a part-used one there, and the rounds belong in it (#2344)
            var rows = con.Rows("SELECT guid, units FROM items WHERE account_id = $a AND item_id = ?1 AND units IS NOT NULL ORDER BY CASE WHEN slot IN (8, 9, 10, 40, 41, 42) THEN 0 WHEN slot NOT IN (0, ?2) THEN 1 ELSE 2 END, guid", id, PLACED_SLOT)
                .Select(r => (Guid: Convert.ToInt64(r[0]), Units: Math.Max(0, Convert.ToInt64(r[1])))).ToList();
            var missing = box * boxes - rows.Sum(r => r.Units);
            foreach (var (guid, units) in rows.Where(r => r.Units < box))
            {
                var add = Math.Min(box - units, Math.Max(0, missing));
                if (add > 0) con.Exec("UPDATE items SET units = ? WHERE account_id = $a AND guid = ?", units + add, guid);
                missing -= add;
            }
            for (; missing > 0; missing -= box)
                con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', ?)", NextId(con, "items", "guid"), id, Math.Min(box, missing));
        }
        if (!UnlimitedAmmo)
            return;
        ArmWeapons(con);
        foreach (var id in con.Rows("SELECT DISTINCT item_id FROM items WHERE account_id = $a AND units IS NOT NULL").Select(r => Convert.ToInt64(r[0])).Where(IsAmmo))
            if (Box(id) is { } box)
                con.Exec("UPDATE items SET units = ?1 WHERE account_id = $a AND item_id = ?2 AND units IS NOT NULL AND units < ?1", box, id);
    }

    /// <summary>The ammunition ids that fit a weapon, in order: the catalogue's `fit` list of the ammunition category, else (a server without a catalogue file) the ammunition among the install's attachments of the weapon.</summary>
    long[] AmmoFor(long weapon) => Arr((items.GetValueOrDefault(weapon) ?? installItems.GetValueOrDefault(weapon))?["fit"]?["3"]) is { Count: > 0 } fit
        ? [.. fit.Select(f => Py.L(f!["id"]))] : installFit.GetValueOrDefault(weapon) ?? [];

    string? SubCategory(long item) => (items.GetValueOrDefault(item) ?? installItems.GetValueOrDefault(item))?["subcat"]?["id"] is { } id ? Py.Str(id) : null;

    /// <summary>The combination slots of a built ammunition (#1680): the game's page treats an empty list as "fits every ammunition slot of the weapon", so a shell was offered in a combination gun's rifle slot. The list of a
    /// combination gun's ammunition (a sample weapon with `usesCombinationSlots`) is copied from the defined ammunition of the same catalogue sub-category that fits the same weapon (a real, equal sub-category; the install-only catalogue has none, and then the list stays empty).</summary>
    // E.g. the 16 GA slug, a combination gun's ammunition that the install's sample lacks.
    JsonArray CombinationSlots(long ammo)
    {
        if (!IsAmmo(ammo))
            return [];
        if (SubCategory(ammo) is not { } subcat)  // an install-only catalogue has none: no evidence of a sibling
            return [];
        foreach (var (weapon, w) in infos)
            if (Py.Truthy(w["usesCombinationSlots"]) && AmmoFor(weapon) is var fit && fit.Contains(ammo))
                foreach (var other in fit)
                    if (infos.TryGetValue(other, out var o) && o["allowedCombinationSlots"] is JsonArray { Count: > 0 } slots
                        && SubCategory(other) == subcat)
                        return (JsonArray)slots.DeepClone();
        return [];
    }

    /// <summary>The weapon slot (2 to 4) an ammunition slot belongs to: 8 to 10 are the weapon slot plus 6, 40 to 42 (the second barrel of a combination gun) the weapon slot plus 38.</summary>
    internal static long WeaponSlot(long ammoSlot) => ammoSlot - (ammoSlot >= 40 ? 38 : 6);

    /// <summary>Whether <paramref name="item"/> may sit in the ammunition <paramref name="slot"/> (8 to 10, or 40 to 42 on a combination gun) of <paramref name="weapon"/>, the item in the weapon slot (<see cref="WeaponSlot"/>) (#1009): an ammunition the catalogue's fit list
    /// of the weapon lacks may not (the game fires whatever sits there, with no check of its own); a weapon with no fit list, and an item that is no ammunition, are left alone. On a combination gun the slot's barrel decides too (#1680):
    /// an ammunition goes only in a slot its `allowedCombinationSlots` lists (shells 8 to 10, the rifle round 40 to 42); one with no list is not judged.</summary>
    bool Suits(long weapon, long item, long slot) => !IsAmmo(item)
        || (AmmoFor(weapon) is not { Length: > 0 } fit || fit.Contains(item))
           && !(infos.TryGetValue(weapon, out var w) && Py.Truthy(w["usesCombinationSlots"]) && ItemInfo(item)?["allowedCombinationSlots"] is JsonArray { Count: > 0 } barrel && !barrel.Any(b => Is(b, slot)));

    /// <summary>The account's ammunition stacks in an ammunition slot beside a weapon they do not fit (<see cref="Suits"/>), as (guid, ammunition, weapon, slot) by slot, each stack once (with two weapons in a weapon slot, one that refuses it is enough);
    /// inside the account's transaction.</summary>
    public List<(long Guid, long Ammo, long Weapon, long Slot)> Misfits(Db con) =>
        [.. con.Rows("SELECT a.guid, a.item_id, w.item_id, a.slot FROM items a JOIN items w ON w.account_id = $a AND w.slot = a.slot - IIF(a.slot < 40, 6, 38) WHERE a.account_id = $a AND a.slot IN (8, 9, 10, 40, 41, 42) ORDER BY a.slot, a.guid, w.guid")
            .Select(r => (Convert.ToInt64(r[0]), Convert.ToInt64(r[1]), Convert.ToInt64(r[2]), Convert.ToInt64(r[3]))).Where(m => !Suits(m.Item3, m.Item2, m.Item4)).GroupBy(m => m.Item1).Select(g => g.First())];

    /// <summary>Moves every ammunition stack of the account that sits beside a weapon or barrel it does not fit (<see cref="Misfits"/>, anywhere on the account, not only what the request moved) to the lodge (slot 0), whole, inside the account's transaction,
    /// after an inventory save or a heartbeat's item move (#1680). One console line per stack: account, slot and item id.</summary>
    // A running game shows the parked stack where it was until its next connect, so the same line can repeat.
    void ParkMisfits(Db con)
    {
        foreach (var m in Misfits(con))
        {
            con.Exec("UPDATE items SET slot = 0 WHERE account_id = $a AND guid = ?", m.Guid);
            Console.WriteLine($"ammunition parked in the lodge: account {con.Account} slot {m.Slot} item {m.Ammo}");
        }
    }

    /// <summary>Puts the equipped slots of the account in order (#1009), inside its transaction, and returns how many items it moved to the lodge (slot 0), each once. One weapon to a weapon slot (2 to 4): the one with the highest guid,
    /// the item the player got last (the two replies of a backup can each hold one); every ammunition stack in an ammunition slot (8 to 10) stays when it fits the weapon in the slot 6 below, or when that has no weapon, and
    /// only the stacks that do not fit it (<see cref="Misfits"/>) move. A moved item stays whole in the lodge.</summary>
    internal int SettleEquipped(Db con)
    {
        var rows = con.Rows("SELECT guid, item_id, slot FROM items WHERE account_id = $a AND slot IN (2, 3, 4, 8, 9, 10, 40, 41, 42) ORDER BY guid DESC")
            .Select(r => (Guid: Convert.ToInt64(r[0]), Item: Convert.ToInt64(r[1]), Slot: Convert.ToInt64(r[2]))).ToList();
        var moved = new List<long>();
        var weapons = new Dictionary<long, long>();  // weapon slot -> the item kept there
        foreach (var group in rows.Where(r => r.Slot <= 4).GroupBy(r => r.Slot))
        {
            weapons[group.Key] = group.First().Item;
            moved.AddRange(group.Skip(1).Select(r => r.Guid));
        }
        foreach (var group in rows.Where(r => r.Slot >= 8).GroupBy(r => r.Slot))
            if (weapons.TryGetValue(WeaponSlot(group.Key), out var weapon))
                moved.AddRange(group.Where(r => !Suits(weapon, r.Item, r.Slot)).Select(r => r.Guid));
        foreach (var guid in moved)
            con.Exec("UPDATE items SET slot = 0 WHERE account_id = $a AND guid = ?", guid);
        return moved.Count;
    }

    /// <summary>`admin ammo-fit` (#1009): one line per ammunition stack that sits in an equipped ammunition slot beside a weapon it does not fit (<see cref="Misfits"/>), for every account (or `only`); with `apply` each is
    /// moved to the lodge (slot 0), whole, one transaction per account. A second run finds none. Then a total line. Without `apply` nothing is written.</summary>
    public List<string> MoveMisfitAmmo(bool apply, long? only = null)
    {
        var (lines, total) = (new List<string>(), 0);
        foreach (var account in only is { } one ? [one] : Store.AccountIds())
        {
            using var con = Con(account);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            var misfits = Misfits(con);
            foreach (var (guid, ammo, weapon, slot) in misfits)
                lines.Add($"account {account} slot {slot}: weapon {weapon} ({ItemName(weapon)}), ammunition {ammo} ({ItemName(ammo)}) stack {guid}: {(apply ? "moved" : "would move")} to the lodge");
            total += misfits.Count;
            if (apply)
            {
                foreach (var m in misfits)
                    con.Exec("UPDATE items SET slot = 0 WHERE account_id = $a AND guid = ?", m.Guid);
                con.Commit();
            }
        }
        lines.Add($"{total} stack(s) {(apply ? "moved" : "to move")}{(apply ? "" : ": dry run, nothing written; add --apply to write")}");
        return lines;
    }

    /// <summary>`admin used-up-stacks` (#1802): one line per row with 0 units or fewer of an item <see cref="DropsWhenUsedUp"/> (a consumable, wherever it sits: lodge, backpack or an equipped slot), for every account (or `only`); with `apply`
    /// each is deleted, one transaction per account, and a second run finds none. Then a total line. Without `apply` nothing is written. A row with units, with null units, of an ammunition or of a free item is never listed.</summary>
    public List<string> DeleteUsedUpStacks(bool apply, long? only = null)
    {
        var (lines, total) = (new List<string>(), 0);
        foreach (var account in only is { } one ? [one] : Store.AccountIds())
        {
            using var con = Con(account);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            var rows = con.Rows("SELECT guid, item_id, slot FROM items WHERE account_id = $a AND units <= 0 ORDER BY guid")
                .Select(r => (Guid: Convert.ToInt64(r[0]), Item: Convert.ToInt64(r[1]), Slot: Convert.ToInt64(r[2]))).Where(r => DropsWhenUsedUp(r.Item)).ToList();
            foreach (var (guid, item, slot) in rows)
            {
                lines.Add($"account {account} slot {slot}: item {item} ({ItemName(item)}) stack {guid}: {(apply ? "deleted" : "would delete")}");
                if (apply)
                {
                    con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", guid);
                    con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);
                }
            }
            total += rows.Count;
            if (apply)
                con.Commit();
        }
        lines.Add($"{total} stack(s) {(apply ? "deleted" : "to delete")}{(apply ? "" : ": dry run, nothing written; add --apply to write")}");
        return lines;
    }

    /// <summary>A hunt the silence rule closed: at its last heartbeat, or at its start when it had none. A late heartbeat reopens such a hunt, however old (the account's latest one only).</summary>
    const string SilentClose = "(end_ts = last_seen OR last_seen IS NULL AND end_ts = start_ts)";

    /// <summary>How long after a game run's last stored sign its account stays out of <see cref="DeleteEmptyAmmo"/>: a chosen window for a run no hunt shows.</summary>
    const double RecentRunSeconds = 3600;

    /// <summary>How long after its last heartbeat a hunt closed for silence (<see cref="SilentClose"/>) keeps its account out of <see cref="DeleteEmptyAmmo"/>: a chosen limit for how long a game may sleep
    /// and still wake, as <c>Heartbeat</c> itself reopens such a hunt at any age.</summary>
    // Accepted risk: a game suspended over a week that wakes puts rounds back into a deleted box, or they are charged to the item that took the box's number.
    const int ReopenDays = 7;

    /// <summary>`admin empty-ammo` (#1746): the ammunition rows with 0 rounds that are a <see cref="SpareRow"/>, wherever they sit, for every account (or `only`): the rows <see cref="DropUsedUp"/> would delete at the
    /// account's next connect. An account is skipped and counted when its game may still hold those boxes and put rounds back into one: it has an open hunt, its latest hunt was closed for silence
    /// (<see cref="SilentClose"/>, last heard within <see cref="ReopenDays"/>), or it has a hunt started, heard or closed, or an event, in the last <see cref="RecentRunSeconds"/>. Its next connect removes the boxes. Without `apply` nothing is written. With it each account is one
    /// transaction, and one JSON line per row, `{account, guid, item, slot, metadata, units, purchase}` (its payment row, null without one), is written to <paramref name="undo"/> and flushed BEFORE the commit (the
    /// record <see cref="RestoreEmptyAmmo"/> undoes the step with); a second run finds none. The returned lines are those lines and then a total line `{rows, accounts, openHunts, items: [{item, name, rows}], applied}`
    /// (`openHunts`: the accounts skipped).</summary>
    // Many skips are no failure: a hunt is also closed for silence when the launcher sees the game exit or a new start replaces it; the next connect removes their boxes, no second stop needed.
    // Rows below 0 (an older version's; the game reads -1 as unlimited) are left: their next use sets 0 and a quantity-0 report then deletes a spare one.
    public List<string> DeleteEmptyAmmo(bool apply, long? only = null, TextWriter? undo = null)
    {
        if (apply && undo is null) throw new ArgumentException("--apply needs a file for the undo record", nameof(undo));
        var (lines, accounts, running, kinds) = (new List<string>(), 0, 0, new SortedDictionary<long, int>());
        foreach (var account in only is { } one ? [one] : Store.AccountIds())
        {
            using var con = Con(account);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            var rows = con.Rows($"SELECT guid, item_id, slot, metadata, units FROM items WHERE account_id = $a AND units = 0 AND {SpareRow} ORDER BY guid")
                .Where(r => IsAmmo((long)r[1])).ToList();
            if (rows.Count == 0)
                continue;
            // an open hunt, a latest hunt closed for silence that was last heard within <see cref="ReopenDays"/>, or a stored sign of a game run lately: a hunt's start, heartbeat or close, or the latest event.
            // Not `HuntAlive`: a hunt outlasts a stopped server
            if (con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND (end_ts IS NULL OR MAX(start_ts, COALESCE(last_seen, 0), end_ts) > ?1"
                           + " OR " + SilentClose + " AND COALESCE(last_seen, start_ts) > ?2 AND id = (SELECT MAX(id) FROM expeditions WHERE account_id = $a))"
                           + " UNION ALL SELECT 1 WHERE (SELECT ts FROM events WHERE account_id = $a ORDER BY id DESC LIMIT 1) > ?1", Clock() - RecentRunSeconds, Clock() - ReopenDays * 86400) is not null)
            {
                running++;
                continue;
            }
            var mine = rows.Select(r => new JsonObject
            {
                ["account"] = account, ["guid"] = (long)r[0], ["item"] = (long)r[1], ["slot"] = (long)r[2], ["metadata"] = Py.FromSql(r[3]), ["units"] = (long)r[4],
                ["purchase"] = con.Rows("SELECT item_id, currency, paid, ts, restored, payment FROM purchases WHERE account_id = $a AND guid = ?", r[0]).FirstOrDefault() is { } p
                    ? new JsonObject { ["item"] = (long)p[0], ["currency"] = (string)p[1], ["paid"] = (long)p[2], ["ts"] = (long)p[3], ["restored"] = (long)p[4], ["payment"] = p[5] as long? } : null,
            }.ToJsonString()).ToList();
            if (apply)
            {
                foreach (var line in mine)
                    undo!.WriteLine(line);
                undo!.Flush();  // the record is on its way to the disk before the rows change
                foreach (var r in rows)
                {
                    con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", r[0]);
                    con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", r[0]);
                }
                con.Commit();
            }
            lines.AddRange(mine);
            foreach (var r in rows)
                kinds[(long)r[1]] = kinds.GetValueOrDefault((long)r[1]) + 1;
            accounts++;
        }
        lines.Add(new JsonObject
        {
            ["rows"] = kinds.Values.Sum(), ["accounts"] = accounts, ["openHunts"] = running,
            ["items"] = new JsonArray([.. kinds.Select(k => (JsonNode?)new JsonObject { ["item"] = k.Key, ["name"] = ItemName(k.Key), ["rows"] = k.Value })]), ["applied"] = apply,
        }.ToJsonString());
        return lines;
    }

    /// <summary>`admin empty-ammo --restore <file>`: gives back what <see cref="DeleteEmptyAmmo"/> recorded, each row (and its payment) under its old guid. A row whose guid the account holds again, or whose account is gone,
    /// is skipped and counted, so a second run restores none. Without `apply` it only counts. One transaction per account. Returns `{restored, skipped, applied}` as one line.</summary>
    // To undo for real: restore with this version's image, then start the older server: this one deletes the rows again at the next connect. A number given to a new item meanwhile is skipped.
    public string RestoreEmptyAmmo(IEnumerable<string> undoLines, bool apply)
    {
        var (restored, skipped) = (0, 0);
        foreach (var group in undoLines.Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).GroupBy(o => (long)o["account"]!))
        {
            using var con = Con(group.Key);
            if (apply)
                con.Begin();
            else
                con.BeginRead();
            var known = con.Scalar("SELECT 1 FROM accounts WHERE id = $a") is not null;
            foreach (var o in group)
            {
                var guid = (long)o["guid"]!;
                if (!known || con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND guid = ?", guid) is not null) { skipped++; continue; }
                restored++;
                if (!apply)
                    continue;
                con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, ?, ?, ?)", guid, (long)o["item"]!, (long)o["slot"]!, (string?)o["metadata"], (long)o["units"]!);
                if (o["purchase"] is JsonObject p)
                    con.Exec("INSERT OR REPLACE INTO purchases (account_id, guid, item_id, currency, paid, ts, restored, payment) VALUES ($a, ?, ?, ?, ?, ?, ?, ?)",
                             guid, (long)p["item"]!, (string)p["currency"]!, (long)p["paid"]!, (long)p["ts"]!, (long)p["restored"]!, p["payment"] is { } n ? Py.L(n) : (long?)null);
            }
            if (apply)
                con.Commit();
        }
        return new JsonObject { ["restored"] = restored, ["skipped"] = skipped, ["applied"] = apply }.ToJsonString();
    }

    /// <summary>`admin empty-hunts` (#1861): every closed hunt that never had a heartbeat (`last_seen` null) and does not end at its start ends there now, with distance 0 and the `duration` and `distance` of its stored statistics 0 (any
    /// stats that exist, also one still flagged `open`: its `open` and `data` stay for the recount), so it counts 0 s (the hunt time of the statistics) like the ones <see cref="CloseStale"/> closes from now on. Nothing else is written: no
    /// other hunt, no hunterscore, wallet or referral row (its kills and pickups, if any, stay counted). One JSON line per hunt before the change, `{account, hunt, start, oldEnd, oldDistance, oldStatsDuration, oldStatsDistance}` with the
    /// times as stored: the record <see cref="RestoreEmptyHunts"/> undoes the step with. Without `apply` nothing is written and no write lock is taken; `apply` needs <paramref name="undo"/>, to which each account's lines are written
    /// and flushed inside its transaction BEFORE the commit, so a run that stops half way leaves the record of every account it changed (and, at worst, lines of one it did not: a restore skips a hunt that is not in the state the
    /// step makes). Each account is one transaction that reads its hunts again; a second run finds none. An open hunt is left to the timer. The returned lines are the same lines and then a total line `{hunts, accounts, hoursRemoved, applied}`.</summary>
    // No recount on purpose: the hunterscore counts kills and pickups, not hours, and referral hours already count such a hunt as 0.
    public List<string> EmptyNoHeartbeatHunts(bool apply, long? only = null, TextWriter? undo = null)
    {
        if (apply && undo is null) throw new ArgumentException("--apply needs a file for the undo record", nameof(undo));
        const string Find = "SELECT id, start_ts, end_ts, distance, json_extract(stats, '$.duration'), json_extract(stats, '$.distance') FROM expeditions WHERE account_id = $a AND end_ts IS NOT NULL AND last_seen IS NULL AND end_ts != start_ts ORDER BY id";
        var (lines, hunts, accounts, removed) = (new List<string>(), 0, 0, 0.0);
        foreach (var account in only is { } one ? [one] : Store.AccountIds())
        {
            using var con = Con(account);
            var rows = con.Rows(Find);
            if (rows.Count == 0)
                continue;
            if (apply)
                con.Begin();
            if (apply)
                rows = con.Rows(Find);
            var mine = rows.Select(r => new JsonObject
            {
                ["account"] = account, ["hunt"] = (long)r[0], ["start"] = Py.FromSql(r[1]), ["oldEnd"] = Py.FromSql(r[2]), ["oldDistance"] = Py.FromSql(r[3]),
                ["oldStatsDuration"] = Py.FromSql(r[4]), ["oldStatsDistance"] = Py.FromSql(r[5]),
            }.ToJsonString()).ToList();
            if (apply)
            {
                foreach (var line in mine)
                    undo!.WriteLine(line);
                undo!.Flush();  // the record is on its way to the disk before the rows change
                con.Exec("UPDATE expeditions SET end_ts = start_ts, distance = 0, stats = CASE WHEN stats IS NULL THEN NULL ELSE json_set(stats, '$.duration', 0, '$.distance', 0) END"
                         + " WHERE account_id = $a AND end_ts IS NOT NULL AND last_seen IS NULL AND end_ts != start_ts");
                con.Commit();
            }
            lines.AddRange(mine);
            removed += rows.Sum(r => Convert.ToDouble(r[2]) - Convert.ToDouble(r[1]));
            hunts += rows.Count;
            accounts++;
        }
        lines.Add(new JsonObject { ["hunts"] = hunts, ["accounts"] = accounts, ["hoursRemoved"] = Math.Round(removed / 3600, 1), ["applied"] = apply }.ToJsonString());
        return lines;
    }

    /// <summary>A number of an undo line as it was stored: a whole number stays an integer, null stays null.</summary>
    static object? Number(JsonNode? n) => n is null ? null : long.TryParse(n.ToJsonString(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var whole) ? (object)whole : n.AsValue().GetValue<double>();

    /// <summary>`admin empty-hunts --restore <file>`: gives back what <see cref="EmptyNoHeartbeatHunts"/> recorded. A hunt is restored only while it is still as the step left it (same account, id and start, no heartbeat, `end_ts = start_ts`,
    /// distance 0): one that reopened, got a heartbeat or closed another way since is skipped and counted. Without `apply` it only counts. One transaction per account; a second run restores none (the hunts are no longer empty).
    /// Returns `{restored, skipped, applied}` as one line.</summary>
    public string RestoreEmptyHunts(IEnumerable<string> undoLines, bool apply)
    {
        var (restored, skipped) = (0, 0);
        foreach (var group in undoLines.Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).GroupBy(o => (long)o["account"]!))
        {
            using var con = Con(group.Key);
            if (apply)
                con.Begin();
            else
                con.BeginRead();
            foreach (var o in group)
            {
                var (hunt, start) = ((long)o["hunt"]!, o["start"]!.AsValue().GetValue<double>());
                var matches = con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND id = ? AND start_ts = ? AND last_seen IS NULL AND end_ts = start_ts AND distance = 0", hunt, start) is not null;
                if (!matches) { skipped++; continue; }
                restored++;
                if (apply)
                {
                    con.Exec("UPDATE expeditions SET end_ts = ?1, distance = ?2, stats = CASE WHEN stats IS NULL OR ?3 IS NULL THEN NULL ELSE json_set(stats, '$.duration', ?3, '$.distance', ?4) END WHERE account_id = $a AND id = ?5",
                             Number(o["oldEnd"]), Number(o["oldDistance"]), Number(o["oldStatsDuration"]), Number(o["oldStatsDistance"]), hunt);
                }
            }
            if (apply)
                con.Commit();
        }
        return new JsonObject { ["restored"] = restored, ["skipped"] = skipped, ["applied"] = apply }.ToJsonString();
    }

    /// <summary>With unlimited ammunition, at a launch, inside its transaction: the account owns a full box of every ammunition that fits a weapon it owns (a weapon with none could not be equipped, and ammunition is not sold),
    /// as a row of its own that the connect that follows lists; only an ammunition the game has a definition for (the catalogue's or the install's ballistics, as a restore needs). An equipped weapon (slots 2 to 4) whose ammunition slot
    /// (the weapon's slot plus 6; a combination gun's second barrel too, the weapon's slot plus 38, #1680) is empty gets a copy of its first ammunition fitting that slot's barrel there, marked as a copy so the lodge keeps its own stack: a shot with an empty ammunition slot closes the game.
    /// Last, every ammunition the account owns has a stack in the lodge (slot 0), also when its only box is equipped: the page lists and copies only what the lodge holds. That stack is marked as a copy,
    /// so the next launch removes it once an older stack is back in the lodge (<see cref="RefillAmmo"/>).</summary>
    void ArmWeapons(Db con)
    {
        var rows = con.Rows("SELECT item_id, slot FROM items WHERE account_id = $a").Select(r => (Id: Convert.ToInt64(r[0]), Slot: Convert.ToInt64(r[1]))).ToList();
        var owned = rows.Select(r => r.Id).ToHashSet();
        foreach (var ammo in MissingAmmo(owned, owned))
        {
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', ?)", NextId(con, "items", "guid"), ammo, Box(ammo));
            owned.Add(ammo);
        }
        var filled = rows.Where(r => r.Slot is >= 8 and <= 10 or >= 40 and <= 42).Select(r => r.Slot).ToHashSet();
        foreach (var (weapon, slot) in rows.Where(r => r.Slot is >= 2 and <= 4 && IsWeapon(r.Id)))
            foreach (var ammoSlot in infos.TryGetValue(weapon, out var w) && Py.Truthy(w["usesCombinationSlots"]) ? new[] { slot + 6, slot + 38 } : [slot + 6])
                if (!filled.Contains(ammoSlot) && AmmoFor(weapon).Where(a => owned.Contains(a) && Suits(weapon, a, ammoSlot)).ToList() is [var ammo, ..] && Box(ammo) is { } box)
                    con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, ?, ?, ?)",
                             NextId(con, "items", "guid"), ammo, ammoSlot, Py.Dumps(new JsonObject { [CLONE] = "launch" }), box);
        foreach (var id in con.Rows("SELECT item_id FROM items WHERE account_id = $a AND slot <> ? GROUP BY item_id HAVING MAX(slot = 0) = 0", PLACED_SLOT).Select(r => Convert.ToInt64(r[0])).Where(IsAmmo).ToList())
            if (Box(id) is { } lodgeBox)
                con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, ?, ?)", NextId(con, "items", "guid"), id, Py.Dumps(new JsonObject { [CLONE] = "launch" }), lodgeBox);
    }

    bool IsWeapon(long id) => (items.GetValueOrDefault(id) ?? installItems.GetValueOrDefault(id)) is { } item && Is(G(item, "cat", null), WeaponCategory);

    /// <summary>The ammunitions that fit a weapon among <paramref name="weapons"/> and are not in <paramref name="owned"/>, those the game has a definition and a box size of: what unlimited ammunition
    /// gives for a weapon, at its grant (<see cref="Give"/>) and at a hunt's start (<see cref="ArmWeapons"/>).</summary>
    List<long> MissingAmmo(IEnumerable<long> weapons, HashSet<long> owned) =>
        [.. weapons.Where(IsWeapon).SelectMany(AmmoFor).Distinct().Where(a => !owned.Contains(a) && IsAmmo(a) && (infos.ContainsKey(a) || ballistics.ContainsKey(a)) && Box(a) is not null)];

    JsonObject HarvestPage(Db con, JsonObject e3, JsonObject spawn, JsonNode? expeditionId, JsonNode? reserveId, JsonNode? score, string? scoreType)
    {
        var page = HarvestPageOf(e3, spawn, expeditionId, reserveId, score, scoreType);
        if (ContentRecord(con, e3) is { } content) page[ContentKey] = content;
        return page;
    }

    /// <summary>The coat number a harvest is stored with: the spawn's, except where the game's own layer table reports a wrong one (#1952), which its base texture corrects: the Dall sheep's normal look (`dall_sheep_dif.dds`) is
    /// coat 0 and the look with no texture name 1 (the game swaps them); the wild boar's tset4 look is coat 3 (the game gives it tset2's 1). A sighting has no base texture and keeps the game's number; stored harvests are not migrated.</summary>
    // The Dall sheep direction is from the game's files, not checked in a game: check it first if coats look swapped. Sighting checks (hit ammunition, mission coats, challenges) read the game's number; no verdict differs today (0 and 1 are
    // in one list of the Halloween event), but an event list separating them would judge a credited multiplayer harvest differently at harvest time and later. A launcher patch of the game's coat rows, like the hare's (#1018), would fix sightings too.
    static JsonNode? CoatOf(JsonObject e3, JsonObject spawn) => (Py.IsNum(e3["extended_species"]) ? Py.L(e3["extended_species"]) : -1, e3["base_texture"] is JsonValue t && t.TryGetValue<string>(out var name) ? name.ToLowerInvariant() : null) switch
    {
        (41, "dall_sheep_dif.dds") => 0,
        (41, "") => 1,
        (10, "wild_boar_tset4_dif.dds") => 3,
        (59, "wolverine_tset0_dif.dds") => 0,
        (59, "wolverine_tset1_dif.dds") => 1,
        (59, "wolverine_tset2_dif.dds") => 2,
        (59, "wolverine_tset4_dif.dds") => 4,
        (59, "wolverine_tset12_dif.dds") => 12,
        (60, "mandarin_duck_male_body_dif.dds" or "mandarin_duck_female_body_dif.dds") => 0,
        (60, "mandarin_duck_male_tset3_dif.dds" or "mandarin_duck_female_tset3_dif.dds") => 2,
        (60, "mandarin_duck_male_tset16_dif.dds" or "mandarin_duck_female_tset16_dif.dds") => 16,
        _ => C(spawn["texture"]),
    };

    JsonObject HarvestPageOf(JsonObject e3, JsonObject spawn, JsonNode? expeditionId, JsonNode? reserveId, JsonNode? score, string? scoreType) => new()
    {
        // ponytail: source of `holed` unknown
        ["antlers_score_percentage"] = C(e3["antlers_score_percentage"]), ["antlers_seed"] = UsableAntlerSeed(e3["antlers_seed"]) ? C(e3["antlers_seed"]) : FallbackAntlerSeed,  // the kill and its event keep what the client sent
        ["base_texture"] = C(e3["base_texture"]), ["expedition_id"] = C(expeditionId),
        ["expedition_is_closed"] = false, ["fur_texture"] = C(e3["fur_texture"]), ["gender"] = C(spawn["gender"]),
        ["holed"] = 0, ["is_skull"] = false, ["reserve_id"] = C(reserveId), ["scale"] = C(e3["scale"]),
        ["score"] = Py.Truthy(score) ? C(score) : 0, ["score_type"] = string.IsNullOrEmpty(scoreType) ? "" : scoreType,
        ["species"] = C(e3["extended_species"]),
        ["species_define"] = C(Lookup(species, e3["extended_species"])?["define"]), ["taxidermized"] = false,
        ["texture_id"] = CoatOf(e3, spawn),
        ["timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
        ["weight"] = C(spawn["weight_grams"]),
    };

    /// <summary>A harvest page as the game reads it (<see cref="HarvestReply"/>, <see cref="TrophyRows"/>): a non-typical rack, stored with its variant (`species` 100 and up), is a page of
    /// its typical species and define, as the original sent it; the game has no model for the variant and leaves it out of the lodge editor. The variant stays in the kill's
    /// `extended_species`, which scoring, the hunterscore, missions and challenges read.</summary>
    JsonObject AsTypical(JsonObject page)
    {
        if (Py.IsNum(page["species"]) && Py.L(page["species"]) >= 100)
        {
            var typical = Mod100(page["species"]);
            page["species"] = typical;
            page["species_define"] = C(Lookup(species, (JsonNode)typical)?["define"]);
        }
        return page;
    }

    /// <summary>GET /game/user/harvest/&lt;kill_id&gt; body: this server's kill, else the harvest record a restore brought; null for an unknown kill.</summary>
    public byte[]? HarvestReply(long account, long killId)
    {
        using var con = Con(account);
        var row = con.Rows("SELECT body FROM harvests WHERE account_id = $a AND kill_id = ?", killId).FirstOrDefault();
        if (row is null)
        {
            // a restored harvest record is the player's file, sent as it is but for the seed (#1946)
            if (!Online || Restored(account, "trophies", "/game/user/harvest", killId.ToString()).FirstOrDefault() is not { } saved) return null;
            if (saved is JsonObject restored) FixAntlerSeed(restored);
            return Py.DumpBytes(saved);
        }
        var page = Parse(row[0]);
        page.Remove(ContentKey);  // the operator's record, not the game's page
        FixAntlerSeed(page);
        return Py.DumpBytes(AsTypical(page));
    }

    /// <summary>Public_user/expedition: the server expedition named by expedition_id (the latest without it) and its kills; else a hunt a restore saved (the newest without an id); else the base reply.</summary>
    public byte[] ExpeditionReply(long account, byte[] baseReply, byte[]? formBody = null)
    {
        var wanted = Form1(Py.ParseQs(formBody is null ? "" : Encoding.UTF8.GetString(formBody)), "expedition_id");
        long wantedId = 0;
        if (wanted != "" && !long.TryParse(wanted, out wantedId))
            return baseReply;
        object[] row;
        JsonArray kills;
        JsonNode? stats = null;
        List<(JsonObject Body, long Type, bool Antler, long Id, long Ts)> pickups;
        using (var con = Con(account))
        {
            con.Begin();
            var stale = CloseStale(con, Clock());
            con.Commit();
            if (stale)
                UpdateHunterscore(con, account);
            var found = con.Rows("SELECT id, reserve, location_id, start_ts, end_ts, first_event, distance, stats FROM expeditions"
                                 + " WHERE account_id = $a" + (wanted == "" ? "" : " AND id = ?") + " ORDER BY id DESC LIMIT 1",
                                 wanted == "" ? [] : [wantedId]).FirstOrDefault();
            if (found is null)
                return (wanted == "" ? PlayerRows.RestoredHunt(con, null) : PlayerRows.RestoredHunt(con, wantedId)) is { } saved ? Py.DumpBytes(LinkPhotos(con, account, saved)) : baseReply;
            row = found;
            var expeditionId = Py.FromSql(row[0]);
            var rows = con.Rows(
                "SELECT k.kill_id, k.individual, k.harvest, h.body FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                + " WHERE k.account_id = $a AND json_extract(h.body, '$.expedition_id') = ? ORDER BY k.kill_id DESC", expeditionId);
            var hits = new Dictionary<long, List<JsonObject>>();
            foreach (var r in rows)
                hits[(long)r[0]] = KillHits(con, Py.FromSql(r[1]), (string)r[2]);
            var userId = Account(account)["user_id"];
            kills = new JsonArray(rows.Select(r => (JsonNode?)KillEntry(userId, (long)r[0], Parse(r[2]), Parse(r[3]), hits[(long)r[0]], expeditionId, HarvestEvent(con, (string)r[2]), KillPhoto(con, account, r[1], (string)r[2], (long)r[0]))).ToArray());
            // an open hunt's are those of its events so far; expeditions from before first_event have no scope; a closed one's are stored at its close
            if (row[5] is not DBNull)
                stats = row[4] is DBNull ? HuntStatsOf(con, account, [row[0], row[3], row[4], row[5], row[6], long.MaxValue]) : row[7] is string s ? Parse(s) : null;
            (stats as JsonObject)?.Remove(CarcassesLeftOut);  // the server's own mark, not the game's
            pickups = Pickups(con, Py.FromSql(row[5]), con.Scalar("SELECT MIN(first_event) FROM expeditions WHERE account_id = $a AND id > ?", row[0]) is long u ? u : long.MaxValue);
        }
        var (x, y, z) = StartPosition(Py.FromSql(row[2]));
        // an open expedition's start_ts is fractional; a closed one's start_ts and end_ts are whole seconds
        var closed = row[4] is not DBNull;
        var expedition = new JsonObject
        {
            ["map"] = 0, ["z"] = Py.L(z), ["x"] = Py.L(x), ["y"] = Py.L(y),
            ["location_id"] = Py.FromSql(row[2]),
            ["end_ts"] = closed ? (long)Convert.ToDouble(row[4]) : null,
            ["start_ts"] = closed ? JsonValue.Create((long)Convert.ToDouble(row[3])) : Py.FromSql(row[3]),
            ["id"] = Py.FromSql(row[0]), ["reserve"] = Py.FromSql(row[1]),
        };
        // as the original servers list them: the site's formatAntlerCollectables reads `species`, `ts` and `type` (its first letter upper-cased)
        var antlers = new JsonArray(pickups.Where(p => p.Antler).Select(p => (JsonNode?)new JsonObject
        {
            ["id"] = p.Id, ["species"] = C(p.Body["species_id"]), ["score"] = C(p.Body["score"]) ?? 0,
            ["type"] = Py.Truthy(p.Body["double_antler"]) ? "double" : "single", ["ts"] = p.Ts,
        }).ToArray());
        return Py.DumpBytes(new JsonObject { ["stats"] = stats, ["antler_collectables"] = antlers, ["kills"] = kills, ["expedition"] = expedition });
    }

    /// <summary>GET &lt;web-host&gt;/user/&lt;handle&gt;/score/?id=&lt;kill_id&gt;: kill details HTML, or null for an unknown kill.</summary>
    public byte[]? ScorePageReply(long account, long killId)
    {
        if (LoadKill(account, killId) is not { } k)
            return null;
        var sheet = k.Features is not null ? Scoring.SheetHtml((int)Py.L(k.Sp), k.Define, k.SpeciesName, k.Features, k.Weight, k.Gender) : null;
        return Encoding.UTF8.GetBytes(ScorePage.Render(k.Kill, k.Handle, k.SpeciesName, k.Define.ToLowerInvariant(), k.ReserveName, items, ItemTexts, locale, textures, sheet, k.Carcass));
    }

    /// <summary>What a kill's score sheet (the page and the website's JSON) is made of: the page's `killData`, the owner's handle, the species' name and define, the reserve's name (and its web number, null without one),
    /// the species id, the antler features (null without), and the weight (grams) and gender of the spawn.</summary>
    sealed record KillSheet(JsonObject Kill, string Handle, string SpeciesName, string Define, string ReserveName, JsonNode? Sp, JsonNode? Features, JsonNode? Weight, JsonNode? Gender, long? ReserveId, bool Carcass);

    /// <summary>The kill of an account that has a harvest on this server; null for an unknown kill.</summary>
    KillSheet? LoadKill(long account, long killId)
    {
        object[] row;
        List<JsonObject> hits;
        JsonObject page, e7, e22;
        object[]? expedition;
        string? photo;
        HuntRule huntEvent;
        using (var con = Con(account))
        {
            var found = con.Rows("SELECT k.individual, k.harvest, h.body FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                                 + " WHERE k.account_id = $a AND k.kill_id = ?", killId).FirstOrDefault();
            if (found is null)
                return null;
            row = found;
            var individual = Py.FromSql(row[0]);
            var harvest = (string)row[1];
            (hits, page) = (KillHits(con, individual, harvest), Parse(row[2]));
            photo = KillPhoto(con, account, row[0], harvest, killId);
            (e7, e22) = KillEvents(con, individual, harvest);
            huntEvent = HarvestEvent(con, harvest);
            expedition = con.Rows("SELECT id, reserve, location_id, start_ts, end_ts FROM expeditions WHERE account_id = $a AND id = ?",
                                  page["expedition_id"]).FirstOrDefault();
        }
        var e3 = Parse(row[1]);
        var sp = G(e3, "extended_species", -1);
        var f = Features(e3, e7, e22);
        var owner = Account(account);
        var entry = KillEntry(owner["user_id"], killId, e3, page, hits, page["expedition_id"], huntEvent, photo);
        var carcass = Facts.IsCarcass(page);
        var handle = Py.Str(G(owner, "handle", ""));
        var last = hits.Count > 0 ? hits[^1] : e3;
        var (x, y, z) = StartPosition(expedition is null ? null : Py.FromSql(expedition[2]));
        var killInfo = (JsonObject)entry["kill"]!.DeepClone();
        // ponytail: ts (shot time) = confirmTs; events carry no time
        killInfo["ts"] = C(killInfo["confirmTs"]);
        killInfo["pos"] = new JsonObject { ["y"] = C(last["player_y"]), ["x"] = C(last["player_x"]), ["z"] = C(last["player_z"]) };
        var expeditions = new JsonArray();
        if (expedition is not null)
            expeditions.Add(new JsonObject
            {
                ["map"] = 0, ["user_id"] = C(entry["userId"]), ["singleplayer"] = 1,
                ["end_ts"] = expedition[4] is DBNull ? 0 : (long)Convert.ToDouble(expedition[4]),
                ["start_ts"] = (long)Convert.ToDouble(expedition[3]), ["y"] = Py.L(y), ["x"] = Py.L(x),
                ["z"] = Py.L(z), ["location_id"] = Py.FromSql(expedition[2]), ["id"] = Py.FromSql(expedition[0]),
                ["reserve"] = Py.FromSql(expedition[1]),
            });
        var kill = new JsonObject
        {
            ["hits"] = new JsonArray(hits.Select(h => (JsonNode?)new JsonObject
            {
                ["distance"] = Times10(G(h, "distance_cms", 0)), ["pose"] = C(h["pose"]), ["handle"] = handle,
                ["weapon_id"] = C(h["weapon_id"]), ["organ"] = C(G(h, "organ2", 0)),
                ["animal_effects"] = C(G(h, "animal_effects", new JsonArray())), ["player_z"] = C(h["player_z"]),
                ["hostname"] = handle.ToLowerInvariant(), ["ammo_id"] = C(h["ammunition_id"]), ["bodypart"] = C(G(h, "organ1", 0)), ["platform"] = 0,
                ["player_y"] = C(h["player_y"]), ["scope_id"] = C(h["scope_id"]), ["animal_state"] = C(G(h, "animal_state", 0)),
                ["shot_id"] = C(h["shot_id"]), ["animal_y"] = C(h["y"]), ["animal_x"] = C(h["x"]),
                ["player_x"] = C(h["player_x"]), ["animal_z"] = C(h["z"]),
            }).ToArray()),
            ["kill"] = killInfo,
            ["features"] = f is not null ? C(f) : new JsonObject(),
            ["weight"] = C(entry["weight"]),
            ["expedition"] = expeditions,
            ["gender"] = C(entry["gender"]), ["variant"] = C(sp), ["id"] = killId, ["texture"] = C(entry["texture"]),
            ["species"] = Mod100(sp),  // the original's: the typical species, the variant (a non-typical rack's 100 and up) apart
        };
        var define = Lookup(species, (JsonNode)Mod100(sp)) is { } s ? Py.Str(G(s, "define", "")) : "";
        var speciesName = (string?)entry["speciesName"] ?? "";
        var reserveKey = expedition is not null && TryKey(Py.FromSql(expedition[1]), out var rid) ? rid : (long?)null;
        var reserveName = reserveKey is { } rk && reserves.TryGetValue(rk, out var rn) ? rn ?? "" : "";
        return new(kill, handle, speciesName, define, reserveName, sp, f, G(e7, "weight_grams", 0), entry["gender"], reserveKey, carcass);
    }

    /// <summary>Expedition/list: the server expeditions (newest first), then the hunts a restore saved, paged by offset and limit.</summary>
    public byte[] ExpeditionListReply(long account, byte[] baseReply, byte[] formBody)
    {
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody));
        var (offset, limit) = (Form1(form, "offset"), Form1(form, "limit"));
        var skip = Py.IsDigit(offset) ? (int)Math.Min(long.Parse(offset), int.MaxValue) : 0;
        List<object[]> rows;
        List<int> counts;
        List<JsonNode?> restored;
        using (var con = Con(account))
        {
            con.Begin();
            var stale = CloseStale(con, Clock());
            con.Commit();
            if (stale)
                UpdateHunterscore(con, account);
            rows = con.Rows(
                "SELECT e.id, e.reserve, e.location_id, e.start_ts, e.end_ts, (SELECT COUNT(*) FROM harvests"
                + $" WHERE account_id = $a AND json_extract(body, '$.expedition_id') = e.id AND {Facts.NotCarcass("body")}), e.first_event,"
                + " (SELECT MIN(n.first_event) FROM expeditions n WHERE n.account_id = $a AND n.id > e.id)"
                + " FROM expeditions e WHERE e.account_id = $a ORDER BY e.id DESC");
            counts = rows.Select(r => Pickups(con, Py.FromSql(r[6]), r[7] is long u ? u : long.MaxValue).Count).ToList();
            restored = PlayerRows.RestoredHunts(con);
        }
        var reply = JsonNode.Parse(baseReply)!.AsObject();
        var ours = rows.Select((r, i) => (JsonNode?)new JsonObject
        {
            ["map"] = 0, ["kills"] = Py.FromSql(r[5]), ["singleplayer"] = 1,
            ["end_ts"] = r[4] is DBNull || Convert.ToDouble(r[4]) == 0 ? null : JsonValue.Create((long)Convert.ToDouble(r[4])),
            ["start_ts"] = (long)Convert.ToDouble(r[3]), ["collectables"] = counts[i], ["location_id"] = Py.FromSql(r[2]),
            ["id"] = Py.FromSql(r[0]), ["reserve"] = Py.FromSql(r[1]),
        }).ToList();
        if (restored.Count > 0)
        {
            // a restored account: the server hunts, then the saved ones as saved; `total` counts what the backup zip holds
            var all = ours.Concat(restored).ToList();
            var from = Math.Min(skip, all.Count);
            var count = Py.IsDigit(limit) ? (int)Math.Min(long.Parse(limit), all.Count - from) : all.Count - from;
            reply["expeditions"] = new JsonArray(all.Skip(from).Take(count).Select(C).ToArray());
            reply["total"] = all.Count;
            reply["has_more"] = from + count < all.Count;
            return Py.DumpBytes(reply);
        }
        var theirs = Py.Truthy(reply["expeditions"]) ? reply["expeditions"]!.AsArray().Select(C).ToList() : [];
        if (skip >= ours.Count && theirs.Count > 0)
        {
            // ponytail: the base reply is one empty page, so saved hunts at the join (or before it, with more server hunts than `limit`) are not
            // shown; `total` is the server hunts. An exact merge needs the whole saved list.
            var t = G(reply, "total", 0);
            reply["total"] = Py.IsInt(t) ? JsonValue.Create(Py.L(t) + ours.Count) : JsonValue.Create(Py.D(t) + ours.Count);
            return Py.DumpBytes(reply);
        }
        var take = Py.IsDigit(limit) ? (int)Math.Min(long.Parse(limit), int.MaxValue) : int.MaxValue;
        var shown = ours.Skip(skip).Take(take).Concat(theirs).ToList();  // the saved entries fill what the server hunts leave
        reply["expeditions"] = new JsonArray(shown.Take(take).ToArray());
        var total = G(reply, "total", 0);
        reply["total"] = Py.IsInt(total) ? JsonValue.Create(Py.L(total) + ours.Count) : JsonValue.Create(Py.D(total) + ours.Count);
        reply["has_more"] = (long)skip + take < ours.Count || shown.Count > take;  // the current build asks for this instead of `total`
        return Py.DumpBytes(reply);
    }

    /// <summary>One Public_user/expedition kill; <paramref name="huntEvent"/> is its hunt's (<see cref="HuntEvent"/>).</summary>
    JsonObject KillEntry(JsonNode? userId, long killId, JsonObject e3, JsonObject page, List<JsonObject> hits, JsonNode? expeditionId, HuntRule huntEvent, string? photo)
    {
        var confirm = DateTime.ParseExact((string)page["timestamp"]!, "yyyy-MM-dd'T'HH:mm:ss'Z'", null,
                                          DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        // The original showed 0 for a bird of the A/G species shot on the ground; the game sends a value all the same (#1108).
        var lastState = hits.LastOrDefault()?["animal_state"];
        // The game does not apply that rule, so it is applied as the page is made. Turkey and wood grouse are not in it, a kill with no recorded hit or state keeps the value, and missions still read the value sent.
        var groundBird = Py.IsNum(page["species"]) && Scoring.BIRDS_AG.Contains((int)Py.L(page["species"])) && Py.IsNum(lastState) && !Scoring.InFlying(lastState);
        return new JsonObject
        {
            ["hits"] = new JsonArray(hits.Select(h => (JsonNode?)new JsonObject
            {
                ["distance"] = Times10(G(h, "distance_cms", 0)), ["weapon_id"] = C(h["weapon_id"]),
                ["organ"] = C(h["organ2"]), ["ammo_id"] = C(h["ammunition_id"]),
            }).ToArray()),
            ["expeditionId"] = C(expeditionId),
            ["speciesName"] = BoardName(Py.IsNum(e3["extended_species"]) ? e3["extended_species"] : page["species"]),
            ["weight"] = C(page["weight"]), ["gender"] = C(page["gender"]),
            ["kill"] = new JsonObject
            {
                ["ethical"] = Ethical(page["species"], page["texture_id"], hits, huntEvent),
                ["trophy_integrity"] = Py.D(G(e3, "trophy_integrity", 0)) / 1000,
                ["score"] = Py.Truthy(page["score"]) ? C(page["score"]) : null,
                ["wound_time"] = Py.D(G(e3, "wound_time", 0)) / 1000,
                ["confirmTs"] = new DateTimeOffset(confirm).ToUnixTimeSeconds(),
                ["photo"] = photo, ["harvest_value"] = groundBird ? 0 : Py.D(G(e3, "harvest_value", 0)) / 1000,
                ["scoreType"] = Py.Truthy(page["score_type"]) ? C(page["score_type"]) : null,
            },
            ["userId"] = C(userId), ["species"] = C(page["species"]),
            ["texture"] = Facts.IsCarcass(page) ? 0 : C(page["texture_id"]), ["id"] = killId,  // a carcass's skin is no coat of the elk's
        };
    }

    string UploadUrl(long photoId, string part) =>
        $"{baseUrl}{UPLOAD_PATH}?uploadType=resumable&upload_id={photoId}" + (part != "" ? $"&part={part}" : "");

    /// <summary>POST of a photo to UploadUrl(): store it, reply like GCS (storage#object). A trophy shot this account took of another member's kill (`taker`, Heartbeat's event 4)
    /// is stored as that member's, in his folder. Each part (the picture or its thumbnail) is stored once and never replaced, so neither the owner nor the taker can change a picture afterwards.
    /// 404, the reply of an unknown id, also for a part already stored with other bytes (the same bytes again answer as the first upload did, whatever the volume's free space), a body that is not a JPEG of a game window's size at most (<see cref="PhotoFits"/>),
    /// a new part when the pictures are on the local disk and the data volume would be left with less than <see cref="ShotMinFreeBytes"/> free (with the room kept for pictures whose thumbnails came first), and past the account's daily uploads or bytes (<see cref="PhotoAdmit"/>; a refusal alerts through <see cref="Refused"/>, at most once an hour).
    /// A store that cannot write the part throws: the route answers a server error, nothing is linked and the upload is not counted.
    /// The thumbnail of a look-at-self picture (`photo_type` 9) becomes the account's avatar (<see cref="AdoptGamePicture"/>).</summary>
    public (int Status, byte[] Body) UploadReply(long account, string query, byte[] data)
    {
        var q = Py.ParseQs(query);
        var photoId = Form1(q, "upload_id");
        var part = q.TryGetValue("part", out var p) && p is ["thumb"] ? "thumb" : "";
        string? name = null;
        var owner = account;
        var capped = false;  // alerted once the transaction is done
        var id = 0L;
        Action? Admit(bool thumbnailFirst)
        {
            var undo = PhotoAdmit(account, id, data.Length, thumbnailFirst, out var over);
            capped = over;
            return undo;
        }
        if (Py.IsDigit(photoId) && PhotoFits(data))
        {
            id = long.Parse(photoId);
            object[]? taken;
            using (var con = Con(account))
                taken = con.Rows("SELECT account_id FROM photos WHERE id = ? AND taker = $a", id).FirstOrDefault();
            if (taken is not null)
                owner = (long)taken[0];
            // a restore writing the account's pictures, or a delete, holds the lock: this does not wait it out on a thread. The route asks again (GameApi): a 429 sent to the game at once could cost a picture taken in a hunt.
            // another upload's short hold is waited out
            var pictures = PhotoLock(owner);
            if (!TryLockPictures(owner, pictures))
                return (429, "{\"error\": {\"code\": 429, \"message\": \"Try again\"}}"u8.ToArray());
            try
            {
                using (var con = Con(owner))
                    name = SavePhoto(con, id, data, Admit, part);
                if (part == "thumb" && !string.IsNullOrEmpty(name) && owner == account)
                    AdoptGamePicture(account, id, data);  // a look-at-self picture's thumbnail is the player's avatar (#1782)
            }
            finally
            {
                Monitor.Exit(pictures);
            }
            if (part == "" && !string.IsNullOrEmpty(name))
            {
                if (!arrivals.Writer.TryWrite((owner, id, data)))  // recorded beside the serving (CheckPicturesAsync)
                    Interlocked.Increment(ref dropped);
                if (TrophyFeed is { } feed) QueueTrophySafely(owner, id, feed);  // #2053
            }
        }
        if (capped)
            Refused(account, $"{PhotoDayCaps.Uploads} photo uploads or {PhotoDayCaps.Bytes >> 20} MiB a day");
        if (string.IsNullOrEmpty(name))
            return (404, "{\"error\": {\"code\": 404, \"message\": \"No such upload\"}}"u8.ToArray());
        var md5 = Convert.ToBase64String(MD5.HashData(data));
        var now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        var path = $"{PHOTO_PREFIX}{owner.ToString(CultureInfo.InvariantCulture)}/{name}";
        return (200, Py.DumpBytes(new JsonObject
        {
            ["kind"] = "storage#object", ["id"] = path, ["name"] = name, ["bucket"] = "photos",
            ["selfLink"] = $"{baseUrl}{path}", ["mediaLink"] = $"{baseUrl}{path}",
            ["generation"] = "1", ["metageneration"] = "1", ["contentType"] = "image/jpeg", ["storageClass"] = "STANDARD",
            ["size"] = data.Length.ToString(), ["md5Hash"] = md5, ["timeCreated"] = now, ["updated"] = now,
        }));
    }

    /// <summary>Whether `data` can be a picture or thumbnail of the game: at most <see cref="PhotoMaxBytes"/>, a JPEG (<see cref="ShotJpeg.Size"/>) no wider or higher than a game window (<see cref="ShotJpeg.MaxWidth"/> x
    /// <see cref="ShotJpeg.MaxHeight"/>; the thumbnail's size is not known, so it has the same). A larger picture is never stored: the gallery, the kill pages and the game show the original, and every viewer would decode all of its pixels.</summary>
    static bool PhotoFits(byte[] data) =>
        data.Length <= PhotoMaxBytes && ShotJpeg.Size(data) is { Width: > 0 and <= ShotJpeg.MaxWidth, Height: > 0 and <= ShotJpeg.MaxHeight };

    /// <summary>GET &lt;PHOTO_PREFIX&gt;&lt;account id&gt;/&lt;name&gt; → the (account, name) to read, or null; the store is not asked. The URL names the account: a photo
    /// is a public picture, shown by its link without a token. Null as for a removed picture for a name the store refuses (<see cref="PhotoStores.ValidName"/>: a bad name is a 404 that reaches no store), and when that account is banned or locked (<see cref="Store.Hidden"/>),
    /// and for an in-game avatar picture (#1782) that is not the account's avatar now, unless `viewer` is the account itself, and for a name that starts with `card-` in any case (<see cref="CardPrefix"/>, #1962: the drawn copies are in a folder of their own that no stored name reaches, and the card link is the only way to one; a disk store opens names without regard to case, so the refusal is made without it).</summary>
    public (long Account, string Name)? PhotoRef(string path, long? viewer = null)
    {
        var rest = path.StartsWith(PHOTO_PREFIX, StringComparison.Ordinal) ? path[PHOTO_PREFIX.Length..] : path;
        var slash = rest.IndexOf('/');
        if (slash < 0 || !long.TryParse(rest[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out var account))
            return null;
        var name = rest[(slash + 1)..];
        return PhotoStores.ValidName(name) && !name.StartsWith(CardPrefix, StringComparison.OrdinalIgnoreCase) && !Store.Hidden(account) && (viewer == account || !GameAvatarName.IsMatch(name) || IsCurrentAvatar(account, name)) ? (account, name) : null;
    }

    /// <summary>The bytes of <see cref="PhotoRef"/>'s picture; null for a refused name, a hidden or not-current one and a picture that is not stored. A store that fails throws: a failing bucket is a server error, never a missing picture.
    /// `knownOnly` (the game's host, open to anyone): a name the account has none of (<see cref="PhotoKnown"/>) is null with no read, which a bucket would bill.</summary>
    public byte[]? PhotoBytes(string path, long? viewer = null, bool knownOnly = false) =>
        PhotoRef(path, viewer) is var (account, name) && (!knownOnly || PhotoKnown(account, name)) ? Photos.Read(account, name) : null;

    // ---- Python dict/str semantics on JSON values

    /// <summary>dict.get(k, default): the default only for a missing key, not for a JSON null.</summary>
    static JsonNode? G(JsonObject o, string k, JsonNode? d) => o.TryGetPropertyValue(k, out var v) ? v : d;

    static JsonNode? C(JsonNode? n) => n?.DeepClone();

    static JsonArray Arr(JsonNode? n) => n as JsonArray ?? new JsonArray();

    static JsonObject Parse(object text) => JsonNode.Parse((string)text)!.AsObject();

    /// <summary>n == v for a JSON number (or bool, as in Python).</summary>
    internal static bool Is(JsonNode? n, double v) => n is JsonValue && !Py.IsStr(n) && Py.D(n) == v;

    /// <summary>n * 10, int stays int; a product beyond a double (a hit distance a player sent) is 0, so it never stores a
    /// number the database cannot read back.</summary>
    static JsonNode Times10(JsonNode? n) => Py.IsInt(n) ? JsonValue.Create(Py.L(n) * 10) : double.IsFinite(Py.D(n) * 10) ? JsonValue.Create(Py.D(n) * 10) : 0;

    /// <summary>Python n % 100 (floor modulo).</summary>
    static long Mod100(JsonNode? n) => ((Py.L(n) % 100) + 100) % 100;

    static void Inc(JsonObject o, string k) => o[k] = Py.L(o[k]) + 1;

    static JsonObject SetDefault(JsonObject o, string k, Func<JsonObject> make)
    {
        if (o[k] is JsonObject v)
            return v;
        var made = make();
        o[k] = made;
        return made;
    }

    /// <summary>An int-valued JSON number as a dict key (Python finds key 1 for 1 and 1.0); false outside the 64-bit range.</summary>
    static bool TryKey(JsonNode? n, out long k)
    {
        k = 0;
        if (!Py.IsNum(n) || Py.D(n) is var d && (d != Math.Floor(d) || d <= -9.223372036854775808E18 || d >= 9.223372036854775808E18))
            return false;
        k = Py.L(n);
        return true;
    }

    static T? Lookup<T>(Dictionary<long, T> d, JsonNode? k) where T : class? => TryKey(k, out var l) && d.TryGetValue(l, out var v) ? v : null;

    /// <summary>(form.get(k) or [""])[0]</summary>
    static string Form1(OrderedDictionary<string, List<string>> form, string k) =>
        form.TryGetValue(k, out var v) && v.Count > 0 ? v[0] : "";

    /// <summary>urlsplit(url).scheme, .netloc</summary>
    static (string Scheme, string Netloc) SchemeNetloc(string url)
    {
        var scheme = "";
        var i = url.IndexOf(':');
        if (i > 0 && char.IsAsciiLetter(url[0]) && url[..i].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
        {
            scheme = url[..i].ToLowerInvariant();
            url = url[(i + 1)..];
        }
        if (!url.StartsWith("//", StringComparison.Ordinal))
            return (scheme, "");
        var end = url.IndexOfAny(['/', '?', '#'], 2);
        return (scheme, end < 0 ? url[2..] : url[2..end]);
    }
}
