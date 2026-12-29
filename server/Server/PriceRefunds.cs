// #2712, docs/server.md#price-refunds: when the regular price of an item or bundle goes down, whoever bought it less than 14 days before gets the difference back, in the currency he paid. What was paid is the wallet
// history's (`wallet_log`: every payment with its time, amount and one item id per piece); what a copy that can be sold back still counts for is `purchases.paid`, lowered with each refund. A refund is a wallet row of
// its own whose `refund` column names the payments it covered and the price a piece of each has cost since, so judging the same cut again finds nothing left.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One lowered regular price (`price_cuts`): of an item or a bundle, in one currency, at the time it went into force. <paramref name="Waits"/>: it is paid only by `admin price-refund --apply`.</summary>
public sealed record PriceCut(long N, long Ts, bool Bundle, long Id, string Currency, long Old, long New, bool Waits = false);

/// <summary>`price_base`, the regular price last seen of everything the store charges, `price_cuts`, and the two `wallet_log` columns: `bundle` (the bundle a payment bought) and `refund` (on a refund's row, JSON
/// [[payment `n`, what a piece of it has cost since], ...]).</summary>
public static class PriceRefunds
{
    public static void Migrate(Db con)
    {
        con.Script("""
            CREATE TABLE IF NOT EXISTS price_base (bundle INTEGER NOT NULL, id INTEGER NOT NULL, currency TEXT NOT NULL, price INTEGER NOT NULL, PRIMARY KEY (bundle, id, currency)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS price_cuts (n INTEGER PRIMARY KEY, ts INTEGER NOT NULL, bundle INTEGER NOT NULL, id INTEGER NOT NULL, currency TEXT NOT NULL, old INTEGER NOT NULL, new INTEGER NOT NULL,
                waits INTEGER NOT NULL DEFAULT 0, done INTEGER NOT NULL DEFAULT 0);
            """);
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('wallet_log') WHERE name = 'refund'")! == 0)
            con.Script("ALTER TABLE wallet_log ADD COLUMN bundle INTEGER; ALTER TABLE wallet_log ADD COLUMN refund TEXT");
    }
}

public sealed partial class State
{
    /// <summary>The `wallet_log` reason of a price refund, followed by the item's or bundle's name. Such a row lists no item (`item_ids`): a restore counts every other row that lists items as items given
    /// (<see cref="GivenHere"/>), on an older server too.</summary>
    public const string PRICE_REFUND = "Price refund: ";

    const long RefundWindow = 14 * 86400;

    /// <summary>The protection against a typing mistake (a price of 2000 saved as 2): a new price below half of the old one is not paid by itself, it waits for `admin price-refund --apply`.</summary>
    static bool WaitsForOperator(long old, long now) => now * 2 < old;

    /// <summary>Who gets no refund now: a banned account, one being deleted and one that is gone. `admin price-refund --apply` judges every recorded cut again, so it pays a banned one after the unban. A lock and a hold
    /// change nothing.</summary>
    static bool NoRefund(Db con) => con.Scalar($"SELECT 1 FROM accounts WHERE id = $a AND banned IN (0, {Locks.Flag})") is null;

    /// <summary>The regular price of everything the store in force charges for: before any sale, `store_items` included. An item not sold in a currency (not buyable, no price) has none there; the taxidermy services are
    /// charged by the facts file's price, not the store's.</summary>
    Dictionary<(bool Bundle, long Id, string Currency), long> RegularPrices()
    {
        var prices = new Dictionary<(bool, long, string), long>();
        foreach (var (id, item) in items)
            if (id is not (TaxidermyItem or SkullItem))
                foreach (var (currency, key) in WALLETS.Values)
                    if ((id == RefillService ? !Py.Truthy(G(item, "notbuyable", null)) : Sellable(item, key)) && Listed(item, key) is > 0 and var price)
                        prices[(false, id, currency)] = price;
        foreach (var b in Shop.Bundles)
            if (Whole(b["price"]) is > 0 and var em)
                (prices[(true, Py.L(b["id"]), "em")], prices[(true, Py.L(b["id"]), "gm")]) = (em, BundleGmList(b));
        return prices;
    }

