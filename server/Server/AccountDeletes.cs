// Account deletes (docs/server/restore.md#what-a-delete-keeps): `POST /account/delete` stores an order and closes the account (OrderDelete) and answers; the worker here then does what Uploads.Delete does,
// and again until it went through. An order is a row of `account_deletions`, so a restart goes on with it. It is not taken back.
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

/// <summary>An open order: when it was made, when it is tried next, the tries that failed, the kind of the evidence archive written for it (null: none yet) and the account's `created_ts`.</summary>
public sealed record DeleteOrder(long Account, long Ts, long Next, int Tries, string? Evidence, long Born);

public sealed class AccountDeletes(State state, Uploads uploads, LinkedRoles? discord)
{
    /// <summary>`accounts.banned` of an account with an order (1 is a ban, <see cref="Locks.Flag"/> a lock): every read that leaves a banned account out leaves it out with no check of its own, and an older
    /// server takes it for a ban, so a rollback does not open the account again. What is the ban's alone (`banned = 1`, the addresses kept for it) is not the order's.</summary>
    public const long Flag = 3;

    /// <summary>Seconds after the order before the account's Discord roles, pictures and rows go: a request that was running when the account closed has ended by then, and its writes go with the rest.
    /// The evidence archive, when one is due, is written before, at once.</summary>
    public const long Settle = 120;

    /// <summary>The failed tries after which the operator is told, once per order (15 minutes after the first).</summary>
    const int ReportAfter = 5;

    static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    readonly SemaphoreSlim running = new(1, 1);
    readonly Dictionary<long, Uploads.EvidenceKept> archived = [];  // the archives this process wrote: what they hold, so that a file that came since is archived too (Uploads.Delete)
    readonly HashSet<long> early = [], unlinked = [];  // the archive's try before the settle time, made once; Discord's side done once

    /// <summary>At every start: the table, and every account with an order closed, whatever an older server's `admin unban` did after a rollback.</summary>
    public static void Migrate(Db con) => con.Script($"""
        CREATE TABLE IF NOT EXISTS account_deletions (account_id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, next_ts INTEGER NOT NULL, tries INTEGER NOT NULL DEFAULT 0, evidence TEXT, born INTEGER NOT NULL);
        UPDATE accounts SET banned = {Flag} WHERE banned IN (0, {Locks.Flag}) AND id IN (SELECT account_id FROM account_deletions);
        """);

