// The harvest card a player draws on their trophy shots (#1961): one settings object per account, kept with the account's display settings (units, date
// format) and read back by account (Store.HarvestCardOf). The website and the launcher draw the card; the share link's server-drawn card (#1962) reads this same record.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

/// <summary>The three colours of a card, each <c>#rrggbb</c> in lower case.</summary>
public sealed record HarvestCardColors(string Bg, string Fg, string Accent);

/// <summary>A player's card (#1961, free placement and look #1994). <see cref="Fields"/> are the shown fields in their order (keys of <see cref="FieldKeys"/>); <see cref="Place"/> is <c>free</c> (a card of its own size, at <see cref="X"/> and <see cref="Y"/>)
/// or a full-width band (<see cref="Places"/>); <see cref="X"/> and <see cref="Y"/> are 0 to 1 across the room the card has inside the picture (0: against the left or top margin, 1: against the right or bottom one; a band has no margin and only <see cref="Y"/>), so
/// a position fits any picture size and the card is always inside it; <see cref="Layout"/> one of <see cref="Layouts"/>; <see cref="Size"/> the text size as a fraction of the picture's width, <see cref="SizeMin"/> to <see cref="SizeMax"/>;
/// <see cref="Gap"/> extra space between items, <see cref="Pad"/> the background's inner padding and <see cref="Radius"/> its corner rounding (a free card only), all in text sizes; <see cref="Shadow"/> a shadow under the text;
/// <see cref="Bare"/> the fields shown as their value alone; <see cref="Accented"/> the fields in the accent colour; <see cref="Opacity"/> the background's, 0 to 1; <see cref="Mark"/> whether the server's mark shows;
/// <see cref="ReservePosition"/> whether the reserve's line also names the shot's place, as the score sheet does.
/// The JSON is <c>{fields, place, x, y, layout, colors: {bg, fg, accent}, opacity, size, gap, pad, radius, shadow, bare, accented, mark, reservePosition}</c>, the last only when it is true.</summary>
public sealed record HarvestCardSettings(IReadOnlyList<string> Fields, string Place, double X, double Y, string Layout, HarvestCardColors Colors, double Opacity, double Size, double Gap, double Pad, double Radius, bool Shadow,
    IReadOnlyList<string> Bare, IReadOnlyList<string> Accented, bool Mark, bool ReservePosition = false)
{
    /// <summary>The card's fields: the species (with its gender and non-typical), the trophy score, the weapon with its ammunition, the shot distance, the organs hit, the shooter's handle, the reserve, the date, the weight.</summary>
    public static readonly string[] FieldKeys = ["species", "score", "weapon", "distance", "organs", "shooter", "reserve", "date", "weight"];

    /// <summary>A card placed by <see cref="X"/> and <see cref="Y"/>, and a band across the picture's full width, placed by <see cref="Y"/> alone.</summary>
    public static readonly string[] Places = ["free", "band"];

    /// <summary>The items stacked in a column, flowing across the card and wrapping onto several lines, or on one line.</summary>
    public static readonly string[] Layouts = ["column", "lines", "line"];

    public const double SizeMin = 0.01, SizeMax = 0.05, GapMax = 3, PadMax = 3, RadiusMax = 2;

    // what a card saved before #1994 meant: its four corners and three text sizes (still read, then kept in the new values), and the layout its place implied
    static readonly Dictionary<string, (double X, double Y)> Corners = new() { ["bottom-left"] = (0, 1), ["bottom-right"] = (1, 1), ["top-left"] = (0, 0), ["top-right"] = (1, 0) };
    static readonly Dictionary<string, double> LegacySizes = new() { ["small"] = 0.0155, ["medium"] = 0.0195, ["large"] = 0.025 };

    /// <summary>The card of an account that chose none (#1994): one line across the top of the picture with the species, score, weapon, distance and date, small, on a dark translucent background with white text and the mark on, so that it hides none of a trophy shot's animal (the animal and the hunter stand in the middle, the sky and the trees are at the top). On a sample of 134 trophy shots it left the animal clear in every one; the old default (all but the weight, in a corner, bottom left) covered it in four of five. A card a player saved is not touched. White on black at this opacity keeps 4.5:1 even over a white picture.</summary>
    public static readonly HarvestCardSettings Default = new(["species", "score", "weapon", "distance", "date"], "band", 0, 0, "line", new("#000000", "#ffffff", "#ffd24a"), 0.7, 0.014, 0, 0.6, 0.5, false, [], ["species"], true);

    static readonly Regex Colour = new(@"\A#[0-9a-fA-F]{6}\z", RegexOptions.Compiled);
    static readonly string[] Required = ["fields", "place", "colors", "opacity", "size", "mark"];
    static readonly string[] Optional = ["x", "y", "layout", "gap", "pad", "radius", "shadow", "bare", "accented", "reservePosition"];

    /// <summary>The settings a request or the store holds, or null when they are not the shape above: an unknown, missing (a required one) or repeated key, an unknown field, place, layout or size name, a field twice, a colour that is not <c>#rrggbb</c>,
    /// a number outside its range. The shape before #1994 (a corner for <c>place</c>, a name for <c>size</c>, none of the optional keys) is read as the card it was only when `stored` (a card already kept): a save in that shape is refused, so an old app or a stale page fails visibly instead of overwriting a card with its old idea of it.
    /// `reservePosition` is what a JSON without that key means: a save passes the kept card's, so an app that does not know the key neither clears nor sets it.</summary>
    public static HarvestCardSettings? Parse(string? json, bool stored = false, bool reservePosition = false)
    {
        if (json is null || json.Length > 3000) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || o.Any(p => !Required.Contains(p.Key) && !Optional.Contains(p.Key)) || !Required.All(o.ContainsKey)) return null;
            if (o["colors"] is not JsonObject c || !Exactly(c, "bg", "fg", "accent")) return null;
            var fields = Keys(o["fields"]);
            var colours = new[] { "bg", "fg", "accent" }.Select(k => Text(c[k])).ToList();
            if (fields is null || colours.Any(x => x is null || !Colour.IsMatch(x))) return null;
            if (o["opacity"] is not JsonValue ov || !ov.TryGetValue<double>(out var opacity) || opacity is < 0 or > 1) return null;
            if (o["mark"] is not JsonValue mv || !mv.TryGetValue<bool>(out var mark)) return null;

            if (o["size"] is not JsonValue sv || !(sv.TryGetValue<double>(out var size) || stored && Text(sv) is { } name && LegacySizes.TryGetValue(name, out size)) || size is < SizeMin or > SizeMax) return null;
            if (Text(o["place"]) is not { } place) return null;
            var (x, y) = Corners.TryGetValue(place, out var corner) ? corner : (0, place == "top-band" ? 0 : 1);
            var layout = place.EndsWith("band", StringComparison.Ordinal) ? "lines" : "column";
            if (!stored && (Corners.ContainsKey(place) || place is "top-band" or "bottom-band")) return null;
            if (Corners.ContainsKey(place)) place = "free";
            else if (place is "top-band" or "bottom-band") place = "band";
            else if (!Places.Contains(place)) return null;
            if (!Number(o, "x", ref x, 0, 1) || !Number(o, "y", ref y, 0, 1)) return null;
            if (o.ContainsKey("layout") && (Text(o["layout"]) is not { } l || !Layouts.Contains(layout = l))) return null;
            double gap = 0, pad = 0.8, radius = 0.5;
            if (!Number(o, "gap", ref gap, 0, GapMax) || !Number(o, "pad", ref pad, 0, PadMax) || !Number(o, "radius", ref radius, 0, RadiusMax)) return null;
            var shadow = false;
            if (o.ContainsKey("shadow") && (o["shadow"] is not JsonValue shv || !shv.TryGetValue(out shadow))) return null;
            var bare = o.ContainsKey("bare") ? Keys(o["bare"]) : [];
            var accented = o.ContainsKey("accented") ? Keys(o["accented"]) : ["species"];
            if (bare is null || accented is null) return null;
            if (o.ContainsKey("reservePosition") && (o["reservePosition"] is not JsonValue rv || !rv.TryGetValue(out reservePosition))) return null;
            return new([.. fields], place, x, y, layout, new(colours[0]!.ToLowerInvariant(), colours[1]!.ToLowerInvariant(), colours[2]!.ToLowerInvariant()), opacity, size, gap, pad, radius, shadow, bare, accented, mark, reservePosition);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException) { return null; }  // ArgumentException: a key twice in an object

        static bool Exactly(JsonObject o, params string[] keys) => o.Count == keys.Length && keys.All(o.ContainsKey);
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        // a list of distinct field keys
        static List<string>? Keys(JsonNode? n)
        {
            if (n is not JsonArray list || list.Count > FieldKeys.Length) return null;
            var keys = list.Select(Text).ToList();
            return keys.Any(k => k is null || !FieldKeys.Contains(k)) || keys.Distinct().Count() != keys.Count ? null : keys!;
        }
        // an optional number key: absent keeps `value`, present is a JSON number within `min` and `max`
        static bool Number(JsonObject o, string key, ref double value, double min, double max)
        {
            if (!o.ContainsKey(key)) return true;
            if (o[key] is not JsonValue v || !v.TryGetValue<double>(out var d) || d < min || d > max) return false;
            value = d;
            return true;
        }
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["fields"] = new JsonArray([.. Fields.Select(f => (JsonNode?)f)]), ["place"] = Place, ["x"] = X, ["y"] = Y, ["layout"] = Layout,
            ["colors"] = new JsonObject { ["bg"] = Colors.Bg, ["fg"] = Colors.Fg, ["accent"] = Colors.Accent },
            ["opacity"] = Opacity, ["size"] = Size, ["gap"] = Gap, ["pad"] = Pad, ["radius"] = Radius, ["shadow"] = Shadow,
            ["bare"] = new JsonArray([.. Bare.Select(f => (JsonNode?)f)]), ["accented"] = new JsonArray([.. Accented.Select(f => (JsonNode?)f)]), ["mark"] = Mark,
        };
        // only when on: a card without it reads, and keys the drawn copies, as it did before the key was there
        if (ReservePosition) json["reservePosition"] = true;
        return json;
    }
}