    /// <summary>Compares the regular prices in force with those seen last (`price_base`) and records each lowered one; returns a line for each that waits for the operator (<see cref="WaitsForOperator"/>): its base stays,
    /// so a corrected price drops it. A price seen for the first time is only noted, so the first start of this feature records nothing. Nothing while the start refused `store_items`: the catalogue's prices are in
    /// force then for want of the operator's.</summary>
    public List<string> RecordPriceCuts()
    {
        var waiting = new List<string>();
        if (StoreItemsRefused) return waiting;
        using var pin = PinNow();
        using var con = Store.Open();
        con.Begin();
        var now = (long)Clock();
        var seen = con.Rows("SELECT bundle, id, currency, price FROM price_base").ToDictionary(r => ((long)r[0] != 0, (long)r[1], (string)r[2]), r => (long)r[3]);
        var held = con.Rows("SELECT bundle, id, currency, n, new FROM price_cuts WHERE waits = 1").ToDictionary(r => ((long)r[0] != 0, (long)r[1], (string)r[2]), r => (N: (long)r[3], New: (long)r[4]));
        foreach (var (key, price) in RegularPrices())
        {
            var (bundle, id, currency) = key;
            var known = seen.TryGetValue(key, out var old);
            var waits = known && WaitsForOperator(old, price);
            if (held.TryGetValue(key, out var w))
            {
                if (waits && w.New == price) continue;  // said once
                con.Exec("DELETE FROM price_cuts WHERE n = ?", w.N);
            }
            if (known && price < old)
            {
                Record(con, new(0, now, bundle, id, currency, old, price, waits));
                if (waits)
                {
                    waiting.Add($"{PriceLabel(bundle, id)}: {currency}$ {old} -> {price} is below half the old price, so nothing is paid by itself: correct the price, or pay with `admin price-refund --apply`");
                    continue;
                }
            }
            if (!known || price != old)
                con.Exec("INSERT OR REPLACE INTO price_base (bundle, id, currency, price) VALUES (?, ?, ?, ?)", bundle ? 1 : 0, id, currency, price);
        }
        con.Commit();
        return waiting;
    }

    static void Record(Db con, PriceCut cut) =>
        con.Exec("INSERT INTO price_cuts (ts, bundle, id, currency, old, new, waits) VALUES (?, ?, ?, ?, ?, ?, ?)", cut.Ts, cut.Bundle ? 1 : 0, cut.Id, cut.Currency, cut.Old, cut.New, cut.Waits ? 1 : 0);

    static List<PriceCut> Cuts(Db con, string where) =>
        [.. con.Rows($"SELECT n, ts, bundle, id, currency, old, new, waits FROM price_cuts WHERE {where} ORDER BY ts, n")
            .Select(r => new PriceCut((long)r[0], (long)r[1], (long)r[2] != 0, (long)r[3], (string)r[4], (long)r[5], (long)r[6], (long)r[7] != 0))];

    /// <summary>The server's pass: pays the recorded cuts no pass has finished (also those of a pass a stop cut short) and returns what it paid, a line per cut.</summary>
    public List<string> PayPriceCuts()
    {
        List<PriceCut> cuts;
        using (var con = Store.Open())
            cuts = Cuts(con, "done = 0 AND waits = 0");
        if (cuts.Count == 0) return [];
        var totals = RefundCuts(cuts, apply: true);
        MarkDone(cuts);
        return Report(totals, accounts: false, "");
    }

    void MarkDone(List<PriceCut> cuts)
    {
        using var con = Store.Open();
        con.Exec($"UPDATE price_cuts SET done = 1 WHERE n IN ({string.Join(", ", cuts.Select(c => c.N))})");
    }

