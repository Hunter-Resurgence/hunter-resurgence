namespace Resurgence.Services;

/// <summary>What the community server serves under <c>/catalog/</c> on the website's host (docs/server.md): the same for everyone. The store, its items and the games need the session cookie (401 <c>signed_out</c> without one),
/// the reserves do not. The website's server calls it over <c>SERVER_URL</c>, the launcher on the public domain.</summary>
public static class ServerCatalogApi
{
    /// <summary>GET: 200 <see cref="ServerStore"/>, or 404 when the server holds no catalogue.</summary>
    public const string Store = "/catalog/store";
    /// <summary>GET: 200 <see cref="ServerLaunchCatalogue"/>, or 404 when the server holds no reserves.</summary>
    public const string Reserves = "/catalog/reserves";
    /// <summary>GET: this path and an item's id: 200 <see cref="ServerItemPage"/> of an item the store lists, or 404.</summary>
    public const string Item = "/catalog/item/";
    /// <summary>GET with the cookie and <c>?lang=</c>: 200 <see cref="ServerMissionItems"/>, or 404 when the server holds no missions.</summary>
    public const string MissionItems = "/catalog/mission-items";
    /// <summary>GET with the cookie: 200 <see cref="ServerPermittedAmmo"/>.</summary>
    public const string PermittedAmmo = "/catalog/permitted-ammo";
    /// <summary>GET: 200 the open multiplayer games, a JSON array of <see cref="ServerGame"/> (empty without one).</summary>
    public const string Games = "/catalog/games";
    /// <summary>GET with the cookie: this path is a game's <see cref="ServerGame.Id"/> and <c>/placed</c>: 200 <see cref="ServerPlaced"/>, the host's placed items, only for a player the game would let in (403 otherwise, 404 for a game that is gone).</summary>
    public static string GamePlaced(long id) => $"{Games}/{id}/placed";
    /// <summary>The header that carries the entered password of a game with one to <see cref="GamePlaced"/>, percent-encoded.</summary>
    public const string GamePassword = "X-Game-Password";
}

/// <summary>What the launcher starts a hunt from: <c>POST</c> with the cookie and <c>X-Requested-With</c> to <see cref="Launch"/> a form of <c>reserve</c> and <c>lodge</c> (a <see cref="ServerStart"/> id)
/// or <c>tent</c> (the id of a tent of <see cref="ServerAccountApi.Placed"/>), <c>time</c> (minutes) and <c>loadout</c> (an id, 0 for the last equipment), or of <c>tutorial</c>, or <c>range=1</c> alone for a range session (400 <see cref="ServerRefusal"/> with <c>hunt_running</c> or <c>the shooting range is not offered</c>): 200 <see cref="ServerLaunch"/>, 400 for a refused start, 401 when signed out.
/// A multiplayer hunt adds <c>mp=host</c> with <c>name</c>, <c>description</c>, <c>language</c> (one of the launcher's interface language codes), <c>public_game</c> (1 anyone, 0 friends only), <c>free_players</c> (1), <c>hs_min</c> and <c>hs_max</c> (only when the Hunter Score is limited),
/// <c>password</c> (only when set) and <c>max_players</c>; or <c>mp=join</c> with <c>network_id</c> (<see cref="ServerGame.Id"/>), <c>lodge</c> or <c>tent</c>, <c>loadout</c>, <c>species_content</c> (1 only when this PC's content folder holds an archive the game would find, which the launcher mounts with the species fixes where they apply; it cannot know before the start that they do: <c>/auth/species_content</c> says so after it; with it, <c>content_version</c> and <c>addons</c> as there) and <c>password</c> (only when set; no reserve, no time: the game has them).
/// A refused join is 400 <see cref="ServerRefusal"/> with <c>password</c>, <c>full</c>, <c>not_allowed</c>, <c>host_not_ready</c>, <c>host_network</c> or <c>banned</c>.</summary>
public static class ServerLaunchApi
{
    public const string Launch = "/auth/launch";
    /// <summary>After the game of a join has started with every lodge patch applied: <c>POST</c> with the cookie and <c>X-Requested-With</c> and a form of <c>session</c> (the join's token of the launch URL) and <c>ok</c> (1 or 0); 200 <c>{lodge_join}</c> (true when the report was taken: a joiner of a game whose current join the session is).</summary>
    public const string LodgeJoin = "/auth/lodge_join";
    /// <summary>From every game whose report does not say the content folder patch is off for want of a folder (applied; refused or skipped count as not applied), after hr_core's patches and before the game runs its own code (so before its first connect): <c>POST</c> with the cookie and <c>X-Requested-With</c> and a form of <c>session</c> (the start's token of the launch URL) and <c>ok</c> (1: the content folder is mounted with the three species fixes applied; 0: any of them was refused, so the game runs without the content; nothing is sent when the patch is off for want of a folder), and, with <c>ok</c> 1, what is mounted: <c>content_version</c> (the permanent content package's version, from its files on disk; left out when not known) and <c>addons</c> (comma-separated ids of the add-ons that were on when the game was started and have everything they need mounted; left out when none); 200 <c>{species_content}</c> (true when the report was taken: the session is the account's current start's). Until it says 1, the connect of that start gets no species of the content folder.</summary>
    public const string SpeciesContent = "/auth/species_content";
    /// <summary>The payload a launch names (<see cref="ServerLaunch.Payload"/>): <c>GET</c> this path plus its SHA-256 (lowercase hex) with the cookie; 200 the blob. Idempotent, so a failed fetch is retried.</summary>
    public const string Payload = "/auth/payload/";
}

