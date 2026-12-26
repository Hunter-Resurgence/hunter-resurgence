// Item names, variants and descriptions, the names of the species, reserves and places, and the places' descriptions, in the player's language (docs/server.md, "Item texts"): display only, the rules and the
// purchases always read the English ones. The folder is laid out like the missions' (MissionTexts): per language the original's texts, then ours, else English; the keys are `i<item id>.name|variant|desc`,
// `b<bundle id>.name|desc`, `s|r|l<species|reserve|location id>.name` and `l<location id>.desc`.
// Not translated yet, English for now (known): category and sub-category titles, the unit word of an item sold by the pack (`contents.name`), the species names of `/catalog/permitted-ammo`, boards, trophies,
// profiles and statistics, the item names on the launch map's placed items, feeders and lodges (`lodge_type`), the referral page's rewards, the public profile and the score sheet.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed class ItemTexts(MissionTexts texts)
{
    /// <summary>No texts at all: every item stays English.</summary>
    public static ItemTexts None => new(MissionTexts.None);

    /// <summary>The texts of the folder `item_texts_dir` (game text: not in the repository); a missing folder or file means English for it, as for <see cref="MissionTexts.Load"/>.</summary>
    public static ItemTexts Load(string dir, TextWriter? log = null) => new(MissionTexts.Load(dir, log, "item"));

    /// <summary>As <see cref="MissionTexts.AddTo"/>.</summary>
    public void AddTo(System.Security.Cryptography.IncrementalHash hash) => texts.AddTo(hash);

    // the fields of an item and of a bundle that have a text, with the end of their keys
    static readonly (string Field, string Key)[] ItemFields = [("name", "name"), ("variationname", "variant"), ("description", "desc")], BundleFields = [("name", "name"), ("description", "desc")];

    /// <summary>The catalogue's sections of named entries, with the letter of their keys and their texts. Only the original's translations are expected for a name (<see cref="ItemTextsTool.Check"/>); a
    /// place's description (the map's window of a lodge) is translated like an item's.</summary>
    public static readonly (string Section, string Kind, (string Field, string Key)[] Fields)[] NamedSections =
        [("species", "s", [("name", "name")]), ("reserves", "r", [("name", "name")]), ("locations", "l", [("name", "name"), ("description", "desc")])];

    string? Of(string? lang, string key, JsonNode? english) =>
        english is JsonValue v && v.TryGetValue<string>(out var text) ? texts.Text(lang, key, text) : null;

    /// <summary>The titles of the catalogue's sub-categories, in place: one whose title is its own `item_subCategory_&lt;id&gt;` key (the original gave sub-category 117 no text) is named from the `define` its items carry,
    /// `EVENT_ITEMS_WHITERIME_COMING` = "Whiterime Coming" (English like the other event names the store takes from the catalogue; the launcher has its own text per sub-category, `Store.Cat.&lt;id&gt;`). One without an item keeps its key.</summary>
    public static void NameSubcategories(JsonObject catalogue)
    {
        var defines = new Dictionary<string, string>();
        foreach (var sub in (catalogue["items"] as JsonArray ?? []).Select(i => i?["subcat"] as JsonObject))
            if (sub is not null && sub["id"] is { } id && Py.IsStr(sub["define"]))
                defines.TryAdd(Py.Str(id), (string)sub["define"]!);
        foreach (var c in (catalogue["categories"] as JsonArray ?? []).OfType<JsonObject>())
            foreach (var s in (c["subcategories"] as JsonArray ?? []).OfType<JsonObject>())
                if (s["id"] is { } id && Py.IsStr(s["title"]) && string.Equals((string)s["title"]!, $"item_subCategory_{Py.Str(id)}", StringComparison.OrdinalIgnoreCase) && defines.TryGetValue(Py.Str(id), out var define))
                    s["title"] = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(System.Text.RegularExpressions.Regex.Replace(define, "^EVENT_ITEMS_|_ITEMS$", "").Replace('_', ' ').ToLowerInvariant());
    }

    /// <summary>A species' name in the language (key `s&lt;species id&gt;.name`), else <paramref name="english"/>.</summary>
    public string Species(string? lang, long id, string english) => texts.Text(lang, $"s{id}.name", english);

    /// <summary>A reserve's name in the language (key `r&lt;reserve id&gt;.name`), else <paramref name="english"/>.</summary>
    public string Reserve(string? lang, long id, string english) => texts.Text(lang, $"r{id}.name", english);

    /// <summary>The item's `name` in the language, as a new node (the English one, or null, when there is no text).</summary>
    public JsonNode? Name(string? lang, JsonObject item) => Node(lang, item, "i", "name", item["name"]);

    /// <summary>The item's `variationname` in the language.</summary>
    public JsonNode? Variant(string? lang, JsonObject item) => Node(lang, item, "i", "variant", item["variationname"]);

    /// <summary>The item's `description` in the language.</summary>
    public JsonNode? Description(string? lang, JsonObject item) => Node(lang, item, "i", "desc", item["description"]);

    /// <summary>The bundle's `name` in the language.</summary>
    public JsonNode? BundleName(string? lang, JsonObject bundle) => Node(lang, bundle, "b", "name", bundle["name"]);

    /// <summary>The bundle's `description` in the language.</summary>
    public JsonNode? BundleDescription(string? lang, JsonObject bundle) => Node(lang, bundle, "b", "desc", bundle["description"]);

    JsonNode? Node(string? lang, JsonObject owner, string kind, string suffix, JsonNode? english) =>
        Py.IsNum(owner["id"]) && Of(lang, $"{kind}{Py.L(owner["id"])}.{suffix}", english) is { } text && text != (string?)english ? JsonValue.Create(text) : english?.DeepClone();

    // an item of a connect reply (`items_locale`, the inventory's `infos`): its id is `item_id`
    static readonly (string Field, string Key)[] InfoFields = [("name", "name"), ("variationName", "variant"), ("description", "desc")];

    /// <summary>The entries of a connect reply's list of item texts (`items_locale`: name and variationName; `inventory.infos`: name, variationName and description) in the language, in place; true when one changed.
    /// Nothing is read for English or a language without texts.</summary>
    public bool ApplyInfos(JsonNode? list, string? lang)
    {
        var changed = false;
        if (MissionTexts.Code(lang) is not { } code)
            return false;
        foreach (var info in (list as JsonArray ?? []).OfType<JsonObject>().Where(i => Py.IsNum(i["item_id"])))
            foreach (var (field, key) in InfoFields)
                if (Of(code, $"i{Py.L(info["item_id"])}.{key}", info[field]) is { } text && text != (string?)info[field])
                    (info[field], changed) = (text, true);
        return changed;
    }

    /// <summary>The connect reply's `locations_descr` (the map's icons get each place's name and description from it) in the language, with the catalogue places' texts, in place; true when one changed.</summary>
    public bool ApplyPlaces(JsonNode? list, string? lang)
    {
        var changed = false;
        var (_, kind, fields) = NamedSections.First(s => s.Section == "locations");
        foreach (var place in (list as JsonArray ?? []).OfType<JsonObject>())
            changed |= Set(place, kind, fields, lang);
        return changed;
    }

    bool Set(JsonObject o, string kind, (string Field, string Key)[] fields, string? lang)
    {
        var changed = false;
        if (!Py.IsNum(o["id"])) return false;
        foreach (var (field, key) in fields)
            if (Of(lang, $"{kind}{Py.L(o["id"])}.{key}", o[field]) is { } text && text != (string?)o[field])
                (o[field], changed) = (text, true);
        return changed;
    }

    /// <summary>The catalogue's items and bundles (their names, variants and descriptions) and the names of its species, reserves and places in the language, in place. The ids and everything else stay as they are.</summary>
    public bool Apply(JsonObject catalogue, string? lang)
    {
        var changed = false;
        foreach (var i in (catalogue["items"] as JsonArray ?? []).OfType<JsonObject>())
            changed |= Set(i, "i", ItemFields, lang);
        foreach (var b in (catalogue["bundles"] as JsonArray ?? []).OfType<JsonObject>())
            changed |= Set(b, "b", BundleFields, lang);
        foreach (var (section, kind, fields) in NamedSections)
            foreach (var entry in (catalogue[section] as JsonArray ?? []).OfType<JsonObject>())
                changed |= Set(entry, kind, fields, lang);
        return changed;
    }
}
