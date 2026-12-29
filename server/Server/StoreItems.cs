// The operator's changes to what the store sells and for how much (settings.json `store_items`, docs/server.md#store-items): made once per change, on copies of the
// catalogue's items and bundles, and swapped in one step. Every reader takes the items and bundles in force (`items`, `Shop`); the catalogue as loaded stays what it was,
// for what was bought or given before the change.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One entry of `store_items`; what is null stays as the catalogue has it.</summary>
public sealed record StoreEntry(bool? Buyable, long? Em, long? Gm)
{
    /// <summary>The highest em$ price an entry takes, far above anything the store sells; the highest gm$ price is <see cref="State.GmPerEm"/> times it, so that a bundle's gm$ price fits too.</summary>
    public const long Most = 1_000_000;

    /// <summary>The entries of the setting by id, none for a missing setting. InvalidDataException names the key that is wrong.</summary>
    public static (Dictionary<long, StoreEntry> Items, Dictionary<long, StoreEntry> Bundles) Parse(JsonNode? node)
    {
        var (items, bundles) = (new Dictionary<long, StoreEntry>(), new Dictionary<long, StoreEntry>());
        if (node is null)
            return (items, bundles);
        foreach (var (block, rows) in node as JsonObject ?? throw new InvalidDataException("store_items: an object with `items` and/or `bundles`"))
        {
            var (into, bundle) = block switch
            {
                "items" => (items, false),
                "bundles" => (bundles, true),
                _ => throw new InvalidDataException($"store_items.{block}: unknown key (items, bundles)"),
            };
            foreach (var (key, row) in rows as JsonObject ?? throw new InvalidDataException($"store_items.{block}: an object of entries by id"))
            {
                var where = $"store_items.{block}.{key}";
                if (!Py.IsDigit(key) || !long.TryParse(key, out var id))
                    throw new InvalidDataException($"{where}: the key is an id, a whole number");
                var entry = new StoreEntry(null, null, null);
                foreach (var (name, value) in row as JsonObject ?? throw new InvalidDataException($"{where}: an object with buyable, em and/or gm"))
                    entry = name switch
                    {
                        "buyable" => entry with { Buyable = Py.IsBool(value) ? Py.Truthy(value) : throw new InvalidDataException($"{where}.buyable: true or false") },
                        "em" => entry with { Em = Price(value, $"{where}.em", Most) },
                        "gm" when !bundle => entry with { Gm = Price(value, $"{where}.gm", State.GmPerEm * Most) },
                        "gm" => throw new InvalidDataException($"{where}.gm: a bundle's gm$ price is {State.GmPerEm} x its em$ price; give em"),
                        _ => throw new InvalidDataException($"{where}.{name}: unknown key (buyable, em{(bundle ? "" : ", gm")})"),
                    };
                if (!into.TryAdd(id, entry))
                    throw new InvalidDataException($"{where}: {id} is listed twice");
            }
        }
        return (items, bundles);
    }

    static long Price(JsonNode? value, string where, long most) =>
        Py.IsInt(value) && Py.D(value) >= 0 && Py.D(value) <= most ? Py.L(value) : throw new InvalidDataException($"{where}: a whole number from 0 to {most}");
}

public sealed partial class State
{
    /// <summary>The items and bundles of one `store_items` setting. Nothing in it is written after it is made: a request reads one from start to end.</summary>
    sealed class Shelf
    {
        public required Dictionary<long, JsonObject> Items { get; init; }  // the catalogue's, the named ones copied and changed
        public required JsonObject[] Rows { get; init; }  // the same, in the catalogue's order
        public required JsonObject[] Bundles { get; init; }
        public Dictionary<long, StoreEntry> ItemEntries { get; init; } = [];
        public Dictionary<long, StoreEntry> BundleEntries { get; init; } = [];
    }

    static readonly string[] StoreFields = ["price", "silver_price", "notbuyable", "hidden"];  // what an item's entry writes

    readonly Shelf catalogueShelf;  // the catalogue as loaded
    volatile Shelf inForce;
    readonly AsyncLocal<Shelf?> pinned = new();  // the one a request started with
    Shelf Shop => pinned.Value ?? inForce;

    /// <summary>The store items in force, by id.</summary>
    Dictionary<long, JsonObject> items => Shop.Items;

