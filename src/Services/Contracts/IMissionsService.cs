namespace Resurgence.Services;

/// <param name="State">active, available, completed or locked</param>
/// <param name="Solo">The mission counts in solo hunts only.</param>
/// <param name="Placed">The reserves where an animal of an open objective appears when a hunt starts; null or empty for a mission with none, or one that is not active.</param>
public sealed record Mission(int Id, string Name, string State, string Description, IReadOnlyList<MissionObjective> Objectives, string Reward, string Reserve, string Species, string Weapon, IReadOnlyList<string>? Needs = null, IReadOnlyList<string>? Placed = null, bool Solo = false);

/// <param name="Weapons">The weapons that count for an objective that names one, one name per weapon (finishes grouped under it); null or empty for an objective that names none.</param>
public sealed record MissionObjective(string Title, bool Done, IReadOnlyList<string>? Weapons = null, ObjectiveCount? Progress = null);

/// <summary>How far an open objective that is counted is: <c>Count</c> of <c>Target</c> ("3 of 5"), 0 up to one short of the target (the server's <c>objective_counts</c>).</summary>
// A count of 0 is shown (0 of 5): the player sees that the objective is counted, and that the count starts over after a new hunt or a time limit.
public sealed record ObjectiveCount(int Count, int Target);

/// <param name="Missions">The missions of the pack, shown when its row is opened.</param>
public sealed record MissionPack(int Id, string Name, int Done, int Total, bool Favourite, string Description, IReadOnlyList<Mission> Missions);

/// <param name="DoneUnpacked">The completed missions that are in no pack (an event's own): the Mission items page counts them as done.</param>
public sealed record RegularMissions(IReadOnlyList<Mission> Missions, IReadOnlyList<MissionPack> Packs, int Completed, int Total, int PacksDone, int PacksTotal, bool Auto, bool OnlyFavourite, bool HideCompletedFavourite, IReadOnlyList<Mission>? DoneUnpacked = null);

/// <param name="Number">The streak day (Day 9), not the place in the seven-day calendar.</param>
/// <param name="Protected">The streak's protection carried this day over: it was missed, pays nothing and is not counted.</param>
public sealed record DailyDay(int Number, int Stars, int Gms, bool Protected = false);

/// <param name="Frozen">The streak is broken: the mission is inactive until the player activates it.</param>
/// <param name="Done">Every objective of the day is finished.</param>
/// <param name="Species">The species define of the mission (RUSA_DEER); null when it names none: no picture.</param>
/// <param name="Female">The mission's gender picks the female picture of the species.</param>
/// <param name="Giver">The alias of the character who gives the mission, in lower case (vera_herzschlag); null when it has none: no portrait.</param>
/// <param name="ObjectiveCounts">One entry per objective, null for one that counts nothing; null as a whole when no open objective of the mission is counted.</param>
public sealed record DailyMission(string Title, string Description, IReadOnlyList<string> Objectives, string Reserve, IReadOnlyList<string> Rewards, bool Frozen, bool Done = false, string? Species = null, bool Female = false, string? Giver = null, IReadOnlyList<bool>? ObjectivesDone = null, IReadOnlyList<ObjectiveCount?>? ObjectiveCounts = null);

/// <summary>The item that continues a broken streak and how many of it the player owns.</summary>
public sealed record ResumeItem(int Id, string Name, int Owned);

/// <param name="Today">The streak day of today: the <see cref="DailyDay.Number"/> of one of the seven days.</param>
/// <param name="Missions">The mission of each day, in the order of <paramref name="Days"/>.</param>
/// <param name="EndsIn">Seconds until the day ends; the page is read again at 0.</param>
/// <param name="Resume">Null when the player has no resume item to offer (the frozen streak then shows only ACTIVATE).</param>
/// <param name="Broken">The frozen streak was broken (a new player's was never started): the page says so.</param>
/// <param name="ProtectionFrom">The date the streak's protection is ready again; null while it is ready.</param>
public sealed record DailyCalendar(int Today, IReadOnlyList<DailyDay> Days, IReadOnlyList<DailyMission> Missions, int EndsIn, ResumeItem? Resume, bool Broken = true, DateOnly? ProtectionFrom = null)
{
    /// <summary>The mission of the day numbered <see cref="Today"/>; null when the calendar has none.</summary>
    public DailyMission? TodayMission
    {
        get
        {
            for (var i = 0; i < Days.Count && i < Missions.Count; i++)
                if (Days[i].Number == Today) return Missions[i];
            return null;
        }
    }
}

public interface IMissionsService
{
    Task<IReadOnlyList<Mission>> ActiveAsync();
    Task<DailyCalendar> DailyAsync();
    Task<RegularMissions> RegularAsync();
    /// <summary>Activates the mission, every available mission (id 0), or the frozen daily streak (id -1). Fake in the mock.</summary>
    Task<Result> ActivateAsync(int id);
    Task<Result> SetFavouriteAsync(int pack, bool favourite);
    /// <param name="setting">auto or onlyfavourite</param>
    Task<Result> SetAutomaticAsync(string setting, bool on);
    Task<Result> SetHideCompletedFavouriteAsync(bool hide);
    /// <summary>Uses the resume item to continue the broken streak; fails when the player owns none.</summary>
    Task<Result> ResumeStreakAsync();
}
