namespace Resurgence.Services;

/// <summary>A store item some objective needs. <paramref name="Kind"/> is weapon, ammo or sight; <paramref name="Ems"/> and <paramref name="Gms"/> are today's store prices; <paramref name="Unlimited"/> is an ammunition
/// every player has (the server's unlimited ammunition). <paramref name="Name"/> and <paramref name="Variant"/> are in the player's language; <paramref name="Group"/> is the English name, the same in every language
/// (null: <paramref name="Name"/>), which the finishes and variants of one item are grouped by.</summary>
public sealed record NeedItem(int Id, string Name, string Variant, string Kind, long Ems, long Gms, bool Buyable, bool Unlimited, string? Group = null)
{
    public string GroupKey => Group ?? Name;
}

/// <summary>One need of an objective: the player needs one of <paramref name="Ids"/> (a weapon's finishes, an ammunition's variants).</summary>
public sealed record Need(string Kind, IReadOnlyList<int> Ids);

/// <summary>An animal's name in an objective's title: <paramref name="Length"/> characters from <paramref name="At"/>, of the animal <paramref name="Species"/> (<see cref="AnimalStats.Id"/>).</summary>
public sealed record AnimalMention(int At, int Length, int Species);

/// <summary>An animal's card: the lowest and highest score of its trophy-rating range and the score the server suggests as worth a taxidermy.</summary>
public sealed record AnimalStats(int Id, string Name, double Min, double Max, double Taxidermy);

/// <param name="Reserves">The reserves the objective's rule ties the hunt to; empty when it can be done anywhere.</param>
/// <param name="Species">The English name of the animal it names, null for none.</param>
/// <param name="Animals">The animals its title names, in the title's order, for their cards; null when it names none the server has figures for.</param>
/// <param name="Unnamed">The animals its rule asks for that <paramref name="Animals"/> does not mark in the title (the language changes the name's ending, or the title does not name it), for cards after the title; null when there are none.</param>
public sealed record NeedObjective(int Id, string Title, IReadOnlyList<Need> Needs, IReadOnlyList<string>? Reserves = null, string? Species = null, IReadOnlyList<AnimalMention>? Animals = null, IReadOnlyList<int>? Unnamed = null);

/// <summary>A regular mission, or a running event's own, then with <paramref name="Until"/>, the event's end; <paramref name="Gms"/> and <paramref name="Ems"/> are what it pays, <paramref name="Reserves"/> the names of the reserves it lists, <paramref name="Objectives"/> all its objectives (the needs empty for one that names no item); <paramref name="Solo"/>: it counts in solo hunts only.</summary>
public sealed record NeedMission(int Id, string Title, long Gms, long Ems, IReadOnlyList<string> Reserves, IReadOnlyList<NeedObjective> Objectives, DateTimeOffset? Until = null, bool Solo = false);

/// <summary>A mission pack: its missions' ids in the pack's order.</summary>
public sealed record NeedPack(int Id, string Title, IReadOnlyList<int> Missions);

/// <param name="Category">The store's sub-category key of the ammunition (rifle, handgun, shotgun, ...), <paramref name="CategoryName"/> its English title.</param>
public sealed record AmmoItem(int Id, string Name, string Variant, string Category = "", string CategoryName = "");

/// <summary>A reserve and the species it holds.</summary>
public sealed record AmmoReserve(int Id, string Name, IReadOnlyList<int> Species);

/// <summary>An animal and the ammunition (<see cref="AmmoItem.Id"/>s) the server permits on it.</summary>
public sealed record AmmoSpecies(int Id, string Name, IReadOnlyList<int> Ammo);

/// <param name="Event">The lists of the animals a running seasonal event possesses (and its creatures), null while none runs.</param>
public sealed record PermittedAmmo(IReadOnlyList<AmmoItem> Ammo, IReadOnlyList<AmmoSpecies> Species, IReadOnlyList<AmmoSpecies>? Event = null, string? EventTitle = null, IReadOnlyList<AmmoReserve>? Reserves = null);

public interface IMissionItemsService
{
    /// <summary>The items the regular missions ask for; null when the server could not be read.</summary>
    Task<MissionNeeds?> ItemsAsync();

    /// <summary>The ammunition each animal permits; null when the server could not be read.</summary>
    Task<PermittedAmmo?> AmmoAsync();
}
