using System.Collections.Concurrent;

namespace Resurgence.Server;

/// <summary>A store that also knows, per account, the names it holds, so a public route can answer "no such picture" for a name nobody stored without asking the bucket (#1876: a bucket bills a miss like a hit,
/// and a walk of wrong names has no session and no cap). The list of an account is made by one `List` on first use and kept in memory for <see cref="FreshMs"/>; every `Write`, `Delete` and `DeleteAccount` through this
/// object updates it at once, so a picture stored or removed after the list was made is seen at once. Another process that writes the bucket (an admin command) shows after the hour. A listing that a write overlaps is
/// made again (twice at most). A call that throws drops the list: the write may have landed. Memory: the names of at most <see cref="MaxAccounts"/> accounts; past that every list is dropped, and made again on use.
/// ponytail: two overlapping writes of one name to one account (a delete and a re-create) can leave the list wrong until the hour is up; names are written once and no flow does that.
/// Only <see cref="Has"/> and <see cref="Names"/> use the list: every other read goes to the store as it always did.</summary>
public sealed class KnownNamesPhotoStore(IPhotoStore inner, Func<long>? ticks = null) : IPhotoStore
{
    const int MaxAccounts = 4096;
    const long FreshMs = 3_600_000;

    sealed class Entry
    {
        public HashSet<string>? Names;
        public long At, Writes;
    }

    readonly ConcurrentDictionary<long, Entry> entries = new();
    readonly Func<long> now = ticks ?? (() => Environment.TickCount64);

    /// <summary>The store this one wraps.</summary>
    public IPhotoStore Inner => inner;

    /// <summary>Is `name` one of the account's pictures (as of the list, which a write through this object keeps current)? No store call once the account's list is made.</summary>
    public bool Has(long account, string name) => Ask(account, names => names.Contains(name));

    /// <summary>The account's names that start with `prefix` (ordinal), in no order.</summary>
    public IReadOnlyList<string> Names(long account, string prefix) => Ask(account, names => (IReadOnlyList<string>)[.. names.Where(n => n.StartsWith(prefix, StringComparison.Ordinal))]);

    T Ask<T>(long account, Func<HashSet<string>, T> answer)
    {
        var entry = entries.GetOrAdd(account, _ =>
        {
            if (entries.Count >= MaxAccounts) entries.Clear();
            return new Entry();
        });
        for (var attempt = 0; ; attempt++)
        {
            long written;
            lock (entry)
            {
                if (entry.Names is { } kept && now() - entry.At < FreshMs) return answer(kept);
                written = entry.Writes;
            }
            var listed = inner.List(account).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            lock (entry)
            {
                if (entry.Writes == written)
                {
                    entry.Names = listed;
                    entry.At = now();
                    return answer(listed);
                }
                if (attempt == 1) return answer(listed);  // still overlapped: this answer only, nothing kept
            }
        }
    }

    /// <summary>Run a change of the store, then tell the account's list. The list is looked up after the call: a list made while the call ran is told too (or made again, <see cref="Ask"/>).</summary>
    T Changed<T>(long account, Func<T> call, Action<HashSet<string>> update)
    {
        var done = false;
        try
        {
            var result = call();
            done = true;
            return result;
        }
        finally
        {
            if (entries.TryGetValue(account, out var entry))
                lock (entry)
                {
                    entry.Writes++;
                    if (done && entry.Names is { } names) update(names);
                    else entry.Names = null;
                }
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
