// Temporary: #1961's settings record (HarvestCard.cs there), with its names and shape, until that branch is merged; then this file is deleted and State.CardSettingsOf reads Store.HarvestCardOf.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed record HarvestCardColors(string Bg, string Fg, string Accent);

public sealed record HarvestCardSettings(IReadOnlyList<string> Fields, string Place, HarvestCardColors Colors, double Opacity, string Size, bool Mark)
{
    public static readonly string[] FieldKeys = ["species", "score", "weapon", "distance", "organs", "shooter", "reserve", "date", "weight"];

    public static readonly HarvestCardSettings Default = new([.. FieldKeys.Where(k => k != "weight")], "bottom-left", new("#000000", "#ffffff", "#ffd24a"), 0.7, "medium", true);

    public JsonObject ToJson() => new()
    {
        ["fields"] = new JsonArray([.. Fields.Select(f => (JsonNode?)f)]), ["place"] = Place,
        ["colors"] = new JsonObject { ["bg"] = Colors.Bg, ["fg"] = Colors.Fg, ["accent"] = Colors.Accent },
        ["opacity"] = Opacity, ["size"] = Size, ["mark"] = Mark,
    };
}
