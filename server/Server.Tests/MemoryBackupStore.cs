using System.Security.Cryptography;

namespace Resurgence.Server.Tests;

/// <summary>An <see cref="IBackupStore"/> in a dictionary, for the tests of everything that uses a backup store. It keeps the contract of <see cref="R2BackupStore"/>: bad keys are an ArgumentException, `Put` of an existing key is false and changes nothing,
/// a file over <see cref="BackupStores.MaxSinglePut"/> or an MD5 that is not the file's is an <see cref="R2Exception"/>, `Get` writes a new file.
/// <see cref="Locked"/> makes `Delete` answer false, as a bucket with a lock rule does (a `Put` of an existing key is false either way, as R2BackupStore answers R2's 412 and the lock's 409); <see cref="Fault"/> makes a call throw (asked first with the method name and the key); <see cref="Calls"/> lists every call as `Method key`.</summary>
sealed class MemoryBackupStore : IBackupStore
{
    readonly object gate = new();
    readonly SortedDictionary<string, (byte[] Bytes, DateTime Modified)> objects = new(StringComparer.Ordinal);

    /// <summary>True: `Delete` is refused (false) and nothing is deleted.</summary>
    public bool Locked { get; set; }

    /// <summary>Asked with ("Put", key), ("Stat", key), ("List", prefix), ("Get", key) or ("Delete", key); a non-null exception is thrown instead of the call.</summary>
    public Func<string, string, Exception?>? Fault { get; set; }

    public List<string> Calls { get; } = [];

    public IReadOnlyDictionary<string, byte[]> Objects { get { lock (gate) return objects.ToDictionary(o => o.Key, o => o.Value.Bytes); } }

    /// <summary>An object put there without a call; `modifiedUtc` defaults to now.</summary>
    public void Seed(string key, byte[] bytes, DateTime? modifiedUtc = null)
    {
        lock (gate) objects[BackupStores.CheckKey(key)] = (bytes, modifiedUtc ?? DateTime.UtcNow);
    }

    void Enter(string method, string key, bool prefix = false)
    {
        BackupStores.CheckKey(key, prefix);
        lock (gate) Calls.Add($"{method} {key}");
        if (Fault?.Invoke(method, key) is { } fault) throw fault;
    }

    static BackupObject Info(string key, (byte[] Bytes, DateTime Modified) o) => new(key, o.Bytes.Length, o.Modified, Convert.ToHexStringLower(MD5.HashData(o.Bytes)));

    public BackupObject? Stat(string key)
    {
        Enter("Stat", key);
        lock (gate) return objects.TryGetValue(key, out var o) ? Info(key, o) : null;
    }

    public bool Put(string key, string file, string md5Hex)
    {
        BackupStores.CheckKey(key);
        BackupStores.CheckMd5(md5Hex);
        Enter("Put", key);
        var length = new FileInfo(file).Length;
        if (length > BackupStores.MaxSinglePut) throw new R2Exception($"R2 PutObject: {length} bytes is over the single-PUT limit ({BackupStores.MaxSinglePut} bytes)");
        var bytes = File.ReadAllBytes(file);
        if (!Convert.ToHexStringLower(MD5.HashData(bytes)).Equals(md5Hex, StringComparison.OrdinalIgnoreCase)) throw new R2Exception("R2 PutObject: HTTP 400 BadDigest");
        lock (gate)
        {
            if (objects.ContainsKey(key)) return false;
            objects[key] = (bytes, DateTime.UtcNow);
            return true;
        }
    }

    public IReadOnlyList<BackupObject> List(string prefix = "backups/")
    {
        Enter("List", prefix, prefix: true);
        lock (gate) return [.. objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(o => Info(o.Key, o.Value))];
    }

    public void Get(string key, string toFile)
    {
        BackupStores.CheckKey(key);
        if (File.Exists(toFile)) throw new IOException("the file to write exists");  // as R2BackupStore: no request, so no call
        Enter("Get", key);
        byte[] bytes;
        lock (gate) bytes = objects.TryGetValue(key, out var o) ? o.Bytes : throw new R2Exception("R2 GetObject: HTTP 404 NoSuchKey");
        using var target = new FileStream(toFile, FileMode.CreateNew, FileAccess.Write);
        target.Write(bytes);
    }

    public bool Delete(string key)
    {
        Enter("Delete", key);
        lock (gate)
        {
            if (Locked) return false;
            objects.Remove(key);
            return true;
        }
    }
}