    /// <summary>`admin price-refund`: what each recorded cut and each price the settings in force here would cut still owes; with <paramref name="apply"/> the recorded ones are paid, those that wait too while their price
    /// is the one in force. <paramref name="accounts"/> adds the account numbers to each line.</summary>
    public List<string> PriceRefundReport(bool apply, bool accounts)
    {
        using var pin = PinNow();
        var prices = RegularPrices();
        List<PriceCut> cuts, unrecorded = [];
        using (var con = Store.Open())
        {
            con.Begin(apply);
            if ((long)con.Scalar("SELECT COUNT(*) FROM price_base")! == 0)
                return ["no prices recorded yet: the server records them when it starts, and pays nothing for what changed before that"];
            cuts = Cuts(con, "1");
            cuts.RemoveAll(c => c.Waits && !(prices.TryGetValue((c.Bundle, c.Id, c.Currency), out var p) && p == c.New));
            if (!apply)
                foreach (var r in con.Rows("SELECT bundle, id, currency, price FROM price_base"))
                {
                    var key = (Bundle: (long)r[0] != 0, Id: (long)r[1], Currency: (string)r[2]);
                    if (prices.TryGetValue(key, out var price) && price < (long)r[3] && !cuts.Any(c => c.Waits && (c.Bundle, c.Id, c.Currency) == key))
                        unrecorded.Add(new(-1 - unrecorded.Count, (long)Clock(), key.Bundle, key.Id, key.Currency, (long)r[3], price, WaitsForOperator((long)r[3], price)));
                }
            else
                foreach (var c in cuts.Where(c => c.Waits))
                {
                    con.Exec("UPDATE price_cuts SET waits = 0 WHERE n = ?", c.N);
                    con.Exec("UPDATE price_base SET price = ? WHERE bundle = ? AND id = ? AND currency = ?", c.New, c.Bundle ? 1 : 0, c.Id, c.Currency);
                }
            con.Commit();
        }
        cuts.AddRange(unrecorded);
        if (cuts.Count == 0) return ["no price went down: nothing to refund"];
        var totals = RefundCuts(cuts, apply);
        if (apply) MarkDone(cuts);
        totals.RemoveAll(x => x.Cut.N > 0 && !x.Cut.Waits && x.Total.Accounts.Count == 0 && x.Total.Unsure == 0);  // recorded cuts paid off long ago
        return Report(totals, accounts, apply ? "" : "dry run, nothing written");
    }

    /// <summary>`admin price-refund --cut <time> --items <ids>`: a cut made before the server recorded prices, from the catalogue's price (the old one) to the one in force, at <paramref name="ts"/>. Refused, with nothing
    /// done, for an item whose price in force is lower in neither currency.</summary>
    public List<string> PastPriceCut(long ts, IReadOnlyList<long> ids, bool apply, bool accounts)
    {
        using var pin = PinNow();
        if (ts > Clock()) throw new InvalidDataException("--cut: the time of a cut made already");
        var prices = RegularPrices();
        var cuts = new List<PriceCut>();
        foreach (var id in ids.Distinct())
        {
            if (!catalogueShelf.Items.TryGetValue(id, out var was))
                throw new InvalidDataException($"item {id}: not in the catalogue");
            var found = cuts.Count;
            foreach (var (currency, key) in WALLETS.Values)
                if (prices.TryGetValue((false, id, currency), out var price) && price < Listed(was, key))
                    cuts.Add(new(-1 - cuts.Count, ts, false, id, currency, Listed(was, key), price));
            if (cuts.Count == found)
                throw new InvalidDataException($"{PriceLabel(false, id)}: the price in force is not lower than the catalogue's (em$ {Listed(was, "price")} -> {prices.GetValueOrDefault((false, id, "em"))}, gm$ {Listed(was, "silver_price")} -> {prices.GetValueOrDefault((false, id, "gm"))}), nothing done");
        }
        if (apply)
        {
            using var con = Store.Open();
            con.Begin();
            foreach (var c in cuts)
                if (con.Scalar("SELECT 1 FROM price_cuts WHERE ts = ? AND bundle = 0 AND id = ? AND currency = ?", c.Ts, c.Id, c.Currency) is null)
                    Record(con, c);
            cuts = [.. Cuts(con, $"ts = {ts} AND bundle = 0").Where(r => cuts.Any(c => (c.Id, c.Currency) == (r.Id, r.Currency)))];
            con.Commit();
        }
        var totals = RefundCuts(cuts, apply);
        if (apply) MarkDone(cuts);
        return Report(totals, accounts, apply ? "" : "dry run, nothing written; add --apply to pay");
    }

    /// <summary>What one cut owes: the accounts, the pieces (bundles) and the sum, in the cut's currency. <see cref="Unsure"/>: bundle payments from before they named their bundle that no item list tells.</summary>
    sealed class CutTotal
    {
        public readonly SortedSet<long> Accounts = [];
        public long Pieces, Amount, Unsure;
    }

