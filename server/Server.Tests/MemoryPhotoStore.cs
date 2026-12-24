using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;

namespace Resurgence.Server.Tests;

/// <summary>An <see cref="IPhotoStore"/> in a dictionary. It counts the calls per method (<see cref="Calls"/>: assert "one List, no Stat per picture"),
/// can hold a method until a test lets it go (<see cref="Hold"/>) and can make a method throw (<see cref="Fail"/>). A call is counted before it is held or failed, and which calls fail is decided by that count (the order they arrive in, not the order they leave the gate).</summary>
public sealed class MemoryPhotoStore : IPhotoStore
{
    readonly Dictionary<(long, string), (byte[] Bytes, DateTime At)> files = [];
    readonly ConcurrentDictionary<string, int> calls = new();
    readonly ConcurrentDictionary<string, ManualResetEventSlim> holds = new();
    readonly ConcurrentDictionary<string, (Exception Error, int Skip, int Times)> failures = new();

    public int Calls(string method) => calls.GetValueOrDefault(method);

    /// <summary>The prefix of every <see cref="List"/> call, in order.</summary>
    public ConcurrentQueue<string> ListedPrefixes { get; } = new();

    /// <summary>Calls of `method` block until the returned event is set.</summary>
    public ManualResetEventSlim Hold(string method) => holds[method] = new ManualResetEventSlim(false);

    /// <summary>Calls of `method` throw `error` from now on; with `skip` the first calls of the method (counted from the start) pass, with `times` only that many calls throw.</summary>
    public void Fail(string method, Exception error, int skip = 0, int times = int.MaxValue) => failures[method] = (error, skip, times);

    /// <summary>Calls of `method` no longer throw.</summary>
    public void Heal(string method) => failures.TryRemove(method, out _);

    void Enter(string method)
    {
        var nth = calls.AddOrUpdate(method, 1, (_, n) => n + 1);
        if (holds.TryGetValue(method, out var gate))
            gate.Wait();
        if (failures.TryGetValue(method, out var f) && nth > f.Skip && nth - f.Skip <= f.Times)
            throw f.Error;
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
        ListedPrefixes.Enqueue(prefix);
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

    public IEnumerable<long> CardFolders()
    {
        lock (files)
            return [.. files.Keys.Select(k => k.Item1).Where(a => a < 0).Select(a => -a).Distinct()];
    }
}