    /// <summary>The catalogue's own store, from the items the constructor read.</summary>
    Shelf CatalogueStore(Dictionary<long, JsonObject> read) => new()
    {
        Items = read,
        Rows = [.. Arr(G(application, "items", null)).OfType<JsonObject>()],
        Bundles = [.. Arr(G(application, "bundles", null)).OfType<JsonObject>()],
    };

    /// <summary>Called as a request starts (ServerApp.cs): it sees the store in force now until it ends, whatever is loaded meanwhile.</summary>
    public void PinStore() => pinned.Value = inForce;

    /// <summary>The store in force now for one purchase or sale, until disposed: taken once the request's body is read, so that a slow one is not judged by the prices of its start.</summary>
    Pin PinNow()
    {
        var pin = new Pin(this, pinned.Value);
        pinned.Value = inForce;
        return pin;
    }

    readonly struct Pin(State state, Shelf? before) : IDisposable
    {
        public void Dispose() => state.pinned.Value = before;
    }

    /// <summary>Whether the item is one the server shows: not hidden, or hidden only by `store_items`. One taken out of the store is not sold, it still exists.</summary>
    bool StillExists(long id) =>
        items.TryGetValue(id, out var item) && (!Py.Truthy(G(item, "hidden", null)) || !Py.Truthy(G(catalogueShelf.Items[id], "hidden", null)));

    /// <summary>Whether the store does not sell the item or bundle now: what a purchase from a page opened before it was taken out is told.</summary>
    public bool NotSold(long id, bool bundle)
    {
        using var pin = PinNow();
        return bundle ? Shop.Bundles.FirstOrDefault(x => Py.Eq(x["id"], id)) is { } b && BundleSale(b) is null : items.GetValueOrDefault(id) is { } item && !Buyable(item);
    }

    /// <summary>The store `store_items` makes of the catalogue (the catalogue's own for no entry). InvalidDataException: the key that is wrong and why.</summary>
    Shelf Stock(JsonNode? setting)
    {
        var (entries, bundleEntries) = StoreEntry.Parse(setting);
        if (entries.Count == 0 && bundleEntries.Count == 0)
            return catalogueShelf;
        var stocked = new Dictionary<long, JsonObject>(catalogueShelf.Items);
        foreach (var (id, entry) in entries)
            stocked[id] = StockItem(id, entry);
        var bundles = catalogueShelf.Bundles.ToArray();
        foreach (var (id, entry) in bundleEntries)
        {
            var at = Array.FindIndex(bundles, b => Py.Eq(b["id"], id));
            if (at < 0)
                throw new InvalidDataException($"store_items.bundles.{id}: the catalogue has no bundle {id}");
            bundles[at] = StockBundle(id, entry, bundles[at]);
        }
        return new()
        {
            Items = stocked, Rows = [.. catalogueShelf.Rows.Select(r => entries.ContainsKey(Py.L(r["id"])) ? stocked[Py.L(r["id"])] : r)], Bundles = bundles,
            ItemEntries = entries, BundleEntries = bundleEntries,
        };
    }

    /// <summary>A price written as the catalogue writes the one it replaces (a bundle's are floats).</summary>
    static JsonNode Number(JsonNode? was, long value) => Py.IsFloat(was) ? JsonValue.Create((double)value) : JsonValue.Create(value);

