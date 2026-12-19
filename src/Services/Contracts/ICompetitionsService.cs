namespace Resurgence.Services;

public sealed record Species(int Id, string Name, int Competitions);

/// <param name="Icon">board (score) or weight, the two little pictures of the lists.</param>
/// <param name="Joinable">False shows "Can't join".</param>
/// <param name="Enrolled">The player has activated it: the lists show Deactivate instead of Activate.</param>
/// <param name="Rule">Set for the server's competitions (<see cref="ICompetitionsService.Automatic"/>), which have no sign-up, players count or attempts.</param>
/// <param name="Own">The player's place; null when not ranked, and for the mock's.</param>
/// <param name="OpenEntry">Every harvest that fits the rules counts by itself, with no limit on entries. True for every server competition today (the server has no entry limit); a competition with limited entries will need its own opt-in and set this false.</param>
/// <remarks>Finished competitions of the mock have no dates and no status.</remarks>
public sealed record Competition(long Id, string Name, string Icon, IReadOnlyList<string> Tags, string Description, string? Requirements, int Players, DateTime? Start, DateTime? End, string? Status, bool Joinable, bool Enrolled = false,
    CompetitionRule? Rule = null, Standing? Own = null, bool OpenEntry = true);

/// <summary>A place on a board and its value with the unit (<see cref="CompetitionValue.Format"/>).</summary>
public sealed record Standing(int Rank, string Value);

/// <summary>What a server competition counts. Empty lists mean any; names are English (the pages show the species' and the weapon categories' own terms).</summary>
/// <param name="ClientSpecies">Set: only a harvest of that variant of the species counts (an event's, not the base species).</param>
/// <param name="Metric">score, weight or distance.</param>
/// <param name="Lowest">The lowest value wins (the closest kill, the smallest score).</param>
/// <param name="Best">How many of a hunter's best harvests are added up: 1 is the best one.</param>
public sealed record CompetitionRule(long Species, long? ClientSpecies, string SpeciesName, IReadOnlyList<RuleItem> Coats, string? Gender, IReadOnlyList<RuleItem> Reserves, IReadOnlyList<string> WeaponsOnly, IReadOnlyList<string> WeaponsNot,
    string Metric, bool Lowest, int Best);

/// <summary>A coat or a reserve of a rule: the server's id and its English name.</summary>
public sealed record RuleItem(long Id, string Name);

/// <summary>How a board's values are shown: metric units, trimmed: a score to 2 decimals without trailing zeros, a weight to 1 decimal, a distance in whole metres (1 decimal under 10 m).</summary>
public static class CompetitionValue
{
    public static string Format(string metric, double v) => metric switch
    {
        "weight" => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " kg",
        "distance" => v.ToString(Math.Abs(v) < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " m",
        _ => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>The value with the decimals the server sent, for the times when <see cref="Format"/> would show two different values alike.</summary>
    public static string Exact(string metric, double v)
    {
        var n = v.ToString(metric == "score" ? "0.####" : "0.###", System.Globalization.CultureInfo.InvariantCulture);
        return metric switch { "weight" => n + " kg", "distance" => n + " m", _ => n };
    }

    /// <summary>Formats the values that are on screen together: <see cref="Format"/> unless it would show two different values alike, then <see cref="Exact"/>.</summary>
    public static Func<double, string> Formatter(string metric, IEnumerable<double> shown)
    {
        var alike = shown.Distinct().GroupBy(v => Format(metric, v)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return v => Format(metric, v) is var text && alike.Contains(text) ? Exact(metric, v) : text;
    }
}

/// <summary>A competition the player has activated.</summary>
public sealed record Enrolled(Competition Competition, int Used, int Max, int? Position);

/// <summary>What a place wins: em$ and gm$ amounts (0 for none) and a trophy, with its picture slot when the server names one. <paramref name="Place"/> is the server's (1 to 3), 0 when the list's order is the place.</summary>
public sealed record Prize(long Ems, long Gms, bool Trophy, string? Image = null, int Place = 0);

/// <remarks>How long it is to the start or the end follows from the dates of <see cref="Competition"/>.</remarks>
public sealed record CompetitionDetails(Competition Competition, bool Active, string Tagline, int? Position, string ScoreToBeat, int Used, int Max,
    IReadOnlyList<Prize> Prizes, string Species, string Reserves, string Description, string Weapons, string Scoring, string Special, string Gamemode);

/// <param name="Kill">The harvest's id (its sheet), 0 for none.</param>
public sealed record Participant(int Position, string Handle, string Result, string Avatar = Avatars.Default, long Kill = 0, DateTimeOffset? When = null);

/// <param name="Runs">Day of the month and competition id of each earlier run.</param>
public sealed record HistoryMonth(int Year, string Month, IReadOnlyList<(int Day, long Id)> Runs);

/// <summary>Competitions and the community league; a league competition has the same details, leaderboard, activate and leave calls under its own id.</summary>
public interface ICompetitionsService
{
    /// <summary>The hunters enter by themselves (the server's competitions): no sign-up, attempts, history or league, so the pages leave those out.</summary>
    bool Automatic => false;
    /// <summary>Rows of a competition's leaderboard page.</summary>
    const int ParticipantsPageSize = 20;
    /// <summary>Id of the synthetic species of the filter for competitions with more than one species.</summary>
    const int Multispecies = 100;

    Task<IReadOnlyList<Enrolled>> EnrolledAsync();
    Task<IReadOnlyList<Species>> SpeciesAsync();
    /// <param name="species">Only the competitions of this species; null for all.</param>
    Task<IReadOnlyList<Competition>> UpcomingAsync(int? species);
    Task<Page<Competition>> PreviousAsync(int page);
    Task<CompetitionDetails?> DetailsAsync(long id);
    Task<Page<Participant>> ParticipantsAsync(long id, int page);
    Task<IReadOnlyList<HistoryMonth>> HistoryAsync(long id);
    /// <summary>Activates (join) or deactivates (leave) the competition. Fake in the mock.</summary>
    Task<Result> JoinAsync(long id);
    Task<Result> LeaveAsync(long id);
    Task<IReadOnlyList<Competition>> LeagueAsync();
    Task<IReadOnlyList<Enrolled>> LeagueEnrolledAsync();
    /// <summary>The best players of the league for the month (or for the whole season).</summary>
    Task<IReadOnlyList<Ranked>> LeagueBoardAsync(bool season);
}
