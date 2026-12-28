using System.Text.Json.Nodes;

namespace Resurgence.Restore;

/// <summary>The server's own catalogues (never one taken from an upload): true when an item has units, a count; the id of the avatar whose picture is at an address.</summary>
public interface IItemCatalogue
{
    bool HasUnits(int itemId);

    /// <summary>The id of the avatar of the list whose picture address is <paramref name="address"/> (its path ends with the list's path, any host); null for no match or no list.</summary>
    int? AvatarId(string? address) => null;

    /// <summary>True when the catalogue holds an avatar list (without one, no address is reported as unmatched).</summary>
    bool HasAvatars => false;
}

/// <summary>A player as read from a backup zip, free of any storage or server type.
/// Extras: every saved JSON reply that is not fully mapped to a typed member (keyed by its path in the zip), plus rows that could not be mapped.</summary>
public sealed record PlayerModel(Identity Identity, Profile Profile, AccountDefaults Account, Wallet? Wallet, IReadOnlyList<ItemRow> Items, SkillSet? Skills,
    StatsBlock? Stats, IReadOnlyList<AchievementRow> Achievements, IReadOnlyList<RawRow> Trophies, IReadOnlyList<RawRow> Lodges,
    IReadOnlyDictionary<string, JsonNode?> Extras);

/// <summary>Mode: "my-account" or "public". Format: 1 for a manifest without one (every release before format 2), 0 for another tool's zip (no manifest). ClaimHash is a hint only: the key is per PC, not per account; null with no manifest claim hash (another tool's zip, an archive claim), as is SteamId64.</summary>
public sealed record Identity(string Uid, string? Handle, string? SteamId64, string Mode, int Format, string? ToolVersion, string? ClaimHash, DateTime? StartedUtc, DateTime? CompletedUtc);

public sealed record Profile(long Id, string? Handle, int Gender, int Hunterscore, string? AvatarUrl, string? MembershipType, int MembershipInt,
    string? Uuid, string? Locale, string? Timezone, string? Country, long? MemberSince, int UserGroup, int? Rank);

/// <summary>Fields of the game's login reply that no web reply holds: the importer's defaults. `Face` is the avatar the catalogue's list gives the profile's picture address (the default without a match); the account id is assigned by the server.</summary>
public sealed record AccountDefaults(bool FacebookEnabled, int ShareOnFacebook, string? FacebookId, string? Email, int EmailVerified, int HasPassword,
    int AccountState, int FirstTime, int Face, string? SteamId, int UseImperial, int UserGroup);

public sealed record Wallet(double Em, double Gm, DateTime? At = null);  // At: the server's clock when the backup tool got the reply that holds it

/// <summary>Integer millimetres.</summary>
public sealed record Vec3I(int X, int Y, int Z);

/// <summary>Units: the saved value only when the catalogue item has units, else null. WebReserve: location.reserve (from 1).</summary>
public sealed record ItemRow(long Guid, int ItemId, int Slot, int? Units, JsonObject Metadata, Vec3I? Position, Vec3I? Direction, int? WebReserve);

/// <summary>Values as Skill/list sends them (level plus progress); Floor() gives the levels the game connects with.</summary>
public sealed record SkillSet(IReadOnlyDictionary<int, double> Weapon, double[] Tracking, double[] Spotting)
{
    public SkillSet Floor() => new(Weapon.ToDictionary(w => w.Key, w => Math.Floor(w.Value)), [.. Tracking.Select(Math.Floor)], [.. Spotting.Select(Math.Floor)]);
}

/// <summary>UserStats: the four data sub-objects of Statistics/total (collectables, weapon, animal, daily_missions).</summary>
public sealed record StatsBlock(JsonObject UserStats, double Distance, double Duration, int? BustThroughScore, int? LaneBanditScore)
{
    /// <summary>The number of spots or tracks an `animal.<species>` entry counts: a JSON number (not text), at most a billion, 0 for anything else. The one reading the estimate and <see cref="HasSkillCounts"/> share.</summary>
    public static double SkillCount(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
            ? Math.Clamp(d, 0, 1e9) : 0;

    /// <summary>Does a species slot (0 to 60, keyed by its canonical number: the key the restore looks up) of `animal` count spots or tracks (<see cref="SkillCount"/>): tracking and spotting can be estimated from it when there is no Skill/list (the server's Skills.Estimate; kills alone give none).</summary>
    public bool HasSkillCounts() =>
        UserStats["animal"] is JsonObject animal && Enumerable.Range(0, 61).Any(slot => animal[slot.ToString(System.Globalization.CultureInfo.InvariantCulture)] is JsonObject c && (SkillCount(c["spots"]) > 0 || SkillCount(c["tracks"]) > 0));
}

/// <summary>Triggers: threshold to unix time (the earn times).</summary>
public sealed record AchievementRow(int Id, int CategoryId, int GroupId, JsonNode? Value, JsonObject Triggers);

/// <summary>A reply row carried as sent. Source: the endpoint it came from; Id: its id (a lodge reply or harvest: the id in the path).</summary>
public sealed record RawRow(string Source, string Id, JsonNode? Node);

/// <summary>What was read. Complete: "yes" (completed_utc present), "no", or "unknown" (a zip from before format 2 without it).
/// UnitsRuleUsed: "catalogue", or "zero-only" when no catalogue was given (0 reads as null, every other value is kept).</summary>
public sealed record Report(string Mode, IReadOnlyList<string> Restored, IReadOnlyList<string> Unsupported, IReadOnlyList<string> Missing, IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Failed, IReadOnlyList<string> Rejected, string Complete, string UnitsRuleUsed, bool MembershipInferred)
{
    public string ToText()
    {
        var w = new System.Text.StringBuilder();
        w.AppendLine($"mode: {Mode}").AppendLine($"complete: {Complete}").AppendLine($"units rule: {UnitsRuleUsed}");
        if (MembershipInferred) w.AppendLine("membership: inferred");
        foreach (var (title, lines) in new[] { ("restored", Restored), ("unsupported", Unsupported), ("missing", Missing), ("warnings", Warnings), ("failed", Failed), ("rejected", Rejected) })
        {
            w.AppendLine($"{title}: {lines.Count}");
            foreach (var l in lines) w.AppendLine("  " + l);
        }
        return w.ToString();
    }
}

/// <summary>Restore result: the model, the report and the saved pictures and score pages (<see cref="MediaFile"/>, by path in the zip; the zip holds their bytes). The same zip always gives the same of all three.</summary>
public sealed record Restored(PlayerModel Model, Report Report, IReadOnlyList<MediaFile> Media);

/// <summary>The zip is refused as a whole; the message says why.</summary>
public sealed class RestoreException(string message) : Exception(message);