    List<string> Report(List<(PriceCut Cut, CutTotal Total)> totals, bool accounts, string note)
    {
        var lines = totals.Select(x =>
        {
            var (c, t) = x;
            return $"{PriceLabel(c.Bundle, c.Id)}: {c.Currency}$ {c.Old} -> {c.New}: {t.Accounts.Count} account(s), {t.Pieces} {(c.Bundle ? "bundle(s)" : "piece(s)")}, {t.Amount} {c.Currency}$"
                + (c.Waits ? ", waits for --apply" : "")
                + (t.Unsure > 0 ? $"; {t.Unsure} older bundle payment(s) cannot be told, not paid" : "")
                + (accounts && t.Accounts.Count > 0 ? $" (account(s) {string.Join(", ", t.Accounts)})" : "");
        }).ToList();
        lines.Add($"price refunds: {totals.SelectMany(x => x.Total.Accounts).Distinct().Count()} account(s), {totals.Where(x => x.Cut.Currency == "em").Sum(x => x.Total.Amount)} em$, "
                  + $"{totals.Where(x => x.Cut.Currency == "gm").Sum(x => x.Total.Amount)} gm${(note.Length > 0 ? $"; {note}" : "")}");
        return lines;
    }

    /// <summary>Judges every account that paid inside a cut's 14 days; with <paramref name="apply"/> one short transaction each, which reads and judges again inside it and writes the money, the lowered prices and the one
    /// message together. The accounts are listed again until no new one shows up, so one a restore gave another id meanwhile is judged under it.</summary>
    List<(PriceCut Cut, CutTotal Total)> RefundCuts(List<PriceCut> cuts, bool apply)
    {
        cuts = [.. cuts.OrderBy(c => c.Ts)];  // stable: the cuts of one look stay in the order recorded
        var totals = cuts.ToDictionary(c => c, _ => new CutTotal());
        var (from, to) = (cuts[0].Ts - RefundWindow, cuts[^1].Ts);
        var judged = new HashSet<long>();
        List<long> accounts;
        do
        {
            using (var all = Store.Open())
                accounts = [.. all.UncheckedRows(string.Create(CultureInfo.InvariantCulture, $"SELECT DISTINCT account_id FROM wallet_log WHERE ts > {from} AND ts <= {to} AND amount < 0 AND summary = '{PAYMENT}'"))
                    .Select(r => (long)r[0]).Where(judged.Add)];
            foreach (var account in accounts)
                RefundAccount(account, cuts, apply, totals);
        } while (accounts.Count > 0);
        return [.. cuts.Select(c => (c, totals[c]))];
    }

    /// <summary>A payment of one account, as far as a refund judges it.</summary>
    sealed class Payment(long n, long ts, string currency, long amount, long[] ids, long? bundle, bool isBundle)
    {
        public long N => n;
        public long Ts => ts;
        public string Currency => currency;
        public long Amount => amount;
        public long[] Ids => ids;
        public long? Bundle => bundle;
        public bool IsBundle => isBundle;
        public long Price = isBundle ? amount : amount / ids.Length;  // what a piece (a bundle: the bundle) has cost so far
        public readonly List<long> Returned = [];  // the item of each piece a restore paid back
        public readonly HeldCopy?[] Copies = new HeldCopy?[ids.Length];  // by the place in ids: the copy still held that this payment bought
    }

    sealed class HeldCopy(long guid, long itemId, string currency, long paid, long ts)
    {
        public long Guid => guid;
        public long ItemId => itemId;
        public string Currency => currency;
        public long Ts => ts;
        public long Paid = paid;
        public bool Taken;
    }

    /// <summary>The bundle a payment from before `wallet_log.bundle` bought: the one whose item list is exactly the payment's, else null.</summary>
    long? BundleOf(long[] ids)
    {
        var sorted = ids.Order().ToList();
        var found = Shop.Bundles.Where(b => Arr(b["items"]).Select(Py.L).Order().SequenceEqual(sorted)).Take(2).ToList();
        return found.Count == 1 ? Py.L(found[0]["id"]) : null;
    }