/// <summary>The reply of <see cref="ServerLaunchApi.Launch"/>. <c>Seed</c> (32 hex digits), <c>LaunchId</c> (at most 63 ASCII characters) and <c>Payload</c> are sent only by a server that serves a payload; all null otherwise. <c>HostContent</c> (<c>host_content</c>, a join's reply): the host's game got the event's content; null from a server that does not say.
/// <c>DayEnd</c> (<c>day_end</c>): false when the hunt starts in a seasonal event's evening hours, so the game's end of day must not come (<see cref="GameLaunch.NoDayEnd"/>); null otherwise.
public sealed record ServerLaunch(string Url, string? Seed = null, string? LaunchId = null, ServerPayload? Payload = null, [property: System.Text.Json.Serialization.JsonPropertyName("host_content")] bool? HostContent = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("day_end")] bool? DayEnd = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("start_part_message")] bool? StartPartMessage = null);

/// <summary>The payload of a launch: its version and the SHA-256 of its blob (lowercase hex), which <see cref="ServerLaunchApi.Payload"/> serves. Neither launcher nor DLL checks <c>Version</c>: the DLL compares the version inside the signed blob with its built-in minimum.</summary>
public sealed record ServerPayload(int Version, string Sha256);

public sealed record ServerRefusal(string? Error);

/// <summary>The 403 of <see cref="ServerCatalogApi.GamePlaced"/>: <c>Why</c> is the join's reason (<c>own</c>, <c>banned</c>, <c>friends</c>, <c>hunterscore</c>, <c>starting</c>, <c>network</c>, <c>password</c>, <c>full</c>).</summary>
public sealed record ServerPlacedRefusal(string? Why);

/// <summary>A game of <see cref="ServerCatalogApi.Games"/>, in the shape of the game's own list (more fields are not read): <c>Id</c> is the network id the join takes, <c>Max</c> the game's size,
/// <c>Min</c> and <c>MaxScore</c> the Hunter Score range (null without one; a host can set any number, so they are wide), <c>Why</c> the server's reason the signed-in player cannot join
/// (<c>own</c>, <c>friends</c>, <c>hunterscore</c>, <c>starting</c>, <c>password</c>, <c>full</c>; null when nothing stops the player; missing on an older server), <c>Language</c> the host's language code (<c>fr</c>, <c>pt-BR</c>; null for none and on an older server),
/// <c>Event</c> the id of the seasonal event the game runs (the host's setting decides it for everyone in the game; null for none) and <c>EventDiffers</c> whether that differs from what the signed-in player's own hunt on that reserve gets now (false when signed out).
/// An older server sends neither of these two: no event, no difference. <c>JoinsFail</c> (<c>joins_fail</c>) is true when several players' joins of the host's games failed lately and none worked since (docs/server/multiplayer.md#joins-that-fail); false on an older server. <c>Distance</c> is how far the host is from the player, <c>short</c> (under 3,000 km), <c>medium</c> (3,000 km to under 7,000 km) or <c>long</c> (7,000 km and more); null when the server does not know (a private address, no IP database, the player's own game) and on an older server.</summary>
public sealed record ServerGame(
    long Id, string? Name, string? Handle, string? Description, bool Password,
    [property: System.Text.Json.Serialization.JsonPropertyName("hs_min")] long? Min,
    [property: System.Text.Json.Serialization.JsonPropertyName("hs_max")] long? MaxScore,
    [property: System.Text.Json.Serialization.JsonPropertyName("max_players")] long Max,
    [property: System.Text.Json.Serialization.JsonPropertyName("start_ts")] long Started,
    ServerGamePlayer[]? Clients, ServerGameReserve? Reserve, string? Why = null, string? Language = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("event")] string? Event = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("event_differs")] bool EventDiffers = false, string? Distance = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("joins_fail")] bool JoinsFail = false);

