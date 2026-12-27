namespace Resurgence.Services;

// The hunting statistics over time (`GET /stats/hunting/daily`, `/now` and `/more`). Days are UTC dates. gm$ figures are "base" (at the reward's base, comparable from one period to another) or "paid" (a bonus included).
// A figure built from fewer than 5 different hunters is never sent: it is null (or, where noted, 0 and listed as hidden).

/// <summary>One UTC day. <paramref name="Hidden"/>: fewer than 5 hunters, every figure is null. <paramref name="Partial"/>: today, which is not over. <paramref name="Base"/> and <paramref name="Paid"/> are the day's harvest gm$,
/// so an average over several days is weighted: the sum of the gm$ over the sum of the hours. The medians are those of the hunters' own gm$ per hour.</summary>
public sealed record HuntingDay(DateOnly Day, bool Hidden, bool Partial, double? Hours = null, int? Hunters = null, int? Hunts = null, int? Harvests = null,
    double? BasePerHour = null, double? PaidPerHour = null, double? BasePerHarvest = null, double? PaidPerHarvest = null,
    double? MedianBasePerHour = null, double? MedianPaidPerHour = null, double? HarvestsPerHour = null, double? Base = null, double? Paid = null);

/// <summary>Something that changed what a hunt pays. <paramref name="Kind"/>: `payout`, `behaviour`, `missions`, `store` or `other` (the operator's, <paramref name="Title"/> is his text in the reader's language, else in English), or `bonus` and `sale`
/// (from the server's settings), which run from <paramref name="At"/> to <paramref name="End"/>. <paramref name="Id"/> stays the same when other markers are added; null for a bonus period or a sale.</summary>
public sealed record HuntingMarker(DateTimeOffset At, DateTimeOffset? End, string Kind, string Title, double? Multiplier = null, int? Species = null, int? Reserve = null, int? Issue = null, long? Id = null);

/// <summary>One entry per date of <paramref name="From"/> to <paramref name="To"/>, oldest first; <paramref name="Since"/> is the first day that counts.</summary>
public sealed record HuntingDaily(DateOnly From, DateOnly To, DateOnly Since, IReadOnlyList<HuntingDay> Days, IReadOnlyList<HuntingMarker> Markers);

/// <summary>A reserve, a species or the whole server (<paramref name="Id"/> 0, no name): base gm$ per hour over the last 7 full days, <paramref name="Before"/> the 7 days before those, and <paramref name="Line"/> one value per day of
/// the last 30 full days (null: a hidden day). <paramref name="Hidden"/>: the last 7 days have fewer than 5 hunters. <paramref name="Since"/>: a species' figures since the server opened; null on other rows and under the floor.</summary>
public sealed record HuntingNowRow(int Id, string Name, bool Hidden, double? BasePerHour, double? Before, IReadOnlyList<double?> Line, HuntingTotal? Since = null);

/// <summary>A species since the server opened, over the same hours as its days (those of the days a hunter harvested it): base gm$ per hour and per harvest, harvests per hour, hours and hunters.</summary>
public sealed record HuntingTotal(double? BasePerHour, double? BasePerHarvest, double? HarvestsPerHour, double Hours, int Hunters);

/// <summary>A species in a reserve over the last 7 full days.</summary>
public sealed record HuntingPair(int Species, int Reserve, double BasePerHour);

/// <summary><paramref name="From"/> to <paramref name="To"/>: the last 7 full days. A row for every reserve and species with hunts or a marker, so ids resolve to names; a pair only when it has 5 hunters.</summary>
public sealed record HuntingNow(DateOnly From, DateOnly To, HuntingNowRow Server, IReadOnlyList<HuntingNowRow> Reserves, IReadOnlyList<HuntingNowRow> Species, IReadOnlyList<HuntingPair> Pairs);

/// <summary>A species' percentage (0 to 100) of the harvests of each of the last 30 days, today last; null: a hidden day.</summary>
public sealed record SpeciesShare(int Species, IReadOnlyList<double?> Share);

/// <summary>The rare fur coats and the top-score trophies of a species harvested in the week that starts on <paramref name="Monday"/>. <paramref name="Partial"/>: the week is not over.</summary>
public sealed record RareWeek(DateOnly Monday, int Species, int Furs, int Trophies, bool Partial);

/// <summary>The hunters of a day who hunted here for the first time and those who had hunted before; both null on a day with fewer than 5 hunters.</summary>
public sealed record HunterDay(DateOnly Day, int? New, int? Returning, bool Partial);

/// <summary><paramref name="HoursByWeekHour"/>: 168 hour-of-week cells of hours hunted (UTC, Monday 00:00 first) over the last 28 full days; a cell with fewer than 5 hunters is 0 and listed in <paramref name="HiddenWeekHours"/>.</summary>
public sealed record HuntingMore(IReadOnlyList<double> HoursByWeekHour, IReadOnlyList<int> HiddenWeekHours, IReadOnlyList<SpeciesShare> Shares, IReadOnlyList<RareWeek> Rare, IReadOnlyList<HunterDay> Hunters);