    /// <summary>The account's payments after <paramref name="after"/> up to <paramref name="to"/>, each with what a piece has cost since its refunds, what a restore paid back and the copies still held.</summary>
    List<Payment> PaymentsOf(Db con, long after, long to)
    {
        var wallets = con.Rows("SELECT currency FROM wallet WHERE account_id = $a").Select(r => (string)r[0]).ToHashSet();
        var payments = con.Rows("SELECT n, ts, currency, amount, item_ids, bundle FROM wallet_log WHERE account_id = $a AND ts > ? AND ts <= ? AND amount < 0 AND summary = ? ORDER BY ts, n", after, to, PAYMENT)
            .Select(r =>
            {
                long[] ids = JsonNode.Parse((string)r[4]) is JsonArray a ? [.. a.Select(Py.L)] : [];
                var named = r[5] as long?;
                var isBundle = named is not null || ids.Distinct().Skip(1).Any();
                return ids.Length == 0 ? null : new Payment((long)r[0], (long)r[1], (string)r[2], -(long)Math.Round(Convert.ToDouble(r[3])), ids, named ?? (isBundle ? BundleOf(ids) : null), isBundle);
            })
            .OfType<Payment>().Where(p => wallets.Contains(p.Currency)).ToList();
        if (payments.Count == 0) return payments;
        var byNumber = payments.ToDictionary(p => p.N);
        foreach (var r in con.Rows("SELECT refund FROM wallet_log WHERE account_id = $a AND refund IS NOT NULL"))
            foreach (var covered in (JsonArray)JsonNode.Parse((string)r[0])!)
                if (byNumber.TryGetValue(Py.L(covered![0]), out var p))
                    p.Price = Math.Min(p.Price, Py.L(covered[1]));
        // a restore's refund names the item, not the payment: it takes a piece of the newest payment before it, one at that price first
        foreach (var r in con.Rows("SELECT ts, currency, amount, item_ids FROM wallet_log WHERE account_id = $a AND ts > ? AND summary LIKE ? ORDER BY n", after, REFUNDED + "%"))
            foreach (var item in ((JsonArray)JsonNode.Parse((string)r[3])!).Select(Py.L))
                payments.Where(p => p.Ts <= (long)r[0] && p.Currency == (string)r[1] && p.Ids.Count(i => i == item) > p.Returned.Count(i => i == item))
                    .OrderByDescending(p => p.Price == (long)Math.Round(Convert.ToDouble(r[2]))).ThenByDescending(p => p.Ts).FirstOrDefault()?.Returned.Add(item);
        var copies = con.Rows("SELECT p.guid, p.item_id, p.currency, p.paid, p.ts FROM purchases p JOIN items i ON i.account_id = $a AND i.guid = p.guid AND i.item_id = p.item_id "
                              + "WHERE p.account_id = $a AND p.restored = 0 AND p.ts > ? ORDER BY p.ts, p.guid", after)
            .Select(r => new HeldCopy((long)r[0], (long)r[1], (string)r[2], (long)r[3], (long)r[4])).ToList();
        foreach (var p in payments)
            for (var k = 0; k < p.Ids.Length; k++)  // the purchase writes its copies' rows right after its wallet row
                if (copies.FirstOrDefault(c => !c.Taken && c.ItemId == p.Ids[k] && c.Currency == p.Currency && c.Ts >= p.Ts && c.Ts <= p.Ts + 2) is { } copy)
                    (p.Copies[k], copy.Taken) = (copy, true);
        return payments;
    }

    /// <summary>One wallet row of a refund: what one thing in one currency pays one account.</summary>
    sealed class RefundRow
    {
        public long Amount;
        public readonly Dictionary<long, long> Covered = [];  // payment n to what a piece of it has cost since
        public readonly HashSet<HeldCopy> Lowered = [];
    }

    /// <summary>A copy of an item that can be sold back is counted by its `purchases` row, so one sold or otherwise gone gets nothing; everything else is counted by the wallet history, used up or not.</summary>
    bool SellsBack(long itemId) => items.TryGetValue(itemId, out var item) && NeverSold(itemId, item) is null;

