// The operator's account locks (docs/server.md#account-locks): a locked account is frozen (a dispute, a legal request, a taken-over account). Its owner cannot sign in, start the game or play, every read of anyone else
// finds it as it finds a handle that does not exist, and none of its rows changes (the purges that age rows out and the payments leave it alone); an unlock gives all of it back (not the sessions: the player signs in again). Set by `admin lock-account`, lifted by `admin unlock-account`,
// listed by `review list` and `admin lock --list`.
using System.ComponentModel;
using System.Globalization;

namespace Resurgence.Server;

public static class Locks
{
    /// <summary>`accounts.banned` of a locked account (1 is a ban). Every read that leaves a banned account out (`banned = 0`: the public reads, the boards, friends, messages, tokens and sessions) leaves a locked one out
    /// with no check of its own, and an older server takes it for a ban; what is the ban's alone (`banned = 1`: the ban's refusal and referral rules) is not the lock's.</summary>
    public const long Flag = 2;

    /// <summary>SQL: the account row aliased <paramref name="account"/> belongs to a locked Steam id. The one test of every lock-specific rule (what a lock hides, refuses or keeps), never the flag: a ban on top of a lock sets the flag to 1 while the lock stays.</summary>
    public static string Of(string account = "a") => $"EXISTS (SELECT 1 FROM locked_accounts lk WHERE lk.steam_id64 = {account}.steam_id64)";

    // locked_accounts: the Steam ids locked, not tied to an account row (as banned_steam: a delete of the account does not lift it, and a new account of the Steam id is made with the flag, Store.CreateAccount).
    // Every start, guarded by IF NOT EXISTS (Store.Version unchanged).
    const string Tables = "CREATE TABLE IF NOT EXISTS locked_accounts (steam_id64 TEXT PRIMARY KEY, ts INTEGER NOT NULL, reason TEXT NOT NULL) WITHOUT ROWID;";

    /// <summary>Makes the table and locks again every account of a locked Steam id that has no flag: an older server rolled back to does not know the lock and its `unban` clears the flag, and sign-ins on it
    /// made sessions and tokens (docs/deploy.md). In the start's transaction, after the tables it writes are made.</summary>
    public static void Migrate(Db con)
    {
        con.Script(Tables);
        foreach (var r in con.Rows("SELECT a.id, a.banned FROM accounts a JOIN locked_accounts l ON l.steam_id64 = a.steam_id64 ORDER BY a.id"))
        {
            if ((long)r[1] == 0) Console.WriteLine($"locks: account {r[0]} of a locked Steam id had no flag, locked again");
            Lock(con, (long)r[0]);  // also ends the sessions an older server made for a flagged account, so the unlock gives none back
        }
    }

    /// <summary>The account's side of a lock, in the caller's transaction: the flag (a banned account keeps the ban's), its game tokens and web sessions deleted as Sign out everywhere does and its board rows dropped.
    /// Its device keys (`devices`) and read counts (`read_days`) stay, and the purges (<see cref="Store.PurgeDevices"/>, <see cref="Store.PurgeReadDays"/>) leave them while the Steam id is locked, a ban on top included: the operator's `admin devices` still lists them.</summary>
    static void Lock(Db con, long id)
    {
        con.Exec("UPDATE accounts SET banned = ? WHERE id = ? AND banned = 0", Flag, id);
        Store.EndSessions(con, id);
        Aggregates.Rebuild(con, id);
    }

    /// <summary>Is the Steam id locked: a sign-in with it opens no account and makes none.</summary>
    public static bool SteamLocked(this Store store, string steamId64)
    {
        using var con = store.Open();
        return con.Scalar("SELECT 1 FROM locked_accounts WHERE steam_id64 = ?", steamId64) is not null;
    }

    /// <summary>Is the account's Steam id locked (the lock itself, not the flag, which a ban of the same account replaces).</summary>
    public static bool AccountLocked(this Store store, long account)
    {
        using var con = store.Open();
        return con.Scalar("SELECT 1 FROM accounts a JOIN locked_accounts l ON l.steam_id64 = a.steam_id64 WHERE a.id = ?", account) is not null;
    }

    /// <summary>Is the cookie a web session of a locked account (one made in a race with the lock: the lock deletes the others). Ends nothing: `/auth/me` does, and says `locked` to the player.</summary>
    public static bool LockedSession(this Store store, string cookie)
    {
        using var con = store.Open();
        return con.Scalar("SELECT 1 FROM web_sessions s JOIN accounts a ON a.id = s.account_id JOIN locked_accounts l ON l.steam_id64 = a.steam_id64 WHERE s.hash = ?", Store.Hash(cookie)) is not null;
    }

    /// <summary>Deletes the cookie's web session when its account is locked (a session made in a race with the lock: the lock deletes the others); true when it did, and the caller answers `locked`.</summary>
    public static bool EndLockedSession(this Store store, string cookie)
    {
        using var con = store.Open();
        return con.Exec("DELETE FROM web_sessions WHERE hash = ? AND account_id IN (SELECT a.id FROM accounts a JOIN locked_accounts l ON l.steam_id64 = a.steam_id64)", Store.Hash(cookie)) > 0;
    }

