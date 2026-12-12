// The operator's holds (docs/server.md#operator-holds): a held archived profile has every claim wait for the operator; a held account (by its Steam id, like a ban) has its claims, renames and uploads wait
// and posts an alert for each sign-in, start and claim lookup. A hold watches and delays, it never refuses or bans. Set by `admin hold-profile` / `hold-account`, listed by `review list` and `admin hold --list`.
using System.Globalization;

namespace Resurgence.Server;

public static class Holds
{
    // held_profiles: the archived uids whose claims wait. held_accounts: the Steam ids watched (not tied to an account row, so a delete of the account or a new account of the same Steam id stays held, as banned_steam).
    // held_renames: the rename of a held account, waiting for the operator (one per account; no foreign key, like handle_history: the list joins `accounts`). Every start, guarded by IF NOT EXISTS (Store.Version unchanged).
    const string Tables = """
        CREATE TABLE IF NOT EXISTS held_profiles (archived_uid INTEGER PRIMARY KEY, handle TEXT NOT NULL, ts INTEGER NOT NULL, reason TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS held_accounts (steam_id64 TEXT PRIMARY KEY, ts INTEGER NOT NULL, reason TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS held_renames (account_id INTEGER PRIMARY KEY, handle TEXT NOT NULL, ts INTEGER NOT NULL) WITHOUT ROWID;
        """;

    public const int MaxReason = 200;

    /// <summary>At every start: make the tables, and turn the hand-written placeholder rows of `claims` (state `held`, written before the holds existed) into profile holds and delete them.
    /// A real claim is never in that state, so the check is the state alone; a second run finds none.</summary>
    public static void Migrate(Db con)
    {
        con.Script(Tables);
        con.Script("""
            INSERT OR IGNORE INTO held_profiles (archived_uid, handle, ts, reason) SELECT archived_uid, handle, ts, COALESCE(NULLIF(note, ''), 'placeholder claim') FROM claims WHERE state = 'held';
            DELETE FROM claims WHERE state = 'held';
            """);
    }

    public static bool ProfileHeld(this Store store, long uid)
    {
        using var con = store.Open();
        return con.Scalar("SELECT 1 FROM held_profiles WHERE archived_uid = ?", uid) is not null;
    }

    /// <summary>Is the account's Steam id held (by the Steam id, so a new account of it is held too).</summary>
    public static bool AccountHeld(this Store store, long account)
    {
        using var con = store.Open();
        return con.Scalar("SELECT 1 FROM accounts a JOIN held_accounts h ON h.steam_id64 = a.steam_id64 WHERE a.id = ?", account) is not null;
    }

    static string Cut(string? reason)
    {
        var r = (reason ?? "").Trim();
        return r.Length > MaxReason ? r[..MaxReason] : r;
    }

    public static void HoldProfile(this Store store, ArchivedPlayer p, string? reason)
    {
        using var con = store.Open();
        con.Begin();
        con.Exec("INSERT INTO held_profiles (archived_uid, handle, ts, reason) VALUES (?1, ?2, ?3, ?4) ON CONFLICT (archived_uid) DO UPDATE SET handle = ?2, ts = ?3, reason = ?4", p.Uid, p.Handle, Store.Now(), Cut(reason));
        con.Commit();
    }

