// The `changes` of a `sync` reply (docs/server.md#anti-cheat-service): each is checked and stored in a transaction of its own (Decisions.cs), and the reply's cursor is kept once its page was applied.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class Seam
{
    /// <summary>The service's place in its changes after the last page that was applied, sent back as it came; null at the start.</summary>
    JsonNode? cursor;
    /// <summary>The last page left changes behind: the next `sync` follows.</summary>
    bool morePages;
    /// <summary>The accounts' Steam ids by their value in the calls, and what the accounts were when it was made.</summary>
    Dictionary<string, string> steamIds = [];
    string? accountsRead;

    /// <summary>Applies a reply's changes and keeps its cursor. True when the next call follows 100 ms later: more changes wait, none of these wrote anything and the cursor moved (a service that stays at one
    /// place is asked at the usual pace).</summary>
    bool TakeChanges(JsonObject reply)
    {
        var wrote = reply["changes"] is JsonArray changes && Keep(changes);
        var moved = !JsonNode.DeepEquals(cursor, reply["cursor"]);
        cursor = reply["cursor"]?.DeepClone();
        morePages = reply["more"] is JsonValue m && m.TryGetValue<bool>(out var more) && more;
        ReadSolo();
        return morePages && !wrote && moved;
    }

    static long? Whole(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    /// <summary>A value of the calls (SeamRefs): lowercase hex, at most 64 digits.</summary>
    static string? Hash(JsonNode? node) => Str(node) is { Length: > 0 and <= 64 } s && !s.AsSpan().ContainsAnyExcept("0123456789abcdef") ? s : null;

    /// <summary>Stores the changes, one transaction each; true when any of them wrote something. One the server cannot take is left out and counted in the log.</summary>
    bool Keep(JsonArray changes)
    {
        var (wrote, read) = (false, false);
        var (malformed, ahead, tooLong) = (0, 0, 0);
        var now = state.Clock();
        var looked = new Dictionary<string, Dictionary<string, long>>();  // the hunts of each account named in this page, hashed once
        Dictionary<string, long> HuntsOf(string steam) => looked.TryGetValue(steam, out var hunts) ? hunts : looked[steam] = Decisions.Hunts(state.Store, refs, steam);
        foreach (var node in changes)
        {
            if (node is not JsonObject change || Hash(change["player"]) is not { } player || Whole(change["at"]) is not { } at)
                malformed++;
            else if (at > (now + Decisions.FutureSeconds) * 1000)
                ahead++;
            else if (change.ContainsKey("solo"))
            {
                if (Whole(change["solo"]) is not (>= 0 and var until)) malformed++;
                else if (until > now + Decisions.SoloDays * 86400L) tooLong++;
                else wrote |= Decisions.Solo(state.Store, player, until, at, SteamOf(player, ref read) is not null, (long)now);
            }
            else if (change.ContainsKey("brought"))
            {
                var hunt = Hash(change["hunt"]);
                if (Whole(change["brought"]) is not (>= 0 and <= 1 and var hidden) || !change.ContainsKey("hunt") || hunt is null && change["hunt"] is not null) malformed++;
                else wrote |= Decisions.Brought(state.Store, player, hunt, hidden == 1, at,
                    SteamOf(player, ref read) is { } steam && (hunt is null || HuntsOf(steam).ContainsKey(hunt)));  // a decision for later harvests is kept only for a hunt he had
            }
            else if (Whole(change["shadow"]) is (>= 0 and <= 2 and var shadow) && Hash(change["hunt"]) is { } hunt)
            {
                var steam = SteamOf(player, ref read);
                wrote |= Decisions.Shadow(state.Store, refs, steam, player, hunt, shadow, at, steam is null ? null : HuntsOf(steam));
            }
            else
                malformed++;
        }
        if (malformed + ahead + tooLong > 0)
            log($"seam: sync changes refused: {ahead} with `at` more than {Decisions.FutureSeconds / 60} minutes ahead, {tooLong} with `solo` more than {Decisions.SoloDays} days ahead, {malformed} unreadable");
        return wrote;
    }

    /// <summary>The accounts under a solo-only limit now (<see cref="State.SoloUntil"/>), from the stored decisions; none unless decisions count (`enforce`). Read at the start and after each good `sync`, so an account made since is found by the next one.</summary>
    void ReadSolo()
    {
        if (Mode != SeamSettings.Enforce) return;
        var limited = new Dictionary<long, long>();
        using (var con = state.Store.Open())
        {
            var read = false;
            foreach (var r in con.Rows("SELECT player, until FROM solo_players WHERE until > ?", (long)state.Clock()))
                if (SteamOf((string)r[0], ref read) is { } steam)
                    foreach (var a in con.Rows("SELECT id FROM accounts WHERE steam_id64 = ?", steam))
                        limited[(long)a[0]] = (long)r[1];
        }
        state.SoloUntil = limited;
    }

    /// <summary>The Steam id behind a player's value, null for one no account has. <paramref name="read"/>: the accounts were looked at in this page; the map is made anew only when they are not the ones it
    /// was made from (one made or deleted), so an unknown value costs no hashing.</summary>
    string? SteamOf(string player, ref bool read)
    {
        if (!read)
        {
            read = true;
            using var con = state.Store.Open();
            var accounts = (string)con.Scalar("SELECT COUNT(*) || ':' || TOTAL(id) || ':' || COALESCE(MAX(created_ts), 0) FROM accounts WHERE steam_id64 IS NOT NULL")!;
            if (accounts != accountsRead)
            {
                steamIds = con.Rows("SELECT steam_id64 FROM accounts WHERE steam_id64 IS NOT NULL").ToDictionary(r => refs.Player((string)r[0]), r => (string)r[0]);
                accountsRead = accounts;
            }
        }
        return steamIds.GetValueOrDefault(player);
    }
}
