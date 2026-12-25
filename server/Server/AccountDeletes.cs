// Account deletes (docs/server/restore.md#what-a-delete-keeps): `POST /account/delete` stores an order and closes the account (OrderDelete) and answers; the worker here then does what Uploads.Delete does,
// and again until it went through. An order is a row of `account_deletions`, so a restart goes on with it. It is not taken back.
using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Resurgence.Server;

/// <summary>An open order: when it was made, when it is tried next, the tries that failed, the kind of the evidence archive written for it (null: none yet), the account's `created_ts` and the seconds after <see cref="Ts"/> before anything goes.</summary>
public sealed record DeleteOrder(long Account, long Ts, long Next, int Tries, string? Evidence, long Born, long Wait);

public sealed class AccountDeletes(State state, Uploads uploads, LinkedRoles? discord)
{
    /// <summary>`accounts.banned` of an account with an order (1 is a ban, <see cref="Locks.Flag"/> a lock): every read that leaves a banned account out leaves it out with no check of its own, and an older
    /// server takes it for a ban, so a rollback does not open the account again. What is the ban's alone (`banned = 1`, the addresses kept for it) is not the order's.</summary>
    public const long Flag = 3;

    /// <summary>The least seconds after the order before the account's Discord roles, pictures and rows go: a request that was running when the account closed has ended by then, and its writes go with the rest.
    /// The wait grows with the gallery (<see cref="WaitFor"/>). The evidence archive, when one is due, is written before, at once.</summary>
    public const long Settle = 120;

    /// <summary>The longest wait: that of 14,400 pictures, and the longest pause between two tries.</summary>
    public const long MaxWait = 3600;

    /// <summary>The seconds after the order before anything goes: 250 ms a picture, from <see cref="Settle"/> to <see cref="MaxWait"/>.</summary>
    public static long WaitFor(long pictures) => Math.Clamp((pictures + 3) / 4, Settle, MaxWait);

    /// <summary>The orders worked on at once, so that one whose store calls hang does not hold up the others.</summary>
    const int AtOnce = 4;

    /// <summary>The failed tries after which the operator is told, once per order (15 minutes after the first).</summary>
    const int ReportAfter = 5;

    static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    readonly SemaphoreSlim slots = new(AtOnce, AtOnce);
    readonly Dictionary<long, Task> inFlight = [];
    readonly ConcurrentDictionary<long, bool> early = new(), unlinked = new();  // the archive's try before the wait is over, made once; Discord's side done once

    /// <summary>At every start, also after a rollback to an older server and back: an order whose id is another account's by now is dropped; every account with an order is closed, whatever an older
    /// server's `admin unban` did; and an account closed with no order is opened again.</summary>
    public static void Migrate(Db con)
    {
        con.Script($"""
            CREATE TABLE IF NOT EXISTS account_deletions (account_id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, next_ts INTEGER NOT NULL, tries INTEGER NOT NULL DEFAULT 0, evidence TEXT, born INTEGER NOT NULL, wait INTEGER NOT NULL);
            DELETE FROM account_deletions WHERE EXISTS (SELECT 1 FROM accounts a WHERE a.id = account_deletions.account_id AND a.created_ts <> account_deletions.born);
            UPDATE accounts SET banned = {Flag} WHERE banned IN (0, {Locks.Flag}) AND id IN (SELECT account_id FROM account_deletions);
            """);
        foreach (var r in con.Rows("SELECT a.id, EXISTS (SELECT 1 FROM locked_accounts l WHERE l.steam_id64 = a.steam_id64) FROM accounts a WHERE a.banned = ? AND a.id NOT IN (SELECT account_id FROM account_deletions)", Flag).ToList())
        {
            var id = (long)r[0];
            Console.WriteLine($"account deletes: account {id} was closed with no order, opened again");
            con.Exec("UPDATE accounts SET banned = ? WHERE id = ?", (long)r[1] == 1 ? Locks.Flag : 0L, id);
            Aggregates.Rebuild(con, id);
        }
    }

