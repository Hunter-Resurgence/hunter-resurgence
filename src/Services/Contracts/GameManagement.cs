using System.Text.Json.Serialization;

namespace Resurgence.Services;

/// <summary>A trophy lodge of the player (<c>GET /account/lodges</c>): <see cref="LodgeType"/> is the lodge type's display name, null when unknown.</summary>
public sealed record LodgeRow(string Id, string Name, bool Locked, [property: JsonPropertyName("lodge_type")] string? LodgeType);
public sealed record LodgeList(LodgeRow[] Lodges);

/// <summary>A placed feeder (<c>GET /account/feeders</c>): <see cref="Status"/> is active, inactive or penalty; <see cref="EmptyAt"/> unix seconds, null when it is not running; <see cref="ActiveAt"/> unix seconds an inactive feeder with bait turns active, else null; <see cref="PenaltyUntil"/> unix seconds the penalty of a feeder in penalty ends, else null (also from a server that sends none); <see cref="BaitOwned"/> the matching bait in the inventory; <see cref="BaitName"/> that bait, <see cref="BaitUnits"/> the units of a stack the store sells and <see cref="BaitPrice"/> a stack's price (0: not sold in that currency).</summary>
public sealed record FeederRow(
    string Id, [property: JsonPropertyName("item_id")] int ItemId, string Name, int Reserve, [property: JsonPropertyName("reserve_name")] string ReserveName, double X, double Y,
    [property: JsonPropertyName("bait_amount")] int BaitAmount, [property: JsonPropertyName("bait_max")] int BaitMax, string Status,
    [property: JsonPropertyName("empty_at")] long? EmptyAt, [property: JsonPropertyName("active_at")] long? ActiveAt, [property: JsonPropertyName("bait_owned")] int BaitOwned,
    [property: JsonPropertyName("bait_name")] string BaitName, [property: JsonPropertyName("bait_units")] int BaitUnits, [property: JsonPropertyName("bait_price")] RefillPrice BaitPrice,
    [property: JsonPropertyName("penalty_until")] long? PenaltyUntil = null);
public sealed record RefillPrice(int Em, int Gm);
public sealed record FeederList(FeederRow[] Feeders, int Packs, [property: JsonPropertyName("refill_price")] RefillPrice RefillPrice);
public sealed record RefillReply(bool Success, int Price, [property: JsonPropertyName("bait_price")] int BaitPrice, [property: JsonPropertyName("bait_amount")] int BaitAmount, [property: JsonPropertyName("empty_at")] long? EmptyAt, string? Status = null);

public interface IGameManagementService
{
    /// <summary>The player's own lodges; never throws: signed out or no answer is none.</summary>
    Task<IReadOnlyList<LodgeRow>> LodgesAsync();

    /// <summary>Renames and locks or unlocks a lodge; <see cref="Result.Error"/> is a localisation key.</summary>
    Task<Result> SaveLodgeAsync(LodgeRow lodge, string name, bool locked);

    /// <summary>The player's placed feeders, the refills in the inventory and the price of a paid refill; never throws: signed out or no answer is none.</summary>
    Task<FeederList> FeedersAsync();

    /// <summary>Refills a feeder up to <paramref name="maxAmount"/> paying with <paramref name="currency"/> (pack, em or gm), buying the bait that is missing when <paramref name="baitCost"/> (the gm$ or em$ the page showed for it) is set. The server refuses a bait that costs more now, and a refill service dearer than <paramref name="price"/>, the one the page showed; <see cref="Result{T}.Error"/> is a localisation key.</summary>
    Task<Result<RefillReply>> RefillAsync(string id, string currency, int maxAmount, int? baitCost = null, int? price = null);
}