    void RefundAccount(long account, List<PriceCut> cuts, bool apply, Dictionary<PriceCut, CutTotal> totals)
    {
        using var pin = PinNow();
        using var con = Con(account);
        con.Begin(apply);
        if (NoRefund(con)) return;
        var payments = PaymentsOf(con, Math.Max(cuts[0].Ts - RefundWindow, RevokedAt(con)), cuts[^1].Ts);
        var rows = new OrderedDictionary<(bool Bundle, long Id, string Currency), RefundRow>();
        foreach (var c in cuts)
            foreach (var p in payments)
            {
                if (p.Currency != c.Currency || p.Ts <= c.Ts - RefundWindow || p.Ts > c.Ts) continue;
                if (c.Bundle && p.IsBundle && p.Bundle is null && Shop.Bundles.Any(b => Py.L(b["id"]) == c.Id && p.Ids.All(Arr(b["items"]).Select(Py.L).Contains)))
                    totals[c].Unsure++;
                if (c.Bundle ? p.Bundle != c.Id : p.IsBundle || p.Ids[0] != c.Id) continue;
                if (p.Price <= c.New) continue;
                long amount = 0, pieces = 0;
                var lowered = new List<(HeldCopy Copy, long Paid)>();
                if (c.Bundle)
                {
                    // the bundle's difference, by the share of the price of the copies still held
                    long[] shares = p.Ids.All(items.ContainsKey) ? Shares(p.Ids, p.Currency, p.Amount) : [.. p.Ids.Select(_ => 0L)];
                    if (shares.Sum() == 0) Array.Fill(shares, 1);
                    var returned = p.Returned.ToList();
                    long held = 0;
                    for (var k = 0; k < p.Ids.Length; k++)
                        if (SellsBack(p.Ids[k]) ? p.Copies[k] is not null : !returned.Remove(p.Ids[k]))
                        {
                            held += shares[k];
                            if (p.Copies[k] is { } copy) lowered.Add((copy, copy.Paid * c.New / p.Price));
                        }
                    (amount, pieces) = ((p.Price - c.New) * held / shares.Sum(), held > 0 ? 1 : 0);
                }
                else
                {
                    foreach (var copy in p.Copies.OfType<HeldCopy>().Where(x => x.Paid > c.New))
                        lowered.Add((copy, c.New));
                    (amount, pieces) = SellsBack(c.Id)
                        ? (lowered.Sum(x => x.Copy.Paid - c.New), lowered.Count)
                        : ((p.Price - c.New) * (p.Ids.Length - p.Returned.Count), p.Ids.Length - p.Returned.Count);
                }
                if (amount <= 0) continue;
                p.Price = c.New;
                var key = (c.Bundle, c.Id, c.Currency);
                if (!rows.TryGetValue(key, out var row)) rows[key] = row = new();
                row.Amount += amount;
                row.Covered[p.N] = c.New;
                foreach (var (copy, paid) in lowered)
                {
                    copy.Paid = paid;
                    row.Lowered.Add(copy);
                }
                totals[c].Accounts.Add(account);
                totals[c].Pieces += pieces;
                totals[c].Amount += amount;
            }
        if (!apply || rows.Count == 0) return;
        foreach (var (key, row) in rows)
        {
            var balance = AddCurrency(con, key.Currency, row.Amount, PRICE_REFUND + PriceName(null, key.Bundle, key.Id))!;  // the wallet row is there (PaymentsOf)
            con.Exec("UPDATE wallet_log SET refund = ? WHERE account_id = $a AND n = last_insert_rowid()",
                     Py.Dumps(new JsonArray([.. row.Covered.Select(x => (JsonNode?)new JsonArray(x.Key, x.Value))])));
            foreach (var copy in row.Lowered)
                con.Exec("UPDATE purchases SET paid = ? WHERE account_id = $a AND guid = ?", copy.Paid, copy.Guid);
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = key.Currency, ["update"] = 15 }));
        }
        Uploads.Notify(con, lang => InboxTexts.Say(lang, "price_refund", rows.GroupBy(r => (r.Key.Bundle, r.Key.Id))
            .Select(g => InboxTexts.Say(lang, "price_refund_item", PriceName(lang, g.Key.Bundle, g.Key.Id),
                InboxTexts.List(lang, [.. g.OrderBy(r => r.Key.Currency, StringComparer.Ordinal).Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Value.Amount} {r.Key.Currency}$"))])))
            .Aggregate((all, next) => InboxTexts.Say(lang, "price_refund_next", all, next))));
        con.Commit();
    }

    /// <summary>The name of an item (with its variant: the packs of one item share a name) or bundle as a player reads it in the language.</summary>
    string PriceName(string? lang, bool bundle, long id)
    {
        if (bundle)
            return Shop.Bundles.FirstOrDefault(b => Py.L(b["id"]) == id) is { } b ? Py.Str(ItemTexts.BundleName(lang, b) ?? "#" + id) : "#" + id;
        if (!items.TryGetValue(id, out var item)) return "#" + id;
        var name = Py.Str(ItemTexts.Name(lang, item) ?? "#" + id);
        return ItemTexts.Variant(lang, item) is { } variant && Py.Str(variant) is { Length: > 0 } text ? $"{name} ({text})" : name;
    }

    /// <summary>An item or bundle as the operator's lines name it.</summary>
    string PriceLabel(bool bundle, long id) => $"{(bundle ? "bundle" : "item")} {id} \"{PriceName(null, bundle, id)}\"";
}
