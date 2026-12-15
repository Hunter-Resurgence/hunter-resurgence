// temporary stub (#1844 owns this file)
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

public sealed class MemoryPhotoStore : IPhotoStore
{
    readonly ConcurrentDictionary<(long, string), (byte[] Bytes, DateTime At)> files = new();

    public PhotoInfo? Stat(long account, string name) => files.TryGetValue((account, PhotoStores.CheckName(name)), out var f) ? new(name, f.Bytes.Length, f.At, Convert.ToHexStringLower(MD5.HashData(f.Bytes))) : null;

    public byte[]? Read(long account, string name) => files.TryGetValue((account, PhotoStores.CheckName(name)), out var f) ? f.Bytes : null;

    public bool Write(long account, string name, byte[] bytes, bool overwrite = true)
    {
        PhotoStores.CheckName(name);
        if (!overwrite) return files.TryAdd((account, name), (bytes, DateTime.UtcNow));
        files[(account, name)] = (bytes, DateTime.UtcNow);
        return true;
    }

    public bool Delete(long account, string name) => files.TryRemove((account, PhotoStores.CheckName(name)), out _);

    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "") =>
        [.. files.Where(f => f.Key.Item1 == account && f.Key.Item2.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(f => f.Key.Item2, StringComparer.Ordinal).Select(f => new PhotoInfo(f.Key.Item2, f.Value.Bytes.Length, f.Value.At, null))];

    public int DeleteAccount(long account) => files.Keys.Where(k => k.Item1 == account).Count(k => files.TryRemove(k, out _));

    public IEnumerable<long> Accounts() => files.Keys.Select(k => k.Item1).Distinct();
}
