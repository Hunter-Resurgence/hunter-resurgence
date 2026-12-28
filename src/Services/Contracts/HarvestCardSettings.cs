namespace Resurgence.Services;

/// <summary>The three colours of a harvest card, each <c>#rrggbb</c>.</summary>
public sealed record CardColors(string Bg, string Fg, string Accent);

/// <summary>A player's harvest card (#1961, free placement and look #1994), the server's <c>GET /account/harvest-card</c> as it is: <see cref="Fields"/> the shown fields in their order (keys of <see cref="FieldKeys"/>); <see cref="Place"/> one of <see cref="Places"/>:
/// <c>free</c> puts the card at <see cref="X"/> and <see cref="Y"/> (0 to 1 across the room it has inside the picture), a band spans the picture's width and moves up and down only; <see cref="Layout"/> one of <see cref="Layouts"/>; <see cref="Size"/> the text size as a fraction of the picture's width
/// (<see cref="SizeMin"/> to <see cref="SizeMax"/>); <see cref="Gap"/>, <see cref="Pad"/> and <see cref="Radius"/> are in text sizes (extra spacing between items, the background's padding and corner rounding); <see cref="Shadow"/> a text shadow;
/// <see cref="Bare"/> the fields shown without their label; <see cref="Accented"/> the fields in the accent colour; <see cref="Opacity"/> the background's (0 to 1); <see cref="Mark"/> whether the server's mark shows.
/// <see cref="ReservePosition"/> the reserve's line with the shot's place in parentheses, as the score sheet shows it; null (never said, the same as off) is left out of a save, and the server then keeps what it has.
/// The lists and ranges repeat the server's <c>HarvestCardSettings</c>; a test keeps them equal.</summary>
public sealed record HarvestCardSettings(IReadOnlyList<string> Fields, string Place, double X, double Y, string Layout, CardColors Colors, double Opacity, double Size, double Gap, double Pad, double Radius, bool Shadow,
    IReadOnlyList<string> Bare, IReadOnlyList<string> Accented, bool Mark,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? ReservePosition = null)
{
    public static readonly string[] FieldKeys = ["species", "score", "weapon", "distance", "organs", "shooter", "reserve", "date", "weight"];
    public static readonly string[] Places = ["free", "band"];
    public static readonly string[] Layouts = ["column", "lines", "line"];
    public const double SizeMin = 0.01, SizeMax = 0.05, GapMax = 3, PadMax = 3, RadiusMax = 2;

    /// <summary>The editor's quick starts: the four corners (a free card at an extreme of the picture) and the two bands, as the place, X, Y and the layout they set.</summary>
    public static readonly IReadOnlyDictionary<string, (string Place, double X, double Y, string Layout)> Presets = new Dictionary<string, (string, double, double, string)>
    {
        ["bottom-left"] = ("free", 0, 1, "column"), ["bottom-right"] = ("free", 1, 1, "column"), ["top-left"] = ("free", 0, 0, "column"), ["top-right"] = ("free", 1, 0, "column"),
        ["top-band"] = ("band", 0, 0, "line"), ["bottom-band"] = ("band", 0, 1, "line"),
    };

    /// <summary>The quick start this card is at (a band at the top or the bottom whatever its layout), or null (a card placed by hand).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Preset => Presets.FirstOrDefault(p => p.Value.Place == Place && p.Value.Y == Y && (Place == "band" || p.Value.X == X && p.Value.Layout == Layout)).Key;

    /// <summary>The card of an account that chose none (#1994): one line across the top of the picture with the species, score, weapon, distance and date, small, on a dark translucent background with white text and the mark on, so that it hides none of a trophy shot's animal (the animal and the hunter stand in the middle, the sky and the trees are at the top). On a sample of 134 trophy shots it left the animal clear in every one; the old default (all but the weight, in a corner, bottom left) covered it in four of five. A card a player saved is not touched. White on black at this opacity keeps 4.5:1 even over a white picture.</summary>
    public static readonly HarvestCardSettings Default = new(["species", "score", "weapon", "distance", "date"], "band", 0, 0, "line", new("#000000", "#ffffff", "#ffd24a"), 0.7, 0.014, 0, 0.6, 0.5, false, [], ["species"], true);
}
