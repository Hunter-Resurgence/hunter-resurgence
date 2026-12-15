using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;

namespace Resurgence.Server.Tests;

/// <summary>An <see cref="IPhotoStore"/> in a dictionary. It counts the calls per method (<see cref="Calls"/>: assert "one List, no Stat per picture"),
/// can hold a method until a test lets it go (<see cref="Hold"/>) and can make a method throw (<see cref="Fail"/>). A call is counted before it is held or failed.</summary>
public sealed class MemoryPhotoStore : IPhotoStore
{
    readonly Dictionary<(long, string), (byte[] Bytes, DateTime At)> files = [];
    readonly ConcurrentDictionary<string, int> calls = new();
    readonly ConcurrentDictionary<string, ManualResetEventSlim> holds = new();
    readonly ConcurrentDictionary<string, Exception> failures = new();

    public int Calls(string method) => calls.GetValueOrDefault(method);

    /// <summary>Calls of `method` block until the returned event is set.</summary>
    public ManualResetEventSlim Hold(string method) => holds[method] = new ManualResetEventSlim(false);

    /// <summary>Calls of `method` throw `error` from now on.</summary>
    public void Fail(string method, Exception error) => failures[method] = error;

    void Enter(string method)
    {
        calls.AddOrUpdate(method, 1, (_, n) => n + 1);
        if (holds.TryGetValue(method, out var gate))
            gate.Wait();
        if (failures.TryGetValue(method, out var error))
            throw error;
    }

    static string Md5(byte[] b) => Convert.ToHexStringLower(MD5.HashData(b));

    public PhotoInfo? Stat(long account, string name)
    {
        Enter(nameof(Stat));
        PhotoStores.CheckName(name);
        lock (files)
            return files.TryGetValue((account, name), out var f) ? new PhotoInfo(name, f.Bytes.Length, f.At, Md5(f.Bytes)) : null;
    }

    public byte[]? Read(long account, string name)
    {
        Enter(nameof(Read));
        PhotoStores.CheckName(name);
        lock (files)
            return files.TryGetValue((account, name), out var f) ? [.. f.Bytes] : null;
    }

    public bool Write(long account, string name, byte[] bytes, bool overwrite = true)
    {
        Enter(nameof(Write));
        PhotoStores.CheckName(name);
        lock (files)
        {
            if (!overwrite && files.ContainsKey((account, name)))
                return false;
            files[(account, name)] = ([.. bytes], DateTime.UtcNow);
            return true;
        }
    }

    public bool Delete(long account, string name)
    {
        Enter(nameof(Delete));
        PhotoStores.CheckName(name);
        lock (files)
            return files.Remove((account, name));
    }

    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
    {
        Enter(nameof(List));
        lock (files)
            return [.. files.Where(f => f.Key.Item1 == account && f.Key.Item2.StartsWith(prefix, StringComparison.Ordinal))
                .Select(f => new PhotoInfo(f.Key.Item2, f.Value.Bytes.Length, f.Value.At, null))
                .OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    public int DeleteAccount(long account)
    {
        Enter(nameof(DeleteAccount));
        lock (files)
            return files.Keys.Where(k => k.Item1 == account).ToList().Count(k => files.Remove(k));
    }

    public IEnumerable<long> Accounts()
    {
        Enter(nameof(Accounts));
        lock (files)
            return [.. files.Keys.Select(k => k.Item1).Distinct()];
    }
}