    /// <summary>A copy of the catalogue's item with the entry on it. `buyable: false` takes it out of the store (not for sale, not shown); what it is worth in gm$ stays, so a present or a reward that pays it in gm$ still does.</summary>
    JsonObject StockItem(long id, StoreEntry entry)
    {
        var where = $"store_items.items.{id}";
        if (!catalogueShelf.Items.TryGetValue(id, out var was))
            throw new InvalidDataException($"{where}: the catalogue has no item {id}");
        if (Is(G(was, "type", null), SERVICE))
            throw new InvalidDataException($"{where}: a service, which the store does not sell");
        if (id is TaxidermyItem or SkullItem)
            throw new InvalidDataException($"{where}: the taxidermy's price is the facts file's (`taxidermy`), not the store's");
        var item = (JsonObject)was.DeepClone();
        if (entry.Em is { } em)
            item["price"] = Number(was["price"], em);
        if (entry.Gm is { } gm)
            item["silver_price"] = Number(was["silver_price"], gm);
        if (entry.Buyable == false)
        {
            if (entry.Gm is null && Listed(item, "silver_price") is > 0 and var worth)
                item["silver_price"] = Number(was["silver_price"], worth);
            (item["notbuyable"], item["hidden"]) = (1, 1);
            return item;
        }
        if (entry.Buyable == true)
            (item["notbuyable"], item["hidden"]) = (0, 0);
        if (Py.Truthy(G(item, "notbuyable", null)) || Py.Truthy(G(item, "hidden", null)))
            return item;  // not for sale, as before: only what it is worth changed
        if (entry.Em == 0 || entry.Gm == 0)
            throw new InvalidDataException($"{where}.{(entry.Em == 0 ? "em" : "gm")}: a price of 0 for something for sale");
        // `buyable: true` needs a real price: an em$ price the item has must be at least 1, since the game buys at an em$ price of 0
        if (entry.Buyable == true && Listed(item, "price") < 1 && (item["price"] is not null || Listed(item, "silver_price") < 1))
            throw new InvalidDataException($"{where}.em: missing; the catalogue has no price for this item, so it is not put on sale without one");
        return item;
    }

    JsonObject StockBundle(long id, StoreEntry entry, JsonObject was)
    {
        var where = $"store_items.bundles.{id}";
        foreach (var listed in Arr(G(was, "items", null)).Select(x => Py.L(x)))
            if (!catalogueShelf.Items.TryGetValue(listed, out var item))
                throw new InvalidDataException($"{where}: the bundle lists item {listed}, which the catalogue lacks");
            else if (Is(G(item, "type", null), SERVICE))
                throw new InvalidDataException($"{where}: the bundle lists a service (item {listed}), which the store does not sell");
        var bundle = (JsonObject)was.DeepClone();
        if (entry.Em is { } em)
            bundle["price"] = Number(was["price"], em);
        if (entry.Buyable == false)
            bundle["hidden"] = 1;
        else if (entry.Em == 0 || entry.Buyable == true && Whole(bundle["price"]) < 1)
            throw new InvalidDataException($"{where}.em: a price of 0 for something for sale");
        return bundle;
    }

    bool? storeLoaded;  // null: nothing tried yet, false: only refused settings so far

    /// <summary>The `store_items` setting was refused and none has been in force since the start: the store sells at the catalogue's prices for want of the operator's.</summary>
    public bool StoreItemsRefused => storeLoaded == false;

    /// <summary>Puts `store_items` in force, the whole of it or nothing (InvalidDataException). Returns one line per item and bundle that is now different, with the old and the new values.</summary>
    public string[] LoadStoreItems(JsonNode? setting)
    {
        Shelf next;
        try { next = Stock(setting); }
        catch (InvalidDataException) { storeLoaded ??= false; throw; }
        var was = inForce;
        (inForce, storeLoaded) = (next, true);
        return [.. was.ItemEntries.Keys.Union(next.ItemEntries.Keys).Order()
            .Select(id => (What: $"item {id} \"{StoreName(id)}\"", Old: StoreValues(was.Items[id]), New: StoreValues(next.Items[id])))
            .Concat(was.BundleEntries.Keys.Union(next.BundleEntries.Keys).Order()
                .Select(id => (What: $"bundle {id} \"{BundleLabel(id)}\"", Old: BundleValues(Bundle(was, id)), New: BundleValues(Bundle(next, id)))))
            .Where(x => x.Old != x.New)
            .Select(x => $"store_items: {x.What}: {Change(x.Old, x.New)}")];
    }

