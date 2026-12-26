// Where the players' pictures live: one folder of files per account. Every picture access goes through <see cref="IPhotoStore"/> so the bytes can sit on the local disk
// (<see cref="DiskPhotoStore"/>, today's layout) or in an object store.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One stored picture. `Name` is the file name without the account part; `Md5` is lower-case hex when the backend knows it, else null (see each store's doc).</summary>
public sealed record PhotoInfo(string Name, long Length, DateTime ModifiedUtc, string? Md5);

/// <summary>The pictures of every account, by (account id, file name). Synchronous: the handlers are.
/// A name the store refuses (<see cref="PhotoStores.CheckName"/>) throws <see cref="ArgumentException"/> from every method, before anything is read or written.
/// An account or a name that is not there is "nothing" (null, false, empty, 0), never an error.</summary>
public interface IPhotoStore
{
    /// <summary>Size, modification time and, where the backend knows it, the MD5 of a picture; null when it is not there.</summary>
    PhotoInfo? Stat(long account, string name);

    /// <summary>The bytes of a picture; null when it is not there.</summary>
    byte[]? Read(long account, string name);

    /// <summary>Store a picture; a torn write never leaves one. False: `overwrite` is false and the name exists (its bytes are kept); two concurrent writes with `overwrite` false, exactly one gets true.</summary>
    bool Write(long account, string name, byte[] bytes, bool overwrite = true);

    /// <summary>False: it was not there.</summary>
    bool Delete(long account, string name);

    /// <summary>The account's pictures whose name starts with `prefix` (ordinal), sorted by name (ordinal). Without temporary files. `Md5` may be null here.</summary>
    // The bucket lists a large account's folder slowly, pages of 1,000 names one after another (#1877): for a page a player waits for, list only the prefix it needs.
    IReadOnlyList<PhotoInfo> List(long account, string prefix = "");

    /// <summary>Remove every picture of the account; how many were removed.</summary>
    int DeleteAccount(long account);

    /// <summary>The ids of the accounts that have a picture folder.</summary>
    IEnumerable<long> Accounts();

    /// <summary>The ids of the accounts whose folder of drawn card copies (#1962, <see cref="State.CardFolder"/>: the negated id) exists, whether the account does or not: `admin card-copies` removes them all, after a database restore.</summary>
    IEnumerable<long> CardFolders() => [];
}

public static class PhotoStores
{
    /// <summary>The store the settings ask for: the local `photos` folder of the data folder, or, with a `photo_store` block, the bucket with that folder behind it as the fallback while the pictures move (<see cref="FallbackPhotoStore"/>).
    /// The one place it is made, so `serve` and every admin command share it (<see cref="Replay.LoadState"/>). Only the settings' own data folder gets the bucket: a command that works on a scratch copy of the
    /// database (`boards-check`, `campaign-check`) gets a folder beside the copy, so a copy of the database never writes or deletes the real pictures.
    /// The bucket stays private (no r2.dev address, custom domain or signed link): the server reads and answers every picture, so bans and deletions hold at each request; a signed link would outlive both. It exists because pictures outgrow the server's disk
    /// (2026-12: 17 of 96 GB, about 20 GB a month).</summary>
    public static IPhotoStore Open(JsonObject cfg, string dataDir)
    {
        var disk = new DiskPhotoStore(Path.Combine(dataDir, "photos"));
        var own = cfg["data_dir"] is JsonValue d && d.TryGetValue<string>(out var configured)
            && Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
        return own && R2Config.Parse(cfg["photo_store"]) is { } r2 ? new KnownNamesPhotoStore(new FallbackPhotoStore(new R2PhotoStore(r2, limits: PhotoReadLimits.Parse(cfg["photo_reads"])), disk)) : disk;  // the disk's misses cost nothing: it has no name list
    }

    /// <summary>The line `serve` prints at start: which store is in force. Never the keys.</summary>
    public static string StartLine(JsonObject cfg, string dataDir)
    {
        var folder = Path.Combine(dataDir, "photos");
        return R2Config.Parse(cfg["photo_store"]) is { } r2 ? $"photo store: R2 bucket {r2.Bucket} at {r2.Endpoint.Host}, local folder {folder} as the fallback" : $"photo store: disk {folder}";
    }

