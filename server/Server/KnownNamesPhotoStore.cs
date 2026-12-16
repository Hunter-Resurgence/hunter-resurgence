using System.Collections.Concurrent;

namespace Resurgence.Server;

/// <summary>A store that also knows, per account, the names it holds, so a public route can answer "no such picture" for a name nobody stored without asking the bucket (#1876: a bucket bills a miss like a hit,
/// and a walk of wrong names has no session and no cap). The list of an account is made by one `List` on first use and kept in memory for <see cref="FreshMs"/>; every `Write`, `Delete` and `DeleteAccount` through this
/// object updates it at once, so a picture stored or removed after the list was made is seen at once. A write by another process (an admin command: a restore, a claim, an approved shot, `admin avatars`) is seen at once too, once
/// <see cref="Bind"/> gave the object the database it shares with them: every change bumps the account's counter (<see cref="Store.BumpPictureVersion"/>), and a list made at an older number is made again when a name is not on it (one
/// database read, no bucket call). A listing that a write overlaps is made again (twice at most). A call that throws drops the list: the write may have landed. Without <see cref="Bind"/> (a test) only the hour's age and the
/// object's own changes keep it current.
/// Memory: the names of at most <see cref="MaxAccounts"/> accounts, by account, not by name (a heavy account keeps all of its names). ponytail: the cap is above the live accounts (about 1,500 in 2026-12), but past it a
/// traffic that cycles through every account clears every list again and again, a full listing (Class A) per request instead of the one read it saved: an LRU, or a higher cap, when accounts near it.
/// ponytail: two overlapping calls to one name of one account in this process (a delete and a re-create) can leave the list wrong until the hour is up; the writers of one account hold `State.PhotoLock`.
/// Only <see cref="Has"/> and <see cref="Names"/> use the list: every other read goes to the store as it always did.</summary>
public sealed class KnownNamesPhotoStore(IPhotoStore inner, Func<long>? ticks = null) : IPhotoStore
{
    const int MaxAccounts = 4096;
    const long FreshMs = 3_600_000;

    sealed class Entry
    {
        public HashSet<string>? Names;
        public long At, Writes, Version;
    }

    readonly ConcurrentDictionary<long, Entry> entries = new();
    readonly Func<long> now = ticks ?? (() => Environment.TickCount64);
    Store? shared;

    /// <summary>The store this one wraps.</summary>
    public IPhotoStore Inner => inner;

    /// <summary>Count every change in `store`'s database too, and look there for the changes of other processes.</summary>
    public void Bind(Store store) => shared = store;

    long VersionOf(long account) => shared?.PictureVersion(account) ?? 0;

    /// <summary>Is `name` one of the account's pictures (as of the list, which a write through this object keeps current)? No store call once the account's list is made; a name that is not on it is looked for again when another process changed the account's pictures.</summary>
    public bool Has(long account, string name) => Ask(account, names => names.Contains(name), found => found);

    /// <summary>The account's names that start with `prefix` (ordinal), in no order; current as of the account's counter.</summary>
    public IReadOnlyList<string> Names(long account, string prefix) => Ask(account, names => (IReadOnlyList<string>)[.. names.Where(n => n.StartsWith(prefix, StringComparison.Ordinal))], _ => false);

    /// <summary>`final`: an answer that needs no look at the counter (a name found stays found until it is read, and a read of a gone one is a miss).</summary>
    T Ask<T>(long account, Func<HashSet<string>, T> answer, Func<T, bool> final)
    {
        var entry = entries.GetOrAdd(account, _ =>
        {
            if (entries.Count >= MaxAccounts) entries.Clear();
            return new Entry();
        });
        for (var attempt = 0; ; attempt++)
        {
            long written, held = 0;
            T? kept = default;
            var fresh = false;
            lock (entry)
            {
                written = entry.Writes;
                if (entry.Names is { } names && now() - entry.At < FreshMs)
                {
                    kept = answer(names);
                    held = entry.Version;
                    fresh = true;
                }
            }
            if (fresh && (final(kept!) || held == VersionOf(account))) return kept!;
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

    /// <summary>Run a change of the store, then count it and tell the account's list. The list is looked up after the call: a list made while the call ran is told too (or made again, <see cref="Ask"/>).</summary>
    T Changed<T>(long account, Func<T> call, Action<HashSet<string>> update)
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
        Touch(account, names =>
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

    public PhotoInfo? Stat(long account, string name) => inner.Stat(account, name);

    public byte[]? Read(long account, string name) => inner.Read(account, name);

    public bool Write(long account, string name, byte[] bytes, bool overwrite = true) => Changed(account, () => inner.Write(account, name, bytes, overwrite), names => names.Add(name));

    public bool Delete(long account, string name) => Changed(account, () => inner.Delete(account, name), names => names.Remove(name));

    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "") => inner.List(account, prefix);

    public int DeleteAccount(long account) => Changed(account, () => inner.DeleteAccount(account), names => names.Clear());

    public IEnumerable<long> Accounts() => inner.Accounts();
}
