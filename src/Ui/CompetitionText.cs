using Microsoft.Extensions.Localization;
using Resurgence.Services;

namespace Resurgence.Ui;

/// <summary>A server competition's rule in the player's words (<see cref="CompetitionRule"/>): "Smallest score", "Closest kill", "Only bows. No crossbows."</summary>
public static class CompetitionText
{
    /// <summary>What counts and which end wins: "Highest score", "Closest kill"; a sum adds how many harvests.</summary>
    public static string Scoring(this IStringLocalizer l, CompetitionRule r) =>
        l["Comp.Scoring." + (r.Metric is "weight" or "distance" ? r.Metric : "score") + (r.Lowest ? ".lowest" : ".highest")] + (r.Best > 1 ? " " + l["Comp.Sum", r.Best] : "");

    /// <summary>"Only bows. No crossbows."; a weapon category has its words, an item keeps its name.</summary>
    public static string Weapons(this IStringLocalizer l, CompetitionRule r)
    {
        string List(IEnumerable<string> w) => string.Join(", ", w.Select(x => l["Comp.Weapon." + x] is { ResourceNotFound: false } s ? s.Value : x));
        if (r is { WeaponsOnly.Count: 0, WeaponsNot.Count: 0 }) return l["Comp.WeaponsAny"];
        return string.Join(" ", new[] { r.WeaponsOnly.Count > 0 ? l["Comp.WeaponsOnly", List(r.WeaponsOnly)].Value : null, r.WeaponsNot.Count > 0 ? l["Comp.WeaponsNot", List(r.WeaponsNot)].Value : null }.OfType<string>());
    }

    /// <summary>The names of a rule's reserves or coats, "Any" for none.</summary>
    public static string AnyOf(this IStringLocalizer l, IReadOnlyList<RuleItem> items) => items.Count == 0 ? l["Comp.Any"] : string.Join(", ", items.Select(i => i.Name));

    public static string Gender(this IStringLocalizer l, string gender) => l[gender == "female" ? "Comp.Female" : "Comp.Male"];

    /// <summary>The heading of the result column.</summary>
    public static string ResultHeader(this IStringLocalizer l, CompetitionRule? r) => l[r is { Lowest: true } ? "Comp.ResultLowest" : "Comp.Result"];
}
