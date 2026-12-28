using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using Resurgence.Services;

namespace Resurgence.Ui;

/// <summary>One line of a harvest card: its field's <paramref name="Key"/> (<see cref="HarvestCardSettings.FieldKeys"/>), its <paramref name="Label"/> and its <paramref name="Value"/>, in the viewer's language and units.</summary>
public sealed record CardLine(string Key, string Label, string Value);

/// <summary>What the harvest card says (#1961): the fields the player chose, in their order, from the kill's score sheet. A field the kill has no value for is left out.</summary>
public static partial class HarvestCardLines
{
    /// <summary>The server's mark, the last line of a card whose player left it on.</summary>
    public const string Mark = "Hunter Resurgence";

    [GeneratedRegex(@"\s*\([^()]*\)\s*$")]
    private static partial Regex Coordinates();

    // a sheet with no position ends in an empty pair: it names the reserve alone, the position asked for or not
    [GeneratedRegex(@"\s*\(\s*,\s*\)\s*$")]
    private static partial Regex NoCoordinates();

    /// <summary>The name of a field in the viewer's language: the card's label and the editor's row.</summary>
    public static string Label(IStringLocalizer l, string key) => key switch
    {
        "species" => l["Stat.Species"],
        "score" => Bare(l["Sheet.trophy_score"]),
        "weapon" => l["Stat.Weapon"],
        "distance" => l["Card.Distance"],
        "organs" => l["Card.Organs"],
        "shooter" => Bare(l["Sheet.score_hunter"]),
        "reserve" => l["Stat.Reserve"],
        "date" => Bare(l["Sheet.score_harvest_time"]),
        _ => l["Stat.Weight"],
    };

    static string N(double v) => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    // the sheet's labels end in a colon ("Trophy score:", "Hunter :" in French)
    static string Bare(string label) => label.TrimEnd(':', '\uFF1A', ' ', '\u00A0');

    /// <summary>The lines of <paramref name="card"/> for the kill of <paramref name="sheet"/>, owned by <paramref name="owner"/> (the kill's hunter, also when another player took the picture): the species with its gender, the score,
    /// the weapon and its ammunition, the distance and the weight in the viewer's units, the organs hit (the body part is left out: hunts with older launchers report it as unknown in most non-English games), the reserve (with the shot's place as the score sheet shows it, if the card asks for it) and the day in the viewer's zone and date format.</summary>
    // No medal line: the score sheet, the card's only source, carries no medal.
    public static List<CardLine> Lines(IStringLocalizer l, ScoreSheet sheet, string owner, HarvestCardSettings card, bool imperial, TimeZoneInfo? zone, string? dateFormat)
    {
        string? Value(string key) => key switch
        {
            "species" => l.Term(sheet.Species) + (sheet.Gender == "male" ? " (M)" : sheet.Gender == "female" ? " (F)" : ""),
            "score" => sheet.HasScore ? Fmt.Score(sheet.Score) : null,
            "weapon" => sheet.Weapon.Length == 0 ? null : sheet.Ammo.Length == 0 ? sheet.Weapon : $"{sheet.Weapon} / {sheet.Ammo}",
            "distance" => sheet.DistanceM > 0 ? imperial ? $"{N(sheet.DistanceM * Fmt.Yards)} yd" : $"{N(sheet.DistanceM)} m" : null,
            "organs" => Organs(l, sheet),
            "shooter" => owner,
            "reserve" => (card.ReservePosition == true ? NoCoordinates() : Coordinates()).Replace(sheet.ShotLocation, ""),
            "date" => sheet.When > DateTime.UnixEpoch ? Fmt.Date(Fmt.Local(sheet.When, zone), dateFormat) : null,
            _ => sheet.WeightKg > 0 ? imperial ? $"{N(sheet.WeightKg * Fmt.Pounds)} lbs" : $"{N(sheet.WeightKg)} kg" : null,
        };
        return [.. card.Fields.Select(k => new CardLine(k, Label(l, k), Value(k) ?? "")).Where(x => x.Value.Length > 0)];
    }

    /// <summary>The organs any hit crossed, by the texts of the sheet's keys; a key this build has no text for is left out.</summary>
    static string Organs(IStringLocalizer l, ScoreSheet sheet) => string.Join(", ", (sheet.ShotRows ?? []).SelectMany(r => r.OrganKeys ?? []).Distinct()
        .Select(k => l["Sheet." + k]).Where(t => !t.ResourceNotFound).Select(t => t.Value));
}