    /// <summary>`admin store-items`: every entry of the setting with the name and the old (the catalogue's) and new values. InvalidDataException for a setting that does not fit the catalogue.</summary>
    public List<string> StoreItemsReport(JsonNode? setting)
    {
        var shelf = Stock(setting);
        if (ReferenceEquals(shelf, catalogueShelf))
            return ["store_items: no entry; the store sells what the catalogue says, at its prices"];
        var lines = new List<string>();
        foreach (var (id, entry) in shelf.ItemEntries.OrderBy(x => x.Key))
        {
            var (was, now) = (catalogueShelf.Items[id], shelf.Items[id]);
            var (old, values) = (StoreValues(was), StoreValues(now));
            var note = "";
            if (entry.Em is not null && entry.Gm is null && values.Gm > 0)
                note = Whole(G(was, "silver_price", null)) >= 1 ? $" (no gm given: gm$ stays {values.Gm}, the catalogue's own)" : $" (no gm given: gm$ is {GmPerEm} x em$)";
            if (!values.ForSale && entry.Buyable is null && (entry.Em ?? entry.Gm) is not null)
                note += " (not for sale; \"buyable\": true sells it)";
            lines.Add($"item {id} \"{StoreName(id)}\": {Change(old, values)}{note}");
            if (old != values)
                lines.AddRange(AlsoAt(shelf, id));
        }
        foreach (var id in shelf.BundleEntries.Keys.Order())
        {
            var (old, values) = (BundleValues(Bundle(catalogueShelf, id)), BundleValues(Bundle(shelf, id)));
            lines.Add($"bundle {id} \"{BundleLabel(id)}\": {Change(old, values)}");
            if (old.Em != values.Em)
                lines.AddRange(RewardsOfBundle(shelf, id));
        }
        return lines;
    }

    /// <summary>The rewards paid from the settings, each with its name, as <see cref="RewardValue"/> pays them.</summary>
    IEnumerable<(string What, Reward Reward)> NamedRewards() =>
        referral.Named().Select(x => ($"referral {x.Name}", x.Reward))
            .Concat(dailyLinks.Select(l => ($"daily link {l.Key}", l.Reward)))
            .Concat((bounty?.Levels ?? new Dictionary<string, Reward?>()).Where(l => l.Value is not null).Select(l => ($"bug bounty {l.Key}", l.Value!)));

    /// <summary>For `--check`: where else a changed item's price counts. A bundle whose price the setting leaves alone, and the rewards and gifts that pay it in gm$, with what they then pay.</summary>
    IEnumerable<string> AlsoAt(Shelf shelf, long id)
    {
        var lines = new List<string>();
        var (was, now) = (StoreValues(catalogueShelf.Items[id]), StoreValues(shelf.Items[id]));
        var before = pinned.Value;
        pinned.Value = shelf;
        try
        {
            foreach (var b in shelf.Bundles.Where(b => BundleSale(b) is { } ids && ids.Contains(id)))
            {
                var (bundle, label) = (Py.L(b["id"]), BundleLabel(Py.L(b["id"])));
                if (!(shelf.BundleEntries.TryGetValue(bundle, out var entry) && entry.Em is not null))
                    lines.Add($"  in bundle {bundle} \"{label}\", whose price stays {Whole(b["price"])} em$");
                if (was.Em == now.Em && was.Gm != now.Gm)
                    lines.Add($"  in bundle {bundle} \"{label}\": the bundle's reduction goes by em$: change em too");
            }
            foreach (var (what, reward) in NamedRewards().Where(x => x.Reward.Items.Any(i => i.Id == id)))
                lines.Add($"  reward item ({what}): {RewardValue(reward, id)} gm$ a copy when it is not given");
            foreach (var name in facts.EventNames.Where(n => facts.PresentsOf(n)?.Tiers.Any(t => t.Items.Contains(id)) == true))
                lines.Add($"  present gift ({name}): {Listed(items[id], "silver_price") * SellBackPercent / 100} gm$ when the player owns it already");
        }
        finally { pinned.Value = before; }
        return lines.Distinct();
    }

    /// <summary>For `--check`: the rewards a bundle whose price changed is part of, with what each of its items then pays.</summary>
    IEnumerable<string> RewardsOfBundle(Shelf shelf, long bundle)
    {
        var lines = new List<string>();
        var before = pinned.Value;
        pinned.Value = shelf;
        try
        {
            foreach (var (what, reward) in NamedRewards())
                foreach (var (item, _) in (reward.FromBundles ?? []).Where(x => x.Bundle == bundle))
                    lines.Add($"  in reward ({what}): item {item} pays {RewardValue(reward, item)} gm$ a copy when it is not given");
        }
        finally { pinned.Value = before; }
        return lines.Distinct();
    }

    static JsonObject Bundle(Shelf shelf, long id) => shelf.Bundles.First(b => Py.Eq(b["id"], id));

