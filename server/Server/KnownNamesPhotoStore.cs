using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Resurgence.Server;

/// <summary>A store that also knows, per account, the names it holds, so a public route can answer "no such picture" for a name nobody stored without asking the bucket (#1876: a bucket bills a miss like a hit,
/// and a walk of wrong names has no session and no cap). The list of an account is made by one `List` on first use and kept in memory for <see cref="FreshMs"/>; every `Write`, `Delete` and `DeleteAccount` through this
/// object updates it at once, so a picture stored or removed after the list was made is seen at once. A write by another process (an admin command: a restore, a claim, an approved shot, `admin avatars`) is seen at once too, once
/// <see cref="Bind"/> gave the object the database it shares with them: every change bumps the account's counter (<see cref="Store.BumpPictureVersion"/>), and a list made at an older number is made again when a name is not on it (one
/// database read, no bucket call). The counter is bumped after the change, so a failed bump fails the picture write on purpose (it may have landed uncounted, and an uncounted write is stale until the hour is up): do not turn it into a swallow.
/// Concurrent requests for one account share one listing (a request that waits for it uses its result, or its failure). A listing that a write overlaps is made again (twice at most). A call that throws drops the list: the write may have landed.
/// A name that is on the list but reads back empty drops it. Without <see cref="Bind"/> (a test) only the hour's age and the object's own changes keep it current.
/// The bump order is not the bucket's order when two processes change one name at once, so a delete never edits the list: it drops it, and the next ask lists afresh and finds the truth; a write can only add a name, which a read then checks.
/// Memory: the names of at most <see cref="MaxAccounts"/> accounts, by account, not by name: with every account listed the lists hold every name in the bucket (195,000 in 2026-12, about 25 to 40 MB, growing with the automatic shots). ponytail: the cap is above the live accounts
/// (about 1,500 in 2026-12), but past it a traffic that cycles through every account clears every list again and again, a full listing (Class A) per request instead of the one read it saved: an LRU, or a higher cap, when accounts near it.
/// ponytail: two overlapping calls to one name of one account in this process (a delete and a re-create) can leave the list wrong until the next miss lists again; the writers of one account hold `State.PhotoLock`.
/// Only <see cref="Has"/> and <see cref="Names"/> use the list: every other read goes to the store as it always did.
/// Unknown names are refused here because no Cloudflare rate rule protects the open picture routes (the free plan has one rule, used for the whole site); the account-wide billing alert (docs/deploy.md, picture storage) tells of a flood.</summary>
public sealed class KnownNamesPhotoStore(IPhotoStore inner, Func<long>? ticks = null) : IPhotoStore
{
    const int MaxAccounts = 4096;
    const long FreshMs = 3_600_000;

    sealed class Entry
    {
        public HashSet<string>? Names;
        public long At, Writes, Version;
        public readonly object Fill = new();  // held while the account is listed: one listing at a time
        public long Failures;  // listings that threw
        public Exception? Failure;  // the last one: the requests that waited for it get it, they do not try again in turn
        public bool LimitedFailure;  // it was a listing with the shorter limits of a player's read: a caller without them lists for itself
    }

    readonly ConcurrentDictionary<long, Entry> entries = new();
    readonly Func<long> now = ticks ?? (() => Environment.TickCount64);
    Store? shared;

    /// <summary>How long a player's request waits for another request's listing of the same account before it is refused: these waits are outside the cap, and each holds a thread.</summary>
    public TimeSpan FillWait { get; init; } = PhotoReadLimits.Default.SlotWait;

    /// <summary>The store this one wraps.</summary>
    public IPhotoStore Inner => inner;

    /// <summary>Count every change in `store`'s database too, and look there for the changes of other processes.</summary>
    public void Bind(Store store) => shared = store;

    long VersionOf(long account) => shared?.PictureVersion(account) ?? 0;

    /// <summary>Is `name` one of the account's pictures (as of the list, which a write through this object keeps current)? No store call once the account's list is made; a name that is not on it is looked for again when another process changed the account's pictures.</summary>
    public bool Has(long account, string name) => Ask(account, names => names.Contains(name), found => found);

    /// <summary>The account's names that start with `prefix` (ordinal), in no order; current as of the account's counter.</summary>
    public IReadOnlyList<string> Names(long account, string prefix) => Ask(account, names => (IReadOnlyList<string>)[.. names.Where(n => n.StartsWith(prefix, StringComparison.Ordinal))], _ => false);

