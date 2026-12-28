namespace Resurgence.Services;

/// <summary>The player's seasonal events setting and the event that runs now (docs/server.md#seasonal-events).</summary>
/// <param name="Play">The player plays seasonal events (on by default, also when unknown; always true while <paramref name="Locked"/>).</param>
/// <param name="Event">The name of the event that runs now, null for none.</param>
/// <param name="Reserves">The game's reserve numbers the event covers (the launch map's reserve id minus 1); empty: every reserve.</param>
/// <param name="Drawn">The other reserves where one of the event's animals is, a client species or a normal one with the event's coat (the server's `drawn_reserves`); null: none.</param>
/// <param name="Hours">The start hours the event offers on its reserves, the first the default; null: the event has none.</param>
/// <param name="Locked">The server does not let the player change the setting now (the event has no opt-out): the box shows ticked and cannot be changed.</param>
public sealed record SeasonalEvents(bool Play, string? Event, IReadOnlyList<int> Reserves, IReadOnlyList<int>? Hours = null, bool Locked = false, IReadOnlyList<int>? Drawn = null)
{
    /// <summary>The player sees the event's mark on the launch map's reserve <paramref name="reserve"/>: the event runs, is on it (covers it or draws one of its animals there) and the player did not opt out.</summary>
    public bool Shows(int reserve) => Covers(reserve) || Play && Event is not null && Drawn?.Contains(reserve - 1) == true;

    /// <summary>The launch map's id of the event's main map: the one reserve it covers; null for no event, or one on several reserves or on every one.</summary>
    public int? MainMap => Event is not null && Reserves.Count == 1 ? Reserves[0] + 1 : null;

    /// <summary>The names of the reserves the event is on among <paramref name="all"/> (the launch map's reserves).</summary>
    public IEnumerable<string> ReserveNames(IReadOnlyList<Reserve> all) => all.Where(r => Reserves.Contains(r.Id - 1) || Drawn?.Contains(r.Id - 1) == true).Select(r => r.Name);

    /// <summary>The start hours a hunt on the launch map's reserve <paramref name="reserve"/> picks from (the server moves any other to the first), null when the event sets none there.</summary>
    public IReadOnlyList<int>? StartHours(int reserve) => Covers(reserve) ? Hours : null;

    /// <summary>The hour of day the event fixes on the launch map's reserve <paramref name="reserve"/> (night: 1.25, on Bushrangers Run 4.7), null when it fixes none.</summary>
    public double? FixedHour(int reserve) => Covers(reserve) && Hours is null && Event == "halloween_2026" ? (reserve == 9 ? 4.7 : 1.25) : null; // ponytail: halloween_2026 is the only event; per-event hours when a second one has them

    // the event's own reserves only: its start hours and fixed time are not for a reserve that just draws an animal of it
    bool Covers(int reserve) => Play && Event is not null && (Reserves.Count == 0 || Reserves.Contains(reserve - 1));
}

/// <param name="Done">Objectives of the mission finished.</param>
/// <param name="Rewards">What the mission pays, in the order the window shows it.</param>
public sealed record EventMission(Mission Mission, int Done, IReadOnlyList<MissionReward> Rewards);

public sealed record EventItem(int Id, string Name);

/// <summary>What a place of a competition wins (em$ and gm$, 0: none); <paramref name="Trophy"/> is its trophy's picture slot, null for none.</summary>
public sealed record EventPrize(int Place, long Em, long Gm, string? Trophy);

/// <summary>A competition of the event window (<see cref="Competition"/>): a running one has the player's place and the top three, an ended one (<paramref name="Ended"/>) its final top three, an upcoming one only its start. <paramref name="Animal"/> is the key of the event's
/// animal it is about (<see cref="EventAnimal.Key"/>), null for none; <paramref name="Metric"/> and <paramref name="Order"/> are its scoring (<c>score</c>, <c>weight</c>, <c>distance</c>; <c>highest</c>, <c>lowest</c>).</summary>
public sealed record EventCompetition(long Id, string Name, bool Running, DateTimeOffset From, DateTimeOffset Until, Standing? Own, IReadOnlyList<EventTop> Top,
    IReadOnlyList<EventPrize>? Prizes = null, string? Animal = null, string Metric = "score", string Order = "highest", bool Ended = false, string? Podium = null);

/// <param name="Avatar">A picture slot or link (<see cref="Avatars.Slot"/>); <paramref name="Value"/> has its unit.</param>
public sealed record EventTop(int Rank, string Handle, string Avatar, string Value);

/// <summary>What the event window shows while an event runs for a player who plays events (<see cref="ServerAccountApi.EventPanel"/>). <paramref name="Banner"/> and <paramref name="Background"/> are picture slot
/// names; <paramref name="Campaign"/> and <paramref name="Presents"/> are null for an event without one.</summary>
public sealed record EventPanelData(string Name, string Title, DateTimeOffset Start, DateTimeOffset End, IReadOnlyList<EventMission> Missions, IReadOnlyList<EventItem> Items,
    EventCampaign? Campaign, string Banner, string Background, EventPresents? Presents = null, IReadOnlyList<EventCompetition>? Competitions = null, IReadOnlyList<EventAnimal>? Animals = null, EventDaily? Daily = null);

/// <summary>The event's daily trophy: <c>Days</c> of the event the player has completed a daily mission, of the <c>Goal</c> that give <c>Trophy</c> (a picture slot).</summary>
public sealed record EventDaily(int Days, int Goal, string Name, string Trophy);

public interface ISeasonalEventsService
{
    /// <summary>The panel of the event that runs now; null when none runs, the player opted out, or there is no answer. Never throws. The banner asks as it shows, the window asks again on the click:
    /// an answer is kept for a minute, so the window opens with it at once; <paramref name="fresh"/> asks the server again (after the player changed something in the window).</summary>
    Task<EventPanelData?> PanelAsync(bool fresh = false);

    /// <summary>Never throws: signed out or no answer is the default, no event and the player plays.</summary>
    Task<SeasonalEvents> GetAsync();

    /// <summary>Stores the setting; <see cref="Result.Error"/> is a localisation key.</summary>
    Task<Result> SetAsync(bool play);
}
