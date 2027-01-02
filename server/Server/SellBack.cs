// Selling an unused item back to the store (#928, community server): `POST /account/sell` and the `sell` offer of each row of `GET /account/inventory`. docs/server.md#selling-back.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The summary of the wallet row of a sale: this text and the item's name. It stays English on purpose: a record of what happened, stored as text.</summary>
    public const string SOLD = "Sold: ";

    /// <summary>The share of the price a sale pays back, in percent (rounded down). It is of the price really paid for the copy (the sale price if bought on sale), so buying on sale and selling back never makes a profit.</summary>
    const long SellBackPercent = 40;

    /// <summary>What selling a copy pays: the item, the currency of the wallet (em, gm) and the amount.</summary>
    public sealed record SellBackOffer(long ItemId, string Currency, long Refund);

    /// <summary>Why no copy of the item is ever sold back (the reason key of <see cref="SellCheck"/>), or null: a copy of it can be. A price refund counts the pieces of such an item by the wallet history alone (PriceRefunds.cs).</summary>
    string? NeverSold(long itemId, JsonObject item) =>
        IsAmmo(itemId) ? "ammunition" : Box(itemId) is not null ? "consumable" : IsLicense(item) ? "license" : facts.LodgeOfItem(itemId) is not null ? "lodge"
        : itemId is LoadoutItem or MissionResetItem or RefillService ? "service" : null;  // a loadout the player may have filled, a reset done at once, a refill: nothing to give back

    /// <summary>The offer for one inventory copy, or null and why not (the reason key `POST /account/sell` answers: `unknown`, `hunting`, `equipped`, `placed`, `ammunition`, `consumable`,
    /// `license`, `lodge`, `service`, `start_kit`, `not_sold`, `no_proof`, `no_wallet`, `too_cheap`). Only a copy in the lodge (slot 0, not placed, on no weapon rack of a lodge that may show it) that a purchase of this server (its price paid, in its currency) or a restore
    /// (the catalogue's gm$ price, or `store_items`' when that is lower; a start item only beyond the kit's count, never an item the catalogue's store does not sell for gm$) tied to it in `purchases` is sold; no time limit. Call inside the account's connection.</summary>
    (SellBackOffer? Offer, string Why) SellCheck(Db con, SellReads reads, long guid, long itemId, long slot, string metadata, object? units, bool hunting)
    {
        if (hunting) return (null, "hunting");
        if (slot != 0) return (null, "equipped");
        if (metadata.Contains(POSITION, StringComparison.Ordinal) || metadata.Contains(CLONE, StringComparison.Ordinal) || reads.OnRack(itemId)) return (null, "placed");
        if (items.GetValueOrDefault(itemId) is not { } item) return (null, "not_sold");
        var never = NeverSold(itemId, item);
        if (never == "ammunition") return (null, never);
        if (units is long) return (null, "consumable");
        if (never == "consumable") return (null, never);
        if (never == "license" || metadata.Contains("\"expires\"", StringComparison.Ordinal)) return (null, "license");
        if (never is not null) return (null, never);
        if (reads.Purchase(guid, itemId) is not { } p) return (null, "no_proof");
        var (currency, paid) = (p.Currency, p.Paid);
        if (p.Restored == 1)
        {
            // a start item sells only beyond the copies the kit gives: the player keeps the kit's count
            if (StartItems().Count(k => Py.L(k!["item_id"]) == itemId) is var kit and > 0
                && (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = ?", itemId)! <= kit) return (null, "start_kit");
            // only a catalogue gm$ price counts: the 17 x em$ one (Listed) is derived, and a restored copy was never paid for here, so a price `store_items` raised does not count either
            var was = catalogueShelf.Items[itemId];
            if (Whole(G(was, "silver_price", null)) < 1 || !StoreSells(was, "silver_price")) return (null, "not_sold");
            paid = Math.Min(Whole(was["silver_price"]), Whole(item["silver_price"]));
        }
        if (!reads.HasWallet(currency)) return (null, "no_wallet");
        var refund = paid * SellBackPercent / 100;
        return refund > 0 ? (new SellBackOffer(itemId, currency, refund), "") : (null, "too_cheap");
    }

    /// <summary>What <see cref="SellCheck"/> asks the database for each copy. <paramref name="all"/> (the inventory: a copy per row, thousands for a collector) reads the account's rack weapons, purchases and wallet currencies once for every row;
    /// without it (one sale) each fact is asked for the one copy. A rack slot's `weapon_id` is an item type id, never a copy's guid,
    /// so a racked type keeps every copy of it. The rack of a lodge whose gun rack is known not to be owned keeps nothing (#2198): the game hides its weapons,
    /// so the player cannot take them down. An id that is not a whole number that fits (decimal, text, 1e20) names no item, as SQL compares it.</summary>
    sealed class SellReads(State state, Db con, bool all)
    {
        const string RackIds = "SELECT json_extract(w.value, '$.weapon_id'), CAST(l.id AS INTEGER) FROM lodges l, json_each(CASE WHEN json_valid(l.node) THEN l.node ELSE '{}' END, '$.weapon_slots') w WHERE l.account_id = $a";
        readonly Dictionary<long, bool> shows = [];
        HashSet<long>? racked;
        Dictionary<long, (long Item, string Currency, long Paid, long Restored)>? bought;
        HashSet<string>? wallets;

        static long? Whole(object? v) => v switch
        {
            long l => l,
            double d when d == Math.Floor(d) && Math.Abs(d) < 9.2e18 => (long)d,
            _ => null,
        };

        /// <summary>Whether the lodge may show its weapons: its gun rack is owned, or unknown to the catalogue (<see cref="Layout"/> of its stored rows).</summary>
        bool Shows(object lodge)
        {
            var id = (long)lodge;
            if (shows.TryGetValue(id, out var known)) return known;
            var layout = Layout(con.Rows("SELECT source, CASE WHEN json_valid(node) THEN node ELSE '{}' END -> '$.lodge_engine_id' FROM lodges WHERE account_id = $a AND source IN (?, ?) AND CAST(id AS INTEGER) = ? ORDER BY n", LodgeList, LodgeOne, id)
                .Select(r => ((string)r[0], r[1] is string json ? JsonNode.Parse(json) : null)));  // `->` keeps the value's JSON type
            return shows[id] = state.RackOwned(con, layout) != false;
        }

        public bool OnRack(long itemId)
        {
            if (!all) return con.Rows(RackIds + " AND json_extract(w.value, '$.weapon_id') = ?", itemId).Any(r => Shows(r[1]));
            racked ??= [.. con.Rows(RackIds).Where(r => Shows(r[1])).Select(r => Whole(r[0])).OfType<long>()];
            return racked.Contains(itemId);
        }

        public (string Currency, long Paid, long Restored)? Purchase(long guid, long itemId)
        {
            if (!all)
                return con.Rows("SELECT currency, paid, restored FROM purchases WHERE account_id = $a AND guid = ? AND item_id = ?", guid, itemId).FirstOrDefault() is { } r ? ((string)r[0], (long)r[1], (long)r[2]) : null;
            bought ??= con.Rows("SELECT guid, item_id, currency, paid, restored FROM purchases WHERE account_id = $a").ToDictionary(r => (long)r[0], r => ((long)r[1], (string)r[2], (long)r[3], (long)r[4]));
            return bought.TryGetValue(guid, out var p) && p.Item == itemId ? (p.Currency, p.Paid, p.Restored) : null;
        }

        public bool HasWallet(string currency) => all
            ? (wallets ??= [.. con.Rows("SELECT currency FROM wallet WHERE account_id = $a").Select(r => (string)r[0])]).Contains(currency)
            : con.Scalar("SELECT 1 FROM wallet WHERE account_id = $a AND currency = ?", currency) is not null;
    }

    /// <summary>Empty the slots that name a sold copy's item type (as <see cref="SellReads"/> reads them). <see cref="SellCheck"/> let the sale pass, so only lodges without their gun rack have such a slot.</summary>
    static void TakeDown(Db con, long itemId)
    {
        foreach (var r in con.Rows("SELECT n, node FROM lodges WHERE account_id = $a AND source IN (?, ?)", LodgeList, LodgeOne))
        {
            if (JsonNode.Parse((string)r[1]) is not JsonObject node || node["weapon_slots"] is not JsonArray slots) continue;
            var sold = slots.OfType<JsonObject>().Where(s => WireId(s["weapon_id"], "weapon_id") == itemId).ToList();
            if (sold.Count == 0) continue;
            foreach (var slot in sold) slots.Remove(slot);
            con.Exec("UPDATE lodges SET node = ? WHERE account_id = $a AND n = ?", Py.Dumps(node), r[0]);
        }
    }

    /// <summary>`admin mark-restored` (#1450): items put into an account by hand (no `admin` command copies items) have no row in `purchases`, so each answers `no_proof`. Marks every copy of `account` with a guid from `from` to `to`
    /// (inclusive) that has no `purchases` row as restored (<see cref="PlayerRows.MarkRestored"/>), so <see cref="SellCheck"/> judges it like a restored one (start kit, slot, ammunition, consumables... still apply).
    /// A copy with a purchase row keeps it, so a second run marks nothing. One line per copy, then a total line. Without `apply` nothing is written and no write lock is taken; with it one transaction reads and writes.</summary>
    public List<string> MarkRestoredRange(long account, long from, long to, bool apply)
    {
        using var con = Con(account);
        con.Begin(apply);
        var rows = con.Rows("SELECT guid, item_id FROM items WHERE account_id = $a AND guid BETWEEN ? AND ? AND guid NOT IN (SELECT guid FROM purchases WHERE account_id = $a) ORDER BY guid", from, to)
            .Select(r => (Guid: (long)r[0], Item: (long)r[1])).ToList();
        var lines = new List<string>();
        foreach (var (guid, item) in rows)
        {
            lines.Add($"account {account} guid {guid} item {item} ({ItemName(item)}): {(apply ? "marked" : "would mark")} restored");
            if (apply) PlayerRows.MarkRestored(con, guid, item);
        }
        var held = (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND guid BETWEEN ? AND ?", from, to)!;
        if (apply) con.Commit();
        lines.Add($"{rows.Count} copy(ies) {(apply ? "marked" : "to mark")} restored, {held - rows.Count} of the {held} in guids {from} to {to} already have a purchase row{(apply ? "" : ": dry run, nothing written; add --apply to write")}");
        return lines;
    }

    /// <summary>The website's and the launcher's sale (`POST /account/sell`): the copy <paramref name="guid"/> of the account's own inventory is removed and its refund paid, with the wallet row `Sold: <item>`, and taken off the racks that hide it (<see cref="TakeDown"/>);
    /// the running game gets the new balance with its next heartbeat and the inventory at its next connect. The offer and the new balance, or null and the reason key (<see cref="SellCheck"/>; `unknown` for a copy the account does not hold).</summary>
    public (SellBackOffer? Offer, JsonNode? Balance, string Why) WebSell(long account, long guid, long? shown = null)
    {
        using var pin = PinNow();
        using var con = Con(account);
        con.Begin();
        if (con.Rows("SELECT item_id, slot, metadata, units FROM items WHERE account_id = $a AND guid = ?", guid).FirstOrDefault() is not { } r)
            return (null, null, "unknown");
        var (offer, why) = SellCheck(con, new SellReads(this, con, all: false), guid, (long)r[0], (long)r[1], (string)r[2], r[3], HuntAlive(con));
        if (offer is null)
            return (null, null, why);
        if (shown is { } said && said != offer.Refund)
            return (null, null, "price_changed");  // the page asked to confirm another amount
        var payment = con.Scalar("SELECT payment FROM purchases WHERE account_id = $a AND guid = ? AND item_id = ? AND restored = 0", guid, (long)r[0]) as long?;
        con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", guid);
        con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);
        TakeDown(con, (long)r[0]);
        var balance = AddCurrency(con, offer.Currency, offer.Refund, SOLD + Py.Str(items[offer.ItemId]["name"]), [offer.ItemId]);
        if (balance is null)
            return (null, null, "no_wallet");
        if (payment is { } of)  // the row names the payment it gives money back of, as a price refund's does (PriceRefunds.cs)
            con.Exec("UPDATE wallet_log SET refund = ? WHERE account_id = $a AND n = last_insert_rowid()", Py.Dumps(new JsonArray(new JsonArray(of))));
        con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = offer.Currency, ["update"] = 15 }));
        con.Commit();
        return (offer, balance, "");
    }
}