    /// <summary>`final`: an answer that needs no look at the counter (a name found stays found until it is read, and a read of a gone one drops the list).</summary>
    T Ask<T>(long account, Func<HashSet<string>, T> answer, Func<T, bool> final)
    {
        var entry = entries.GetOrAdd(account, _ =>
        {
            if (entries.Count >= MaxAccounts) entries.Clear();
            return new Entry();
        });
        if (Kept(entry, account, answer, final, out var kept)) return kept;
        long failures;
        lock (entry) failures = entry.Failures;
        if (!Monitor.TryEnter(entry.Fill, PictureReads.PlayerWaits.Value ? FillWait : Timeout.InfiniteTimeSpan))
            throw new PictureReadRefused("the account's pictures are being listed");
        try
        {
            if (Kept(entry, account, answer, final, out kept)) return kept;  // the request that held the lock listed
            lock (entry)
                if (entry.Failures != failures && (PictureReads.PlayerWaits.Value || !entry.LimitedFailure)) ExceptionDispatchInfo.Throw(entry.Failure!);  // the listing this request waited for failed: so does it, a bucket outage costs one timeout, not one each
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    long written;
                    lock (entry) written = entry.Writes;
                    var seen = VersionOf(account);  // before the listing: a change that lands during it is newer than this
                    var listed = inner.List(account).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                    lock (entry)
                    {
                        if (entry.Writes == written)
                        {
                            entry.Names = listed;
                            entry.At = now();
                            entry.Version = seen;
                            return answer(listed);
                        }
                        if (attempt == 1) return answer(listed);  // still overlapped: this answer only, nothing kept
                    }
                }
            }
            catch (Exception e)
            {
                lock (entry)
                {
                    entry.Failures++;
                    entry.Failure = e;
                    entry.LimitedFailure = PictureReads.PlayerWaits.Value;
                }
                throw;
            }
        }
        finally
        {
            Monitor.Exit(entry.Fill);
        }
    }

    /// <summary>The answer from the list when it is fresh and, unless `final` says it needs no look, no other process changed the account since it was made.</summary>
    bool Kept<T>(Entry entry, long account, Func<HashSet<string>, T> answer, Func<T, bool> final, out T found)
    {
        long held;
        lock (entry)
        {
            if (entry.Names is not { } names || now() - entry.At >= FreshMs)
            {
                found = default!;
                return false;
            }
            found = answer(names);
            held = entry.Version;
        }
        return final(found) || held == VersionOf(account);
    }

    /// <summary>Run a change of the store, then count it and tell the account's list. The list is looked up after the call: a list made while the call ran is told too (or made again, <see cref="Ask"/>).
    /// `update` null (a delete): the list is dropped, not edited (<see cref="KnownNamesPhotoStore"/>).</summary>
    T Changed<T>(long account, Func<T> call, Action<HashSet<string>>? update)
    {
        T result;
        long? version;
        try
        {
            result = call();
            version = shared?.BumpPictureVersion(account);
        }
        catch
        {
            Touch(account, null);  // the change may have landed, and may be uncounted
            throw;
        }
        Touch(account, update is null ? null : names =>
        {
            update(names);
            return true;
        }, version);
        return result;
    }

    /// <summary>Tell the account's list (if any) of a change: `update` (true: the list stays) or, without one or when it says no, drop the list. `version` is the counter after this change; the list takes it when no other process changed the account meanwhile.</summary>
    void Touch(long account, Func<HashSet<string>, bool>? update, long? version = null)
    {
        if (!entries.TryGetValue(account, out var entry)) return;
        lock (entry)
        {
            entry.Writes++;
            if (update is not null && entry.Names is { } names && update(names))
            {
                if (version == entry.Version + 1) entry.Version = version.Value;  // ours was the only change since the list: it is current
            }
            else entry.Names = null;
        }
    }

    /// <summary>A name the list has and the store has not: the list is wrong, drop it.</summary>
    void Gone(long account, string name)
    {
        if (entries.TryGetValue(account, out var entry))
            lock (entry)
                if (entry.Names is { } names && names.Contains(name))
                {
                    entry.Writes++;
                    entry.Names = null;
                }
    }

    public PhotoInfo? Stat(long account, string name)
    {
        var info = inner.Stat(account, name);
        if (info is null) Gone(account, name);
        return info;
    }

    public byte[]? Read(long account, string name)
    {
        var bytes = inner.Read(account, name);
        if (bytes is null) Gone(account, name);
        return bytes;
    }

    public bool Write(long account, string name, byte[] bytes, bool overwrite = true) => Changed(account, () => inner.Write(account, name, bytes, overwrite), names => names.Add(name));

    public bool Delete(long account, string name) => Changed(account, () => inner.Delete(account, name), null);

    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "") => inner.List(account, prefix);

    public int DeleteAccount(long account) => Changed(account, () => inner.DeleteAccount(account), null);

    public IEnumerable<long> Accounts() => inner.Accounts();

    public IEnumerable<long> CardFolders() => inner.CardFolders();
}
