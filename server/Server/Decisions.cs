// What the anti-cheat service decided, as this server keeps it (docs/server.md#anti-cheat-service): a hunt's mark (`expeditions.shadowed`, `shadowed_at`), a player's solo-only limit
// (`solo_players`) and the harvests one player's game brought to another (`brought_harvests`). A decision is applied only when it is newer than the stored one. No board or game answer reads any of it.
namespace Resurgence.Server;

/// <summary>A harvest one player's game brought to another, as `GET /admin/brought-harvests` and `admin brought-harvests` list it: the shooter and his kill, when it was harvested (Unix seconds), the value of
/// the bringer's hunt, whether that hunt is shadowed (<c>Marked</c>), whether the kill is left off the boards (<c>Hidden</c>) and the latest decision's time (Unix milliseconds).</summary>
public sealed record BroughtHarvest(long Account, string Handle, long Kill, long Ts, string? Hunt, bool Marked, bool Hidden, long? DecidedAt);

public static class Decisions
{
    /// <summary>A decision's time may lie this far ahead of the server's clock (seconds); a solo-only limit may end this many days ahead, and its row stays as long after both its end and its decision; the
    /// hashes of a bringer without an account stay this many days on a harvest that is neither marked nor left out.</summary>
    public const int FutureSeconds = 300, SoloDays = 90, HashDays = 7;

    // No foreign key, like `present_hunts`: a server of the version before, after a rollback, does not know the tables, and a restore that gives an account another user id would fail at its commit on rows
    // that stay with the old id. DeleteAccount drops the shooter's rows, Restorer.Adopt moves them, a start drops those of an account an older server removed. `player` and `hunt` are the bringer's hashes.
    const string Tables = """
        CREATE TABLE IF NOT EXISTS solo_players (player TEXT PRIMARY KEY, until INTEGER NOT NULL, at INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS brought_harvests (
            account_id INTEGER NOT NULL, kill_id INTEGER NOT NULL, ts INTEGER NOT NULL, player TEXT, hunt TEXT,
            marked INTEGER NOT NULL DEFAULT 0, hidden INTEGER NOT NULL DEFAULT 0, decided_at INTEGER,
            PRIMARY KEY (account_id, kill_id)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS brought_harvests_player ON brought_harvests (player, hunt) WHERE player IS NOT NULL;
        """;

    /// <summary>Every start, each step guarded by itself (`Store.Version` unchanged).</summary>
    public static void Migrate(Db con)
    {
        foreach (var column in (string[])["shadowed", "shadowed_at"])
            if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = ?", column)! == 0)
                con.Script($"ALTER TABLE expeditions ADD COLUMN {column} INTEGER");
        con.Script(Tables);
        con.Exec("DELETE FROM brought_harvests WHERE account_id NOT IN (SELECT id FROM accounts)");
    }

    /// <summary>The game of <paramref name="bringer"/>'s account brought <paramref name="kill"/> to <paramref name="shooter"/>, in the bringer's hunt <paramref name="huntId"/> (null: his latest). A harvest of a
    /// hunt already shadowed is marked and left out at once. A bringer without a Steam id has no hash: no row.</summary>
    public static void Bring(Db bringer, SeamRefs refs, long? huntId, long shooter, long kill, long ts)
    {
        if (bringer.Scalar("SELECT steam_id64 FROM accounts WHERE id = $a") is not string steam) return;
        var hunt = bringer.Rows("SELECT id, start_ts, shadowed, shadowed_at FROM expeditions WHERE account_id = $a AND (?1 IS NULL OR id = ?1) ORDER BY id DESC LIMIT 1", huntId).FirstOrDefault();
        // a row that moved here with the kill keeps the game that brought it first
        bringer.Exec("INSERT OR IGNORE INTO brought_harvests (account_id, kill_id, ts, player, hunt, marked, hidden, decided_at) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?6, ?7)",
            shooter, kill, ts, refs.Player(steam), hunt is null ? null : refs.Hunt((long)hunt[0], Convert.ToDouble(hunt[1])), hunt?[2] is 1L, hunt?[3]);
    }