    /// <summary>Lock the Steam id (again: the time and the reason are replaced) and, in the same transaction, its current account, if any: the flag (a banned account keeps the ban's), its game tokens and web sessions
    /// deleted (a running game is refused at its next request, a signed-in page at its next read) and its board rows dropped (<see cref="Aggregates.Rebuild"/>, which <see cref="UnlockSteam"/> makes again from its data).
    /// Nothing else of the account changes. Returns that account.
    /// A display link or imported avatar that a CDN or browser kept may still be served from there for up to 4 hours (the server clears no cache), which matters for a legal request.</summary>
    public static long? LockSteam(this Store store, string steam, string? reason, long at)
    {
        using var con = store.Open();
        con.Begin();
        con.Exec("INSERT INTO locked_accounts (steam_id64, ts, reason) VALUES (?1, ?2, ?3) ON CONFLICT (steam_id64) DO UPDATE SET ts = ?2, reason = ?3", steam, at, Holds.Cut(reason));
        var account = con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steam) as long?;
        if (account is { } id) Lock(con, id);
        con.Commit();
        return account;
    }

    /// <summary>Lift the lock of the Steam id and of its current account, if any: the flag goes (a ban's stays) and its board rows are made again. Its sessions and tokens are ended once more in the same transaction, so a credential
    /// made during the lock (a race with it, an older server's) does not come alive with the flag gone. False: it was not locked.</summary>
    public static bool UnlockSteam(this Store store, string steam, out bool opened)
    {
        opened = false;
        using var con = store.Open();
        con.Begin();
        var unlocked = con.Exec("DELETE FROM locked_accounts WHERE steam_id64 = ?", steam) > 0;
        var account = con.Scalar("SELECT id FROM accounts WHERE steam_id64 = ?", steam) as long?;
        // also an account closed with no delete order (AccountDeletes.ReportClosed)
        opened = account is { } closed && con.Exec("UPDATE accounts SET banned = CASE WHEN steam_id64 IN (SELECT steam_id64 FROM banned_steam WHERE lifted_ts IS NULL) THEN 1 ELSE 0 END"
                                                      + " WHERE id = ?1 AND banned = ?2 AND id NOT IN (SELECT account_id FROM account_deletions)", closed, AccountDeletes.Flag) > 0;
        if (!unlocked && !opened) return false;
        if (account is { } id)
        {
            con.Exec("UPDATE accounts SET banned = 0 WHERE id = ? AND banned = ?", id, Flag);
            Store.EndSessions(con, id);
            Aggregates.Rebuild(con, id);
        }
        con.Commit();
        return true;
    }

    public sealed record LockResult([property: Description("The Steam id (17 digits)")] string Steam, [property: Description("The account of that Steam id that was locked or unlocked; null: it has none")] long? Account,
        [property: Description("The account was closed with no delete order: opened, or back to banned if its Steam id is banned")] bool Opened = false);

    public sealed record LockRow([property: Description("The Steam id (17 digits)")] string Steam, [property: Description("Its account now; null: it has none")] long? Account,
        [property: Description("That account's handle")] string? Handle, [property: Description("When it was locked, Unix seconds")] long Ts, [property: Description("The operator's reason")] string Reason);

    /// <summary>`admin lock-account`: the Steam id the operator names (<see cref="Holds.Target"/>: an account by user id or handle, or the Steam id itself) is locked, with a reason of at most <see cref="Holds.MaxReason"/> characters.
    /// Status and Error say why Done is null: 404 no such account, 409 no Steam id.</summary>
    public static (LockResult? Done, int Status, string? Error) LockAccount(State state, string who, string? reason)
    {
        var (steam, status, error) = Holds.Target(state, who, "lock");
        return steam is null ? (null, status, error) : (new LockResult(steam, state.Store.LockSteam(steam, reason, (long)state.Clock())), 200, null);
    }

    /// <summary>`admin unlock-account`: as <see cref="LockAccount"/>; 404 also for a Steam id that is not locked (NotLocked is true then, and false for an unknown account).</summary>
    public static (LockResult? Done, int Status, string? Error, bool NotLocked) UnlockAccount(State state, string who)
    {
        var (steam, status, error) = Holds.Target(state, who, "unlock");
        if (steam is null) return (null, status, error, false);
        return state.Store.UnlockSteam(steam, out var opened) ? (new LockResult(steam, state.Store.AccountBySteam(steam), opened), 200, null, false) : (null, 404, $"Steam id {steam} is not locked", true);
    }

    /// <summary>The locks, oldest first.</summary>
    public static List<LockRow> LockRows(this Store store)
    {
        using var con = store.Open();
        return [.. con.Rows("SELECT l.steam_id64, a.id, a.handle, l.ts, l.reason FROM locked_accounts l LEFT JOIN accounts a ON a.steam_id64 = l.steam_id64 ORDER BY l.ts, l.steam_id64")
            .Select(r => new LockRow((string)r[0], r[1] as long?, r[2] as string, (long)r[3], (string)r[4]))];
    }

    /// <summary>The locks as the lines `review list` and `admin lock --list` print, tab separated, oldest first.</summary>
    public static List<string> LockLines(this Store store) =>
        [.. store.LockRows().Select(r => $"locked account\tsteam id {r.Steam}\taccount {(r.Account is { } a ? a.ToString(CultureInfo.InvariantCulture) : "none")}\thandle {r.Handle ?? "none"}"
                                     + $"\t{DateTimeOffset.FromUnixTimeSeconds(r.Ts).ToString("u", CultureInfo.InvariantCulture)}\t{r.Reason}")];
}