/// <param name="MapX">The player's place as percent of the reserve's map picture from the left (<c>mapX</c>), <paramref name="MapY"/> from the top; null before the host's heartbeat gave a position, and for a game the player may not join.</param>
public sealed record ServerGamePlayer(string? Handle, long Hunterscore, string? Avatar, double? MapX = null, double? MapY = null);

public sealed record ServerGameReserve(long Id);

/// <summary>The JSON of <see cref="ServerCatalogApi.Reserves"/>.</summary>
/// <param name="Range">Only while the server offers a range session (docs/server.md#range-session); null otherwise and from a server that does not know it.</param>
public sealed record ServerLaunchCatalogue(ServerReserve[] Reserves, ServerTutorial[] Tutorials, ServerRange? Range = null);

/// <param name="Reserve">The reserve of the shooting range.</param>
public sealed record ServerRange(int Reserve);

public sealed record ServerReserve(int Id, string Name, ServerStart[] Starts);

/// <param name="Kind">lodge, campsite, tower or interest.</param>
/// <param name="X">Percent of the reserve's map picture, from the left (two decimals).</param>
/// <param name="Y">Percent of the reserve's map picture, from the top (two decimals).</param>
/// <param name="Description">A lodge's text (a few sentences, its common prey, its ranges) with <c>&lt;br/&gt;</c>, <c>&lt;b&gt;</c> and <c>&lt;/b&gt;</c> as its only markup; null for another kind, and from a server that does not send it.</param>
public sealed record ServerStart(int Id, string Kind, string Name, double X, double Y, string? Description = null, string? Variant = null);

public sealed record ServerTutorial(int Id, string Name, int Reserve);

/// <summary>The JSON of <see cref="ServerCatalogApi.Store"/>. A category's <c>Key</c> is the store address part, a top-level one the key of its first sub-category.</summary>
public sealed record ServerStore(ServerCategory[] Categories, ServerItem[] Items, ServerBundle[] Bundles);

public sealed record ServerCategory(string Key, string Name, ServerCategory[]? Children = null);

/// <summary><see cref="Ems"/> and <see cref="Gms"/> are today's prices (an operator's sale or a daily deal taken off), <see cref="Was"/> the em$ price and <see cref="Gwas"/> the gm$ price before it (null when that price is not on sale), <see cref="Sale"/> the sale that applies (null without one); <see cref="Category"/> the key of its sub-category; <see cref="Unlimited"/> an ammunition every player has all of (not sold); <see cref="Fuel"/> a vehicle fuel while the server gives every player unlimited fuel (not sold); <see cref="Limit"/> the most copies a player owns, 0 for no limit.</summary>
public sealed record ServerItem(int Id, string Name, string Variant, string Description, string Category, int Ems, int? Was, int Gms, bool Buyable, bool Unlimited = false, bool Fuel = false, int Limit = 0, int? Gwas = null, ServerSale? Sale = null)
{
    /// <summary>One of its prices is on sale.</summary>
    public bool OnSale => Was is not null || Gwas is not null;
}

/// <summary>The sale an item is on: its <see cref="Name"/>, the <see cref="Percent"/> off and the end of the sale period (<see cref="Until"/>: the earlier of the sale's end, its event's end and the end of the random period).</summary>
public sealed record ServerSale(string Name, int Percent, DateTimeOffset Until);