    /// <summary>A hunt is shown (0), shadowed (1) or held (2). The mark goes on the hunt, found among the hunts of the account with Steam id <paramref name="steam"/> (null: no account), and on the harvests
    /// its game brought, which the stored hashes name, so also when that account or hunt is gone. True when anything was written.</summary>
    public static bool Shadow(Store store, SeamRefs refs, string? steam, string player, string hunt, long shadow, long at)
    {
        using var con = store.Open();
        con.Begin();
        var written = 0;
        if (steam is not null && con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steam) is long account)
        {
            var theirs = con.Sharing(account);
            if (theirs.Rows("SELECT id, start_ts, shadowed_at FROM expeditions WHERE account_id = $a ORDER BY id DESC")
                    .FirstOrDefault(r => refs.Hunt((long)r[0], Convert.ToDouble(r[1])) == hunt) is { } row)
            {
                if (row[2] is long known && known >= at) return false;  // older or sent again: nothing of it is written
                written = theirs.Exec("UPDATE expeditions SET shadowed = ?, shadowed_at = ? WHERE account_id = $a AND id = ?", shadow, at, row[0]);
            }
        }
        written += con.Exec("UPDATE brought_harvests SET marked = ?1, hidden = ?1, decided_at = ?2 WHERE player = ?3 AND hunt = ?4 AND (decided_at IS NULL OR decided_at < ?2)",
            shadow == 1, at, player, hunt);
        con.Commit();
        return written > 0;
    }

    /// <summary>Until when (Unix seconds, 0: free) the player may only play solo. Stored for a hash no account has too.</summary>
    public static bool Solo(Store store, string player, long until, long at)
    {
        using var con = store.Open();
        return con.Exec("INSERT INTO solo_players (player, until, at) VALUES (?1, ?2, ?3) ON CONFLICT (player) DO UPDATE SET until = ?2, at = ?3 WHERE at < ?3", player, until, at) > 0;
    }

    /// <summary>The harvests the player's game brought before <paramref name="at"/>, in one hunt or (null) all of them, are left out or shown. By the hashes alone.</summary>
    public static bool Brought(Store store, string player, string? hunt, bool hidden, long at)
    {
        using var con = store.Open();
        return con.Exec("UPDATE brought_harvests SET hidden = ?1, decided_at = ?2 WHERE player = ?3 AND (?4 IS NULL OR hunt = ?4) AND ts * 1000 < ?2 AND (decided_at IS NULL OR decided_at < ?2)",
            hidden, at, player, hunt) > 0;
    }

    /// <summary>The harvests the player's game brought, newest first.</summary>
    public static BroughtHarvest[] List(Db con, string player) =>
    [
        .. con.Rows("SELECT b.account_id, a.handle, b.kill_id, b.ts, b.hunt, b.marked, b.hidden, b.decided_at FROM brought_harvests b JOIN accounts a ON a.id = b.account_id"
                    + " WHERE b.player = ? ORDER BY b.ts DESC, b.account_id, b.kill_id", player)
            .Select(r => new BroughtHarvest((long)r[0], (string)r[1], (long)r[2], (long)r[3], r[4] as string, (long)r[5] != 0, (long)r[6] != 0, r[7] as long?)),
    ];

    /// <summary>`admin restore-brought`: none of the harvests the player's game brought is left out any more, as of <paramref name="now"/> (Unix milliseconds), so a decision made before does not leave them out
    /// again. The rows as they were.</summary>
    public static BroughtHarvest[] Restore(Store store, string player, long now)
    {
        using var con = store.Open();
        con.Begin();
        var rows = List(con, player);
        // not below a stored decision's time (it may lie a few minutes ahead), or that one could be applied again
        con.Exec("UPDATE brought_harvests SET hidden = 0, decided_at = MAX(?1, COALESCE(decided_at, 0)) WHERE player = ?2", now, player);
        con.Commit();
        return rows;
    }

    const string ClearHashes = "UPDATE brought_harvests SET player = NULL, hunt = NULL WHERE player = ?1 AND marked = 0 AND hidden = 0 AND ts <= ?2";

    /// <summary>Before the account is deleted, in its transaction: its own brought rows go with its kills, and its hashes leave the harvests its game brought that are old enough and neither marked nor left
    /// out. <paramref name="now"/>: Unix seconds.</summary>
    public static void Delete(Db con, Store store, long account, long now)
    {
        con.Exec("DELETE FROM brought_harvests WHERE account_id = ?", account);
        // the key is read (and made, when there is none) only when there is something to find by it
        if (con.Scalar("SELECT 1 FROM brought_harvests WHERE player IS NOT NULL LIMIT 1") is not null && con.Scalar("SELECT steam_id64 FROM accounts WHERE id = ?", account) is string steam)
            con.Exec(ClearHashes, new SeamRefs(store.JwtKey).Player(steam), now - HashDays * 86400L);
    }

    /// <summary>Hourly: a solo-only row whose end and decision are both <see cref="SoloDays"/> old goes, and a hash no account has any more leaves the harvests it may leave (<see cref="HashDays"/>).
    /// <paramref name="now"/>: Unix seconds.</summary>
    public static void Purge(Store store, long now)
    {
        using var con = store.Open();
        con.Exec("DELETE FROM solo_players WHERE until < ?1 AND at < ?1 * 1000", now - SoloDays * 86400L);
        var cutoff = now - HashDays * 86400L;
        var brought = con.Rows("SELECT DISTINCT player FROM brought_harvests WHERE player IS NOT NULL AND marked = 0 AND hidden = 0 AND ts <= ?", cutoff);
        if (brought.Count == 0) return;
        var refs = new SeamRefs(store.JwtKey);
        var held = con.Rows("SELECT steam_id64 FROM accounts WHERE steam_id64 IS NOT NULL").Select(r => refs.Player((string)r[0])).ToHashSet();
        foreach (var player in brought.Select(r => (string)r[0]).Where(p => !held.Contains(p)))
            con.Exec(ClearHashes, player, cutoff);
    }
}
