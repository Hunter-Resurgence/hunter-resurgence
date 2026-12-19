// The harvest card a player draws on their trophy shots (#1961): one settings object per account, kept with the account's display settings (units, date
// format) and read back by account (Store.HarvestCardOf). The website and the launcher draw the card; the share link's server-drawn card (#1962) reads this same record.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

/// <summary>The three colours of a card, each <c>#rrggbb</c> in lower case.</summary>
public sealed record HarvestCardColors(string Bg, string Fg, string Accent);

/// <summary>A player's card: <see cref="Fields"/> are the shown fields in their order (keys of <see cref="FieldKeys"/>), <see cref="Place"/> one of <see cref="Places"/>, <see cref="Opacity"/> the background's, 0 to 1,
/// <see cref="Size"/> one of <see cref="Sizes"/>, <see cref="Mark"/> whether the server's mark shows. The JSON is <c>{fields, place, colors: {bg, fg, accent}, opacity, size, mark}</c>.</summary>
public sealed record HarvestCardSettings(IReadOnlyList<string> Fields, string Place, HarvestCardColors Colors, double Opacity, string Size, bool Mark)
{
    /// <summary>The card's fields: the species (with its gender and non-typical), the trophy score, the weapon with its ammunition, the shot distance, the organs hit, the shooter's handle, the reserve, the date, the weight.</summary>
    public static readonly string[] FieldKeys = ["species", "score", "weapon", "distance", "organs", "shooter", "reserve", "date", "weight"];

    /// <summary>The four corners, and a band across the top or the bottom.</summary>
    public static readonly string[] Places = ["bottom-left", "bottom-right", "top-left", "top-right", "top-band", "bottom-band"];

    public static readonly string[] Sizes = ["small", "medium", "large"];

    /// <summary>The card of an account that chose none: bottom left, a dark translucent background, white text, every field but the weight, the mark on. White on black at this opacity keeps 4.5:1 even over a white picture.</summary>
    public static readonly HarvestCardSettings Default = new([.. FieldKeys.Where(k => k != "weight")], "bottom-left", new("#000000", "#ffffff", "#ffd24a"), 0.7, "medium", true);

    static readonly Regex Colour = new(@"\A#[0-9a-fA-F]{6}\z", RegexOptions.Compiled);

    /// <summary>The settings a request or the store holds, or null when they are not exactly the shape above: an unknown, missing or repeated key, an unknown field, place or size, a field twice, a colour that is not <c>#rrggbb</c>, an opacity outside 0 to 1.</summary>
    public static HarvestCardSettings? Parse(string? json)
    {
        if (json is null || json.Length > 2000) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || !Exactly(o, "fields", "place", "colors", "opacity", "size", "mark")) return null;
            if (o["fields"] is not JsonArray list || list.Count > FieldKeys.Length || o["colors"] is not JsonObject c || !Exactly(c, "bg", "fg", "accent")) return null;
            var fields = list.Select(Text).ToList();
            var colours = new[] { "bg", "fg", "accent" }.Select(k => Text(c[k])).ToList();
            if (fields.Any(f => f is null || !FieldKeys.Contains(f)) || fields.Distinct().Count() != fields.Count || colours.Any(x => x is null || !Colour.IsMatch(x))) return null;
            if (Text(o["place"]) is not { } place || !Places.Contains(place) || Text(o["size"]) is not { } size || !Sizes.Contains(size)) return null;
            if (o["opacity"] is not JsonValue ov || !ov.TryGetValue<double>(out var opacity) || opacity is < 0 or > 1) return null;
            if (o["mark"] is not JsonValue mv || !mv.TryGetValue<bool>(out var mark)) return null;
            return new([.. fields.Select(f => f!)], place, new(colours[0]!.ToLowerInvariant(), colours[1]!.ToLowerInvariant(), colours[2]!.ToLowerInvariant()), opacity, size, mark);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException) { return null; }  // ArgumentException: a key twice in an object

        static bool Exactly(JsonObject o, params string[] keys) => o.Count == keys.Length && keys.All(o.ContainsKey);
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    public JsonObject ToJson() => new()
    {
        ["fields"] = new JsonArray([.. Fields.Select(f => (JsonNode?)f)]), ["place"] = Place,
        ["colors"] = new JsonObject { ["bg"] = Colors.Bg, ["fg"] = Colors.Fg, ["accent"] = Colors.Accent },
        ["opacity"] = Opacity, ["size"] = Size, ["mark"] = Mark,
    };
}
