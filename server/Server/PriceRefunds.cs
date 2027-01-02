// #2712, docs/server.md#price-refunds: when the regular price of an item or bundle goes down, whoever bought it less than 14 days before gets the difference back, in the currency he paid. What was paid is the wallet
// history's (`wallet_log`: every payment with its time, amount and one item id per piece); what a copy that can be sold back still counts for is `purchases.paid`, lowered with each refund. A refund is a wallet row of
// its own whose `refund` column names the payments it covered and the part of a piece's price it gave back ([from, to]); a part is given back once, so judging the same cut again finds nothing left, and the
// steps of several cuts add up to at most what was paid above the lowest price, in whatever order they are paid.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One lowered regular price (`price_cuts`): of an item or a bundle, in one currency, at the time it went into force. <paramref name="Waits"/>: it is paid only by `admin price-refund --apply`.</summary>
public sealed record PriceCut(long N, long Ts, bool Bundle, long Id, string Currency, long Old, long New, bool Waits = false);

/// <summary>`price_base`, the regular price last seen of everything the store charges, `price_cuts`, and the two `wallet_log` columns: `bundle` (the bundle a payment bought) and `refund` (on a refund's row, JSON
/// [[payment `n`, from, to], ...]: the prices between which a piece of that payment was paid back). Every payment this version writes has `bundle` set (0: none), so one without it is an older server's.</summary>
public static class PriceRefunds
{
    public static void Migrate(Db con)
    {
        con.Script("""
            CREATE TABLE IF NOT EXISTS price_base (bundle INTEGER NOT NULL, id INTEGER NOT NULL, currency TEXT NOT NULL, price INTEGER NOT NULL, PRIMARY KEY (bundle, id, currency)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS price_cuts (n INTEGER PRIMARY KEY, ts INTEGER NOT NULL, bundle INTEGER NOT NULL, id INTEGER NOT NULL, currency TEXT NOT NULL, old INTEGER NOT NULL, new INTEGER NOT NULL,
                waits INTEGER NOT NULL DEFAULT 0, done INTEGER NOT NULL DEFAULT 0);
            """);
        foreach (var (table, column, type) in new[] { ("wallet_log", "bundle", "INTEGER"), ("wallet_log", "refund", "TEXT"), ("wallet_log", "shares", "TEXT"), ("purchases", "payment", "INTEGER") })
            if ((long)con.Scalar($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'")! == 0)
                con.Script($"ALTER TABLE {table} ADD COLUMN {column} {type}");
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

    /// <summary>Who gets no refund now: a banned or locked account, one being deleted and one that is gone. `admin price-refund --apply` judges every recorded cut again, so it pays one after the unban or unlock. A hold changes
    /// nothing.</summary>
    static bool NoRefund(Db con) => con.Scalar("SELECT 1 FROM accounts WHERE id = $a AND banned = 0") is null;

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
            if (BundleSale(b) is not null && Whole(b["price"]) is var em)
                (prices[(true, Py.L(b["id"]), "em")], prices[(true, Py.L(b["id"]), "gm")]) = (em, BundleGmList(b));
        return prices;
    }

    /// <summary>Compares the regular prices in force with those seen last (`price_base`) and records each lowered one, measured from the price just before it; returns a line for each new one that waits for the
    /// operator (<see cref="WaitsForOperator"/>). A waiting one stays, unpaid, until the command pays it or the price goes above it (<see cref="PriceStep"/>). A price seen for the first time is only noted, so the first
    /// start of this feature records nothing. Nothing while the start refused `store_items`: the catalogue's prices are in force then for want of the operator's.</summary>
    public List<string> RecordPriceCuts()
    {
        var waiting = new List<string>();
        if (StoreItemsRefused) return waiting;
        using var pin = PinNow();
        using var con = Store.Open();
        con.Begin();
        var now = (long)Clock();
        var seen = con.Rows("SELECT bundle, id, currency, price FROM price_base").ToDictionary(r => ((long)r[0] != 0, (long)r[1], (string)r[2]), r => (long)r[3]);
        var held = Cuts(con, "waits = 1").ToLookup(c => (c.Bundle, c.Id, c.Currency));
        foreach (var (key, price) in RegularPrices())
        {
            var (bundle, id, currency) = key;
            var known = seen.TryGetValue(key, out var last);
            if (known && price == last) continue;
            if (known)
            {
                var (corrected, from) = PriceStep(last, price, held[key]);
                foreach (var c in corrected)
                    con.Exec("DELETE FROM price_cuts WHERE n = ?", c.N);
                if (price < from)
                {
                    var waits = WaitsForOperator(from, price);
                    Record(con, new(0, now, bundle, id, currency, from, price, waits));
                    if (waits)
                        waiting.Add($"{PriceLabel(bundle, id)}: {currency}$ {from} -> {price} is below half the old price, so nothing is paid by itself: correct the price, or pay with `admin price-refund --apply`");
                }
            }
            con.Exec("INSERT OR REPLACE INTO price_base (bundle, id, currency, price) VALUES (?, ?, ?, ?)", bundle ? 1 : 0, id, currency, price);
        }
        con.Commit();
        return waiting;
    }

    /// <summary>What a price going from <paramref name="last"/> to <paramref name="price"/> does: a price above that of a waiting cut corrects it (it is dropped), and the change is then measured from the price it was
    /// cut from.</summary>
    static (List<PriceCut> Corrected, long From) PriceStep(long last, long price, IEnumerable<PriceCut> waiting)
    {
        List<PriceCut> corrected = price > last ? [.. waiting.Where(c => price > c.New)] : [];
        return (corrected, corrected.Count > 0 ? corrected.Max(c => c.Old) : last);
    }

    static void Record(Db con, PriceCut cut) =>
        con.Exec("INSERT INTO price_cuts (ts, bundle, id, currency, old, new, waits) VALUES (?, ?, ?, ?, ?, ?, ?)", cut.Ts, cut.Bundle ? 1 : 0, cut.Id, cut.Currency, cut.Old, cut.New, cut.Waits ? 1 : 0);

    static List<PriceCut> Cuts(Db con, string where) =>
        [.. con.Rows($"SELECT n, ts, bundle, id, currency, old, new, waits FROM price_cuts WHERE {where} ORDER BY ts, n")
            .Select(r => new PriceCut((long)r[0], (long)r[1], (long)r[2] != 0, (long)r[3], (string)r[4], (long)r[5], (long)r[6], (long)r[7] != 0))];

    /// <summary>The server's pass: pays the recorded cuts no pass has finished (also those of a pass a stop cut short) and returns what it paid, a line per cut. An account that fails goes to
    /// <paramref name="failed"/>; the cuts stay unfinished then, so the next pass tries it again.</summary>
    public List<string> PayPriceCuts(List<long>? failed = null)
    {
        List<PriceCut> cuts;
        using (var con = Store.Open())
            cuts = Cuts(con, "done = 0 AND waits = 0");
        if (cuts.Count == 0) return [];
        failed ??= [];
        var totals = RefundCuts(cuts, apply: true, failed);
        if (failed.Count == 0) MarkDone(cuts);
        return Report(totals, failed, accounts: false, "");
    }

    void MarkDone(List<PriceCut> cuts)
    {
        using var con = Store.Open();
        con.Exec($"UPDATE price_cuts SET done = 1 WHERE n IN ({string.Join(", ", cuts.Select(c => c.N))})");
    }

    /// <summary>Whether a start or `admin migrate` of a server with price refunds has been at this database.</summary>
    bool KeepsPrices()
    {
        using var con = Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('wallet_log') WHERE name = 'refund'")! > 0;
    }

    const string NoPriceRecords = "this database has no price records yet: start the server of this version on it once (or run `admin migrate` with the server stopped)";

    /// <summary>`admin price-refund`: what each recorded cut and each price the settings in force here would cut still owes; with <paramref name="apply"/> the recorded ones are paid, those that wait too (down to the price
    /// in force) unless it is above theirs. <paramref name="accounts"/> adds the account numbers to each line.</summary>
    public List<string> PriceRefundReport(bool apply, bool accounts)
    {
        if (!KeepsPrices()) return [NoPriceRecords];
        using var pin = PinNow();
        var prices = RegularPrices();
        List<PriceCut> cuts, unrecorded = [];
        using (var con = Store.Open())
        {
            con.Begin(apply);
            if ((long)con.Scalar("SELECT COUNT(*) FROM price_base")! == 0)
                return ["no prices recorded yet: the server records them when it starts, and pays nothing for what changed before that"];
            cuts = Cuts(con, "1");
            if (!apply)
                foreach (var r in con.Rows("SELECT bundle, id, currency, price FROM price_base"))
                {
                    var key = (Bundle: (long)r[0] != 0, Id: (long)r[1], Currency: (string)r[2]);
                    if (!prices.TryGetValue(key, out var price) || price == (long)r[3]) continue;
                    var (corrected, from) = PriceStep((long)r[3], price, cuts.Where(c => c.Waits && (c.Bundle, c.Id, c.Currency) == key));
                    cuts.RemoveAll(corrected.Contains);
                    if (price < from)
                        unrecorded.Add(new(-1 - unrecorded.Count, (long)Clock(), key.Bundle, key.Id, key.Currency, from, price, WaitsForOperator(from, price)));
                }
            cuts.RemoveAll(c => c.Waits && !(prices.TryGetValue((c.Bundle, c.Id, c.Currency), out var p) && p <= c.New));
            cuts = [.. cuts.Select(c => c.Waits ? c with { New = prices[(c.Bundle, c.Id, c.Currency)], Waits = !apply } : c)];
            if (apply)
                foreach (var c in cuts)
                    con.Exec("UPDATE price_cuts SET waits = 0, new = ? WHERE n = ? AND waits = 1", c.New, c.N);
            con.Commit();
        }
        cuts.AddRange(unrecorded);
        if (cuts.Count == 0) return ["no price went down: nothing to refund"];
        var failed = new List<long>();
        var totals = RefundCuts(cuts, apply, failed);
        if (apply && failed.Count == 0) MarkDone(cuts);
        totals.RemoveAll(x => x.Cut.N > 0 && !x.Cut.Waits && x.Total.Accounts.Count == 0 && x.Total.Unsure == 0);  // recorded cuts paid off long ago
        return Report(totals, failed, accounts, apply ? "" : "dry run, nothing written");
    }

    /// <summary>`admin price-refund --cut <time> --items <ids>`: a cut made before the server recorded prices, from the catalogue's price (the old one) to the one in force, at <paramref name="ts"/>. Refused, with nothing
    /// done, for an item whose price in force is lower in neither currency.</summary>
    public List<string> PastPriceCut(long ts, IReadOnlyList<long> ids, bool apply, bool accounts)
    {
        if (!KeepsPrices()) return [NoPriceRecords];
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
        var failed = new List<long>();
        var totals = RefundCuts(cuts, apply, failed);
        if (apply && failed.Count == 0) MarkDone(cuts);
        return Report(totals, failed, accounts, apply ? "" : "dry run, nothing written; add --apply to pay");
    }

    /// <summary>What one cut owes: the accounts, the pieces (bundles) and the sum, in the cut's currency. <see cref="Unsure"/>: bundle payments from before they named their bundle that no item list tells.</summary>
    sealed class CutTotal
    {
        public readonly SortedSet<long> Accounts = [];
        public long Pieces, Amount, Unsure;
    }

    List<string> Report(List<(PriceCut Cut, CutTotal Total)> totals, List<long> failed, bool accounts, string note)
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
        if (failed.Count > 0)
            lines.Add($"price refunds: not paid for account(s) {string.Join(", ", failed)}: an error (see the log); the next pass or `--apply` tries again");
        return lines;
    }

    /// <summary>Judges every account that paid inside a cut's 14 days; with <paramref name="apply"/> one short transaction each, which reads and judges again inside it and writes the money, the lowered prices and the one
    /// message together; an account that fails is left out, logged and put in <paramref name="failed"/>. The accounts are listed again until no new one shows up, so one a restore gave another id meanwhile is judged under it.</summary>
    List<(PriceCut Cut, CutTotal Total)> RefundCuts(List<PriceCut> cuts, bool apply, List<long> failed)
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
                try
                {
                    foreach (var share in RefundAccount(account, cuts, apply))
                    {
                        var total = totals[share.Cut];
                        total.Unsure += share.Unsure;
                        if (share.Amount == 0) continue;
                        total.Accounts.Add(account);
                        total.Pieces += share.Pieces;
                        total.Amount += share.Amount;
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Console.Error.WriteLine($"price refunds: account {account}: {e.GetType().Name}");
                    failed.Add(account);
                }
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
        public long Paid = isBundle ? amount : amount / ids.Length;  // for a piece (a bundle: the bundle)
        public readonly List<(long From, long To)> Back = [];  // the parts of that price refunded already, none overlapping
        public long Net => Paid - Back.Sum(x => x.To - x.From);
        public readonly List<long> Gone = [];  // the item of each piece paid back or taken otherwise: a restore's refund, a sale, a take-back
        public readonly HeldCopy?[] Copies = new HeldCopy?[ids.Length];  // by the place in ids: the copy still held that this payment bought
        public long[]? Split;  // a bundle: what of the amount each piece cost, fixed at the purchase

        /// <summary>The parts of (<paramref name="from"/>, <paramref name="to"/>] not refunded yet.</summary>
        public List<(long From, long To)> Open(long from, long to)
        {
            var open = new List<(long, long)>();
            foreach (var (a, b) in Back.OrderBy(x => x.From))
            {
                if (a >= to) break;
                if (b <= from) continue;
                if (a > from) open.Add((from, a));
                from = b;
            }
            if (from < to) open.Add((from, to));
            return open;
        }
    }

    sealed class HeldCopy(long guid, long itemId, string currency, long paid, long ts)
    {
        public long Guid => guid;
        public long ItemId => itemId;
        public string Currency => currency;
        public long Ts => ts;
        public long Paid = paid;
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
        var payments = con.Rows("SELECT n, ts, currency, amount, item_ids, bundle, shares FROM wallet_log WHERE account_id = $a AND ts > ? AND ts <= ? AND amount < 0 AND summary = ? ORDER BY ts, n", after, to, PAYMENT)
            .Select(r =>
            {
                long[] ids = JsonNode.Parse((string)r[4]) is JsonArray a ? [.. a.Select(Py.L)] : [];
                var signed = r[5] as long?;  // null: an older server's payment, which names no bundle
                var named = signed is > 0 ? signed : null;
                var isBundle = named is not null || ids.Distinct().Skip(1).Any();
                if (ids.Length == 0) return null;
                var (n, ts, currency, amount) = ((long)r[0], (long)r[1], (string)r[2], -(long)Math.Round(Convert.ToDouble(r[3])));
                // an older payment with one item, once or several times, may be a bundle (of which the rest was owned, or of that one item): it is the item's only when each piece cost what the item did
                if (!isBundle && signed is null && Shop.Bundles.Any(b => Arr(b["items"]).Select(Py.L).Contains(ids[0]))
                    && !(amount % ids.Length == 0 && ItemPriceThen(con, ids[0], currency, amount / ids.Length, ts)))
                    return new Payment(n, ts, currency, amount, ids, ids.Length > 1 ? BundleOf(ids) : null, isBundle: true);
                return new Payment(n, ts, currency, amount, ids, named ?? (isBundle ? BundleOf(ids) : null), isBundle)
                { Split = r[6] is string split ? [.. ((JsonArray)JsonNode.Parse(split)!).Select(Py.L)] : null };
            })
            .OfType<Payment>().Where(p => wallets.Contains(p.Currency)).ToList();
        if (payments.Count == 0) return payments;
        var byNumber = payments.ToDictionary(p => p.N);
        var given = new List<(long Row, long Payment, long Each)>();  // what each refund row gave back of a piece of a payment
        foreach (var r in con.Rows("SELECT n, refund FROM wallet_log WHERE account_id = $a AND refund IS NOT NULL AND summary LIKE ?", PRICE_REFUND + "%"))
            foreach (var part in (JsonArray)JsonNode.Parse((string)r[1])!)
                if (byNumber.TryGetValue(Py.L(part![0]), out var p))
                {
                    var (low, high) = (Py.L(part[1]), Py.L(part[2]));
                    p.Back.Add((low, high));
                    given.Add(((long)r[0], p.N, high - low));
                }
        var copies = con.Rows("SELECT p.guid, p.item_id, p.currency, p.paid, p.ts, p.payment FROM purchases p JOIN items i ON i.account_id = $a AND i.guid = p.guid AND i.item_id = p.item_id "
                              + "WHERE p.account_id = $a AND p.restored = 0 AND p.ts > ? ORDER BY p.ts, p.guid", after)
            .Select(r => (Copy: new HeldCopy((long)r[0], (long)r[1], (string)r[2], (long)r[3], (long)r[4]), Payment: r[5] as long?)).ToList();
        foreach (var (copy, number) in copies.OrderBy(c => c.Payment is null))
        {
            // the purchase writes its copies' rows right after its wallet row, and names that row in them
            var of = payments.Where(p => p.Currency == copy.Currency && p.Ids.Contains(copy.ItemId) && copy.Ts >= p.Ts && copy.Ts <= p.Ts + 2 && (number is null || p.N == number)).ToList();
            // a copy that names none (bought before the rows did): when payments that differ could have bought it, it cannot be told, and it counts for none
            if (of.Count > 1 && (of.Any(p => p.IsBundle) || of.Select(p => p.Paid).Distinct().Count() > 1)) continue;
            foreach (var p in of)
            {
                // of two pieces of one item, the smaller share first
                var free = Enumerable.Range(0, p.Ids.Length).Where(k => p.Ids[k] == copy.ItemId && p.Copies[k] is null).OrderBy(k => p.Split?[k] ?? 0).ToList();
                if (free.Count == 0) continue;
                p.Copies[free[0]] = copy;
                break;
            }
        }
        foreach (var p in payments)
            if (p.IsBundle)  // an older bundle payment has no shares stored: only those of the copies still held can be told
                p.Split ??= [.. p.Copies.Select(c => c?.Paid ?? -1)];  // -1: not known
        // a row that gives a piece back or takes it off lists the item. A restore's refund and a sale name its payment too (`refund`)
        // a restore's refund without it (an older server's): one at that price first, then the newest before it
        foreach (var r in con.Rows("SELECT ts, currency, amount, item_ids, refund FROM wallet_log WHERE account_id = $a AND ts > ? AND summary LIKE ? ORDER BY refund IS NULL, n", after, REFUNDED + "%"))
            foreach (var item in ((JsonArray)JsonNode.Parse((string)r[3])!).Select(Py.L))
            {
                if (r[4] is string named)
                    byNumber.GetValueOrDefault(Py.L(((JsonArray)JsonNode.Parse(named)!)[0]![0]))?.Gone.Add(item);
                else
                    payments.Where(p => p.Ts <= (long)r[0] && p.Currency == (string)r[1] && p.Ids.Count(i => i == item) > p.Gone.Count(i => i == item))
                        .OrderByDescending(p => p.Net == (long)Math.Round(Convert.ToDouble(r[2]))).ThenByDescending(p => p.Ts).FirstOrDefault()?.Gone.Add(item);
            }
        // a sale or a take-back: only a piece that is not held any more. A take-back's row lists its items once, whatever they were paid in. A sale's row names its payment (`refund`); first those, then the rest
        foreach (var r in con.Rows("SELECT n, ts, currency, summary, item_ids, amount, refund FROM wallet_log WHERE account_id = $a AND ts > ? AND (summary LIKE ? OR summary = ?) ORDER BY refund IS NULL, n",
                                   after, SOLD + "%", TakenBackSummary))
        {
            var (row, sale) = ((long)r[0], (string)r[3] != TakenBackSummary);
            var back = (long)Math.Round(Convert.ToDouble(r[5]));
            // what a piece of the payment still cost when the row was written
            long Then(Payment p) => p.Paid - given.Where(g => g.Payment == p.N && g.Row < row).Sum(g => g.Each);
            foreach (var item in JsonNode.Parse((string)r[4]) is JsonArray listed ? listed.Select(Py.L) : [])
            {
                if (r[6] is string named)
                {
                    byNumber.GetValueOrDefault(Py.L(((JsonArray)JsonNode.Parse(named)!)[0]![0]))?.Gone.Add(item);
                    continue;
                }
                var open = payments.Where(p => p.Ts <= (long)r[1] && (!sale || p.Currency == (string)r[2])
                    && p.Ids.Count(i => i == item) > p.Gone.Count(i => i == item) + p.Copies.Count(c => c?.ItemId == item));
                // a sale without it (an older server's): the one whose price then fits the amount, else the dearest, the older of two alike; a take-back: the newest
                (sale ? open.OrderByDescending(p => Then(p) * SellBackPercent / 100 == back).ThenByDescending(Then).ThenBy(p => p.Ts).ThenBy(p => p.N)
                      : open.OrderByDescending(p => p.Ts)).FirstOrDefault()?.Gone.Add(item);
            }
        }
        return payments;
    }

    /// <summary>Whether <paramref name="amount"/> is what a copy of the item cost around <paramref name="ts"/>: its regular price of the catalogue, of the store now or of a recorded cut, or that price in the sale
    /// of that time.</summary>
    bool ItemPriceThen(Db con, long itemId, string currency, long amount, long ts)
    {
        var key = WALLETS.Values.First(w => w.Currency == currency).Key;
        var regular = con.Rows("SELECT old FROM price_cuts WHERE bundle = 0 AND id = ?1 AND currency = ?2 UNION SELECT new FROM price_cuts WHERE bundle = 0 AND id = ?1 AND currency = ?2 "
                               + "UNION SELECT price FROM price_base WHERE bundle = 0 AND id = ?1 AND currency = ?2", itemId, currency).Select(r => (long)r[0]).ToList();
        if (catalogueShelf.Items.TryGetValue(itemId, out var was)) regular.Add(Listed(was, key));
        if (!items.TryGetValue(itemId, out var item)) return regular.Contains(amount);
        regular.Add(Listed(item, key));
        var sale = SaleOn(item, key, ts);
        return regular.Any(price => amount == price || sale is not null && amount == Discounted(price, sale.Percent));
    }

    /// <summary>One wallet row of a refund: what one thing in one currency pays one account.</summary>
    sealed class RefundRow
    {
        public long Amount;
        public readonly List<(long Payment, long From, long To)> Back = [];
        public readonly HashSet<HeldCopy> Lowered = [];
    }

    /// <summary>A copy of an item that can be sold back is counted by its `purchases` row, so one sold or otherwise gone gets nothing; everything else is counted by the wallet history, used up or not. A Resume
    /// Streak card sells back, but using it deletes its row too, so the wallet counts it.</summary>
    bool CountsByCopy(long itemId) => itemId != ResumeItem && items.TryGetValue(itemId, out var item) && NeverSold(itemId, item) is null;

    /// <summary>What one cut owes or pays one account.</summary>
    readonly record struct CutShare(PriceCut Cut, long Pieces, long Amount, long Unsure);

    List<CutShare> RefundAccount(long account, List<PriceCut> cuts, bool apply)
    {
        using var pin = PinNow();
        using var con = Con(account);
        if (apply) con.YieldToWriters(TimeSpan.FromSeconds(0.5));  // the pass takes the lock account after account: players waiting for it go first (#2080)
        con.Begin(apply);
        var shares = new List<CutShare>();
        if (NoRefund(con)) return shares;
        var payments = PaymentsOf(con, Math.Max(cuts[0].Ts - RefundWindow, WalletFrom(con)), cuts[^1].Ts);
        var rows = new OrderedDictionary<(bool Bundle, long Id, string Currency), RefundRow>();
        foreach (var c in cuts)
            foreach (var p in payments)
            {
                if (p.Currency != c.Currency || p.Ts <= c.Ts - RefundWindow || p.Ts > c.Ts) continue;
                if (p.IsBundle && p.Bundle is null && (c.Bundle
                        ? Shop.Bundles.Any(b => Py.L(b["id"]) == c.Id && p.Ids.All(Arr(b["items"]).Select(Py.L).Contains))
                        : p.Ids.Length == 1 && p.Ids[0] == c.Id))
                    shares.Add(new(c, 0, 0, 1));
                if (c.Bundle ? p.Bundle != c.Id : p.IsBundle || p.Ids[0] != c.Id) continue;
                // this cut's own step: from the price just before it (or what was paid, if less) down to its price
                var open = p.Open(c.New, Math.Min(c.Old, p.Paid));
                var part = open.Sum(x => x.To - x.From);
                if (part <= 0) continue;
                long amount = 0, pieces = 0;
                var lowered = new List<(HeldCopy Copy, long Paid)>();
                if (c.Bundle)
                {
                    // the bundle's difference, by the shares of the pieces still held, as paid at the purchase
                    var gone = p.Gone.ToList();
                    var known = p.Split!.All(x => x >= 0) ? p.Split!.Sum() : 0;
                    var whole = known > 0 ? known : p.Amount;  // every share known: the bundle's whole difference for all of them
                    long held = 0;
                    for (var k = 0; k < p.Ids.Length; k++)
                        if (CountsByCopy(p.Ids[k]) ? p.Copies[k] is not null : !gone.Remove(p.Ids[k]))
                        {
                            held += Math.Max(0, p.Split![k]);
                            if (p.Copies[k] is { } copy)  // rounded up: what is left is what a later sale back goes by
                                lowered.Add((copy, Math.Max(0, copy.Paid - (part * Math.Max(0, p.Split[k]) + whole - 1) / whole)));
                        }
                    // rounded down over all that was ever given back, so the steps add up the same in any order
                    var done = p.Paid - p.Net;
                    (amount, pieces) = (held > 0 ? (done + part) * held / whole - done * held / whole : 0, held > 0 ? 1 : 0);
                }
                else
                {
                    foreach (var copy in p.Copies.OfType<HeldCopy>().Where(x => x.Paid > 0))
                        lowered.Add((copy, copy.Paid - Math.Min(part, copy.Paid)));
                    pieces = CountsByCopy(c.Id) ? lowered.Count : p.Ids.Length - p.Gone.Count;
                    amount = CountsByCopy(c.Id) ? lowered.Sum(x => x.Copy.Paid - x.Paid) : part * pieces;
                }
                if (amount <= 0) continue;
                p.Back.AddRange(open);
                if (apply && c.Bundle)  // an older payment: its shares are fixed now, before its copies' prices are lowered
                    con.Exec("UPDATE wallet_log SET shares = ? WHERE account_id = $a AND n = ? AND shares IS NULL", Py.Dumps(new JsonArray([.. p.Split!.Select(x => (JsonNode?)x)])), p.N);
                var key = (c.Bundle, c.Id, c.Currency);
                if (!rows.TryGetValue(key, out var row)) rows[key] = row = new();
                row.Amount += amount;
                row.Back.AddRange(open.Select(x => (p.N, x.From, x.To)));
                foreach (var (copy, paid) in lowered)
                {
                    copy.Paid = paid;
                    row.Lowered.Add(copy);
                }
                shares.Add(new(c, pieces, amount, 0));
            }
        if (!apply || rows.Count == 0) return shares;
        foreach (var (key, row) in rows)
        {
            var balance = AddCurrency(con, key.Currency, row.Amount, PRICE_REFUND + PriceName(null, key.Bundle, key.Id))!;  // the wallet row is there (PaymentsOf)
            con.Exec("UPDATE wallet_log SET refund = ? WHERE account_id = $a AND n = last_insert_rowid()",
                     Py.Dumps(new JsonArray([.. row.Back.Select(x => (JsonNode?)new JsonArray(x.Payment, x.From, x.To))])));
            foreach (var copy in row.Lowered)
                con.Exec("UPDATE purchases SET paid = ? WHERE account_id = $a AND guid = ?", copy.Paid, copy.Guid);
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = key.Currency, ["update"] = 15 }));
        }
        Uploads.Notify(con, lang => InboxTexts.Say(lang, "price_refund", rows.GroupBy(r => (r.Key.Bundle, r.Key.Id))
            .Select(g => InboxTexts.Say(lang, "price_refund_item", PriceName(lang, g.Key.Bundle, g.Key.Id),
                InboxTexts.List(lang, [.. g.OrderBy(r => r.Key.Currency, StringComparer.Ordinal).Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Value.Amount} {r.Key.Currency}$"))])))
            .Aggregate((all, next) => InboxTexts.Say(lang, "price_refund_next", all, next))));
        con.Commit();
        return shares;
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