    (long Em, long Gm, bool ForSale) StoreValues(JsonObject item) => (Listed(item, "price"), Listed(item, "silver_price"), Buyable(item));

    (long Em, long Gm, bool ForSale) BundleValues(JsonObject bundle) => (Whole(bundle["price"]), BundleGmList(bundle), BundleSale(bundle) is not null);

    static string Change((long Em, long Gm, bool ForSale) old, (long Em, long Gm, bool ForSale) now) =>
        $"em$ {old.Em} -> {now.Em}, gm$ {old.Gm} -> {now.Gm}, {ForSale(old.ForSale)} -> {ForSale(now.ForSale)}";

    static string ForSale(bool forSale) => forSale ? "for sale" : "not for sale";

    string StoreName(long id) => ItemName(id) + (Py.IsStr(items[id]["variationname"]) && (string)items[id]["variationname"]! is { Length: > 0 } finish ? $" ({finish})" : "");

    string BundleLabel(long id) => Bundle(Shop, id)["name"] is { } name && Py.IsStr(name) ? (string)name! : "";

    /// <summary>The game's catalogue with the store in force: the changed items' prices and sale flags and the bundles' prices written in, a bundle taken out of the store removed. True when it changed something.</summary>
    bool Restock(JsonObject catalogue)
    {
        var shelf = Shop;
        if (ReferenceEquals(shelf, catalogueShelf))
            return false;
        foreach (var item in Arr(G(catalogue, "items", null)).OfType<JsonObject>())
            if (item["id"] is { } n && shelf.ItemEntries.ContainsKey(Py.L(n)))
                foreach (var key in StoreFields)
                    if (shelf.Items[Py.L(n)].TryGetPropertyValue(key, out var value))
                        item[key] = value?.DeepClone();
        var bundles = Arr(G(catalogue, "bundles", null));
        for (var i = bundles.Count - 1; i >= 0; i--)
            if (bundles[i] is JsonObject b && b["id"] is { } n && shelf.BundleEntries.TryGetValue(Py.L(n), out var entry))
                if (entry.Buyable == false)
                    bundles.RemoveAt(i);
                else if (entry.Em is not null)
                    b["price"] = Bundle(shelf, Py.L(n))["price"]!.DeepClone();
        return true;
    }

    /// <summary>The offline game's catalogue: the file with the store in force (<see cref="Restock"/>), the file itself without `store_items`.</summary>
    public byte[] StockedCatalogue(byte[] catalogue) =>
        !ReferenceEquals(Shop, catalogueShelf) && JsonNode.Parse(catalogue) is JsonObject parsed && Restock(parsed) ? Py.DumpBytes(parsed) : catalogue;

    // What each account's game was sent when it started. The game's own shop reads its prices in one place only, the connect reply's `ingame_store`, and a purchase from the game carries no price, so
    // one that got dearer since is refused, not charged. A hunt or a tutorial started in a running game has a new session token of the same launch (Store.LaunchOf): the first connect of a launch counts.
    // The lists of the last two launches are kept in `extras` (two games of one account can run), so they outlive a restart of the server; each purchase is judged by the list of its own launch.
    // A session without a launch counts as its own launch (by the token's hash); a game without a token is taken as started at each connect and is not saved.
    sealed record Screen(string? Launch, Shelf? Shelf, Dictionary<long, (long Em, long Gm)> Rows);

    readonly ConcurrentDictionary<long, Screen[]> onScreen = new();  // oldest first

    const int ScreensKept = 2;

    /// <summary>The `extras` path of the saved lists. No part of a save: a backup zip cannot bring it in (Restorer).</summary>
    internal const string ShownList = "ShownStore.json";

