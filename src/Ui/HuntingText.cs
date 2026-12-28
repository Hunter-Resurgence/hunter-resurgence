using System.Globalization;
using Microsoft.Extensions.Localization;

namespace Resurgence.Ui;

/// <summary>The words of the hunting statistics that more than one of its parts says.</summary>
public static class HuntingText
{
    /// <summary>Why a change has no difference yet, or none at all.</summary>
    public static string Why(IStringLocalizer l, HuntingMeasure m) =>
        m.Left > 0 ? m.Left == 1 ? l["Hs.Early1"] : l["Hs.Early", m.Left]
        : m.Had < HuntingFigures.Week ? m.Had == 1 ? l["Hs.OnlyBefore1"] : l["Hs.OnlyBefore", m.Had]
        : l["Hs.NotKnownDays"];

    /// <summary>"25 Nov", in the page's language.</summary>
    public static string ShortDay(DateOnly d) => d.ToString("d MMM", CultureInfo.CurrentUICulture);

    /// <summary>"Thursday, 3 December", in the page's language.</summary>
    public static string LongDay(DateOnly d) => d.ToString("dddd, d MMMM", CultureInfo.CurrentUICulture);

    /// <summary>A note written after a date in the same line: ", " and the note, its first letter lower-case.</summary>
    public static string After(string note) => ", " + char.ToLower(note[0], CultureInfo.CurrentUICulture) + note[1..];
}
