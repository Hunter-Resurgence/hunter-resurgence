namespace Resurgence.Services;

/// <summary>The three colours of a harvest card, each <c>#rrggbb</c>.</summary>
public sealed record CardColors(string Bg, string Fg, string Accent);

/// <summary>A player's harvest card (#1961), the server's <c>GET /account/harvest-card</c> as it is: <see cref="Fields"/> the shown fields in their order (keys of <see cref="FieldKeys"/>), <see cref="Place"/> one of <see cref="Places"/>,
/// <see cref="Opacity"/> the background's (0 to 1), <see cref="Size"/> one of <see cref="Sizes"/>, <see cref="Mark"/> whether the server's mark shows. The lists repeat the server's <c>HarvestCardSettings</c>; a test keeps them equal.</summary>
public sealed record HarvestCardSettings(IReadOnlyList<string> Fields, string Place, CardColors Colors, double Opacity, string Size, bool Mark)
{
    public static readonly string[] FieldKeys = ["species", "score", "weapon", "distance", "organs", "shooter", "reserve", "date", "weight"];
    public static readonly string[] Places = ["bottom-left", "bottom-right", "top-left", "top-right", "top-band", "bottom-band"];
    public static readonly string[] Sizes = ["small", "medium", "large"];

    /// <summary>The card of a player who chose none: bottom left, a dark translucent background, white text, every field but the weight, the mark on.</summary>
    public static readonly HarvestCardSettings Default = new([.. FieldKeys.Where(k => k != "weight")], "bottom-left", new("#000000", "#ffffff", "#ffd24a"), 0.7, "medium", true);
}
