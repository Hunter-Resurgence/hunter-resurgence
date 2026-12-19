// Per-account caps on the write routes (#1975, docs/server.md#harvest-checks): the heartbeat (which carries the harvests and pickups), the store, the missions and the rewards, each a minute's and a UTC day's count
// (setting `write_limits`). Past a cap the route answers 429 `rate_limited`; half of a cap alerts the review channel, as the read limits do.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    public enum Write { Heartbeat, Store, Mission, Reward }

    /// <summary>The caps when `write_limits` leaves one out: far above the busiest real account (measured on a copy of the live database: 39 heartbeats with events in a minute and 3,435 in a day,
    /// 40 store writes in a minute and 125 in a day, 4 mission payments in a minute and 49 in a day, 3 reward claims in a day).</summary>
    static readonly Dictionary<Write, (int Minute, int Day)> WriteDefaults = new()
    {
        [Write.Heartbeat] = (300, 20_000), [Write.Store] = (300, 2_000), [Write.Mission] = (300, 5_000), [Write.Reward] = (60, 600),
    };

    /// <summary>Checks `write_limits` (`{heartbeat|store|mission|reward: {minute, day}}`, a whole number from 0, off, to 1000000; absent: the default) and returns every cap; InvalidDataException says what is wrong.</summary>
    public static JsonObject WriteLimitsOf(JsonNode? node)
    {
        if (node is not (null or JsonObject)) throw new InvalidDataException("write_limits: an object");
        var json = new JsonObject();
        foreach (var (route, (minute, day)) in WriteDefaults)
            json[Key(route)] = new JsonObject { ["minute"] = minute, ["day"] = day };
        foreach (var (key, v) in (node as JsonObject ?? []))
        {
            if (json[key] is not JsonObject caps || v is not JsonObject set) throw new InvalidDataException($"write_limits: {key} is none of heartbeat, store, mission, reward, or not an object");
            foreach (var (span, n) in set)
                caps[span] = span is "minute" or "day" && n is JsonValue value && value.TryGetValue<int>(out var cap) && cap is >= 0 and <= 1_000_000 ? cap
                    : throw new InvalidDataException($"write_limits.{key}: minute and day, whole numbers from 0 (off) to 1000000");
        }
        return json;
    }

    /// <summary>The caps in force, as <see cref="WriteLimitsOf"/> returns them (read again by <see cref="GmBonusWatch"/>).</summary>
    public JsonObject WriteLimits
    {
        get => writeLimits;
        set
        {
            writeCaps = Enum.GetValues<Write>().ToDictionary(w => w, w => ((int)value[Key(w)]!["minute"]!, (int)value[Key(w)]!["day"]!));
            writeLimits = value;
        }
    }

    static string Key(Write route) => route.ToString().ToLowerInvariant();

    JsonObject writeLimits = WriteLimitsOf(null);
    Dictionary<Write, (int Minute, int Day)> writeCaps = WriteDefaults;
    readonly Dictionary<(long Account, Write Route), (long Day, int Count)> writeDays = [];

    /// <summary>Count one call of a write route by the account: false, nothing counted, past its cap of the last minute or of the UTC day (the route answers 429 `rate_limited`, and the review channel is alerted).
    /// Half of either cap alerts and is answered. ponytail: in memory, so a restart forgets the counts.</summary>
    public bool WriteAllowed(long account, Write route)
    {
        var (minute, day) = writeCaps[route];
        var name = Key(route);
        int inMinute = 0, today;
        string? refused = null;
        lock (readTimes)
        {
            var date = (long)Clock() / 86400;
            var (seen, count) = writeDays.GetValueOrDefault((account, route));
            today = seen == date ? count : 0;
            if (day > 0 && today >= day) refused = $"{day} {name} calls a day";
            else if (minute > 0 && !Take(account, Cap.Heartbeat + (int)route, minute, 60, out inMinute)) refused = $"{minute} {name} calls a minute";
            else writeDays[(account, route)] = (date, ++today);
        }
        if (refused is not null) return Refused(account, refused);
        if (minute > 0 && inMinute == minute / 2) Alert(account, $"{minute / 2} {name} calls a minute (alert only)");
        else if (day > 0 && today == day / 2) Alert(account, $"{day / 2} {name} calls a day (alert only)");
        return true;
    }
}