    /// <summary>The one choke point for file names: empty, `.`, `..`, a name with `/`, `\` or `:` (drive-relative on Windows), or `%` (a percent-encoded `..` reaches the store as written on the game's host, whose path is not decoded; every name the server stores is made of
    /// digits, letters, `.`, `_`, `=` and `-`: `State.PhotoName`, the avatar names and `Importer.CleanName`), one over 255 UTF-8 bytes (a file name's limit on disk, and an object key part the bucket would refuse), or one ending in `.tmp` or `.part` (a store's own temporary files, which <see cref="DiskPhotoStore"/> never lists: a picture named so could be served and never removed or moved) is refused.</summary>
    // a file on disk with `%` or `:` in its name was not written by the server (a restore or a hand): ask before deleting or renaming it
    public static bool ValidName(string name) =>
        name.Length is > 0 and <= 255 && name is not ("." or "..") && name.IndexOfAny(['/', '\\', ':', '%']) < 0 && !name.EndsWith(".tmp", StringComparison.Ordinal) && !name.EndsWith(".part", StringComparison.Ordinal) && System.Text.Encoding.UTF8.GetByteCount(name) <= 255;

    /// <summary>The name itself when <see cref="ValidName"/>, else an <see cref="ArgumentException"/>.</summary>
    public static string CheckName(string name) =>
        ValidName(name) ? name : throw new ArgumentException($"not a picture name: '{name}'", nameof(name));
}

/// <summary>`&lt;root&gt;/&lt;account id&gt;/&lt;name&gt;` on the local disk. A write goes to a temporary file in the folder and is renamed; `overwrite: false` is an atomic create.
/// `Stat` and `List` leave `Md5` null (computing it reads the file; the avatar's 5-minute rule only wants the time).</summary>
public sealed class DiskPhotoStore(string root) : IPhotoStore
{
    string Dir(long account) => Path.Combine(root, account.ToString(CultureInfo.InvariantCulture));

    string PathOf(long account, string name) => Path.Combine(Dir(account), PhotoStores.CheckName(name));

    static bool Temporary(string name) => name.EndsWith(".tmp", StringComparison.Ordinal) || name.EndsWith(".part", StringComparison.Ordinal);

    public PhotoInfo? Stat(long account, string name)
    {
        var info = new FileInfo(PathOf(account, name));
        return info.Exists ? new PhotoInfo(name, info.Length, info.LastWriteTimeUtc, null) : null;
    }

    public byte[]? Read(long account, string name)
    {
        try { return File.ReadAllBytes(PathOf(account, name)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public bool Write(long account, string name, byte[] bytes, bool overwrite = true)
    {
        var path = PathOf(account, name);
        Directory.CreateDirectory(Dir(account));
        var tmp = Path.Combine(Dir(account), $"{Guid.NewGuid():N}.tmp");  // its own file per writer: two writers of one name never share a temporary; a short name of its own, so a picture name of 255 bytes still writes
        try
        {
            File.WriteAllBytes(tmp, bytes);
            if (overwrite)
            {
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            return CreateOnce(tmp, path);
        }
        finally
        {
            try { File.Delete(tmp); }  // gone after a move
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }  // the failure that got here is the one reported
        }
    }

    /// <summary>Give `tmp`'s bytes the name `path` unless it exists: atomic, one of two racing writers wins. `File.Move` is not enough on Unix (.NET checks, then rename(2) replaces), so there it is link(2), which fails with EEXIST.</summary>
    // So the data volume must support hard links (a Docker volume does): without them (some network or FAT mounts) every picture upload fails.
    static bool CreateOnce(string tmp, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Move(tmp, path, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                return false;
            }
        }
        if (link(tmp, path) == 0)
            return true;  // the temporary name is removed by the caller
        var errno = Marshal.GetLastPInvokeError();
        return errno == EEXIST ? false : throw new IOException($"link failed, errno {errno}: {path}");
    }

    const int EEXIST = 17;

    [DllImport("libc", SetLastError = true)]
    static extern int link(string oldpath, string newpath);

    public bool Delete(long account, string name)
    {
        var path = PathOf(account, name);
        if (!File.Exists(path))
            return false;
        File.Delete(path);
        return true;
    }

    public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
    {
        var dir = new DirectoryInfo(Dir(account));
        if (!dir.Exists)
            return [];
        return [.. dir.EnumerateFiles()
            .Where(f => !Temporary(f.Name) && f.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(f => new PhotoInfo(f.Name, f.Length, f.LastWriteTimeUtc, null))
            .OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    public int DeleteAccount(long account)
    {
        var dir = Dir(account);
        if (!Directory.Exists(dir))
            return 0;
        var n = Directory.EnumerateFiles(dir).Count(f => !Temporary(Path.GetFileName(f)));
        Directory.Delete(dir, recursive: true);
        return n;
    }

    public IEnumerable<long> Accounts() =>
        Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Select(d => long.TryParse(Path.GetFileName(d), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : -1).Where(id => id >= 0)
            : [];

    public IEnumerable<long> CardFolders() =>
        Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Select(d => Path.GetFileName(d)).Where(n => n.StartsWith('-')).Select(n => long.TryParse(n[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id > 0)
            : [];
}
