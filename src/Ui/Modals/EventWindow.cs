using System.Text.RegularExpressions;
using Resurgence.Services;

namespace Resurgence.Ui.Modals;

/// <summary>What the event window works out from the panel's data (<see cref="EventModal"/>, docs/launcher.md#seasonal-events).</summary>
public static partial class EventWindow
{
    /// <summary>The community bar in percent, for the tiles above it (one equal column each): each level reached is one equal share of the bar, plus the part of the next share the community's count between the last level and the next one makes.</summary>
    public static double Fill(IEnumerable<(int Min, bool Reached)> levels, int community)
    {
        var all = levels.ToArray();
        var reached = all.Count(t => t.Reached);
        if (reached == all.Length) return 100;
        var share = 100.0 / all.Length;
        var from = reached > 0 ? all[reached - 1].Min : 0;
        return reached * share + share * Math.Clamp((double)(community - from) / (all[reached].Min - from), 0, 1);
    }

    /// <summary>The player's own count against the number that qualifies him, in percent: never 0 (an empty bar reads as broken), never above 100.</summary>
    public static int Own(int own, int qualify) => Math.Clamp((int)Math.Round(100.0 * own / Math.Max(qualify, 1), MidpointRounding.AwayFromZero), 1, 100);

    /// <summary>The em$ the campaign pays the player now: the highest level reached, not the sum (#2026), and only once he qualifies.</summary>
    public static int RewardNow(EventCampaign c) => c.Qualified ? c.Tiers.LastOrDefault(t => t.Reached)?.Em ?? 0 : 0;

    /// <summary>"Dec 20": a day by the page's culture, without its year.</summary>
    public static string Day(DateTime d) => d.ToString("MMM d", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>A share in percent as text ("60", "33.3"): the number the cards show before " %".</summary>
    public static string Percent(double percent) => percent.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture);

    [GeneratedRegex(@"^(\d+)×")]
    private static partial Regex Count();

    /// <summary>How many items rewards <paramref name="rewards"/> give: a reward listed several times carries its count in its name ("6× First Aid Kit").</summary>
    public static int Items(IEnumerable<MissionReward> rewards) =>
        rewards.Where(r => r.Kind == "item").Sum(r => Count().Match(r.Name) is { Success: true } m ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 1);

    /// <summary>Competitions that share their window, the whole event's first and then the earliest window first; <paramref name="Whole"/> is the window of (nearly) the whole event.</summary>
    public sealed record Lane(bool Whole, DateTimeOffset From, DateTimeOffset Until, IReadOnlyList<EventCompetition> Items);

    public static IReadOnlyList<Lane> Lanes(IEnumerable<EventCompetition> competitions, DateTimeOffset start, DateTimeOffset end) =>
        [.. competitions.GroupBy(c => (c.From, c.Until))
            .Select(g => new Lane(g.Key.Until - g.Key.From >= (end - start) * .9, g.Key.From, g.Key.Until, [.. g.OrderByDescending(c => c.Running)]))
            .OrderByDescending(l => l.Whole).ThenBy(l => l.From).ThenBy(l => l.Until)];

    /// <summary>The animals that live on the same reserves, in the order of the list: one line each in the window's "where to hunt".</summary>
    public static IEnumerable<IGrouping<string, EventAnimal>> ByReserves(IEnumerable<EventAnimal> animals) =>
        animals.GroupBy(a => string.Join(",", (a.Reserves ?? []).Order()));
}
