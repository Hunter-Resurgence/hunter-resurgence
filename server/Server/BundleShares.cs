// The price of a bundle's copies (#1729, docs/server.md#selling-back): each copy of a bundle bought here is tied in `purchases` to its share of the price paid, so it sells back like a single purchase,
// and `admin backfill-bundle-shares` writes the shares of the bundles bought before that.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>What each of the delivered copies cost: <paramref name="price"/> split in proportion to the item's own list price in the currency (<see cref="Listed"/>: the catalogue's `silver_price` for gm$, `price` for em$,
    /// the derived 17 x em$ when an item has no gm$ price of its own), each share rounded down and the remainder paid to nobody. A price below 0 counts as none (an item with no weight has no share), so the shares add up to
    /// at most the price paid. The same rule for one item bought n times (equal weights: price / n). Nothing to split by (no weight): 0 each.
    /// <paramref name="of"/>: the items whose prices split it, the ones in force unless the payment is older than `store_items`.</summary>
    long[] Shares(IReadOnlyList<long> ids, string currency, long price, Dictionary<long, JsonObject>? of = null)
    {
        var key = currency == "gm" ? "silver_price" : "price";
        long[] weight = [.. ids.Select(i => Math.Max(0, Listed((of ?? items)[i], key)))];
        var sum = weight.Sum();
        return [.. weight.Select(w => sum == 0 ? 0 : price * w / sum)];
    }

    /// <summary>One bundle payment of an account and the copies it delivered that still have no `purchases` row: <see cref="Shares"/> of the amount paid, per copy in delivery order.</summary>
    sealed record BundleCopies(long Payment, long Ts, string Currency, long Paid, long[] Guids, long[] ItemIds, long[] Shares);

    /// <summary>A payment `BundleCopiesOf` left, and why: <c>restore</c> (before the account's latest profile-replacing restore), <c>partial</c> (its items are not the full item list of one catalogue bundle, or cost more than the bundle's list
    /// price: a bundle that skipped items the player owned looks like a smaller bundle), <c>other delivery</c> (another wallet row delivered one of its items: a larger bundle, a repeat purchase or a reward could own the copies),
    /// <c>no run</c> (the account holds no complete run of exactly those items without a row), <c>runs</c> (more than one run: a grant or a second delivery), <c>neighbour</c> (a copy without a row sits next to the run) and <c>window</c> (the run is
    /// not between the account's earlier and later purchases).</summary>
    sealed record Skipped(long Payment, string Currency, long Paid, string Why);

    /// <summary>What <see cref="BundleCopiesOf"/> found for an account: the copies to tie, the payments already handled (`bundle_share_payments`) and the ones left, each with its reason.</summary>
    sealed record BundlePlan(List<BundleCopies> Found, int Done, List<Skipped> Left);

    /// <summary>The bundle payments of an account whose copies <see cref="BackfillBundleShares"/> ties to their share, and what it leaves. Strictly without doubt: the wallet names the items of a payment, not their guids, so a payment is tied
    /// only when (1) it is a payment (`In-game payment.`) from before <paramref name="since"/> (when the server first started with the rule: a later purchase wrote its own rows) and after the account's latest profile-replacing restore, not handled
    /// before (`bundle_share_payments`, by payment id); (2) its item list is exactly the full item list of one catalogue bundle, in the bundle's order, at no more than the bundle's list price in the currency (a sale only lowers it); (3) no other
    /// wallet row of the account delivers any of its items (a larger bundle could have left the same partial run; a repeat purchase or a reward could own the copies; a payment from after `since` wrote its own rows and is no doubt); (4) the account holds exactly one run of copies without a `purchases` row at
    /// consecutive guids holding those items in order, with no copy without a row at the guid before or after it; (5) the run lies above the guid of every copy the account bought here earlier and below every one bought later (their
    /// `purchases` times). It can tie a free copy instead of a used-up paid one: accepted (#1729), the history cannot tell them apart. Anything else is left unsellable, with its reason (<see cref="Skipped"/>). <paramref name="forced"/> (an operator who has read the account's history, `--force-run --payment <wallet id>`) judges that one payment alone and drops (4)'s neighbour test and (5) for it: the other rules stay.</summary>
    // `--force-run` is also the by-hand way for copies listed as `neighbour` or `window`: `mark-restored` would price them at the catalogue's gm$ price, not at their share, so more than was paid.
    // Known limit: a mission reward (and an admin grant from before grants wrote a 0 gm$ row) leaves no wallet row naming its items: with the paid run gone, a lone run of such copies cannot be told
    // from a bought bundle. Read the preview before `--apply`.
    BundlePlan BundleCopiesOf(Db con, long since, long? forced = null)
    {
        SortedDictionary<long, long> held = [];
        List<(long Guid, long Ts)> anchors = [];
        foreach (var r in con.Rows("SELECT i.guid, i.item_id, p.item_id, p.ts, p.restored FROM items i LEFT JOIN purchases p ON p.account_id = $a AND p.guid = i.guid WHERE i.account_id = $a"))
            if (r[2] is DBNull) held[(long)r[0]] = (long)r[1];  // any row on the guid, even a stale one of another item, is a proof or a mark that is not ours to replace
            else if ((long)r[2] == (long)r[1] && (long)r[4] == 0) anchors.Add(((long)r[0], (long)r[3]));
        var restoredAt = con.Scalar("SELECT MAX(ts) FROM restore_audit WHERE account_id = $a AND report LIKE ?", "%account: profile replaced%") is long at ? at : 0;
        var handled = con.Rows("SELECT payment FROM bundle_share_payments WHERE account_id = $a").Select(r => (long)r[0]).ToHashSet();
        var wallet = new List<(long N, long Ts, string Currency, long Amount, bool Payment, long[] Ids)>();
        foreach (var r in con.Rows("SELECT n, ts, currency, amount, summary, item_ids FROM wallet_log WHERE account_id = $a AND item_ids <> '[]' AND summary NOT LIKE ? ORDER BY n", SOLD + "%"))
            if (JsonNode.Parse((string)r[5]) is JsonArray a)
                wallet.Add(((long)r[0], (long)r[1], (string)r[2], (long)Math.Round(Convert.ToDouble(r[3])), (string)r[4] == PAYMENT, [.. a.Select(Py.L)]));
        var (found, left, done) = (new List<BundleCopies>(), new List<Skipped>(), 0);
        foreach (var p in wallet.Where(w => w.Payment && w.Amount < 0 && w.Currency is "em" or "gm" && w.Ids.Distinct().Count() >= 2 && w.Ts < since && (forced is null || w.N == forced)))
        {
            var paid = -p.Amount;
            string? why = null;
            if (handled.Contains(p.N)) { done++; continue; }
            if (!p.Ids.All(items.ContainsKey) || !IsBundleItems(p.Ids, p.Currency, paid)) why = "partial";
            else if (p.Ts <= restoredAt) why = "restore";
            else if (wallet.Any(w => w.N != p.N && !(w.Payment && w.Ts >= since) && w.Ids.Intersect(p.Ids).Any())) why = "other delivery";  // a payment after `since` wrote its own rows: it owns no run
            else
            {
                var starts = held.Keys.Where(g => p.Ids.Select((id, j) => held.TryGetValue(g + j, out var h) && h == id).All(x => x)).ToList();
                var k = p.Ids.Length;
                if (starts.Count == 0) why = "no run";
                else if (starts.Count > 1) why = "runs";
                else if (forced is null && (held.ContainsKey(starts[0] - 1) || held.ContainsKey(starts[0] + k))) why = "neighbour";
                else if (forced is null && !Between(anchors, p.Ts, starts[0], k)) why = "window";
                else found.Add(new(p.N, p.Ts, p.Currency, paid, [.. Enumerable.Range(0, k).Select(j => starts[0] + j)], p.Ids, Shares(p.Ids, p.Currency, paid, catalogueShelf.Items)));
            }
            if (why is not null) left.Add(new(p.N, p.Currency, paid, why));
        }
        return new([.. found.OrderBy(f => f.Guids[0])], done, left);
    }

    /// <summary>Whether the run of <paramref name="k"/> copies from <paramref name="start"/> lies where a delivery at <paramref name="ts"/> can be: above the guid of every copy the account bought here earlier and below that of every one
    /// bought later (<paramref name="anchors"/>: guid and purchase time). Guids that do not grow with time (a guid taken again, a copy given back) leave no place.</summary>
    static bool Between(List<(long Guid, long Ts)> anchors, long ts, long start, int k)
    {
        var lo = anchors.Where(a => a.Ts < ts).Select(a => a.Guid).DefaultIfEmpty(0).Max();
        var hi = anchors.Where(a => a.Ts > ts).Select(a => a.Guid).DefaultIfEmpty(long.MaxValue).Min();
        return lo < hi && start > lo && start + k - 1 < hi;
    }

    /// <summary>Whether <paramref name="ids"/> is the full item list of one catalogue bundle (the bundle's order: what <see cref="Offer"/> delivers when the player owns none of them) listed at a price in the currency of at least <paramref name="paid"/>.
    /// By the catalogue's own price, not `store_items`': the payments judged here are older than that.</summary>
    bool IsBundleItems(long[] ids, string currency, long paid) =>
        catalogueShelf.Bundles.Any(b => Arr(b["items"]).Select(x => Py.L(x)).SequenceEqual(ids) && (currency == "gm" ? BundleGmList(b) : Whole(b["price"])) >= paid);

    /// <summary>`admin backfill-bundle-shares` (#1729): the copies of a bundle bought before each copy had a price (a bundle's payment is in the wallet history, <see cref="BundleCopiesOf"/>) get their `purchases` row, at their share of the amount paid, so they sell back.
    /// One JSON line per payment {account, payment, ts, currency, paid, copies: [{guid, item, name, share}]} in account and guid order, then one line per payment it leaves {account, payment, currency, paid, skipped: the reason} (<see cref="Skipped"/>), then a total line {accounts, payments, copies, em, gm (the shares), done, doubtful (the payments left), applied}. With
    /// <paramref name="exclude"/> accounts are skipped, <paramref name="forced"/> (one wallet payment of the one account, judged alone) is <see cref="BundleCopiesOf"/>'s. With <paramref name="apply"/> each account is one transaction that judges again inside it; without it nothing is written and no write lock is taken. A second run lists nothing.</summary>
    public List<string> BackfillBundleShares(bool apply, long? only = null, IReadOnlySet<long>? exclude = null, long? forced = null)
    {
        if (forced is not null && only is null) throw new InvalidOperationException("--force-run needs --account and --payment: it is for one payment of one account whose history the operator has read");
        long since;
        using (var shared = Store.Open())
            since = shared.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'bundle_shares'") is 1L && shared.Scalar("SELECT since FROM bundle_shares") is long t
                ? t : throw new InvalidOperationException("the database has no bundle_shares mark: start the server of this version once");
        if (forced is { } wanted)
        {
            using var check = Con(only!.Value);
            if (check.Scalar("SELECT 1 FROM wallet_log WHERE account_id = $a AND n = ? AND summary = ? AND amount < 0 AND ts < ?", wanted, PAYMENT, since) is null)
                throw new InvalidOperationException($"--payment {wanted} is not a payment of that account from before the rule (bundle_shares.since)");
        }
        var lines = new List<string>();
        long accounts = 0, payments = 0, copies = 0, em = 0, gm = 0, doubt = 0, done = 0;
        foreach (var account in only is { } one ? [one] : Store.AccountIds().Order().ToList())
        {
            if (exclude?.Contains(account) == true) continue;
            using var con = Con(account);
            con.Begin(apply);
            var plan = BundleCopiesOf(con, since, forced);
            (doubt, done) = (doubt + plan.Left.Count, done + plan.Done);
            var found = plan.Found;
            if (found.Count > 0) accounts++;
            foreach (var f in found)
            {
                lines.Add(new JsonObject
                {
                    ["account"] = account, ["payment"] = f.Payment, ["ts"] = f.Ts, ["currency"] = f.Currency, ["paid"] = f.Paid,
                    ["copies"] = new JsonArray([.. f.Guids.Select((g, j) => (JsonNode?)new JsonObject { ["guid"] = g, ["item"] = f.ItemIds[j], ["name"] = ItemName(f.ItemIds[j]), ["share"] = f.Shares[j] })]),
                }.ToJsonString(LineJson));
                (payments, copies) = (payments + 1, copies + f.Guids.Length);
                if (f.Currency == "gm") gm += f.Shares.Sum(); else em += f.Shares.Sum();
                if (apply)
                {
                    for (var j = 0; j < f.Guids.Length; j++)
                        PlayerRows.MarkBought(con, f.Guids[j], f.ItemIds[j], f.Currency, f.Shares[j], f.Ts, f.Payment);
                    con.Exec("INSERT INTO bundle_share_payments (account_id, payment, ts) VALUES ($a, ?, ?)", f.Payment, Store.Now());  // handled for good: a sale of a copy never reopens it
                }
            }
            foreach (var l in plan.Left)
                lines.Add(new JsonObject { ["account"] = account, ["payment"] = l.Payment, ["currency"] = l.Currency, ["paid"] = l.Paid, ["skipped"] = l.Why }.ToJsonString(LineJson));
            if (apply) con.Commit();
        }
        lines.Add(new JsonObject { ["accounts"] = accounts, ["payments"] = payments, ["copies"] = copies, ["em"] = em, ["gm"] = gm, ["done"] = done, ["doubtful"] = doubt, ["applied"] = apply }.ToJsonString(LineJson));
        return lines;
    }
}
