// What a restore keeps of what the account bought (#1473) and got (#1924) here (docs/server/restore.md#what-a-restore-keeps), and the repair of the restores made before those rules (`admin restore-repair`).
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The summary of the wallet row that gives a price back after a restore: this text and the item's name.</summary>
    public const string REFUNDED = "Refunded after a restore: ";

    /// <summary>The lodge item a lodge row names (`lodge_type_id`: a number, or text holding one); null when it names none.</summary>
    internal static long? LodgeTypeOf(JsonNode? node) =>
        node?["lodge_type_id"] is { } t ? Py.IsNum(t) ? Py.L(t) : Py.IsStr(t) && long.TryParse((string)t!, out var n) ? n : null : null;

    /// <summary>One copy of an item the account bought in the store here (a `purchases` row that is not `restored`) and still holds, as it was stored. Currency null (and nothing paid): not a purchase but a copy got here
    /// (<see cref="GotHere"/>), which gets no `purchases` row.</summary>
    internal sealed record Bought(long Guid, long ItemId, string Metadata, object Units, string? Currency, long Paid, long Ts, bool Swapped = false, long? Payment = null);

    /// <summary>What a restore is about to wipe and puts back: the copies bought here, oldest first, then those got here (<see cref="GotHere"/>), and the rows of the lodges the server made
    /// (ids from <see cref="ServerLodgeBase"/>) when one of the copies is a lodge item.</summary>
    internal sealed record BoughtHere(List<Bought> Copies, List<(string Source, string Id, string Node)> Lodges)
    {
        /// <summary>The copies the restored backup is proven to share with the account, by number and item: empty for any other zip.</summary>
        public IReadOnlySet<(long Guid, long Item)> InBackup { get; init; } = new HashSet<(long, long)>();

        /// <summary>The items of the copies without a row that are not put back, one entry per copy, for the report.</summary>
        public List<long> Left { get; init; } = [];
    }

    /// <summary>The copies the account bought or got here, or null when it has none. Read before <see cref="PlayerRows.ClearModel"/>, inside the restore's transaction;
    /// <paramref name="backup"/>: see <see cref="BoughtHere.InBackup"/>.
    /// A lodge with an id below 10,000,000 (granted before #1337) is never kept: the lodge pass after the restore makes the lodge of a kept item again, new and empty.</summary>
    internal BoughtHere? BoughtBefore(Db con, IReadOnlySet<(long Guid, long Item)> backup)
    {
        List<Bought> copies = [.. con.Rows("SELECT i.guid, i.item_id, i.metadata, i.units, p.currency, p.paid, p.ts, p.payment FROM items i JOIN purchases p ON p.guid = i.guid AND p.item_id = i.item_id"
                                           + " WHERE i.account_id = $a AND p.account_id = $a AND p.restored = 0 ORDER BY i.guid")
            .Select(r => new Bought((long)r[0], (long)r[1], (string)r[2], r[3], (string)r[4], (long)r[5], (long)r[6], Payment: r[7] as long?))];
        List<long> left = [];
        copies.AddRange(GotHere(con, left, backup));  // after the bought ones: over an item's limit a purchase is kept first
        copies.AddRange(Swapped(con, copies));
        if (copies.Count == 0 && left.Count == 0) return null;
        return new(copies, copies.Any(c => facts.LodgeOfItem(c.ItemId) is not null)
            ? [.. LodgeRows(con).Where(r => ExactId(r.Id) >= ServerLodgeBase).Select(r => (r.Source, r.Id, r.Node))] : [])
        { Left = left, InBackup = backup };
    }

    /// <summary>The copies the account holds that it got here without buying them (rewards of missions, presents, referrals, the bug bounty and daily links, admin grants): those no `purchases` row names (a bought copy and one a restore brought have one).
    /// Of an item the server makes copies of by itself or that is used up (<see cref="Counted"/>) at most as many as its records say it gave (<see cref="GivenHere"/>), those the backup lacks first (the others come back with it anyway), then the fullest and the newest, never a hunt's copy (<see cref="CLONE"/>);
    /// so too of an item whose copies of an old restore may have no row (<see cref="Unmarked"/>), counted by the records since that restore. Of every other item all of them, but the start kit's (<see cref="KitCopies"/>).
    /// Only the records a held copy can come from count (<see cref="RecordsFrom"/>).</summary>
    IEnumerable<Bought> GotHere(Db con, List<long> left, IReadOnlySet<(long Guid, long Item)> backup)
    {
        var from = RecordsFrom(con);
        var given = GivenHere(con, from);
        var old = Unmarked(con);
        var since = old is { } o ? Bundled(con, Math.Max(o.At, from), GivenHere(con, Math.Max(o.At, from))) : [];
        var recorded = Bundled(con, from, new(given));  // a copy of a bundle bought before each copy had a row is owned as a given one is
        var kit = KitCopies(con, recorded);
        foreach (var g in Rowless(con))
        {
            var doubt = old is { } u && u.Items.Contains(g.Key);
            List<Bought> mine = doubt || Counted(g.Key) ? [.. g.Where(c => !c.Metadata.Contains(CLONE, StringComparison.Ordinal)).OrderBy(c => backup.Contains((c.Guid, c.ItemId)))] : [.. g.SkipLast(kit(g.Key, g.Count()))];
            var keep = doubt || Counted(g.Key) ? (int)Math.Min(mine.Count, (doubt ? since : recorded).GetValueOrDefault(g.Key)) : mine.Count;
            left.AddRange(Enumerable.Repeat(g.Key, mine.Skip(keep).Count(c => !backup.Contains((c.Guid, c.ItemId)))));
            foreach (var c in mine.Take(keep)) yield return c;
        }
    }

    /// <summary><paramref name="counts"/> with, per item, the copies of the bundles paid for after `after` that no `purchases` row of a bought copy stands for (bought before each copy of a bundle had one, #1729).</summary>
    Dictionary<long, long> Bundled(Db con, long after, Dictionary<long, long> counts)
    {
        var paid = new Dictionary<long, long>();
        var inBundles = BundleItems();
        foreach (var r in con.Rows("SELECT currency, amount, item_ids FROM wallet_log WHERE account_id = $a AND summary = ? AND amount < 0 AND ts > ?", PAYMENT, after))
        {
            List<long> ids = JsonNode.Parse((string)r[2]) is JsonArray a ? [.. a.Select(Py.L)] : [];
            if (ids.Count > 0 && (ids.Distinct().Count() > 1 || LooksLikeBundle(inBundles, ids[0], (string)r[0], -Convert.ToDouble(r[1]), ids.Count)))
                foreach (var id in ids)
                    paid[id] = paid.GetValueOrDefault(id) + 1;
        }
        foreach (var (item, count) in paid)
        {
            var rows = (long)con.Scalar("SELECT COUNT(*) FROM items i JOIN purchases p ON p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND p.account_id = $a AND p.restored = 0 AND i.item_id = ?", item)!
                + (long)con.Scalar("SELECT COUNT(*) FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND w.ts > ? AND w.summary LIKE ? AND j.value = ?", after, SOLD + "%", item)!;
            if (count > rows) counts[item] = counts.GetValueOrDefault(item) + count - rows;
        }
        return counts;
    }

    /// <summary>The copies a restore brought that stand for one the account got here: of an item with an ownership limit a backup's copy takes the place of the given or bought one, and the next backup may lack it. As many as <see cref="OwnedHere"/> says the
    /// account has, less the copies <paramref name="kept"/> already; never what is counted or used up. A lodge item has no limit, but the backup's lodges of its type take the place of those got here (<see cref="KeepBought"/>): while the account holds a
    /// lodge of the type a restore brought or an item of it, as many as <see cref="OwnedHere"/> says are read, with or without a copy of the item; each one put back gets a new, empty lodge after the restore (<see cref="BackfillLodges"/>).
    /// Known limit: with several lodges of one type got here, one can be missing after a restore whose backup brings fewer of them without their items, until a later backup without a lodge of the type.</summary>
    IEnumerable<Bought> Swapped(Db con, List<Bought> kept)
    {
        var brought = con.Rows("SELECT i.guid, i.item_id, i.metadata, i.units FROM items i JOIN purchases p ON p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND p.account_id = $a AND p.restored = 1 ORDER BY i.item_id, i.guid DESC")
            .Select(r => new Bought((long)r[0], (long)r[1], (string)r[2], r[3], null, 0, 0, Swapped: true))
            .GroupBy(c => c.ItemId).Where(g => !Counted(g.Key) && (OwnLimit(g.Key) is not null || facts.LodgeOfItem(g.Key) is not null)).ToDictionary(g => g.Key, g => g.ToList());
        // the lodges a restore brought (not the server's own, which come back with their items), per type
        var lodges = LodgeRows(con).Where(r => ExactId(r.Id) < ServerLodgeBase).Select(r => (r.Id, Type: LodgeTypeOf(JsonNode.Parse(r.Node)))).Where(r => r.Type is { } t && facts.LodgeOfItem(t) is not null)
            .DistinctBy(r => r.Id).GroupBy(r => r.Type!.Value).ToDictionary(g => g.Key, g => g.Count());
        foreach (var type in lodges.Keys)
            brought.TryAdd(type, []);
        if (brought.Count == 0) return [];
        var owned = OwnedHere(con);
        List<Bought> swapped = [];
        foreach (var (item, copies) in brought.OrderBy(g => g.Key))
        {
            var n = (int)Math.Max(0, owned.GetValueOrDefault(item) - kept.Count(c => c.ItemId == item));
            swapped.AddRange(copies.Take(n));
            if (facts.LodgeOfItem(item) is not null)  // a lodge of the type without a copy of its item stands for one too
                for (var i = copies.Count; i < Math.Min(n, lodges.GetValueOrDefault(item)); i++)
                    swapped.Add(new(-(item * 1000 + i), item, "{}", DBNull.Value, null, 0, 0, Swapped: true));
        }
        return swapped;
    }

    /// <summary>The summaries of the wallet rows that record a gift of items (their `item_ids`), as a JSON list: the one list for every reader of what was given. A summary may go on with " (in gm$ instead of ...)".</summary>
    static readonly string GiftSummaries = new JsonArray(ReferralSummary, BugBountySummary, DailyLinkSummary, GrantSummary, SpecialRewardSummary).ToJsonString();

    /// <summary>How many copies of each item with an ownership limit, and of each lodge item, the account has from here: its gifts, rewards and purchases (+) and its sales, refunds and take-backs (-) since a revoke, taken in time order with the count held between 0 and the limit, so a gift
    /// recorded but not handed over (the account had it) adds nothing to a later sale, and the sale of a backup's copy takes nothing from a later gift. Of one second what adds comes first.
    /// Known limits: the count does not cover a copy given by hand without a record; and a refund of a later purchase can cancel an older gift of the same item that an old restore lost, as the two count as one (`admin restore-repair` still lists that gift).</summary>
    Dictionary<long, long> OwnedHere(Db con)
    {
        var revoked = RevokedAt(con);
        var events = con.Rows("SELECT mission_id, ts FROM mission_rewards WHERE account_id = $a AND ts > ?", revoked)
            .SelectMany(r => missions.TryGetValue((long)r[0], out var m) && Owed(m) is { } owed
                ? owed.Lines.Where(l => l.ItemId is not null).Select(l => (Ts: (long)r[1], Item: l.ItemId!.Value, Change: (long)l.Count)) : [])
            .Concat(con.Rows("SELECT ts, item FROM present_prizes WHERE account_id = $a AND gm = 0 AND ts > ?", revoked).Select(r => (Ts: (long)r[0], Item: (long)r[1], Change: 1L)))
            .Concat(con.Rows("SELECT w.ts, j.value, CASE WHEN w.summary LIKE ?3 OR w.summary LIKE ?4 OR w.summary = ?6 THEN -1 ELSE 1 END FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND w.ts > ?1 AND ((w.summary = ?2 AND w.amount < 0)"
                             + " OR w.summary LIKE ?3 OR w.summary LIKE ?4 OR w.summary = ?6 OR substr(w.summary, 1, instr(w.summary || ' (', ' (') - 1) IN (SELECT value FROM json_each(?5)))",
                    revoked, PAYMENT, SOLD + "%", REFUNDED + "%", GiftSummaries, TakenBackSummary)
                .Select(r => (Ts: (long)r[0], Item: (long)r[1], Change: (long)r[2])));
        var owned = new Dictionary<long, long>();
        foreach (var (_, item, change) in events.OrderBy(e => e.Ts).ThenByDescending(e => e.Change))
            if ((OwnLimit(item) ?? (facts.LodgeOfItem(item) is null ? null : long.MaxValue)) is { } limit)
                owned[item] = Math.Clamp(owned.GetValueOrDefault(item) + change, 0, limit);
        return owned;
    }

    /// <summary>The copies no `purchases` row names, per item, the fullest first and then the newest.</summary>
    static IEnumerable<IGrouping<long, Bought>> Rowless(Db con) =>
        con.Rows("SELECT i.guid, i.item_id, i.metadata, i.units FROM items i WHERE i.account_id = $a AND NOT EXISTS (SELECT 1 FROM purchases p WHERE p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id)"
                 + " ORDER BY i.item_id, i.units DESC, i.guid DESC")
            .Select(r => new Bought((long)r[0], (long)r[1], (string)r[2], r[3], null, 0, 0))
            .GroupBy(c => c.ItemId);

    /// <summary>How many of an item's `count` copies without a row are the start kit's (its oldest), asked once per account: before the first restore that keeps what was got here. That restore takes the kit's copy off, and the kit a restore adds back is marked
    /// restored, so later ones have none to take. None when the account holds a copy a restore brought; never more than the kit holds, nor than the copies the records do not explain (<paramref name="given"/>).
    /// Known limit: a start item given by hand with no record, held in place of the kit's copy, is taken for it and goes at the account's first restore (`admin grant` writes a record).</summary>
    Func<long, int, int> KitCopies(Db con, Dictionary<long, long> given)
    {
        // the latest restore that replaced the items: after a rollback the older server's kit copy has no mark, and is taken off again
        if (con.Scalar("SELECT report FROM restore_audit WHERE account_id = $a AND (report LIKE ? OR report LIKE ?) ORDER BY id DESC LIMIT 1", "%account: profile replaced%", "%account: created%") is string last
            && last.Contains(GotHerePutBack, StringComparison.Ordinal)) return (_, _) => 0;
        var kit = StartItems().GroupBy(k => Py.L(k!["item_id"])).ToDictionary(g => g.Key, g => g.Count());
        var brought = con.Rows("SELECT DISTINCT i.item_id FROM items i JOIN purchases p ON p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND p.account_id = $a AND p.restored = 1")
            .Select(r => (long)r[0]).ToHashSet();
        return (item, count) => brought.Contains(item) ? 0 : (int)Math.Clamp(count - given.GetValueOrDefault(item), 0, kit.GetValueOrDefault(item));
    }

    /// <summary>The items whose copies without a row may be an old restore's. When `purchases` was made, the copies restores had brought were marked, except of the items the account had also paid for (<see cref="Store.RestoredBackfill"/>).
    /// So while the account got its whole set of items from a backup no later than the keeping rules (`restore_keep.since`), a copy of such an item without a row may be that backup's. A backup's items came into an account by a restore that created it (`account: created`)
    /// or replaced its profile (`account: profile replaced`). A claim filling what the account lacked stores items only when it holds none and a merge brings none, so neither counts. `At` is the time of the latest create or replace before the rules; null when there is no such doubt:
    /// none was made before them, one since replaced or created the items, or the latest one is a claim that put won or given items back (made since `purchases` exists, so its copies are marked).
    /// The doubt errs one way, keep it so: no copy too many is given, but a player can lose a copy given by hand without a record since that restore, or one bought before the server recorded which copy was bought (a restore already dropped those before #1924).</summary>
    static (long At, HashSet<long> Items)? Unmarked(Db con)
    {
        if (con.Rows("SELECT ts, report FROM restore_audit WHERE account_id = $a AND mode <> 'merge' AND report NOT LIKE ? AND ts < (SELECT since FROM restore_keep) ORDER BY ts DESC, id DESC LIMIT 1", "%account: profile kept%") is not [var r]
            || ((string)r[1]).Contains("items won or given here, put back: ", StringComparison.Ordinal)
            || con.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND (report LIKE ? OR report LIKE ?) AND ts >= (SELECT since FROM restore_keep)", "%account: profile replaced%", "%account: created%") is not null) return null;
        var at = (long)r[0];
        return (at, [.. con.Rows("SELECT DISTINCT j.value FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND w.amount < 0 AND w.ts < (SELECT since FROM restore_keep)").Select(r => (long)r[0])]);
    }

    /// <summary>The time after which a record of something given can stand for a copy held: not before an operator's revoke, and not before the latest restore that replaced the profile and dropped what had been given, as every one made before the keeping rules did,
    /// except an archive claim whose report says it put won or given items back.</summary>
    static long RecordsFrom(Db con) =>
        Math.Max(RevokedAt(con), (long)con.Scalar("SELECT COALESCE(MAX(ts), 0) FROM restore_audit WHERE account_id = $a AND report LIKE ? AND report NOT LIKE ? AND report NOT LIKE ?",
                                                  "%account: profile replaced%", $"%{GotHerePutBack}%", "%items won or given here, put back: %")!);

    /// <summary>When an operator last revoked a restore of the account, 0 for never: what was given before it is taken away for good. A revoke writes it as the `restore_repairs` row of payment 0; an older claim revoke left it on the claim's row.
    /// Known limit: a revoke of a backup made before the got-here rule (#1924) left no record of its time, so what was given before that revoke can still count as got here.</summary>
    static long RevokedAt(Db con) =>
        (long)con.Scalar("SELECT MAX(COALESCE((SELECT ts FROM restore_repairs WHERE account_id = $a AND payment = 0), 0), COALESCE((SELECT decided_ts FROM claims WHERE account_id = $a AND state = 'revoked'), 0))")!;

    /// <summary>An ammunition, a license, a fuel or an item with units: the server makes copies of such items by itself (free, refilled, a hunt's copy) and uses them up.</summary>
    bool Counted(long item) => Unlimited(item) || Box(item) is not null;

    /// <summary>The copies of each item the server's records say it gave the account after `after` up to `until`: the reward items of its event missions (`mission_rewards`), the present gifts given as items (`present_prizes` with `gm` 0) and the items on the wallet rows of
    /// referrals, the bug bounty, daily links and admin grants.
    /// Known limit: a copy of a counted item (ammunition, license, fuel, item with units) with no record (an admin grant from before grants wrote a wallet row, or the reward of a mission the facts file no longer holds) is replaced by a restore, as nothing tells it from a free one.</summary>
    Dictionary<long, long> GivenHere(Db con, long after, long until = long.MaxValue)
    {
        var given = GivenUntil(con, until);
        if (after > 0)
            foreach (var (item, count) in GivenUntil(con, Math.Min(after, until)))
                given[item] -= count;
        return given;
    }

    Dictionary<long, long> GivenUntil(Db con, long until) =>
        RecordedRewards(con, until).Where(l => l.ItemId is not null).Select(l => (Item: l.ItemId!.Value, Count: (long)l.Count))
            .Concat(con.Rows("SELECT item, COUNT(*) FROM present_prizes WHERE account_id = $a AND gm = 0 AND ts <= ? GROUP BY item", until)
                .Concat(con.Rows("SELECT j.value, COUNT(*) FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND substr(w.summary, 1, instr(w.summary || ' (', ' (') - 1) IN (SELECT value FROM json_each(?)) AND w.ts <= ? GROUP BY j.value",
                    GiftSummaries, until))
                .Select(r => (Item: (long)r[0]!, Count: (long)r[1]!)))
            .GroupBy(l => l.Item).ToDictionary(g => g.Key, g => g.Sum(l => l.Count));

    /// <summary>What a lodge holds that the player did, over both its rows: the trophies and weapons in its slots (the row that holds more), and one more for a name other than its type's.
    /// The weapons of a gun rack the account sold count too: they are kept, and the game shows them again once it owns the rack.</summary>
    static int LodgeUse(List<JsonObject> rows, string typeName) =>
        rows.Max(row => Held(key => row[key]).Count())
        + (rows.Any(row => Py.IsStr(row["name"]) && (string)row["name"]! != typeName) ? 1 : 0);

    /// <summary>What is left for the lodges once the copies are put back (<see cref="KeepLodges"/>, after the restore's lodges and trophies): the rows of <see cref="BoughtHere.Lodges"/> and for each lodge item how many copies were put back, with its type's name.</summary>
    internal sealed record KeptLodges(List<(string Source, string Id, string Node)> Rows, Dictionary<long, (int Copies, string Name)> Types)
    {
        /// <summary>How many of the copies got here (not bought) were put back.</summary>
        public int GotHere { get; init; }
    }

    /// <summary>The copies of <paramref name="held"/> (bought or got here) are put back next to the restored items, inside the restore's transaction, after the restored items and the wallet are written (<see cref="Restorer"/>). A copy the backup holds too is not added again
    /// (<see cref="TakeOver"/>). Of the others, in their order, a copy is kept (slot 0, a
    /// stack's units as they were, its number unless a restored item has it) unless it would put the account over its item's limit (<see cref="OverOwnLimit"/>; never an ammunition, a license or a fuel: <see cref="Unlimited"/>), or is a lodge item of a type the restore brings
    /// a lodge of (<paramref name="restoredLodgeTypes"/>). Such a copy is refunded (its price paid back in the currency paid, a wallet row naming the item) only when the restore keeps the account's wallet (<paramref name="refund"/>: a claim,
    /// a public zip); a restore that replaces the wallet with the zip's drops it with no refund, as the money of the wallet it replaces is lost too. Which lodges stay with the copies of a lodge item is decided later (<see cref="KeepLodges"/>).</summary>
    internal KeptLodges KeepBought(Db con, BoughtHere held, IEnumerable<long?> restoredLodgeTypes, bool refund, List<string> lines)
    {
        var restored = restoredLodgeTypes.OfType<long>().GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
        var (kept, dropped, got, there, em, gm) = (0, 0, 0, 0, 0L, 0L);
        var result = new KeptLodges(held.Lodges, []);
        var written = con.Rows("SELECT guid, item_id, metadata FROM items WHERE account_id = $a").ToDictionary(r => (long)r[0], r => (Item: (long)r[1], Metadata: (string)r[2]));
        var taken = written.Keys.ToHashSet();
        var next = Math.Max(NextId(con, "items", "guid"), held.Copies.Select(c => c.Guid + 1).DefaultIfEmpty().Max());  // no new number takes one a later copy keeps
        foreach (var g in held.Copies.GroupBy(c => c.ItemId).OrderBy(g => g.Key))
        {
            var (lodge, put) = (facts.LodgeOfItem(g.Key), 0);
            // the restored lodges of a type stand for as many of the account's (a backup's copy of the item for one taken over from a backup's copy too): the last ones give way, those bought stay first
            var stands = lodge is null ? 0 : restored.GetValueOrDefault(g.Key);
            var items = lodge is null ? 0 : Math.Max(stands, (int)(long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = ?", g.Key)!);
            var others = new List<Bought>();
            foreach (var c in g)
            {
                if (!held.InBackup.Contains((c.Guid, c.ItemId)) || !written.TryGetValue(c.Guid, out var row) || row.Item != c.ItemId)
                {
                    others.Add(c);
                    continue;
                }
                TakeOver(con, c, row.Metadata);
                if (!c.Swapped) there++;
                // a restored lodge stands for this copy and no other; without one it keeps one of the account's
                if (stands > 0) stands--;
                else put++;
                items = Math.Max(0, items - 1);
            }
            foreach (var (c, at) in others.Select((c, at) => (c, at)))
            {
                if (lodge is not null && at >= others.Count - (c.Swapped ? items : stands) || !Unlimited(c.ItemId) && OverOwnLimit(con, c.ItemId, 1))
                {
                    if (c.Currency is not null) dropped++;
                    if (!c.Swapped) held.Left.Add(c.ItemId);
                    if (refund && c is { Currency: { } money, Paid: > 0 } && AddCurrency(con, money, c.Paid, REFUNDED + ItemName(c.ItemId), [c.ItemId]) is not null)
                    {
                        (em, gm) = money == "em" ? (em + c.Paid, gm) : (em, gm + c.Paid);
                        if (c.Payment is { } of)  // the row names the payment it gives money back of, as a sale's does (PriceRefunds.cs)
                            con.Exec("UPDATE wallet_log SET refund = ? WHERE account_id = $a AND n = last_insert_rowid()", Py.Dumps(new JsonArray(new JsonArray(of))));
                    }
                    continue;
                }
                var guid = c.Guid > 0 && taken.Add(c.Guid) ? c.Guid : next++;  // under the same number a later backup holding it is the same copy
                // a kept stack stays its own row: merged into the restored one, the game would lose units, as it reads no stack larger than the item's box
                PlayerRows.AddItem(con, guid, c.ItemId, 0, c.Units is DBNull ? null : c.Units, Unplaced(c.Metadata));  // the units as stored (a whole number or a fraction)
                if (c.Currency is { } currency)
                {
                    kept++;
                    PlayerRows.MarkBought(con, guid, c.ItemId, currency, c.Paid, c.Ts, c.Payment);
                }
                else got++;
                put++;
            }
            if (lodge is { } type) result.Types[g.Key] = (put, type.Name);
        }
        lines.Add($"bought here, put back: {kept} kept, {dropped} {(refund ? $"refunded ({em} em, {gm} gm)" : "dropped, not refunded (the zip's wallet replaced the account's)")}");
        if (there > 0) lines.Add($"already in the backup, not added again: {there}");
        // the line also names the free starting ammunition, which no record names: the game gives it again, so it is no loss
        if (held.Left.Count > 0)
            lines.Add("left out: " + string.Join(", ", held.Left.GroupBy(i => i).OrderBy(g => g.Key).Select(g => $"{ItemName(g.Key)} x{g.Count()}")));
        return result with { GotHere = got };
    }

    /// <summary>A copy's data without what says where it is: the restored placements win, a copy put back comes to the lodge.</summary>
    static JsonObject Unplaced(string metadata)
    {
        var data = JsonNode.Parse(metadata) as JsonObject ?? [];
        foreach (var key in new[] { POSITION, DIRECTION, RESERVE, CLONE })
            data.Remove(key);
        return data;
    }

    /// <summary>A copy the account holds that the restored backup holds too (the same number and item) is one copy: the account's units and data stay, in the place the backup has it (<paramref name="restored"/>, that row's data).
    /// A bought one keeps its price and one got here has no `purchases` row, so a restore of an older backup keeps them too; a stand-in for one (<see cref="Swapped"/>) stays marked restored.</summary>
    static void TakeOver(Db con, Bought c, string restored)
    {
        var data = Unplaced(c.Metadata);
        var placed = JsonNode.Parse(restored) as JsonObject;
        foreach (var key in new[] { POSITION, DIRECTION, RESERVE })
            if (placed?[key] is { } value)
                data[key] = value.DeepClone();
        con.Exec("UPDATE items SET metadata = ?, units = ? WHERE account_id = $a AND guid = ?", Py.Dumps(data), c.Units is DBNull ? null : c.Units, c.Guid);
        if (c.Currency is { } currency) PlayerRows.MarkBought(con, c.Guid, c.ItemId, currency, c.Paid, c.Ts, c.Payment);
        else if (!c.Swapped) con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", c.Guid);
    }

    /// <summary>The server-made lodges come back, after the restore's own lodges, items and trophies are written. First every slot that no longer holds anything of the account is emptied. A rack slot (`weapon_id`, an item type id)
    /// whose type the account has no item of is empty. An animal slot keeps its trophy only when the account still has it (a trophy row or a harvest) and no restored lodge mounts it.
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
                if (WireId(slot["weapon_id"], "weapon_id") is { } w and not 0 && !items.Contains(w))  // an item type id, never a copy's guid: the new guids of the copies change nothing here
                    slot["weapon_id"] = null;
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

    /// <summary>The items some bundle holds, built once for a walk over payments.</summary>
    HashSet<long> BundleItems() => [.. Shop.Bundles.SelectMany(b => Arr(b["items"])).Select(x => Py.L(x))];

    /// <summary>A payment of one item that the catalogue's bundles list too, paid something else than that item's list price times the count: a bundle that gave one item (the others were owned) or one item several times, not a purchase of the item alone.
    /// So a purchase on sale of such an item is read as a bundle too: the repair leaves it, counted, and does not give it back.
    /// The list price is the one in force or the catalogue's own (`store_items`: a payment made before a price changed is of the item alone too).</summary>
    bool LooksLikeBundle(HashSet<long> inBundles, long item, string currency, double paid, int count)
    {
        var key = currency == "gm" ? "silver_price" : "price";
        bool ListPrice(Dictionary<long, JsonObject> of) => of.TryGetValue(item, out var def) && Math.Abs(paid - count * Listed(def, key)) <= 0.5;
        return inBundles.Contains(item) && items.ContainsKey(item) && !ListPrice(items) && !ListPrice(catalogueShelf.Items);
    }

    /// <summary>Per item the copies without a row that no record explains, on an account a restore has kept what was got here for: each may stand for a payment (a backup's copy took its place), so the repair gives none again for it.
    /// After a new restore such a copy can hold back an owed payment of the same item with no line in the output: run the repair soon after the deploy that brings it.</summary>
    Dictionary<long, int> Unexplained(Db con)
    {
        if (con.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND report LIKE ?", $"%{GotHerePutBack}%") is null) return [];
        var given = GivenHere(con, RecordsFrom(con));
        return con.Rows("SELECT i.item_id, COUNT(*) FROM items i WHERE i.account_id = $a AND NOT EXISTS (SELECT 1 FROM purchases p WHERE p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id) GROUP BY i.item_id")
            .ToDictionary(r => (long)r[0], r => (int)Math.Max(0, (long)r[1] - given.GetValueOrDefault((long)r[0])));
    }

    /// <summary>The repair of one account, read in its connection (<see cref="RepairRestores"/>). The payments are the account's `wallet_log` rows `In-game payment.` before its latest restore that replaced the profile (`restore_audit`, `account: profile replaced`) made before this rule started (`restore_keep.since`: a later restore kept what was bought, so it lost nothing);
    /// a row that bought one item `n` times is `n` copies, each at the price of its share. A `Sold: ` row before that restore takes the oldest copy of its item bought in the same currency at the price whose sell-back is that amount (<see cref="SellBackPercent"/>); a sale of a restored
    /// or bundle copy matches none, except that a restored copy sells for the same amount as a gm$ copy bought at the list price, so that sale can take the bought one (the player gets less back, never more). A payment that lists more than one item, or looks like a bundle (<see cref="LooksLikeBundle"/>), is a bundle: not a purchase of the rule, counted. An item with no catalogue entry, a paid service
    /// (<see cref="IsPaidService"/>) and what is counted or used up (ammunition, consumables, licenses and fuel: a copy used up leaves no trace) are left, counted too. A payment the repair handled before (`restore_repairs`) is not given again.
    /// The copies of an item are given back oldest first while the account is within the item's limit and has no lodge of that type; the rest are left (<see cref="Repair.OverLimit"/>), and nothing is refunded.</summary>
    Plan? RepairPlan(Db con)
    {
        if (con.Rows("SELECT ts, zip_sha256, mode FROM restore_audit WHERE account_id = $a AND report LIKE ? AND ts < (SELECT since FROM restore_keep) ORDER BY id DESC LIMIT 1", "%account: profile replaced%") is not [var last]) return null;
        var (restoredAt, restore) = ((long)last[0], RestoreKind(last[1], last[2]));
        var handled = con.Rows("SELECT payment FROM restore_repairs WHERE account_id = $a").Select(r => (long)r[0]).ToHashSet();
        var pool = new SortedDictionary<long, List<Copy>>();
        var bundles = 0;
        var inBundles = BundleItems();
        foreach (var r in con.Rows("SELECT n, ts, currency, amount, summary, item_ids FROM wallet_log WHERE account_id = $a AND ts < ?1 AND ts > ?4 AND ((summary = ?2 AND amount < 0) OR summary LIKE ?3) ORDER BY n", restoredAt, PAYMENT, SOLD + "%", RevokedAt(con)))
        {
            List<long> ids = JsonNode.Parse((string)r[5]) is JsonArray a ? [.. a.Select(Py.L)] : [];
            var (currency, amount) = ((string)r[2], Convert.ToDouble(r[3]));
            if (((string)r[4]).StartsWith(SOLD, StringComparison.Ordinal))
            {
                if (ids is [var sold] && pool.TryGetValue(sold, out var held) && held.FindIndex(c => c.Currency == currency && c.Paid * SellBackPercent / 100 == amount) is var at and >= 0) held.RemoveAt(at);
            }
            else if (ids.Distinct().Count() > 1 || ids.Count > 0 && LooksLikeBundle(inBundles, ids[0], currency, -amount, ids.Count)) bundles++;
            else if (ids.Count > 0)
            {
                var copy = new Copy((long)r[0], (long)r[1], ids[0], currency, (long)(-amount) / ids.Count);
                if (!pool.TryGetValue(ids[0], out var held)) pool[ids[0]] = held = [];
                held.AddRange(Enumerable.Repeat(copy, ids.Count));
            }
        }
        var (repairs, consumables, services) = (new List<Repair>(), 0, 0);
        Dictionary<long, int>? unexplained = null;
        foreach (var (item, copies) in pool)
        {
            var open = copies.Where(c => !handled.Contains(c.Payment)).ToList();
            unexplained ??= Unexplained(con);
            open = [.. open.Take(open.Count - unexplained.GetValueOrDefault(item))];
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

    /// <summary>The line a restore that replaced a profile writes since it keeps what was got here (#1924): the repair looks only at the ones without it.</summary>
    internal const string GotHerePutBack = "got here, put back: ";

    /// <summary>What the repair appends to a restore's report once it has judged what that restore dropped of the items got here: a second run lists nothing.</summary>
    const string GotHereRepairedMark = "got here: repaired (admin restore-repair)";

    /// <summary>What the repair does for the items got here of one account: the restore that dropped them (its `restore_audit` row and kind, as <see cref="Plan.Restore"/>), per item what it gives back, what it leaves and what it cannot decide, and the copies it cannot judge.</summary>
    sealed record GotPlan(long Audit, string Restore, List<(long Item, int Given, int OverLimit, int Undecided, long Restored)> Items, int Consumables, int Services);

    /// <summary>The kind of the restore of a `restore_audit` row: `archive claim`, or the row's mode.</summary>
    static string RestoreKind(object sha, object mode) => ((string)sha).StartsWith("archive:", StringComparison.Ordinal) ? "archive claim" : (string)mode;

    /// <summary>The items got here (#1924) that the latest restore made before they were kept dropped, or null without such a restore or once it was repaired. Owed is what the records say was given up to that restore (<see cref="GivenHere"/>) less the
    /// copies without a row that the account holds, the start kit's aside: so a copy a later restore kept, or an operator gave back by hand, is not given twice. Where the records since that restore may explain the copies held, or an old restore's copies may
    /// have no row (<see cref="Unmarked"/>), the difference cannot be decided: it is listed and not given. A consumable, an ammunition, a license, a fuel and a paid service are left and counted; an item over its limit (with <paramref name="planned"/>, the
    /// copies the purchases' repair gives) or of a lodge type the account has too.
    /// Never recovered, and never listed: copies with no record, rewards and gifts whose records an earlier own-backup restore (or a claim before #2199) removed, trophies, and skills a past claim replaced (only from a database backup, by hand;
    /// `admin restore-skills` estimates tracking and spotting).</summary>
    GotPlan? RepairGotHere(Db con, Plan? planned)
    {
        if (con.Rows("SELECT id, ts, zip_sha256, mode, report FROM restore_audit WHERE account_id = $a AND report LIKE ? AND report NOT LIKE ? ORDER BY id DESC LIMIT 1", "%account: profile replaced%", $"%{GotHerePutBack}%") is not [var last]
            || ((string)last[4]).Contains(GotHereRepairedMark, StringComparison.Ordinal)) return null;
        var (restoredAt, revoked) = ((long)last[1], RevokedAt(con));
        var given = GivenHere(con, revoked, restoredAt);
        // what a take-back took or let go (#2678) does not come back
        foreach (var id in con.Rows("SELECT j.value FROM referral_takebacks t, json_each(t.record, '$.goneItems') j WHERE t.account_id = $a").Select(r => (long)r[0]))
            if (given.ContainsKey(id)) given[id]--;
        var after = GivenHere(con, Math.Max(restoredAt, revoked));
        var old = Unmarked(con);
        var kit = KitCopies(con, Bundled(con, RecordsFrom(con), GivenHere(con, RecordsFrom(con))));
        var held = Rowless(con).ToDictionary(g => g.Key, g => g.Count() - kit(g.Key, g.Count()));
        var (items, consumables, services) = (new List<(long, int, int, int, long)>(), 0, 0);
        var bundled = Bundled(con, Math.Max(restoredAt, revoked), []);  // a bundle's copy without a row is not the owed item
        foreach (var (item, count) in given.OrderBy(g => g.Key))
        {
            var have = (int)Math.Max(0, held.GetValueOrDefault(item) - bundled.GetValueOrDefault(item));
            var doubt = old is { } o && o.Items.Contains(item);
            var owed = doubt ? 0 : (int)Math.Max(0, count - have);
            // at most what would be owed if every copy held that a later record explains came from that record
            var possible = (int)(doubt ? count : Math.Max(0, count - Math.Max(0, have - after.GetValueOrDefault(item))));
            if (possible <= 0 || ItemInfo(item) is null) continue;
            if (IsPaidService(item)) services += owed;
            else if (Counted(item)) consumables += owed;
            else
            {
                var before = planned?.Repairs.FirstOrDefault(r => r.Item == item)?.Given.Count ?? 0;
                var lodge = facts.LodgeOfItem(item) is not null && LodgeTypeCounts(con).ContainsKey(item);
                var n = 0;
                while (n < owed && !lodge && !OverOwnLimit(con, item, before + n + 1)) n++;
                var restored = (long)con.Scalar("SELECT COUNT(*) FROM items i JOIN purchases p ON p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND p.account_id = $a AND p.restored = 1 AND i.item_id = ?", item)!;
                items.Add((item, n, owed - n, possible - owed, restored));
            }
        }
        return new((long)last[0], RestoreKind(last[2], last[3]), items, consumables, services);
    }

    /// <summary>`admin restore-repair` (#1473): the items an account bought here before a restore that replaced its profile and lost by it are given back (<see cref="RepairPlan"/>), for every account (or `only`). Nothing is refunded and no wallet is
    /// touched (the gm$ the old floor gave stays too): a copy over its item's limit, or of a lodge type the account has, is left and counted. A lodge item that is given back makes its lodge under a new id from the counter, never the old one.
    /// The same run gives back what the restores dropped of the items got here (<see cref="RepairGotHere"/>, #1924), without a `purchases` row, in lines marked `from`: `got here` that also have `undecided`.
    /// One JSON line per account and item {account, restore, item, name, count, given, overLimit}, then one line per kind of restore {restore, accounts, given, skippedOverLimit, skippedConsumables, skippedServices, skippedBundles, undecided}, then a total line of the same
    /// counts with `applied`. With `apply` each account is one short transaction that judges again inside it and writes the copies (`purchases` for a bought one, so it sells back and a later restore keeps it) and what it handled (`restore_repairs`, also for a copy left,
    /// and a mark on the restore's report for the items got here, so a second run lists nothing); before its commit one line of what it wrote goes to <paramref name="undo"/> (needed with `apply`), which <see cref="UndoRepair"/> reads. Without `apply` nothing is written and no write lock is taken (#1199).</summary>
    public List<string> RepairRestores(bool apply, long? only = null, TextWriter? undo = null)
    {
        if (apply && undo is null) throw new ArgumentException("--apply needs a file for the undo record", nameof(undo));
        var lines = new List<string>();
        var counts = new SortedDictionary<string, long[]>(StringComparer.Ordinal);  // restore -> accounts, given, over limit, consumables, services, bundles, undecided
        foreach (var account in only is { } one ? [one] : Store.AccountIds().Order().ToList())
        {
            using var con = Con(account);
            con.Begin(apply);
            var plan = RepairPlan(con);
            var got = RepairGotHere(con, plan);
            if (plan is null && got is null) continue;
            long[] Counts(string restore) => counts.TryGetValue(restore, out var known) ? known : counts[restore] = new long[7];
            var listed = false;
            void Line(string restore, long item, int given, int overLimit, int? undecided, bool recorded = false, long restored = 0)
            {
                var line = new JsonObject
                {
                    ["account"] = account, ["restore"] = restore, ["item"] = item, ["name"] = ItemName(item), ["count"] = given + overLimit, ["given"] = given, ["overLimit"] = overLimit,
                };
                if (undecided is { } u) (line["undecided"], line["from"]) = (u, "got here");
                if (recorded) line["recorded"] = "in the undo file";
                if (restored > 0 && given > 0) line["restored"] = restored;  // copies marked as restored, which may be the item returned by hand
                lines.Add(line.ToJsonString(LineJson));
                var c = Counts(restore);
                (c[1], c[2], c[6]) = (c[1] + given, c[2] + overLimit, c[6] + (undecided ?? 0));
                if (!listed) { c[0]++; listed = true; }  // an account counts once
            }
            // what is there before the writes: the undo record names the rows above it
            var (guid, loadout, pending) = apply ? (Top(con, "items", "guid"), Top(con, "loadouts", "id"), Top(con, "pending", "id")) : default;
            var lodges = apply ? LodgeRows(con).Select(r => r.Id).ToHashSet() : [];
            var payments = new List<long>();
            var paid = new Dictionary<long, long>();  // the guid of a bought copy given back to its payment
            long? marked = null;
            var open = new JsonArray();
            if (plan is not null)
            {
                var c = Counts(plan.Restore);
                (c[3], c[4], c[5]) = (c[3] + plan.Consumables, c[4] + plan.Services, c[5] + plan.Bundles);
                foreach (var r in plan.Repairs)
                {
                    Line(plan.Restore, r.Item, r.Given.Count, r.OverLimit.Count, null);
                    if (!apply) continue;
                    var guids = r.Given.Count > 0 ? Give(con, Enumerable.Repeat(r.Item, r.Given.Count)) : [];
                    for (var k = 0; k < r.Given.Count; k++)
                    {
                        PlayerRows.MarkBought(con, guids[k], r.Item, r.Given[k].Currency, r.Given[k].Paid, r.Given[k].Ts, r.Given[k].Payment);
                        paid[guids[k]] = r.Given[k].Payment;
                    }
                    foreach (var p in r.Given.Concat(r.OverLimit).GroupBy(x => x.Payment))
                    {
                        con.Exec("INSERT OR REPLACE INTO restore_repairs (account_id, payment, ts, given) VALUES ($a, ?, ?, ?)", p.Key, Store.Now(), r.Given.Count(x => x.Payment == p.Key));
                        payments.Add(p.Key);
                    }
                }
            }
            if (got is not null)
            {
                var c = Counts(got.Restore);
                (c[3], c[4]) = (c[3] + got.Consumables, c[4] + got.Services);
                // the mark ends the listing of this restore, so what stays undecided goes into the undo file
                var mark = apply && got.Items.Any(i => i.Given + i.OverLimit > 0);
                foreach (var (item, given, overLimit, undecided, restored) in got.Items)
                {
                    Line(got.Restore, item, given, overLimit, undecided, mark && undecided > 0, restored);
                    if (apply && given > 0) Give(con, Enumerable.Repeat(item, given));
                    if (mark && undecided > 0) open.Add(new JsonArray(item, undecided));
                }
                if (mark)
                {
                    con.Exec("UPDATE restore_audit SET report = report || ? WHERE account_id = $a AND id = ?", $"{GotHereRepairedMark}{Environment.NewLine}", got.Audit);
                    marked = got.Audit;
                }
            }
            if (!apply) continue;
            if (payments.Count > 0 || marked is not null)
            {
                // [guid, item, the payment or null, the `purchases` row's currency, price and time or nulls]: what the undo compares the row with
                JsonNode Item(object[] r) => new JsonArray((long)r[0], (long)r[1], paid.TryGetValue((long)r[0], out var p) ? p : (long?)null, r[2] as string, r[3] as long?, r[4] as long?);
                JsonArray New(string sql, long above) => [.. con.Rows(sql, above).Select(r => (JsonNode)new JsonArray((long)r[0], (string)r[1]))];
                undo!.WriteLine(new JsonObject
                {
                    ["account"] = account,
                    ["items"] = new JsonArray([.. con.Rows("SELECT i.guid, i.item_id, p.currency, p.paid, p.ts FROM items i LEFT JOIN purchases p ON p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND i.guid > ?", guid)
                        .Select(Item)]),
                    ["lodges"] = new JsonArray([.. LodgeRows(con).Select(r => r.Id).Distinct().Where(id => !lodges.Contains(id)).Select(id => (JsonNode)id)]),
                    ["loadouts"] = New("SELECT id, name || entries FROM loadouts WHERE account_id = $a AND id > ?", loadout),
                    ["pending"] = New("SELECT id, body FROM pending WHERE account_id = $a AND id > ?", pending),
                    ["payments"] = new JsonArray([.. payments.Distinct().Select(p => (JsonNode)p)]),
                    ["audit"] = marked,
                    ["undecided"] = open,  // [item, copies]: for the operator to read, the undo does not use it
                }.ToJsonString());
                undo.Flush();  // the record is on its way to the disk before the rows change
            }
            con.Commit();
        }
        static JsonObject Totals(string? restore, long[] c) => new()
        {
            ["restore"] = restore, ["accounts"] = c[0], ["given"] = c[1], ["skippedOverLimit"] = c[2], ["skippedConsumables"] = c[3], ["skippedServices"] = c[4], ["skippedBundles"] = c[5], ["undecided"] = c[6],
        };
        foreach (var (restore, c) in counts)
            lines.Add(Totals(restore, c).ToJsonString(LineJson));
        var all = new long[7];
        foreach (var c in counts.Values)
            for (var k = 0; k < 7; k++) all[k] += c[k];
        var total = Totals(null, all);
        total.Remove("restore");
        total["applied"] = apply;
        lines.Add(total.ToJsonString(LineJson));
        return lines;
    }

    static long Top(Db con, string table, string column) => (long)con.Scalar($"SELECT COALESCE(MAX({column}), 0) FROM {table} WHERE account_id = $a")!;

    /// <summary>`admin restore-repair --restore <file>`: takes back what <see cref="RepairRestores"/> recorded. A row goes only while it is still the one the repair wrote: a copy by guid, item and `purchases` row (guids are used again), a loadout and a hunt
    /// update by id and content. A payment is marked open again only when every copy of it was taken back, and the mark on the restore's report goes only when every copy got here was; the lodges stay when a lodge item could not be taken.
    /// One transaction per account; without `apply` it only counts, and a second run finds nothing. One JSON line per copy left {account, item, name, guid, skipped} and per payment kept marked {account, payment, kept}, then `{restored, skipped, applied}`.</summary>
    public List<string> UndoRepair(IEnumerable<string> undoLines, bool apply)
    {
        var (restored, skipped) = (0, 0);
        var lines = new List<string>();
        foreach (var o in undoLines.Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()))
        {
            var account = (long)o["account"]!;
            using var con = Con(account);
            con.Begin(apply);
            var kept = new HashSet<long>();
            var (gotKept, lodgeKept) = (false, false);
            foreach (var item in o["items"]!.AsArray())
            {
                var (guid, id, payment) = ((long)item![0]!, (long)item[1]!, (long?)item[2]);
                var row = con.Rows("SELECT p.currency, p.paid, p.ts, p.restored FROM items i LEFT JOIN purchases p ON p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND i.guid = ? AND i.item_id = ?", guid, id)
                    .FirstOrDefault();
                var same = row is not null && row[0] as string == (string?)item[3] && row[1] as long? == (long?)item[4] && row[2] as long? == (long?)item[5] && row[3] is DBNull or 0L;
                if (!same)
                {
                    skipped++;
                    if (payment is { } p) kept.Add(p);
                    else gotKept = true;
                    lodgeKept |= facts.LodgeOfItem(id) is not null;
                    lines.Add(new JsonObject { ["account"] = account, ["item"] = id, ["name"] = ItemName(id), ["guid"] = guid, ["skipped"] = "gone or not the repair's copy" }.ToJsonString(LineJson));
                    continue;
                }
                restored++;
                if (!apply) continue;
                con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", guid);
                con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);
            }
            foreach (var payment in kept.Order())
                lines.Add(new JsonObject { ["account"] = account, ["payment"] = payment, ["kept"] = "a copy of it was not taken back, so it stays handled" }.ToJsonString(LineJson));
            if (!apply) continue;
            if (!lodgeKept)
                foreach (var id in o["lodges"]!.AsArray())
                    con.Exec("DELETE FROM lodges WHERE account_id = $a AND id = ?", (string)id!);
            foreach (var row in o["loadouts"]!.AsArray())
                con.Exec("DELETE FROM loadouts WHERE account_id = $a AND id = ? AND name || entries = ?", (long)row![0]!, (string)row[1]!);
            foreach (var row in o["pending"]!.AsArray())
                con.Exec("DELETE FROM pending WHERE account_id = $a AND id = ? AND body = ?", (long)row![0]!, (string)row[1]!);
            foreach (var payment in o["payments"]!.AsArray().Select(p => (long)p!).Where(p => !kept.Contains(p)))
                con.Exec("DELETE FROM restore_repairs WHERE account_id = $a AND payment = ?", payment);
            if (!gotKept && o["audit"] is { } audit)
                con.Exec("UPDATE restore_audit SET report = replace(report, ?, '') WHERE account_id = $a AND id = ?", $"{GotHereRepairedMark}{Environment.NewLine}", (long)audit);
            con.Commit();
        }
        lines.Add(new JsonObject { ["restored"] = restored, ["skipped"] = skipped, ["applied"] = apply }.ToJsonString(LineJson));
        return lines;
    }
}
