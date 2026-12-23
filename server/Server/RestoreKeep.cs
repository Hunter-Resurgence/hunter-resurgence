// What a restore keeps of the store purchases made here (#1473, docs/server/restore.md#what-a-restore-keeps) and the repair of the restores made before it (`admin restore-repair`).
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The summary of the wallet row that gives a price back after a restore: this text and the item's name.</summary>
    public const string REFUNDED = "Refunded after a restore: ";

    /// <summary>The lodge item a lodge row names (`lodge_type_id`: a number, or text holding one); null when it names none.</summary>
    internal static long? LodgeTypeOf(JsonNode? node) =>
        node?["lodge_type_id"] is { } t ? Py.IsNum(t) ? Py.L(t) : Py.IsStr(t) && long.TryParse((string)t!, out var n) ? n : null : null;

    /// <summary>One copy of an item the account bought in the store here (a `purchases` row that is not `restored`) and still holds, as it was stored. Currency null (and nothing paid): not a purchase but a copy won or given here
    /// (<see cref="RewardCopies"/>), which gets no `purchases` row.</summary>
    internal sealed record Bought(long Guid, long ItemId, string Metadata, object Units, string? Currency, long Paid, long Ts);

    /// <summary>What a restore is about to wipe and puts back: the copies bought here, oldest first, then for an archive claim those won or given here (<see cref="RewardCopies"/>), and the rows of the lodges the server made
    /// (ids from <see cref="ServerLodgeBase"/>) when one of the copies is a lodge item.</summary>
    internal sealed record BoughtHere(List<Bought> Copies, List<(string Source, string Id, string Node)> Lodges);

    /// <summary>The copies the account bought here, and with `rewards` the copies of what it won or was given here (<see cref="RewardCopies"/>), or null when it has none. Read before <see cref="PlayerRows.ClearModel"/>, inside the restore's transaction.</summary>
    internal BoughtHere? BoughtBefore(Db con, bool rewards = false)
    {
        List<Bought> copies = [.. con.Rows("SELECT i.guid, i.item_id, i.metadata, i.units, p.currency, p.paid, p.ts FROM items i JOIN purchases p ON p.guid = i.guid AND p.item_id = i.item_id"
                                           + " WHERE i.account_id = $a AND p.account_id = $a AND p.restored = 0 ORDER BY i.guid")
            .Select(r => new Bought((long)r[0], (long)r[1], (string)r[2], r[3], (string)r[4], (long)r[5], (long)r[6]))];
        if (rewards) copies.AddRange(RewardCopies(con));  // after the bought ones: over an item's limit a purchase is kept first
        if (copies.Count == 0) return null;
        return new(copies, copies.Any(c => facts.LodgeOfItem(c.ItemId) is not null)
            ? [.. LodgeRows(con).Where(r => ExactId(r.Id) >= ServerLodgeBase).Select(r => (r.Source, r.Id, r.Node))] : []);
    }

    /// <summary>What a lodge holds that the player did, over both its rows: the trophies and weapons in its slots (the row that holds more), and one more for a name other than its type's.
    /// The weapons of a gun rack the account sold count too: they are kept, and the game shows them again once it owns the rack.</summary>
    static int LodgeUse(List<JsonObject> rows, string typeName) =>
        rows.Max(row => Held(key => row[key]).Count())
        + (rows.Any(row => Py.IsStr(row["name"]) && (string)row["name"]! != typeName) ? 1 : 0);

    /// <summary>What is left for the lodges once the copies are put back (<see cref="KeepLodges"/>, after the restore's lodges and trophies): the rows of <see cref="BoughtHere.Lodges"/>, what became of each copy's old guid (its new guid,
    /// or null when the copy was not kept), and for each lodge item how many copies were put back, with its type's name.</summary>
    internal sealed record KeptLodges(List<(string Source, string Id, string Node)> Rows, Dictionary<long, long?> Guids, Dictionary<long, (int Copies, string Name)> Types);

    /// <summary>The copies of <paramref name="held"/> (bought here, and for an archive claim won or given here) are put back next to the restored items, inside the restore's transaction, after the restored items and the wallet are written (<see cref="Restorer"/>). In their order, a copy is kept (slot 0, a
    /// stack's units as they were, a new guid) unless it would put the account over its item's limit (<see cref="OverOwnLimit"/>; never an ammunition, a license or a fuel: <see cref="Unlimited"/>), or is a lodge item of a type the restore brings
    /// a lodge of (<paramref name="restoredLodgeTypes"/>). Such a copy is refunded (its price paid back in the currency paid, a wallet row naming the item) only when the restore keeps the account's wallet (<paramref name="refund"/>: a claim,
    /// a public zip); a restore that replaces the wallet with the zip's drops it with no refund, as the money of the wallet it replaces is lost too. Which lodges stay with the copies of a lodge item is decided later (<see cref="KeepLodges"/>).</summary>
    internal KeptLodges KeepBought(Db con, BoughtHere held, IEnumerable<long?> restoredLodgeTypes, bool refund, List<string> lines)
    {
        var restored = restoredLodgeTypes.OfType<long>().ToHashSet();
        var (kept, dropped, rewards, em, gm) = (0, 0, 0, 0L, 0L);
        var result = new KeptLodges(held.Lodges, [], []);
        foreach (var g in held.Copies.GroupBy(c => c.ItemId).OrderBy(g => g.Key))
        {
            var (lodge, put) = (facts.LodgeOfItem(g.Key), 0);
            foreach (var c in g)
            {
                if (lodge is not null && restored.Contains(c.ItemId) || !Unlimited(c.ItemId) && OverOwnLimit(con, c.ItemId, 1))
                {
                    if (c.Currency is not null) dropped++;
                    result.Guids[c.Guid] = null;
                    if (refund && c is { Currency: { } money, Paid: > 0 } && AddCurrency(con, money, c.Paid, REFUNDED + ItemName(c.ItemId), [c.ItemId]) is not null)
                        (em, gm) = money == "em" ? (em + c.Paid, gm) : (em, gm + c.Paid);
                    continue;
                }
                var metadata = JsonNode.Parse(c.Metadata) as JsonObject ?? [];
                foreach (var key in new[] { POSITION, DIRECTION, RESERVE, CLONE })  // the restored placements win: a copy comes back to the lodge
                    metadata.Remove(key);
                var guid = NextId(con, "items", "guid");
                PlayerRows.AddItem(con, guid, c.ItemId, 0, c.Units is DBNull ? null : c.Units, metadata);  // the units as stored (a whole number or a fraction)
                if (c.Currency is { } currency)
                {
                    kept++;
                    PlayerRows.MarkBought(con, guid, c.ItemId, currency, c.Paid, c.Ts);
                }
                else rewards++;
                result.Guids[c.Guid] = guid;
                put++;
            }
            if (lodge is { } type) result.Types[g.Key] = (put, type.Name);
        }
        lines.Add($"bought here, put back: {kept} kept, {dropped} {(refund ? $"refunded ({em} em, {gm} gm)" : "dropped, not refunded (the zip's wallet replaced the account's)")}");
        if (rewards > 0) lines.Add($"items won or given here, put back: {rewards}");
        return result;
    }

    /// <summary>The server-made lodges come back, after the restore's own lodges, items and trophies are written. First every slot that no longer holds anything of the account is emptied. A rack slot (`weapon_id`) that
    /// named the old guid of a kept copy names its new guid, one that named a dropped copy is empty, and one that names neither a guid of a copy kept here nor an item id the account owns is empty too (so it never points at a restored copy that
    /// happens to share the old guid). An animal slot keeps its trophy only when the account still has it (a trophy row or a harvest) and no restored lodge mounts it.
    /// Then, of each lodge item's type, as many lodges are written as copies of it were put back, both rows under the id they had: the most used by what stays in them (<see cref="LodgeUse"/>), then the newest. No lodge is tied to one copy:
    /// the lodges of a type are all alike but for what the player did with them. The others are dropped: their ids are retired (`restore_keep`) and the trophies mounted in them are the account's again, unmounted (a harvest made here is a
    /// trophy by its own row, the lodge's slots were all that held it). A restored lodge is never touched.</summary>
    internal void KeepLodges(Db con, KeptLodges kept)
    {
        if (kept.Rows.Count == 0) return;
        var items = con.Rows("SELECT DISTINCT item_id FROM items WHERE account_id = $a").Select(r => (long)r[0]).ToHashSet();
        var trophies = con.Rows("SELECT id FROM trophies WHERE account_id = $a").Select(r => (string)r[0])
            .Concat(con.Rows("SELECT CAST(kill_id AS TEXT) FROM harvests WHERE account_id = $a").Select(r => (string)r[0])).ToHashSet();
        var mounted = con.Rows("SELECT node FROM lodges WHERE account_id = $a AND source IN (?, ?)", LodgeList, LodgeOne)
            .SelectMany(r => (JsonNode.Parse((string)r[0])?["animal_slots"] as JsonArray ?? []).OfType<JsonObject>())
            .Select(s => TrophyId(s["trophy_id"])).OfType<JsonNode>().Select(Py.Str).ToHashSet();
        var lodges = kept.Rows.Select(r => (r.Source, r.Id, Node: (JsonNode.Parse(r.Node) as JsonObject)!)).Where(r => r.Node is not null).ToList();  // an uploaded save can hold `null` for a lodge
        foreach (var (_, _, node) in lodges)
        {
            foreach (var slot in (node["weapon_slots"] as JsonArray ?? []).OfType<JsonObject>())
                if (IdOf(slot["weapon_id"]) is { } w and not 0)
                {
                    if (kept.Guids.TryGetValue(w, out var now)) slot["weapon_id"] = now;
                    else if (!items.Contains(w)) slot["weapon_id"] = null;
                }
            foreach (var slot in (node["animal_slots"] as JsonArray ?? []).OfType<JsonObject>())
                if (TrophyId(slot["trophy_id"]) is { } t && !(trophies.Contains(Py.Str(t)) && !mounted.Contains(Py.Str(t))))
                {
                    slot["trophy_id"] = null;
                    slot.Remove("trophy_details");
                }
        }
        foreach (var (type, (copies, name)) in kept.Types)
        {
            var ids = lodges.GroupBy(l => l.Id)
                .Select(g => (Id: g.Key, Rows: g.OrderByDescending(l => l.Source == LodgeList).Select(l => l.Node).ToList()))
                .Where(l => l.Rows.Select(LodgeTypeOf).FirstOrDefault(t => t is not null) == type)
                .OrderByDescending(l => LodgeUse(l.Rows, name)).ThenByDescending(l => ExactId(l.Id)).Select(l => l.Id).ToList();
            var own = ids.Take(copies).ToHashSet();
            foreach (var (source, id, node) in lodges.Where(l => own.Contains(l.Id)))
                PlayerRows.AddLodge(con, source, id, node);
            foreach (var id in ids.Skip(copies))
                con.Exec("UPDATE restore_keep SET lodge_last = MAX(lodge_last, ?)", ExactId(id));  // retired: the counter never gives it again
        }
    }

    /// <summary>One copy a repair found: the payment (`wallet_log.n`) and its time, the item, the currency and the price of this copy.</summary>
    sealed record Copy(long Payment, long Ts, long ItemId, string Currency, long Paid);

    /// <summary>What the repair does for one item of an account: the copies it gives back and the ones it leaves because the account is over the item's limit or has a lodge of that type.</summary>
    sealed record Repair(long Item, List<Copy> Given, List<Copy> OverLimit);

    /// <summary>The repair of one account: the kind of restore that lost the copies (`archive claim`, or the audit row's mode: `my-account`, `public by handle`, ...), what it gives back and what it leaves, counted by reason.</summary>
    sealed record Plan(string Restore, List<Repair> Repairs, int Consumables, int Services, int Bundles);

    /// <summary>Items that are paid for but leave no copy that lasts: the mission reset, the Resume Streak card (used up by the streak), taxidermy, the skull mount and the bait refill, and any item of the catalogue's service type. Never given back.</summary>
    bool IsPaidService(long item) => item is MissionResetItem or ResumeItem or 744 or 1111 or 791 || ItemInfo(item) is { } i && Is(i["type"], SERVICE);

    /// <summary>A payment of one item that the catalogue's bundles list too, paid something else than that item's list price times the count: a bundle that gave one item (the others were owned) or one item several times, not a purchase of the item alone.</summary>
    bool LooksLikeBundle(long item, string currency, double paid, int count) =>
        Arr(G(application, "bundles", null)).Any(b => Arr(b!["items"]).Any(x => Py.L(x) == item))
        && items.GetValueOrDefault(item) is { } def && Math.Abs(paid - count * Listed(def, currency == "gm" ? "silver_price" : "price")) > 0.5;

    /// <summary>The repair of one account, read in its connection (<see cref="RepairRestores"/>). The payments are the account's `wallet_log` rows `In-game payment.` before its latest restore that replaced the profile (`restore_audit`, `account: profile replaced`) made before this rule started (`restore_keep.since`: a later restore kept what was bought, so it lost nothing);
    /// a row that bought one item `n` times is `n` copies, each at the price of its share. A `Sold: ` row before that restore takes the oldest copy of its item bought in the same currency at the price whose sell-back is that amount (<see cref="SellBackPercent"/>); a sale of a restored
    /// or bundle copy matches none, so no bought copy is dropped for it. A payment that lists more than one item, or looks like a bundle (<see cref="LooksLikeBundle"/>), is a bundle: not a purchase of the rule, counted. An item with no catalogue entry, a paid service
    /// (<see cref="IsPaidService"/>) and what is counted or used up (ammunition, consumables, licenses and fuel: a copy used up leaves no trace) are left, counted too. A payment the repair handled before (`restore_repairs`) is not given again.
    /// The copies of an item are given back oldest first while the account is within the item's limit and has no lodge of that type; the rest are left (<see cref="Repair.OverLimit"/>), and nothing is refunded.</summary>
    Plan? RepairPlan(Db con)
    {
        if (con.Rows("SELECT ts, zip_sha256, mode FROM restore_audit WHERE account_id = $a AND report LIKE ? AND ts < (SELECT since FROM restore_keep) ORDER BY id DESC LIMIT 1", "%account: profile replaced%") is not [var last]) return null;
        var (restoredAt, restore) = ((long)last[0], ((string)last[1]).StartsWith("archive:", StringComparison.Ordinal) ? "archive claim" : (string)last[2]);
        var handled = con.Rows("SELECT payment FROM restore_repairs WHERE account_id = $a").Select(r => (long)r[0]).ToHashSet();
        var pool = new SortedDictionary<long, List<Copy>>();
        var bundles = 0;
        foreach (var r in con.Rows("SELECT n, ts, currency, amount, summary, item_ids FROM wallet_log WHERE account_id = $a AND ts < ?1 AND ((summary = ?2 AND amount < 0) OR summary LIKE ?3) ORDER BY n", restoredAt, PAYMENT, SOLD + "%"))
        {
            List<long> ids = JsonNode.Parse((string)r[5]) is JsonArray a ? [.. a.Select(Py.L)] : [];
            var (currency, amount) = ((string)r[2], Convert.ToDouble(r[3]));
            if (((string)r[4]).StartsWith(SOLD, StringComparison.Ordinal))
            {
                if (ids is [var sold] && pool.TryGetValue(sold, out var held) && held.FindIndex(c => c.Currency == currency && c.Paid * SellBackPercent / 100 == amount) is var at and >= 0) held.RemoveAt(at);
            }
            else if (ids.Distinct().Count() > 1 || ids.Count > 0 && LooksLikeBundle(ids[0], currency, -amount, ids.Count)) bundles++;
            else if (ids.Count > 0)
            {
                var copy = new Copy((long)r[0], (long)r[1], ids[0], currency, (long)(-amount) / ids.Count);
                if (!pool.TryGetValue(ids[0], out var held)) pool[ids[0]] = held = [];
                held.AddRange(Enumerable.Repeat(copy, ids.Count));
            }
        }
        var (repairs, consumables, services) = (new List<Repair>(), 0, 0);
        foreach (var (item, copies) in pool)
        {
            var open = copies.Where(c => !handled.Contains(c.Payment)).ToList();
            if (open.Count == 0 || ItemInfo(item) is null) continue;
            if (IsPaidService(item))
            {
                services += open.Count;
                continue;
            }
            if (Unlimited(item) || Box(item) is not null)
            {
                consumables += open.Count;
                continue;
            }
            var lodge = facts.LodgeOfItem(item) is not null && LodgeTypeCounts(con).ContainsKey(item);  // the account has a lodge of that type: it wins
            Repair repair = new(item, [], []);
            foreach (var c in open)
                (lodge || OverOwnLimit(con, item, repair.Given.Count + 1) ? repair.OverLimit : repair.Given).Add(c);
            repairs.Add(repair);
        }
        return new(restore, repairs, consumables, services, bundles);
    }

    /// <summary>`admin restore-repair` (#1473): the items an account bought here before a restore that replaced its profile and lost by it are given back (<see cref="RepairPlan"/>), for every account (or `only`). Nothing is refunded and no wallet is
    /// touched (the gm$ the old floor gave stays too): a copy over its item's limit, or of a lodge type the account has, is left and counted. A lodge item that is given back makes its lodge under a new id from the counter, never the old one.
    /// One JSON line per account and item {account, restore, item, name, count, given, overLimit}, then one line per kind of restore {restore, accounts, given, skippedOverLimit, skippedConsumables, skippedServices, skippedBundles}, then a total line of the same
    /// counts with `applied`. With `apply` each account is one short transaction that judges again inside it and writes the copies (`purchases`, so they sell back and a later restore keeps them) and what it handled (`restore_repairs`, also for a copy left,
    /// so a second run lists nothing). Without `apply` nothing is written and no write lock is taken (#1199).</summary>
    public List<string> RepairRestores(bool apply, long? only = null)
    {
        var lines = new List<string>();
        var counts = new SortedDictionary<string, long[]>(StringComparer.Ordinal);  // restore -> accounts, given, over limit, consumables, services, bundles
        foreach (var account in only is { } one ? [one] : Store.AccountIds().Order().ToList())
        {
            using var con = Con(account);
            con.Begin(apply);
            if (RepairPlan(con) is not { } plan) continue;
            var c = counts.TryGetValue(plan.Restore, out var known) ? known : counts[plan.Restore] = new long[6];
            (c[3], c[4], c[5]) = (c[3] + plan.Consumables, c[4] + plan.Services, c[5] + plan.Bundles);
            foreach (var r in plan.Repairs)
            {
                lines.Add(new JsonObject
                {
                    ["account"] = account, ["restore"] = plan.Restore, ["item"] = r.Item, ["name"] = ItemName(r.Item), ["count"] = r.Given.Count + r.OverLimit.Count, ["given"] = r.Given.Count, ["overLimit"] = r.OverLimit.Count,
                }.ToJsonString(LineJson));
                (c[1], c[2]) = (c[1] + r.Given.Count, c[2] + r.OverLimit.Count);
                if (!apply) continue;
                var guids = r.Given.Count > 0 ? Give(con, Enumerable.Repeat(r.Item, r.Given.Count)) : [];
                for (var k = 0; k < r.Given.Count; k++)
                    PlayerRows.MarkBought(con, guids[k], r.Item, r.Given[k].Currency, r.Given[k].Paid, r.Given[k].Ts);
                foreach (var p in r.Given.Concat(r.OverLimit).GroupBy(x => x.Payment))
                    con.Exec("INSERT OR REPLACE INTO restore_repairs (account_id, payment, ts, given) VALUES ($a, ?, ?, ?)", p.Key, Store.Now(), r.Given.Count(x => x.Payment == p.Key));
            }
            if (apply) con.Commit();
            if (plan.Repairs.Count > 0) c[0]++;
        }
        static JsonObject Totals(string? restore, long[] c) => new()
        {
            ["restore"] = restore, ["accounts"] = c[0], ["given"] = c[1], ["skippedOverLimit"] = c[2], ["skippedConsumables"] = c[3], ["skippedServices"] = c[4], ["skippedBundles"] = c[5],
        };
        foreach (var (restore, c) in counts)
            lines.Add(Totals(restore, c).ToJsonString(LineJson));
        var all = new long[6];
        foreach (var c in counts.Values)
            for (var k = 0; k < 6; k++) all[k] += c[k];
        var total = Totals(null, all);
        total.Remove("restore");
        total["applied"] = apply;
        lines.Add(total.ToJsonString(LineJson));
        return lines;
    }
}