    /// <summary>The server's loop, until it stops.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        using var tick = new PeriodicTimer(Every);
        try
        {
            while (await tick.WaitForNextTickAsync(stop))  // the orders a stop left are taken up at the first tick
                try { Start(stop); }  // not awaited: an order that takes long does not hold up the next tick
                catch (Exception e)  // the next tick
                {
                    Broke(e);
                }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One step of every order that is due, and the end of the steps under way.</summary>
    public async Task RunDueAsync(CancellationToken stop = default)
    {
        Task[] before;
        lock (inFlight) before = [.. inFlight.Values];
        await Task.WhenAll(before);
        await Task.WhenAll(Start(stop));
    }

    // a step for every due order that has none under way; returns the steps of all the due ones
    List<Task> Start(CancellationToken stop)
    {
        var steps = new List<Task>();
        lock (inFlight)
            foreach (var order in state.Store.DueDeletes((long)state.Clock()))
            {
                if (!inFlight.TryGetValue(order.Account, out var step))
                    inFlight[order.Account] = step = Task.Run(() => Work(order, stop), CancellationToken.None);
                steps.Add(step);
            }
        return steps;
    }

    async Task Work(DeleteOrder order, CancellationToken stop)
    {
        try
        {
            await slots.WaitAsync(stop);
            try
            {
                try { await Step(order); }
                catch (Exception e) { Failed(order, e); }
            }
            finally
            {
                slots.Release();
            }
        }
        catch (OperationCanceledException) { }  // the server stops: the next start takes the order up
        catch (Exception e) { Broke(e); }  // the failure could not be noted: the next tick
        finally
        {
            lock (inFlight) inFlight.Remove(order.Account);
        }
    }

    void Broke(Exception e)
    {
        uploads.Log($"account deletes: {e.GetType().Name}: {e.Message}");
        ErrorReports.Capture(e, "account deletes");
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
        if (born != order.Born)  // the id is another account's: nothing of it is the order's
        {
            uploads.Log($"account delete of {account}: the id is another account's now, the order is dropped");
            Done(account);
            return;
        }
        if (state.Store.AccountLocked(account)) return;  // a lock freezes its rows: the order waits for the unlock
        if (state.Clock() < order.Ts + order.Wait)
        {
            if (!early.TryAdd(account, true)) return;
            try { Evidence(order); }
            catch (EvidenceException) { }  // logged and alerted by KeepEvidence; the tries are counted from the end of the wait on
            return;
        }
        var decided = Evidence(order);
        if (discord is not null && !unlinked.ContainsKey(account))
        {
            await discord.UnlinkAsync(account, () => { });  // Discord's access is revoked first; the pictures go outside Discord's gate, which other orders wait for
            unlinked[account] = true;
        }
        if (!uploads.Delete(account, decided, order.Tries)) throw new IOException("its pictures could not all be removed from the store");
        Done(account);
    }

    /// <summary>The evidence decision of the order: its one archive, or a fresh look (a hold placed meanwhile counts).</summary>
    Uploads.EvidenceKept Evidence(DeleteOrder order)
    {
        var file = Resurgence.Server.Evidence.Name(order.Account, DateTimeOffset.FromUnixTimeSeconds(order.Ts));
        if (order.Evidence is { } before) return new(before, file);  // the delete writes it again when something came since
        Uploads.EvidenceKept mine;
        using (state.RestoreLock(order.Account).Enter())
            mine = uploads.KeepEvidence(order.Account, told: order.Tries > 0, file);
        if (mine.Kind is { } kind) state.Store.NoteDeleteEvidence(order.Account, kind);
        return mine;
    }

    void Done(long account)
    {
        state.Store.EndDelete(account);
        early.TryRemove(account, out _);
        unlinked.TryRemove(account, out _);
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
        using var con = store.Open(account);
        con.Begin();
        if (con.Scalar("SELECT created_ts FROM accounts WHERE id = ?", account) is not long born)
        {
            con.Rollback();
            return false;
        }
        var pictures = (long)con.Scalar("SELECT (SELECT COUNT(*) FROM photos WHERE account_id = $a) + (SELECT COUNT(*) FROM local_shots WHERE account_id = $a AND state = 'review')")!;
        con.Exec("INSERT OR IGNORE INTO account_deletions (account_id, ts, next_ts, born, wait) VALUES (?1, ?2, 0, ?3, ?4)", account, now, born, AccountDeletes.WaitFor(pictures));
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
        return [.. con.Rows("SELECT account_id, ts, next_ts, tries, evidence, born, wait FROM account_deletions WHERE next_ts <= ? ORDER BY tries, ts, account_id", now)
            .Select(r => new DeleteOrder((long)r[0], (long)r[1], (long)r[2], (int)(long)r[3], r[4] as string, (long)r[5], (long)r[6]))];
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
