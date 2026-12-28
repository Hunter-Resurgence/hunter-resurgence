// What the anti-cheat service's stored decisions leave out for other players (docs/server.md#anti-cheat-service), while the mode is `enforce` (the store's `Filtering`, kept in the database as `boards_mark` so that a
// command filters as the server does): a harvest of a shadowed hunt and a brought harvest that is left out are on nobody else's boards, counts or statistics, and their owner still sees them. Also the solo-only limit.
// Known limits, not bugs: a community gift already given stays with the player, and the direct link of a left-out trophy picture still opens.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The SQL condition that the harvest `h` of the account `$a` is left out for others.</summary>
    internal const string Withheld = "(EXISTS (SELECT 1 FROM expeditions x WHERE x.account_id = $a AND x.id = json_extract(h.body, '$.expedition_id') AND x.shadowed = 1)"
                                     + " OR EXISTS (SELECT 1 FROM brought_harvests b WHERE b.account_id = $a AND b.kill_id = h.kill_id AND b.hidden = 1))";

    /// <summary>The SQL condition that a harvest `h` of the account `$a` is counted: <see cref="Unflagged"/> for its owner (<paramref name="own"/>); for others, while decisions are applied, also not <see cref="Withheld"/>.</summary>
    internal static string Counted(Db con, bool own) => own || !con.Filtering ? Unflagged : Unflagged + " AND NOT " + Withheld;

    /// <summary>Whether decisions are applied and leave anything of the account of <paramref name="con"/> out: else its owner's view and the others' are the same.</summary>
    internal static bool Withholds(Db con) => con.Filtering && con.Scalar("SELECT 1 WHERE EXISTS (SELECT 1 FROM expeditions WHERE account_id = $a AND shadowed = 1)"
                                                                            + " OR EXISTS (SELECT 1 FROM brought_harvests WHERE account_id = $a AND hidden = 1)") is not null;

    /// <summary>The statistics of the account of <paramref name="con"/> as others see them, the shadowed hunts and the left-out brought harvests not counted; null when they are its own statistics.</summary>
    /// <remarks>`pending`: hunt statistics not stored yet, counted as if they were (the reading half of the hunterscore).</remarks>
    JsonObject? PublicStatistics(Db con, long account, IReadOnlyDictionary<long, string>? pending = null)
    {
        if (!Withholds(con)) return null;
        // "" leaves a hunt out whole; a hunt with a left-out brought harvest is counted again without it
        var instead = pending?.ToDictionary() ?? [];
        foreach (var r in con.Rows("SELECT id FROM expeditions WHERE account_id = $a AND shadowed = 1"))
            instead[(long)r[0]] = "";
        foreach (var e in con.Rows("SELECT id, start_ts, end_ts, first_event, distance, (SELECT MIN(n.first_event) FROM expeditions n WHERE n.account_id = $a AND n.id > e.id), stats IS NULL FROM expeditions e"
                                   + " WHERE account_id = $a AND shadowed IS NOT 1 AND id IN (SELECT json_extract(h.body, '$.expedition_id') FROM brought_harvests b"
                                   + " JOIN harvests h ON h.account_id = $a AND h.kill_id = b.kill_id WHERE b.account_id = $a AND b.hidden = 1)"))
            if ((long)e[6] == 0 || pending?.ContainsKey((long)e[0]) == true)  // one with no statistics yet and none pending counts nothing
                instead[(long)e[0]] = Py.Dumps(HuntStatsOf(con, account, e, others: true));
        return StoredStats(con, account, recounted: instead);
    }

    /// <summary>Statistics/total of an account as its owner or as another player sees it.</summary>
    JsonNode StatisticsSeen(Db con, long account, bool own) => (own ? null : PublicStatistics(con, account)) ?? RestoredReads.StatisticsTotal(con);

    /// <summary>`accounts.shown_hunterscore`: the hunterscore others see, NULL when it is the account's own.</summary>
    void ICampaignCount.StoreShownScore(Db con) => StoreShown(con, ShownScore(con));

    /// <summary>The hunterscore others are shown of the account of <paramref name="con"/>; null: its own.</summary>
    long? ShownScore(Db con, IReadOnlyDictionary<long, string>? pending = null)
    {
        var account = con.Account!.Value;
        return Online && account != LocalAccount && PublicStatistics(con, account, pending) is { } stats ? Score(facts, (JsonObject)stats["data"]!, ArchivedRanks(con, account)) : null;
    }

    static void StoreShown(Db con, long? shown) => con.Exec("UPDATE accounts SET shown_hunterscore = ? WHERE id = ?", shown, con.Account!.Value);

    /// <summary>The hunterscore of <paramref name="me"/> (the account's `Me/me`) as its owner or as another player sees it.</summary>
    JsonNode? ScoreSeen(Db con, long account, JsonObject me, bool own) =>
        !own && con.Filtering && con.Scalar("SELECT shown_hunterscore FROM accounts WHERE id = ?", account) is long shown ? shown : C(me["hunterscore"]);

    /// <summary>Steam id to the end of its solo-only limit (Unix seconds), as last read from the stored decisions (<see cref="Seam"/>). By Steam id, not account id: a restore that gives an account another user id,
    /// also one made by another process (`review approve`), keeps the limit.</summary>
    internal volatile IReadOnlyDictionary<string, long> SoloUntil = new Dictionary<string, long>();

    /// <summary>Whether the account may only play solo now.</summary>
    // ponytail: one indexed read per asked account while anyone is limited (also under the games lock); keep account ids in memory if joins get slow
    public bool Solo(long account)
    {
        var limited = SoloUntil;
        return limited.Count > 0 && Store.SteamId64(account) is { } steam && limited.TryGetValue(steam, out var until) && until > Clock();
    }
}