/// <summary><see cref="Buyable"/>: the server sells it (a price of at least 1, only items of its catalogue). <see cref="Price"/> is today's price (a sale taken off), <see cref="Was"/> the price before the sale (null when not on sale), <see cref="Sale"/> the sale that applies (null without one).</summary>
public sealed record ServerBundle(int Id, string Name, string Description, int Price, bool Buyable, ServerBundleItem[] Items, int? Was = null, ServerSale? Sale = null, int Gms = 0, int? Gwas = null);

public sealed record ServerBundleItem(int Id, string Name, int? Ems = null, string? Variant = null, int Limit = 0);

/// <summary>A bundle of <see cref="ServerAccountApi.Bundles"/>, as it costs the signed-in player now: <see cref="Price"/> is the em$ the server charges (the list price less the share of the items the player already owns up to their limit),
/// <see cref="Owned"/> of its <see cref="Of"/> items are not given again, <see cref="Buyable"/> is false when the store does not sell it or it would give nothing.</summary>
public sealed record ServerBundleOffer(int Id, int Price, int Owned, int Of, bool Buyable, int Gms = 0);

public sealed record ServerBundleOffers(ServerBundleOffer[] Bundles);

/// <summary>The JSON of <see cref="ServerCatalogApi.Item"/>: what an item's page shows beyond the list. <see cref="Capacity"/> is the inventory weight as the store shows it, with no unit (0 for none); <see cref="Fits"/> what fits it, under
/// its category's title; <see cref="Ethics"/> the permitted species of a weapon's ammunition or of an ammunition for the normal animals, <see cref="EventEthics"/> the same for the event's animals (null while no event runs
/// and none owns the item), by the rules the server judges kills by; neither depends on the player.</summary>
public sealed record ServerItemPage(double Capacity, ServerContents? Contents, ServerFits[]? Fits, ServerEthical? Ethics, ServerEthical? EventEthics);

/// <summary>An item sold by the pack: <c>10 cartridges</c>.</summary>
public sealed record ServerContents(int Count, string Name);

public sealed record ServerFits(string Title, string Key, ServerFit[] Items);

public sealed record ServerFit(int Id, string Name, string Variant);

/// <summary><see cref="Species"/> have one flag per name of <see cref="Ammo"/>.</summary>
public sealed record ServerEthical(ServerFit[] Ammo, ServerEthicalSpecies[] Species);

public sealed record ServerEthicalSpecies(int Id, string Name, bool[] Permitted);

/// <summary>The JSON of <see cref="ServerCatalogApi.MissionItems"/>: the regular missions that need an item and every item they name with today's prices.</summary>
public sealed record ServerMissionItems(ServerNeedPack[]? Packs, ServerNeedMission[]? Missions, ServerNeedItem[]? Items, DateTimeOffset? Until = null, ServerAnimalStats[]? Species = null);

public sealed record ServerAnimalStats(int Id, string Name, double Min, double Max, double Taxidermy);

public sealed record ServerAnimalMention(int At, int Length, int Species);

public sealed record ServerNeedPack(int Id, string Title, int[] Missions);

public sealed record ServerNeedMission(int Id, string Title, long Gms, long Ems, string[] Reserves, ServerNeedObjective[] Objectives, DateTimeOffset? Until = null, bool Solo = false);

public sealed record ServerNeedObjective(int Id, string Title, ServerNeed[] Needs, string[]? Reserves = null, string? Species = null, ServerAnimalMention[]? Animals = null, int[]? Unnamed = null);

/// <param name="Kind">weapon, ammo or sight.</param>
/// <param name="Ids">The store items of which one is needed.</param>
public sealed record ServerNeed(string Kind, int[] Ids);

public sealed record ServerNeedItem(int Id, string Name, string Variant, string Kind, long Ems, long Gms, bool Buyable, bool Unlimited, string? Group = null);

/// <summary>The JSON of <see cref="ServerCatalogApi.PermittedAmmo"/>.</summary>
public sealed record ServerPermittedAmmo(ServerAmmo[]? Ammo, ServerAmmoSpecies[]? Species, ServerAmmoEvent? Event, ServerAmmoReserve[]? Reserves = null);

public sealed record ServerAmmoReserve(int Id, string Name, int[] Species);

public sealed record ServerAmmo(int Id, string Name, string Variant, string? Category = null, string? CategoryName = null);

public sealed record ServerAmmoSpecies(int Id, string Name, int[] Ammo);

public sealed record ServerAmmoEvent(string Title, ServerAmmoSpecies[] Species);
