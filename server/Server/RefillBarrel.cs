// Inventory/refillBarrel: the Bait Sites page's Refill of a placed feeder.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    const long RefillService = 791, RefillPackType = 38;
    static readonly string[] RefillShown = ["start_attr_ts", "bait_attractiveness", "feeder_status", "bait_amount", "start_bait_ts", "bait_amount_org"];

    /// <summary>The (guid, units) stacks of the bait a feeder's catalogue item takes (its `bait_item` define) that the account owns, oldest first.</summary>
    List<object[]> BaitStock(Db con, JsonObject feeder) =>
        con.Rows($"SELECT guid, units FROM items WHERE account_id = $a AND item_id IN ({string.Join(',', BaitItems(feeder).Select(i => Py.L(i["id"])).Append(-1))}) AND units > 0 AND {Shown} ORDER BY guid");

    /// <summary>The catalogue rows of the bait a feeder takes (the items whose `define` is its `bait_item`).</summary>
    IEnumerable<JsonObject> BaitItems(JsonObject feeder) => items.Values.Where(i => Py.IsStr(i["define"]) && Py.Str(i["define"]) == Py.Str(feeder["bait_item"]));

    /// <summary>The store's offer of the feeder's bait in a currency (`price` em$, `silver_price` gm$): the catalogue row, the units of one stack and the stack's price; null when the website's store does not sell it in that currency (<see cref="StoreSells"/>: a hidden item is not sold).</summary>
    (JsonObject Item, long Units, long Price)? BaitSale(JsonObject feeder, string key) =>
        BaitItems(feeder).FirstOrDefault(i => StoreSells(i, key)) is { } i && Box(Py.L(i["id"])) is { } units ? (i, units, Price(i, key)) : null;

    /// <summary>The catalogue ids of the refill packs, as an SQL list.</summary>
    string PackIds => string.Join(',', items.Values.Where(i => Is(i["type"], RefillPackType)).Select(i => Py.L(i["id"])).Append(-1));

    /// <summary>Inventory/refillBarrel (JSON `barrel_id`, `currency`, `max_amount`): the bait the account owns for the feeder (its item's `bait_item` define) goes into it, up to
    /// `max_amount` (at most 50) and what the feeder still holds, by the rule of <see cref="Feeders.Refill"/>. The service is paid with `currency`: `pack` takes one use of a refill pack the account owns (type 38),
    /// `gold` (em$) or `silver` (gm$) the price of the refill service (item 791), which leaves no item; the new balance (update 15) comes with the next heartbeat. The bait leaves the stacks at once, a running hunt sees it at its next connect.
    /// `{price, success: true, metadata}` with the feeder's new `start_attr_ts`, `bait_attractiveness`, `feeder_status`, `bait_amount`, `start_bait_ts` and `bait_amount_org`; `price` is 0 for a pack.
    /// With <paramref name="buyBait"/> (the website's page; the game's own call never sets it) the bait the account lacks for the fill is bought in the same transaction: whole stacks of the bait item at the store's price, in the currency of the service (gm$ for a pack),
    /// and the reply adds `bait_price` (0 when none was bought). The bait already owned is used first. Each bought stack is a purchase like the store's (`purchases`, so a restore keeps it, #1473). With <paramref name="maxBaitPrice"/> (the cost the page showed) a bait that costs more now is refused, nothing charged.
    /// The service is refused when it costs more than <paramref name="maxPrice"/> (the website's: what its page showed), and for the game (not <paramref name="website"/>) when it got dearer since the game started (<see cref="DearerThanShown"/>).
    /// `{"success": false}` for that, for a request that is not valid, a feeder that is not the account's, no bait (and none bought) or room, no pack, an unknown service, a bait that is not sold in the currency, over the bait's own limit or too little currency: nothing changes.</summary>
    // A paid refill also using up the account's own bait is no double charge: the original's Refill was enabled only with bait in the inventory, and its recorded refill moved the held stock
    // into the barrel. `price` 0 for a pack is this server's choice: the original's reply for a pack is not known.
    public byte[] RefillBarrelReply(long account, byte[] body, bool buyBait = false, long? maxBaitPrice = null, bool website = false, long? maxPrice = null, string? launch = null)
    {
        using var pin = PinNow();
        JsonObject? request;
        try { request = JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { return BUY_FAILED; }
        if (request is null || !Py.IsNum(request["barrel_id"]) || !Py.IsNum(request["max_amount"]) || request["currency"] is not JsonValue c || !c.TryGetValue<string>(out var currency))
            return BUY_FAILED;
        using var con = Con(account);
        con.Begin();
        if (con.Rows($"SELECT item_id, metadata FROM items WHERE account_id = $a AND guid = ? AND slot = {PLACED_SLOT} AND {Shown}", Py.L(request["barrel_id"])).FirstOrDefault() is not { } barrel
            || items.GetValueOrDefault((long)barrel[0]) is not { } feeder || !Py.IsStr(feeder["bait_item"]))
            return BUY_FAILED;
        var metadata = Parse(barrel[1]);
        var now = Clock();
        var stock = BaitStock(con, feeder);
        var hunting = HuntAlive(con);  // a deleted row's guid is reused by the next item delivered, and the running game would spend that item's units: in a hunt the used-up row waits at 0 and the next connect's quantity-0 report deletes it (#1802)
        var left = Feeders.Left(metadata, now);
        var needed = Math.Clamp(Py.L(request["max_amount"]), 0, Feeders.MaxAmount) - left;
        var owned = stock.Sum(r => (long)r[1]);
        if (needed <= 0 || owned <= 0 && !buyBait)
            return BUY_FAILED;
        double price = 0, baitPrice = 0;
        string? paid = null;  // the wallet charged last: its balance goes out with the heartbeat
        JsonNode? balance = null;
        if (currency == "pack")
        {
            if (con.Rows($"SELECT guid FROM items WHERE account_id = $a AND item_id IN ({PackIds}) AND units > 0 ORDER BY guid LIMIT 1").FirstOrDefault() is not { } pack)
                return BUY_FAILED;
            con.Exec("UPDATE items SET units = units - 1, slot = CASE WHEN units - 1 <= 0 THEN 0 ELSE slot END WHERE account_id = $a AND guid = ?", pack[0]);
            if (!hunting)
                DropUsedUp(con, (long)pack[0]!, DropsWhenUsedUp);
        }
        else
        {
            if (!(currency is "gold" or "silver") || items.GetValueOrDefault(RefillService) is not { } service)
                return BUY_FAILED;
            var (wallet, key) = WALLETS[currency == "gold" ? "GOLD" : "SILVER"];
            // the game's request names no price: a service dearer than in the store it started with is refused, as for a purchase (BuyReply)
            if (!Sellable(service, key) || !website && DearerThanShown(account, launch, RefillService, key))
                return BUY_FAILED;
            if ((price = Price(service, key)) > maxPrice)  // the website's page showed less
                return REFILL_ROSE;
            if (AddCurrency(con, wallet, -price, PAYMENT, [RefillService]) is not { } charged)
                return BUY_FAILED;
            (paid, balance) = (wallet, charged);
        }
        if (buyBait && needed > owned)  // whole stacks, the owned bait first: what is over stays in the inventory
        {
            var (wallet, key) = WALLETS[currency == "gold" ? "GOLD" : "SILVER"];  // a pack pays the service only: the bait is gm$
            if (BaitSale(feeder, key) is not { } sale)
                return BUY_FAILED;
            var stacks = (int)((needed - owned + sale.Units - 1) / sale.Units);
            var id = Py.L(sale.Item["id"]);
            if (maxBaitPrice < stacks * sale.Price)
                return REFILL_ROSE;
            if (OverOwnLimit(con, id, stacks) || AddCurrency(con, wallet, -(baitPrice = stacks * sale.Price), PAYMENT, [.. Enumerable.Repeat(id, stacks)]) is not { } charged)
                return BUY_FAILED;
            (paid, balance) = (wallet, charged);
            var payment = (long)con.Scalar("SELECT last_insert_rowid()")!;
            foreach (var guid in Give(con, Enumerable.Repeat(id, stacks)))  // a running hunt is told of the whole stack and can use all of it until its next connect
                PlayerRows.MarkBought(con, guid, id, wallet, sale.Price, (long)Py.Now(), payment);
            stock = BaitStock(con, feeder);
        }
        if (paid is not null)
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = paid, ["update"] = 15 }));
        var moved = Math.Min(needed, stock.Sum(r => (long)r[1]));
        var rest = moved;
        foreach (var r in stock)
        {
            var take = Math.Min(rest, (long)r[1]);
            con.Exec("UPDATE items SET units = units - ?1, slot = CASE WHEN units - ?1 <= 0 THEN 0 ELSE slot END WHERE account_id = $a AND guid = ?2", take, r[0]);
            if (!hunting)
                DropUsedUp(con, (long)r[0]!, DropsWhenUsedUp);
            rest -= take;
        }
        var fields = Feeders.Refill(metadata, left + moved, now)!;  // left + moved is above what is left
        con.Exec("UPDATE items SET metadata = json_patch(metadata, ?) WHERE account_id = $a AND guid = ?", Py.Dumps(fields), Py.L(request["barrel_id"]));
        con.Commit();
        var reply = new JsonObject
        {
            ["price"] = price, ["success"] = true,
            ["metadata"] = new JsonObject(RefillShown.Select(k => KeyValuePair.Create(k, fields[k]!.DeepClone()))),
        };
        if (buyBait)
            reply["bait_price"] = baitPrice;
        return Py.DumpBytes(reply);
    }

    /// <summary>The unix second a feeder's bait runs out (the fill's start plus 8,640 s a unit); null for a feeder never filled.</summary>
    static long? EmptyAt(JsonObject md) =>
        md["start_bait_ts"] is { } start && Py.IsNum(start) && md["bait_amount_org"] is { } org && Py.IsNum(org) ? Py.L(start) + Feeders.UnitSeconds * Py.L(org) : null;

    /// <summary>The unix second an inactive feeder that holds bait turns active (its `delay_start_ts` plus the warm-up); null for any other.</summary>
    static long? ActiveAt(JsonObject md, string status, long left) =>
        status == "inactive" && left > 0 && md["delay_start_ts"] is { } delay && Py.IsNum(delay) ? Py.L(delay) + Feeders.WarmupSeconds : null;

    /// <summary>The unix second a feeder's penalty ends (its `shot_ts` plus the penalty); null for any other.</summary>
    static long? PenaltyUntil(JsonObject md, string status) =>
        status == "penalty" && md["shot_ts"] is { } shot && Py.IsNum(shot) ? Py.L(shot) + Feeders.PenaltySeconds : null;

    /// <summary>The catalogue item and refreshed metadata of the account's placed feeder `guid` (a placed item whose catalogue item takes bait); null for any other.</summary>
    (long ItemId, JsonObject Item, JsonObject Md)? PlacedFeeder(Db con, long guid)
    {
        if (con.Rows($"SELECT item_id, metadata FROM items WHERE account_id = $a AND guid = ? AND slot = {PLACED_SLOT} AND {Shown}", guid).FirstOrDefault() is not { } r
            || items.GetValueOrDefault((long)r[0]) is not { } item || !Py.IsStr(item["bait_item"]))
            return null;
        var md = Parse(r[1]);
        Feeders.Refresh(md, Clock());
        return ((long)r[0], item, md);
    }

    /// <summary>`GET /account/feeders`: the account's placed feeders by reserve and id with the bait they hold, `{feeders: [...], packs, refill_price: {em, gm}}` (docs/server.md, "Game management"): a feeder also names its bait (`bait_name`) and the store's offer of it (`bait_units` in a stack, `bait_price: {em, gm}` of a stack, 0 where it is not sold).</summary>
    public JsonObject AccountFeeders(long account)
    {
        var reserves = new Dictionary<long, string>();
        foreach (var r in Arr(G(application, "reserves", null)).OfType<JsonObject>())
            if (TryKey(r["id"], out var id))
                reserves.TryAdd(id, Py.IsStr(r["name"]) ? (string)r["name"]! : "");
        using var con = Con(account);
        var now = Clock();
        var feeders = con.Rows($"SELECT guid FROM items WHERE account_id = $a AND slot = {PLACED_SLOT} AND {Shown}").Select(r => (long)r[0])
            .Select(guid => (Guid: guid, Feeder: PlacedFeeder(con, guid))).Where(f => f.Feeder is not null)
            .Select(f => (f.Guid, Feeder: f.Feeder!.Value, Reserve: TryKey(f.Feeder!.Value.Md[RESERVE], out var rs) ? rs : 0L)).OrderBy(f => f.Reserve).ThenBy(f => f.Guid).ToList();
        var owned = new Dictionary<string, long>();  // bait define -> units owned
        var list = new JsonArray();
        foreach (var (guid, (itemId, item, md), reserve) in feeders)
        {
            var define = Py.Str(item["bait_item"]);
            if (!owned.TryGetValue(define, out var have))
                owned[define] = have = BaitStock(con, item).Sum(r => (long)r[1]);
            var at = md[POSITION] as JsonObject;
            var left = Feeders.Left(md, now);
            var status = (Py.IsStr(md["feeder_status"]) ? (string)md["feeder_status"]! : "Inactive").ToLowerInvariant();
            list.Add(new JsonObject
            {
                ["id"] = guid.ToString(), ["item_id"] = itemId, ["name"] = ItemTexts.ShownName(item) ?? "", ["reserve"] = reserve, ["reserve_name"] = reserves.GetValueOrDefault(reserve, ""),
                ["x"] = at is null ? 0 : Math.Round(Py.D(at["x"]) / 1000, 1), ["y"] = at is null ? 0 : Math.Round(Py.D(at["z"]) / 1000, 1),  // metres (millimetres stored)
                ["bait_amount"] = left, ["bait_max"] = Feeders.MaxAmount, ["status"] = status,
                ["empty_at"] = EmptyAt(md), ["active_at"] = ActiveAt(md, status, left), ["penalty_until"] = PenaltyUntil(md, status), ["bait_owned"] = have,
                ["bait_name"] = BaitItems(item).Select(i => ItemTexts.ShownName(i) ?? "").FirstOrDefault(""), ["bait_units"] = BaitSale(item, "price")?.Units ?? BaitSale(item, "silver_price")?.Units ?? 0,
                ["bait_price"] = new JsonObject { ["em"] = BaitSale(item, "price")?.Price ?? 0, ["gm"] = BaitSale(item, "silver_price")?.Price ?? 0 },
            });
        }
        var service = items.GetValueOrDefault(RefillService);
        long PriceIn(string key) => service is not null && Sellable(service, key) ? Price(service, key) : 0;
        return new JsonObject
        {
            ["feeders"] = list, ["packs"] = Convert.ToInt64(con.Scalar($"SELECT COALESCE(SUM(units), 0) FROM items WHERE account_id = $a AND item_id IN ({PackIds}) AND units > 0")),
            ["refill_price"] = new JsonObject { ["em"] = PriceIn("price"), ["gm"] = PriceIn("silver_price") },
        };
    }

    /// <summary>`POST /account/feeders/&lt;guid&gt;/refill` `{currency: pack|em|gm, max_amount, buy_bait?, max_bait_price?, max_price?}`: <see cref="RefillBarrelReply"/> for the account's feeder (`buy_bait` true: it buys the bait that is missing, refused when it costs more than `max_bait_price`, the cost the page showed; a service dearer than `max_price`, the one the page showed, is refused too); `{success, price, bait_price, bait_amount, empty_at}` (the feeder as it is after).
    /// 400 for a currency, amount, `buy_bait`, `max_bait_price` or `max_price` that is not valid, 404 for a feeder the account has not; a refill that cannot be made is 200 with `success` false.</summary>
    public (int Status, JsonObject? Body) AccountRefill(long account, long guid, byte[] body)
    {
        string? currency;
        long amount;
        bool buy;
        long? maxBait, maxPrice;
        try
        {
            var sent = JsonNode.Parse(body) as JsonObject;
            currency = sent?["currency"] is JsonValue c && c.TryGetValue<string>(out var s) ? s : null;
            if (currency is not ("pack" or "em" or "gm") || sent?["max_amount"] is not JsonValue m || !m.TryGetValue(out amount) || amount is < 0 or > Feeders.MaxAmount)
                return (400, null);
            buy = sent["buy_bait"]?.GetValue<bool>() ?? false;
            maxBait = sent["max_bait_price"]?.GetValue<long>();
            maxPrice = sent["max_price"]?.GetValue<long>();
            if (maxBait < 0 || maxPrice < 0)
                return (400, null);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return (400, null);
        }
        using (var con = Con(account))
            if (PlacedFeeder(con, guid) is null)
                return (404, null);
        var reply = (JsonObject)JsonNode.Parse(RefillBarrelReply(account, Py.DumpBytes(new JsonObject
        { ["barrel_id"] = guid, ["currency"] = currency == "em" ? "gold" : currency == "gm" ? "silver" : "pack", ["max_amount"] = amount }), buy, maxBait, website: true, maxPrice))!;
        using var after = Con(account);
        var md = PlacedFeeder(after, guid)!.Value.Md;
        var answer = new JsonObject
        {
            ["success"] = reply["success"]?.GetValue<bool>() == true, ["price"] = (long)Py.D(reply["price"] ?? 0), ["bait_price"] = (long)Py.D(reply["bait_price"] ?? 0), ["bait_amount"] = Feeders.Left(md, Clock()), ["empty_at"] = EmptyAt(md),
        };
        if (reply["status"] is { } why)
            answer["status"] = why.DeepClone();
        return (200, answer);
    }

    /// <summary>The website's refusal of a refill, or of its bait, that costs more than its page showed.</summary>
    static readonly byte[] REFILL_ROSE = Py.DumpBytes(new JsonObject { ["success"] = false, ["status"] = "price_changed" });
}