    /// <summary>The server's loop, until it stops.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        using var tick = new PeriodicTimer(Every);
        try
        {
            while (await tick.WaitForNextTickAsync(stop))  // the orders a stop left are taken up at the first tick
                try { await RunDueAsync(stop); }
                catch (Exception e) when (e is not OperationCanceledException)  // the next tick
                {
                    uploads.Log($"account deletes: {e.GetType().Name}: {e.Message}");
                    ErrorReports.Capture(e, "account deletes");
                }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One step of every order that is due, one at a time.</summary>
    public async Task RunDueAsync(CancellationToken stop = default)
    {
        await running.WaitAsync(stop);
        try
        {
            foreach (var order in state.Store.DueDeletes((long)state.Clock()))
            {
                stop.ThrowIfCancellationRequested();
                try { await Step(order); }
                catch (Exception e) when (e is not OperationCanceledException) { Failed(order, e); }
            }
        }
        finally
        {
            running.Release();
        }
    }

    async Task Step(DeleteOrder order)
    {
        var account = order.Account;
        if (state.Store.BornOf(account) is not { } born)  // the rows are gone: what stayed of the pictures and folders
        {
            uploads.DeleteLeftovers(account);
            Done(account);
            return;
        }
        if (born != order.Born)  // an older server deleted it and a restore there took the id again: another account
        {
            uploads.Log($"account delete of {account}: the id is another account's now, the order is dropped");
            Done(account);
            return;
        }
        if (state.Store.AccountLocked(account)) return;  // a lock freezes its rows: the order waits for the unlock
        if (state.Clock() < order.Ts + Settle)
        {
            if (!early.Add(account)) return;
            try { Evidence(order); }
            catch (EvidenceException) { }  // logged and alerted by KeepEvidence; the tries are counted from the settle time on
            return;
        }
        var decided = Evidence(order);
        var gone = true;
        void Delete() => gone = uploads.Delete(account, decided, order.Tries);
        if (discord is not null && unlinked.Add(account)) await discord.UnlinkAsync(account, Delete);  // Discord's access is revoked first, with no push in between
        else Delete();
        if (!gone) throw new IOException("its pictures could not all be removed from the store");
        Done(account);
    }

    /// <summary>The evidence decision of the order: the archive written for it, or a fresh look (a hold placed meanwhile counts).</summary>
    Uploads.EvidenceKept Evidence(DeleteOrder order)
    {
        if (archived.TryGetValue(order.Account, out var mine)) return mine;
        if (order.Evidence is { } before) return new(before);
        using (state.RestoreLock(order.Account).Enter())
            mine = uploads.KeepEvidence(order.Account, told: order.Tries > 0);
        if (mine.Kind is { } kind)
        {
            archived[order.Account] = mine;
            state.Store.NoteDeleteEvidence(order.Account, kind);
        }
        return mine;
    }

    void Done(long account)
    {
        state.Store.EndDelete(account);
        archived.Remove(account);
        early.Remove(account);
        unlinked.Remove(account);
    }

    void Failed(DeleteOrder order, Exception e)
    {
        var tries = order.Tries + 1;
        var pause = Math.Min(30L << Math.Min(tries, 7), 3600);  // 1, 2, 4, 8, 16, 32 minutes, then every hour
        state.Store.NoteDeleteFailed(order.Account, tries, (long)state.Clock() + pause);
        uploads.Log($"account delete of {order.Account} failed (try {tries}), again in {pause / 60} min: {e.GetType().Name}: {e.Message}");
        if (e is not (EvidenceException or DeleteRefusedException or IOException or UnauthorizedAccessException or SqliteException)) ErrorReports.Capture(e, "account delete");
        if (tries == ReportAfter) uploads.Alert(Alerts.Text("\u26A0\uFE0F", "Account delete keeps failing", null, ("account", order.Account)));
    }
}

/// <summary>The orders in the database.</summary>
public static class DeleteOrders
{
    /// <summary>Stores the order and closes the account in one transaction: off the boards and out of every read of others, its sessions and tokens resolve to nothing. False when there is no such account.
    /// Ordering again changes nothing.</summary>
    public static bool OrderDelete(this Store store, long account, long now)
    {
        using var con = store.Open();
        con.Begin();
        if (con.Scalar("SELECT created_ts FROM accounts WHERE id = ?", account) is not long born)
        {
            con.Rollback();
            return false;
        }
        con.Exec("INSERT OR IGNORE INTO account_deletions (account_id, ts, next_ts, born) VALUES (?1, ?2, 0, ?3)", account, now, born);
        con.Exec("UPDATE accounts SET banned = ? WHERE id = ? AND banned <> 1", AccountDeletes.Flag, account);
        Aggregates.Rebuild(con, account);
        con.Commit();
        return true;
    }

    /// <summary>Is there an order for the account (or for the id of one whose rows are gone and whose pictures are not all yet)?</summary>
    public static bool DeletePending(this Store store, long account)
    {
        using var con = store.Open();
        return con.DeletePending(account);
    }

    /// <summary>As <see cref="DeletePending(Store, long)"/>, inside the caller's transaction.</summary>
    internal static bool DeletePending(this Db con, long account) => con.Scalar("SELECT 1 FROM account_deletions WHERE account_id = ?", account) is not null;

    /// <summary>The orders due at <paramref name="now"/>.</summary>
    public static List<DeleteOrder> DueDeletes(this Store store, long now)
    {
        using var con = store.Open();
        return [.. con.Rows("SELECT account_id, ts, next_ts, tries, evidence, born FROM account_deletions WHERE next_ts <= ? ORDER BY ts, account_id", now)
            .Select(r => new DeleteOrder((long)r[0], (long)r[1], (long)r[2], (int)(long)r[3], r[4] as string, (long)r[5]))];
    }

    public static void NoteDeleteEvidence(this Store store, long account, string kind)
    {
        using var con = store.Open();
        con.Exec("UPDATE account_deletions SET evidence = ?2 WHERE account_id = ?1", account, kind);
    }

    public static void NoteDeleteFailed(this Store store, long account, int tries, long next)
    {
        using var con = store.Open();
        con.Exec("UPDATE account_deletions SET tries = ?2, next_ts = ?3 WHERE account_id = ?1", account, tries, next);
    }

    public static void EndDelete(this Store store, long account)
    {
        using var con = store.Open();
        con.Exec("DELETE FROM account_deletions WHERE account_id = ?", account);
    }
}
