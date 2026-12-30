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
    /// The wait grows with the gallery (<see cref="WaitFor"/>).</summary>
    public const long Settle = 120;

    /// <summary>The longest wait.</summary>
    public const long MaxWait = 7200;

    /// <summary>The seconds after the order before anything goes: the wait grows with the gallery, from <see cref="Settle"/> to <see cref="MaxWait"/>.</summary>
    public static long WaitFor(long rows) => Math.Clamp((rows + 1) / 2, Settle, MaxWait);

    /// <summary>The seconds between two looks at a waiting order's evidence.</summary>
    const long Look = 60;

    /// <summary>The orders worked on at once, so that one whose store calls hang does not hold up the others.</summary>
    const int AtOnce = 4;

    /// <summary>The failed tries after which the operator is told, once per order (15 minutes after the first).</summary>
    const int ReportAfter = 5;

    static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    readonly SemaphoreSlim slots = new(AtOnce, AtOnce);
    readonly Dictionary<long, Task> inFlight = [];
    readonly ConcurrentDictionary<long, long> looks = new();  // a waiting order's next look at its evidence
    readonly ConcurrentDictionary<long, bool> unlinked = new();  // Discord's side done once
    readonly ConcurrentDictionary<long, bool> unnoted = new();  // orders whose failure could not be written down: reported once until one can

    /// <summary>At every start, also after a rollback to an older server and back. An order whose id is another account's by now (the older server deleted the account, and a new player or a restore has the id) is
    /// dropped and changes nothing on that account. Every account with an order is closed again, whatever an older server's `admin unban` did. An account at <see cref="Flag"/> with no order stays as it is:
    /// the older server may have moved a closed account to another id (an approved backup), and it must not open (<see cref="ReportClosed"/>).</summary>
    public static void Migrate(Db con) => con.Script($"""
        CREATE TABLE IF NOT EXISTS account_deletions (account_id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, next_ts INTEGER NOT NULL, tries INTEGER NOT NULL DEFAULT 0, evidence TEXT, born INTEGER NOT NULL, wait INTEGER NOT NULL);
        DELETE FROM account_deletions WHERE EXISTS (SELECT 1 FROM accounts a WHERE a.id = account_deletions.account_id AND a.created_ts <> account_deletions.born);
        UPDATE accounts SET banned = {Flag} WHERE banned IN (0, {Locks.Flag}) AND id IN (SELECT account_id FROM account_deletions);
        """);

    /// <summary>Tells the operator, once a start, of each account that is closed with no order.</summary>
    public void ReportClosed()
    {
        foreach (var account in state.Store.ClosedWithNoOrder())
        {
            uploads.Log($"account {account} is closed with no delete order and stays closed; admin revoke {account} --delete --apply deletes it (the player had asked for that; without --apply it only shows what would go), admin unlock-account {account} opens it");
            uploads.Alert(Alerts.Text("\u26A0\uFE0F", "Account closed with no delete order", $"admin revoke {account} --delete", ("account", account))
                          + $"\nit needs `--apply` (without it only a dry run); the player had asked for the delete; to open the account instead: `admin unlock-account {account}`");
        }
    }

    /// <summary>The server's loop, until it stops.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        using var tick = new PeriodicTimer(Every);
        var told = false;
        var broken = false;  // a fault that stays is reported once, not at every tick
        try
        {
            while (await tick.WaitForNextTickAsync(stop))  // the orders a stop left are taken up at the first tick
                try
                {
                    if (!told)
                    {
                        told = true;
                        ReportClosed();
                    }
                    Start(stop);  // not awaited: an order that takes long does not hold up the next tick
                    broken = false;
                }
                catch (Exception e)  // the next tick
                {
                    if (!broken) Broke(e);
                    broken = true;
                }
        }
        catch (OperationCanceledException) { }
        await UnderWay();
    }

    Task UnderWay()
    {
        lock (inFlight) return Task.WhenAll(inFlight.Values);
    }

    /// <summary>One step of every order that is due, and the end of the steps under way.</summary>
    public async Task RunDueAsync(CancellationToken stop = default)
    {
        await UnderWay();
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
                catch (Exception e)
                {
                    Failed(order, e);
                    unnoted.TryRemove(order.Account, out _);
                }
            }
            finally
            {
                slots.Release();
            }
        }
        catch (OperationCanceledException) { }  // the server stops: the next start takes the order up
        catch (Exception e)  // the failure could not be noted: the next tick
        {
            if (unnoted.TryAdd(order.Account, true)) Broke(e);
        }
        finally
        {
            lock (inFlight) inFlight.Remove(order.Account);
        }
    }

    void Broke(Exception e)
    {
        Console.Error.WriteLine($"account deletes: {e.GetType().Name}: {e.Message}");  // as the server's other loops: apart from the operator's lines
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
            var now = (long)state.Clock();
            if (now < looks.GetValueOrDefault(account)) return;
            looks[account] = now + Look;
            try  // a file that came since the last look is archived
            {
                var found = Evidence(order);
                if (order.Evidence is not null)
                    using (state.RestoreLock(account).Enter())
                        uploads.ArchiveLate(account, found, told: false);
            }
            catch (EvidenceException) { }  // logged and alerted by the archive; the next look tries again, and the tries are counted from the end of the wait on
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
        looks.TryRemove(account, out _);
        unlinked.TryRemove(account, out _);
        unnoted.TryRemove(account, out _);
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
        var rows = (long)con.Scalar("SELECT (SELECT COUNT(*) FROM photos WHERE account_id = $a) + (SELECT COUNT(*) FROM local_shots WHERE account_id = $a AND state = 'review')")!;
        con.Exec("INSERT OR IGNORE INTO account_deletions (account_id, ts, next_ts, born, wait) VALUES (?1, ?2, 0, ?3, ?4)", account, now, born, AccountDeletes.WaitFor(rows));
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

    /// <summary>The accounts at <see cref="AccountDeletes.Flag"/> that no order is for.</summary>
    public static List<long> ClosedWithNoOrder(this Store store)
    {
        using var con = store.Open();
        return [.. con.Rows("SELECT id FROM accounts WHERE banned = ? AND id NOT IN (SELECT account_id FROM account_deletions) ORDER BY id", AccountDeletes.Flag).Select(r => (long)r[0]!)];
    }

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
