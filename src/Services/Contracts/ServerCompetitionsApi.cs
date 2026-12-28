using System.Text.Json.Serialization;

namespace Resurgence.Services;

/// <summary>The community server's competitions (docs/server.md#competitions), signed-in, never cached. Times are unix seconds, values are score as is, kilograms and metres.</summary>
public static class ServerCompetitionsApi
{
    /// <summary>GET with the cookie: 200 <see cref="ServerCompetitionList"/>, the newest start first.</summary>
    public const string List = "/account/competitions";

    /// <summary>GET with the cookie: 200 <see cref="ServerCompetition"/> with its page of rows (20 a page), or 404 (<c>no_competition</c>).</summary>
    public static string One(long id, int page) => $"{List}/{id}?page={page}";
}

public sealed record ServerCompetitionList(ServerCompetition[]? Competitions);

/// <param name="Until">Excluded.</param>
/// <param name="State"><c>upcoming</c>, <c>running</c> or <c>ended</c>.</param>
/// <param name="Own">Null when the player is not ranked.</param>
/// <param name="Rows">Only in <see cref="ServerCompetitionsApi.One"/>, with <paramref name="Page"/>, <paramref name="Pages"/> and <paramref name="Total"/>.</param>
public sealed record ServerCompetition(long Id, string Name, long From, long Until, string State, ServerCompetitionRule Rule, ServerCompetitionPrize[]? Prizes, ServerCompetitionOwn? Own,
    int Page = 1, int Pages = 1, int Total = 0, ServerCompetitionRow[]? Rows = null, double? Podium = null);

/// <param name="Coats">Empty: any coat; the same for <paramref name="Reserves"/>. <paramref name="Gender"/> is <c>male</c>, <c>female</c> or null.</param>
/// <param name="Metric"><c>score</c>, <c>weight</c> or <c>distance</c>; <paramref name="Order"/> is <c>highest</c> or <c>lowest</c>.</param>
public sealed record ServerCompetitionRule(long Species, [property: JsonPropertyName("client_species")] long? ClientSpecies, [property: JsonPropertyName("species_name")] string? SpeciesName, ServerNamed[]? Coats, string? Gender, ServerNamed[]? Reserves,
    ServerCompetitionWeapons? Weapons, string Metric, string? Order, ServerCompetitionPick? Pick);

public sealed record ServerNamed(long Id, string Name);

/// <summary>Both empty: any weapon.</summary>
public sealed record ServerCompetitionWeapons(ServerCompetitionWeapon[]? Include, ServerCompetitionWeapon[]? Exclude);

/// <summary>A <c>Category</c> (bow, crossbow, rifle, shotgun, handgun, muzzleloader) or one item with its <c>Id</c> and <c>Name</c>.</summary>
public sealed record ServerCompetitionWeapon(string? Category, long? Id, string? Name);

/// <summary><c>{"best": 1}</c> or <c>{"sum": N}</c>.</summary>
public sealed record ServerCompetitionPick(int? Best, int? Sum);

/// <param name="Trophy">The place trophy's picture slot, null for none.</param>
public sealed record ServerCompetitionPrize(int Place, long Em, long Gm, string? Trophy);

public sealed record ServerCompetitionOwn(int Rank, double Value, int Row = 0);

public sealed record ServerCompetitionRow(int Rank, string Handle, string? Avatar, double Value, long Kill, long Ts);

/// <summary>A competition of the event panel's <c>competitions</c>: <c>Top</c> is up to three rows of a running one, empty for an upcoming one.</summary>
public sealed record ServerEventCompetition(long Id, string Name, string State, long From, long Until, string Metric, string? Order, ServerCompetitionOwn? Own, ServerEventTop[]? Top, ServerCompetitionPrize[]? Prizes = null, string? Animal = null, double? Podium = null);

public sealed record ServerEventTop(int Rank, string Handle, string? Avatar, double Value);
