// The `changes` of a `sync` reply (docs/server.md#anti-cheat-service): each is checked and stored in a transaction of its own (Decisions.cs), and the reply's cursor is kept once its page was applied.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class Seam
{
    /// <summary>The service's place in its changes after the last page that was applied, sent back as it came; null at the start.</summary>
    JsonNode? cursor;
    /// <summary>The last page left changes behind: the next `sync` follows.</summary>
    bool morePages;
    /// <summary>The accounts' Steam ids by their value in the calls; read again at most once per `sync`, when a value is not in it.</summary>
    Dictionary<string, string>? steamIds;

    /// <summary>Applies a reply's changes and keeps its cursor. True when the next call follows at once: more changes wait and none of these wrote anything.</summary>
    bool TakeChanges(JsonObject reply)
    {
        var wrote = reply["changes"] is JsonArray changes && Keep(changes);
        cursor = reply["cursor"]?.DeepClone();
        morePages = reply["more"] is JsonValue m && m.TryGetValue<bool>(out var more) && more;
        return morePages && !wrote;
    }

    static long? Whole(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    /// <summary>Stores the changes, one transaction each; true when any of them wrote something. One the server cannot take is left out and counted in the log.</summary>
    bool Keep(JsonArray changes)
    {
        var (wrote, read) = (false, false);
        var (malformed, ahead, tooLong) = (0, 0, 0);
        var now = state.Clock();
        foreach (var node in changes)
        {
            if (node is not JsonObject change || Str(change["player"]) is not { Length: > 0 } player || Whole(change["at"]) is not { } at)
                malformed++;
            else if (at > (now + Decisions.FutureSeconds) * 1000)
                ahead++;
            else if (change.ContainsKey("solo"))
            {
                if (Whole(change["solo"]) is not (>= 0 and var until)) malformed++;
                else if (until > now + Decisions.SoloDays * 86400L) tooLong++;
                else wrote |= Decisions.Solo(state.Store, player, until, at);
            }
            else if (change.ContainsKey("brought"))
            {
                var hunt = Str(change["hunt"]);
                if (Whole(change["brought"]) is not (>= 0 and <= 1 and var hidden) || !change.ContainsKey("hunt") || hunt is null && change["hunt"] is not null) malformed++;
                else wrote |= Decisions.Brought(state.Store, player, hunt, hidden == 1, at);
            }
            else if (Whole(change["shadow"]) is (>= 0 and <= 2 and var shadow) && Str(change["hunt"]) is { } hunt)
                wrote |= Decisions.Shadow(state.Store, refs, SteamOf(player, ref read), player, hunt, shadow, at);
            else
                malformed++;
        }
        if (malformed + ahead + tooLong > 0)
            log($"seam: sync changes refused: {ahead} with `at` more than {Decisions.FutureSeconds / 60} minutes ahead, {tooLong} with `solo` more than {Decisions.SoloDays} days ahead, {malformed} unreadable");
        return wrote;
    }

    string? SteamOf(string player, ref bool read)
    {
        if (steamIds?.GetValueOrDefault(player) is { } known) return known;
        if (read) return null;
        read = true;
        using var con = state.Store.Open();
        steamIds = con.Rows("SELECT steam_id64 FROM accounts WHERE steam_id64 IS NOT NULL").ToDictionary(r => refs.Player((string)r[0]), r => (string)r[0]);
        return steamIds.GetValueOrDefault(player);
    }
}
