// Loadouts (community server): the rows a restore or a purchase made, the page's save of one, and the one a launch applies to the account's item slots.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The store item "Inventory Loadout": every unit an account owns is one loadout, so a delivery adds a default loadout per unit.
    /// A placed item is no part of a loadout (<see cref="PLACED_SLOT"/>); weapons are the catalogue's category 1 and ammunition its category 3.</summary>
    internal const long LoadoutItem = 811;
    const long AmmoCategory = 3;
    internal const long WeaponCategory = 1;
    const int MinName = 2, MaxName = 50, MaxColor = 11, MaxItems = 200;  // the limits of the page's rename box, its 12 colours, and a loadout's items

    /// <summary>A weapon goes only into the lodge (slot 0) and the slots of its own list (the catalogue's `inventory.slots`, the game's `allowedSlots`). Any other item, an item the catalogue lacks and a weapon without a list, or with an empty one (no weapon of the catalogue has that), go anywhere.</summary>
    internal bool SlotFits(long itemId, long slot) =>
        slot == 0 || items.GetValueOrDefault(itemId) is not { } item || !Is(G(item, "cat", null), WeaponCategory)
        || (item["inventory"] as JsonObject)?["slots"] is not JsonArray { Count: > 0 } slots || slots.Any(s => Is(s, slot));

    static JsonObject Loadout(long id, string name, JsonNode? color, JsonNode items) => new() { ["name"] = name, ["color"] = color, ["items"] = items, ["id"] = id };

    static bool IntOf(JsonNode? v, out long l)
    {
        l = 0;
        return v is JsonValue j && j.TryGetValue<long>(out l);
    }

    static long Int(JsonNode? v, string field, long min, long max = long.MaxValue) => IntOf(v, out var l) && l >= min && l <= max ? l : throw new FormatException(field);

    /// <summary>A slot a loadout may name: a whole number from 1, never the placed items' slot.</summary>
    static long Slot(JsonNode? v) => Int(v, "slot", 1) is var slot && slot != PLACED_SLOT ? slot : throw new FormatException("slot");

    static readonly string[] LoadoutGroups = ["weapons", "scopes", "ammunition", "gear", "backpack", "dog", "clothing"];

    /// <summary>The slot group of the save's log line (the dog's slot 29 and the dog backpack's 32 are both "dog"); -1 for a slot no group names.</summary>
    static int LoadoutGroup(long slot) => slot switch
    {
        >= 2 and <= 4 => 0,
        >= 5 and <= 7 => 1,
        >= 8 and <= 10 => 2,
        >= 11 and <= 17 => 3,
        1 or (>= 35 and <= 39) => 4,
        29 or 32 => 5,
        >= 18 and <= 22 => 6,
        _ => -1,
    };

    /// <summary>`GET /game/user/loadout`: the account's loadouts, ascending by id.</summary>
    public byte[] LoadoutsReply(long account)
    {
        using var con = Con(account);
        return Py.DumpBytes(new JsonArray(con.Rows("SELECT id, name, color, entries FROM loadouts WHERE account_id = $a ORDER BY id")
            .Select(r => (JsonNode?)Loadout((long)r[0], (string)r[1], Py.FromSql(r[2]), JsonNode.Parse((string)r[3]) as JsonArray ?? [])).ToArray()));
    }

    /// <summary>One entry of a save as stored: a slot of 1 or more (never the placed items' slot), an `item_id` of 0 or more (item 0, the wind indicator, is every account's own and the
    /// original page saved it: #1105) and an `item_guid` absent, null or 1 or more. Anything else throws a FormatException naming the field.</summary>
    static JsonObject Entry(JsonNode? entry) => entry is JsonObject e
        ? new() { ["slot_id"] = Slot(e["slot_id"]), ["item_id"] = Int(e["item_id"], "item_id", 0), ["item_guid"] = e["item_guid"] is null ? null : Int(e["item_guid"], "item_guid", 1) }
        : throw new FormatException("item");

    /// <summary>`PUT loadout/<id>` `{name, color, items}`: replaces all three of the account's loadout; the inventory is not touched. 200 with the saved loadout;
    /// 400 for a body that is not as sent (a name of 2 to 50 characters, a color 0 to 11, a list of at most MaxItems items); 404 for a loadout the account has not. An entry that is
    /// no usable item (see <see cref="Entry"/>), and a weapon in a slot it does not fit (<see cref="SlotFits"/>), is left out and the rest is saved, as one bad entry must not lose the whole kit. One log line per save: its outcome (a 400 names the
    /// field that failed), how many entries each slot group has and the entries left out with their field and slot (#1105).</summary>
    public (int Status, byte[] Body) SaveLoadout(long account, long id, byte[] body)
    {
        string name;
        long color;
        var items = new JsonArray();
        JsonArray? list = null;
        List<string> skipped = [];
        (int Status, byte[] Body) Done(int status, string? refusal = null)
        {
            var groups = new int[LoadoutGroups.Length];
            foreach (var s in (list ?? []).OfType<JsonObject>())
                if (IntOf(s["slot_id"], out var slot) && LoadoutGroup(slot) is var g and >= 0) groups[g]++;
            // The only trace of a failed save: the in-game page shows no result, and on the web API host a refusal is HTTP 200 with an `errorCode` in the body, so the request log cannot tell it from a success.
            Console.WriteLine($"loadout save: account {account} loadout {id} {(status == 400 ? $"400 {refusal}" : $"{status}")} entries {list?.Count ?? 0} "
                              + $"({string.Join(", ", LoadoutGroups.Select((label, i) => $"{label} {groups[i]}"))})"
                              + (skipped.Count > 0 ? $" skipped {skipped.Count} ({string.Join(", ", skipped)})" : ""));
            return (status, []);
        }
        try
        {
            if (JsonNode.Parse(body) is not JsonObject sent) return Done(400, "body");
            list = sent["items"] as JsonArray;
            name = sent["name"] is JsonValue n && n.TryGetValue<string>(out var text) && text.Length is >= MinName and <= MaxName ? text : throw new FormatException("name");
            color = Int(sent["color"], "colour", 0, MaxColor);
            if (list is null || list.Count > MaxItems) return Done(400, "items count");
            foreach (var entry in list)
                try
                {
                    var usable = Entry(entry);
                    if (!SlotFits((long)usable["item_id"]!, (long)usable["slot_id"]!))
                        throw new FormatException("slot");
                    items.Add(usable);
                }
                catch (FormatException e)
                {
                    skipped.Add(entry is JsonObject o && IntOf(o["slot_id"], out var slot) ? $"slot {slot}: {e.Message}" : e.Message);
                }
        }
        catch (JsonException)
        {
            return Done(400, "body");
        }
        catch (FormatException e)
        {
            return Done(400, e.Message);
        }
        using var con = Con(account);
        if (con.Exec("UPDATE loadouts SET name = ?, color = ?, entries = ? WHERE account_id = $a AND id = ?", name, color, Py.Dumps(items), id) == 0)
            return Done(404);
        Done(200);
        return (200, Py.DumpBytes(Loadout(id, name, color, items)));
    }

    /// <summary>One default loadout (`<handle>'s Loadout #<n>`, color 0, no items) for a unit of <see cref="LoadoutItem"/> delivered; inside the caller's transaction.</summary>
    static void AddLoadout(Db con)
    {
        var handle = con.Scalar("SELECT handle FROM accounts WHERE id = $a");
        var n = (long)con.Scalar("SELECT COUNT(*) FROM loadouts WHERE account_id = $a")! + 1;
        con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, ?, 0, '[]')", $"{handle}'s Loadout #{n}");
    }

    /// <summary>The account's saved loadouts, as a restore compares and puts them back (<see cref="PutBackLoadouts"/>).</summary>
    internal static List<(string Name, long Color, string Entries)> SavedLoadouts(Db con) =>
        [.. con.Rows("SELECT name, color, json(entries) FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => ((string)r[0], (long)r[1], (string)r[2]))];

    /// <summary>For each unit of <see cref="LoadoutItem"/> the account keeps beyond the zip's <paramref name="inZip"/>, one of its saved loadouts that the restored ones lack comes back, filled ones before empty ones, then the newest
    /// (a unit's loadout is made when it is delivered). Equal loadouts count one each. An edited loadout the zip holds in its old form is not one the account keeps a unit for.</summary>
    internal static void PutBackLoadouts(Db con, List<(string Name, long Color, string Entries)> own, int inZip)
    {
        var extra = (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = ?", LoadoutItem)! - inZip;
        if (extra <= 0) return;
        var lacked = own.ToList();
        foreach (var restored in SavedLoadouts(con))
            lacked.Remove(restored);
        foreach (var (name, color, entries) in lacked.OrderBy(l => l.Entries != "[]").TakeLast((int)extra))
            con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, ?, ?, ?)", name, color, entries);
    }

    /// <summary>Every unit of <see cref="LoadoutItem"/> the account owns is one loadout: adds an empty default one (<see cref="AddLoadout"/>) for each unit that has none, inside the caller's transaction; returns how many.
    /// The loadouts the account has (saved, restored, filled or empty) are never changed, and an account with more loadouts than units keeps them all (#1402: a profile restored from public data brings the item and no loadout).</summary>
    internal static long AddMissingLoadouts(Db con)
    {
        var missing = (long)con.Scalar("SELECT (SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = ?) - (SELECT COUNT(*) FROM loadouts WHERE account_id = $a)", LoadoutItem)!;
        for (var i = 0L; i < missing; i++)
            AddLoadout(con);
        return Math.Max(missing, 0);
    }

    /// <summary>The launch's `loadout_id`, inside the launch's transaction: the account's loadout of that id sets the item slots as the page does when it is clicked.
    /// Every owned item goes to slot 0 (a placed one stays), then each entry in order takes the owned row of its `item_guid`, else the first row of its `item_id` still in
    /// slot 0, and gives it the entry's slot; an entry with no such row is skipped. Without unlimited ammunition, an ammunition box with no rounds, or a named one that no longer exists, gives way to the oldest box of its item with rounds in slot 0 (#2344). While unlimited ammunition is on (<see cref="UnlimitedAmmo"/>, or the connect template has it), an ammunition entry with no
    /// free row clones a row the account owns of it. An entry that puts a weapon in a slot it does not fit (<see cref="SlotFits"/>) is skipped. An ammunition entry for the ammunition slot (8 to 10, or 40 to 42 on a combination gun) of a weapon the loadout puts in the slot below that it does not fit (<see cref="Suits"/>, the slot's barrel included, #1680) is skipped (#1009).
    /// 0, a loadout of another account or none: nothing changes and the answer is null, else the loadout's id.
    /// The slots set stay after the hunt (they are the equipment last saved); a tutorial start puts no loadout on.</summary>
    long? ApplyLoadout(Db con, string loadoutId)
    {
        if (!long.TryParse(loadoutId, out var id) || con.Scalar("SELECT entries FROM loadouts WHERE account_id = $a AND id = ?", id) is not string list)
            return null;
        con.Exec("UPDATE items SET slot = 0 WHERE account_id = $a AND slot <> ?", PLACED_SLOT);
        var unlimited = UnlimitedService;
        var entries = (JsonNode.Parse(list) as JsonArray ?? []).OfType<JsonObject>().ToList();
        bool Matters(long item) => !unlimited && IsAmmo(item);  // free ammunition too: the refill after this only tops up its total
        // the order among the entries of one kind: those that name a row, then those that name an empty box, then those that name none, then those that name a vanished box.
        // So no entry takes a box another one names, and a stale one takes only what is left
        int Rank(JsonObject e)
        {
            if (!IntOf(e["item_guid"], out var box)) return 2;
            if (!IntOf(e["item_id"], out var item) || !Matters(item)) return 0;
            var row = con.Rows("SELECT units FROM items WHERE account_id = $a AND guid = ? AND item_id = ?", box, item).FirstOrDefault();
            return row is null ? 3 : row[0] is long left && left <= 0 ? 1 : 0;
        }
        // the weapons go first, so an ammunition entry is judged against the weapon really placed in its slot (an entry for a weapon the account lacks places none), whatever the order of the entries
        foreach (var e in entries.OrderBy(e => IntOf(e["slot_id"], out var s) && s is >= 2 and <= 4 ? 0 : 1).ThenBy(Rank))
        {
            if (!IntOf(e["slot_id"], out var slot) || !IntOf(e["item_id"], out var itemId) || slot < 1 || slot == PLACED_SLOT || !SlotFits(itemId, slot)) continue;
            if (slot is >= 8 and <= 10 or >= 40 and <= 42 && con.Scalar("SELECT item_id FROM items WHERE account_id = $a AND slot = ? ORDER BY guid DESC LIMIT 1", WeaponSlot(slot)) is long weapon && !Suits(weapon, itemId, slot)) continue;
            long? guid = IntOf(e["item_guid"], out var g) ? g : null;
            // a consumable's used-up row (#1802) is deleted anyway: the oldest row with units is taken. Any other item keeps the oldest row, 0 units or not: the launch refills the oldest free item after this (RefillFreeItems), so a bought copy must not take its place
            var spent = new Lazy<bool>(() => DropsWhenUsedUp(itemId));  // asked only for a row at 0 or below
            var found = con.Rows("SELECT guid, units FROM items WHERE account_id = $a AND slot = 0 AND item_id = ?1 AND (?2 IS NULL OR guid = ?2) ORDER BY guid", itemId, guid)
                .FirstOrDefault(r => !(r[1] is long u && u <= 0 && spent.Value));
            var chosen = found?[0] as long?;
            // an empty box, or a named one that is gone (not one that only sits in another slot), gives way to a box with rounds
            if (Matters(itemId) && (found is null ? guid is not null && con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND guid = ? AND item_id = ?", guid, itemId) is null : found[1] is long left && left <= 0))
                chosen = con.Scalar("SELECT guid FROM items WHERE account_id = $a AND slot = 0 AND item_id = ? AND (units IS NULL OR units > 0) ORDER BY guid LIMIT 1", itemId) as long? ?? chosen;
            if (chosen is { } free)
                con.Exec("UPDATE items SET slot = ? WHERE account_id = $a AND guid = ?", slot, free);
            else if (unlimited && items.TryGetValue(itemId, out var definition) && Is(G(definition, "cat", null), AmmoCategory)
                     && con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND item_id = ?", itemId) is not null)
                con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, ?, '{}', ?)",
                         NextId(con, "items", "guid"), itemId, slot, Box(itemId));
        }
        // a box with rounds never stays in the backpack while an ammunition slot holds an empty one of its item, whatever order the entries are in: the two change places
        foreach (var empty in con.Rows("SELECT guid, item_id, slot FROM items WHERE account_id = $a AND slot IN (8, 9, 10, 40, 41, 42) AND units <= 0"))
            if (Matters((long)empty[1])
                && con.Rows("SELECT guid, slot FROM items WHERE account_id = $a AND item_id = ? AND slot NOT IN (0, ?, 8, 9, 10, 40, 41, 42) AND (units IS NULL OR units > 0) ORDER BY guid LIMIT 1", empty[1], PLACED_SLOT)
                       .FirstOrDefault() is { } full)
            {
                con.Exec("UPDATE items SET slot = ? WHERE account_id = $a AND guid = ?", empty[2], full[0]);
                con.Exec("UPDATE items SET slot = ? WHERE account_id = $a AND guid = ?", full[1], empty[0]);
            }
        return id;
    }
}