    /// <summary>Lift the hold of the profile named by archived user id or by handle (any case) as it was held; the archive is not needed. The held handle, else null: it was not held.</summary>
    public static string? UnholdProfile(this Store store, string who)
    {
        using var con = store.Open();
        con.Begin();
        who = who.Trim();
        var row = con.Rows("SELECT archived_uid, handle FROM held_profiles WHERE handle = ? COLLATE NOCASE", who).FirstOrDefault()  // a name first, as a claim reads it
                  ?? (long.TryParse(who, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? con.Rows("SELECT archived_uid, handle FROM held_profiles WHERE archived_uid = ?", uid).FirstOrDefault() : null);
        if (row is not null) con.Exec("DELETE FROM held_profiles WHERE archived_uid = ?", row[0]);
        con.Commit();
        return (string?)row?[1];
    }

    public static void HoldAccount(this Store store, string steam, string? reason)
    {
        using var con = store.Open();
        con.Begin();
        con.Exec("INSERT INTO held_accounts (steam_id64, ts, reason) VALUES (?1, ?2, ?3) ON CONFLICT (steam_id64) DO UPDATE SET ts = ?2, reason = ?3", steam, Store.Now(), Cut(reason));
        con.Commit();
    }

    public static bool UnholdAccount(this Store store, string steam)
    {
        using var con = store.Open();
        con.Begin();
        var lifted = con.Exec("DELETE FROM held_accounts WHERE steam_id64 = ?", steam) > 0;
        con.Commit();
        return lifted;
    }

    /// <summary>`admin hold-account` / `unhold-account`: the Steam id an operator names: itself (17 digits; an account of it may not exist) or the one of an account (user id or handle). Status and Error say why it is null: 404 no such account, 409 no Steam id.</summary>
    public static (string? Steam, int Status, string? Error) Target(State state, string who)
    {
        who = who.Trim();
        if (AdminApi.IsSteamId(who)) return (who, 200, null);
        if (who == "" || AdminApi.ResolveAccount(state, who) is not { } id) return (null, 404, $"no account {who}");
        return state.Store.SteamId64(id) is { } steam ? (steam, 200, null) : (null, 409, $"account {who} has no Steam id: nothing to hold");
    }

    /// <summary>The holds as the lines `review list` and `admin hold --list` print: kind, target, time and reason, tab separated; profiles first, then accounts, each oldest first.</summary>
    public static List<string> Lines(this Store store)
    {
        static string At(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u", CultureInfo.InvariantCulture);
        using var con = store.Open();
        var lines = con.Rows("SELECT archived_uid, handle, ts, reason FROM held_profiles ORDER BY ts, archived_uid")
            .Select(r => $"held profile\tarchived {r[0]}\thandle {r[1]}\t{At((long)r[2])}\t{r[3]}").ToList();
        lines.AddRange(con.Rows("SELECT h.steam_id64, (SELECT a.id FROM accounts a WHERE a.steam_id64 = h.steam_id64), h.ts, h.reason FROM held_accounts h ORDER BY h.ts, h.steam_id64")
            .Select(r => $"held account\tsteam id {r[0]}\taccount {(r[1] is long a ? a.ToString(CultureInfo.InvariantCulture) : "none")}\t{At((long)r[2])}\t{r[3]}"));
        return lines;
    }

    /// <summary>A rename of a held account that waits for the operator.</summary>
    public sealed record WaitingRename(long Account, string Old, string New, long Ts);

    /// <summary>The rename waits: a second one of the account replaces the first.</summary>
    public static void WaitRename(this Store store, long account, string handle)
    {
        using var con = store.Open();
        con.Begin();
        con.Exec("INSERT INTO held_renames (account_id, handle, ts) VALUES (?1, ?2, ?3) ON CONFLICT (account_id) DO UPDATE SET handle = ?2, ts = ?3", account, handle, Store.Now());
        con.Commit();
    }

    public static List<WaitingRename> WaitingRenames(this Store store, long? account = null)
    {
        using var con = store.Open();
        return [.. con.Rows("SELECT r.account_id, a.handle, r.handle, r.ts FROM held_renames r JOIN accounts a ON a.id = r.account_id WHERE ?1 IS NULL OR r.account_id = ?1 ORDER BY r.ts, r.account_id", account)
            .Select(r => new WaitingRename((long)r[0], (string)r[1], (string)r[2], (long)r[3]))];
    }

    /// <summary>Drop the waiting rename of the account (decided: done or rejected). False: none waited.</summary>
    public static bool DropRename(this Store store, long account)
    {
        using var con = store.Open();
        con.Begin();
        var dropped = con.Exec("DELETE FROM held_renames WHERE account_id = ?", account) > 0;
        con.Commit();
        return dropped;
    }
}