    /// <summary>The connect reply's `ingame_store`: the rows of the connect sample, and for an item `store_items` changed the price charged now (em$ and gm$, a sale taken off) or, when it is not for sale, no row
    /// (the game offers nothing without one). Without a change the sample's rows as they are. Notes what this account's game now shows.</summary>
    JsonArray GameShop(long account, string? session)
    {
        var shop = new JsonArray();
        var shown = new Dictionary<long, (long Em, long Gm)>();
        foreach (var row in connect["ingame_store"] as JsonArray ?? [])
        {
            var sent = (JsonObject)row!.DeepClone();
            var id = Py.L(sent["id"]);
            if (items.TryGetValue(id, out var item))
            {
                if (StoreValues(catalogueShelf.Items[id]) != StoreValues(item))
                {
                    if (!Buyable(item)) continue;
                    (sent["price"], sent["silver_price"]) = (Price(item, "price"), Price(item, "silver_price"));
                    shown[id] = (Whole(sent["price"]), Whole(sent["silver_price"]));
                }
                else  // the sample's row, which may show less than the catalogue charges: that is not a raise
                    shown[id] = (Math.Max(Whole(sent["price"]), Listed(item, "price")), Math.Max(Whole(sent["silver_price"]), Listed(item, "silver_price")));
            }
            shop.Add((JsonNode)sent);
        }
        NoteShown(account, session, shown);
        return shop;
    }

    void NoteShown(long account, string? session, Dictionary<long, (long Em, long Gm)> rows)
    {
        var launch = session is null ? null : Store.LaunchOf(session) ?? Store.Hash(session);  // never the token itself
        var held = Screens(account);
        if (launch is not null && held.Any(s => s.Launch == launch)) return;
        Screen[] kept = [.. held.Where(s => s.Launch != launch).TakeLast(ScreensKept - 1), new(launch, Shop, rows)];
        onScreen[account] = kept;
        if (launch is null) return;
        var body = new JsonObject
        {
            ["launches"] = new JsonArray([.. kept.Where(s => s.Launch is not null).Select(s => new JsonObject
            {
                ["launch"] = s.Launch,
                ["rows"] = new JsonObject(s.Rows.Select(r => KeyValuePair.Create(r.Key.ToString(CultureInfo.InvariantCulture), (JsonNode?)new JsonArray(r.Value.Em, r.Value.Gm)))),
            })]),
        };
        using var con = Con(account);
        con.Exec("INSERT INTO extras (account_id, path, body) VALUES ($a, ?, ?) ON CONFLICT (account_id, path) DO UPDATE SET body = excluded.body", ShownList, body.ToJsonString());
    }

    /// <summary>What the account's games were sent; after a restart of the server the saved lists, without the stores of that time.</summary>
    Screen[] Screens(long account)
    {
        if (onScreen.TryGetValue(account, out var held)) return held;
        using var con = Con(account);
        return onScreen.GetOrAdd(account, con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = ?", ShownList) is string body ? ReadScreens(body) : []);
    }

    /// <summary>The saved lists, or none when the text is not what <see cref="NoteShown"/> writes: the next connect writes it anew.</summary>
    static Screen[] ReadScreens(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject saved || saved["launches"] is not JsonArray launches) return [];
            var screens = new List<Screen>();
            foreach (var entry in launches)
            {
                if (entry is not JsonObject o || o["launch"] is not JsonValue l || !l.TryGetValue(out string? launch) || o["rows"] is not JsonObject rows) return [];
                var read = new Dictionary<long, (long Em, long Gm)>();
                foreach (var (key, value) in rows)
                {
                    if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || value is not JsonArray { Count: 2 } pair
                        || pair[0] is not JsonValue a || !a.TryGetValue(out long em) || pair[1] is not JsonValue b || !b.TryGetValue(out long gm)) return [];
                    read[id] = (em, gm);
                }
                screens.Add(new(launch, null, read));
            }
            return [.. screens.TakeLast(ScreensKept)];
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException) { return []; }  // no JSON, or a key twice
    }

    /// <summary>Whether the item costs more now than the buying game shows: by the list its <paramref name="launch"/> was sent, else (not in the game's list) by the store it started with, today's sales on both.
    /// A launch without a list of its own has seen none. A purchase that names no launch is judged by the latest list.</summary>
    bool DearerThanShown(long account, string? launch, long itemId, string key)
    {
        var screens = Screens(account);
        if ((launch is null ? screens.LastOrDefault() : screens.LastOrDefault(s => s.Launch == launch)) is not { } held || !items.TryGetValue(itemId, out var item)) return false;
        if (held.Rows.TryGetValue(itemId, out var row)) return Price(item, key) > (key == "price" ? row.Em : row.Gm);
        return held.Shelf is { } shelf && shelf != Shop && shelf.Items.TryGetValue(itemId, out var was) && Price(item, key) > Price(was, key);
    }
}
