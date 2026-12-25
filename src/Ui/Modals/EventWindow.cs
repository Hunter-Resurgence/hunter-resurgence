using Resurgence.Services;

namespace Resurgence.Ui.Modals;

/// <summary>What the event window works out from the panel's data (<see cref="EventModal"/>, docs/launcher.md#seasonal-events).</summary>
public static class EventWindow
{
    /// <summary>The community bar in percent, for the columns under it (one equal column each): each level reached is one equal share of the bar, plus the part of the next share the community's count between the last level and the next one makes.</summary>
    public static double Fill(IEnumerable<(int Min, bool Reached)> levels, int community)
    {
        var all = levels.ToArray();
        var reached = all.Count(t => t.Reached);
        if (reached == all.Length) return 100;
        var share = 100.0 / all.Length;
        var from = reached > 0 ? all[reached - 1].Min : 0;
        return reached * share + share * Math.Clamp((double)(community - from) / (all[reached].Min - from), 0, 1);
    }

    /// <summary>A share in percent as text ("60", "33.3"): the number the cards show before " %".</summary>
    public static string Percent(double percent) => percent.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>The cards of the animals view: the variants of one species (no coats of their own) share a card, an animal with coats has its own. In the order of the list.</summary>
    public static IReadOnlyList<IReadOnlyList<EventAnimal>> Cards(IEnumerable<EventAnimal> animals) =>
        [.. animals.GroupBy(a => a.Coats is { Length: > 0 } ? a.Key : "species " + a.Species).Select(g => g.ToList())];

    /// <summary>The ordinal form of a place in a language, the suffix of the <c>Events.Ordinal.*</c> texts: English has "st", "nd", "rd", "th", French and Swedish a form of their own for the first places, the others one.</summary>
    public static string OrdinalForm(string language, int n) => language switch
    {
        "en" => (n % 10, n % 100) switch
        {
            (1, not 11) => "One",
            (2, not 12) => "Two",
            (3, not 13) => "Few",
            _ => "Other",
        },
        "fr" => n == 1 ? "One" : "Other",
        "sv" => n % 10 is 1 or 2 && n % 100 is not (11 or 12) ? "One" : "Other",
        _ => "Other",
    };

    /// <summary>How many groups of <paramref name="size"/> hold <paramref name="count"/> objectives.</summary>
    public static int Groups(int count, int size) => (count + size - 1) / size;

    /// <summary>The tab a key moves to from <paramref name="tab"/> of <paramref name="count"/> (the arrows go round, Home and End to the ends); null for any other key.</summary>
    public static int? TabAfter(string key, int tab, int count) => key switch
    {
        "ArrowRight" => (tab + 1) % count,
        "ArrowLeft" => (tab + count - 1) % count,
        "Home" => 0,
        "End" => count - 1,
        _ => null,
    };
}
