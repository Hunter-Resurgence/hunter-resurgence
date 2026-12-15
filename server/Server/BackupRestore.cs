using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

/// <summary>The arguments of `admin backups-pull`: the day (yyyymmdd), the exact key (`--key`, optional) and the folder (`--to`, default `/backups`).</summary>
public sealed record BackupPull(string Day, string? Key, string Folder);

/// <summary>`admin backups-list` and `admin backups-pull` (#1873): what the backup bucket holds and one copy brought back, verified. They only read the bucket (LIST, GET). A line holds a backup's key (the list's own content),
/// never the secret or a signature: a failure is the store's message (known S3 codes only) or, for a local file, the exception's type. Exit codes: 0 done, 1 usage, no `backup_store` block or a refused target, 2 a failed list, download or check.</summary>
public static partial class BackupRestore
{
    const long Spare = 1L << 30;

    // backups/<name>-<yyyymmdd>-<HHmmss>.db; the probes of `backups-check` and any other key are not backups
    [GeneratedRegex(@"^backups/[A-Za-z0-9_.-]+-(?<day>\d{8})-\d{6}\.db$")]
    private static partial Regex Shape();

    static string? Day(string key) => Shape().Match(key) is { Success: true } m ? m.Groups["day"].Value : null;

    static bool NoBlock(BackupStoreConfig? config, string command, TextWriter output)
    {
        if (config is not null) return false;
        output.WriteLine($"{command}: settings.json has no backup_store block: the backups stay on the local disk, nothing to read");
        return true;
    }

    static string Why(Exception e) => e is R2Exception ? e.Message : e.GetType().Name;  // a local file: its type, never its message

    /// <summary>Every backup of the bucket, in key order.</summary>
    static List<BackupObject> Backups(IBackupStore store) => [.. store.List().Where(o => Day(o.Key) is not null).OrderBy(o => o.Key, StringComparer.Ordinal)];

    public static int List(BackupStoreConfig? config, TextWriter output, TextWriter error, IBackupStore? store = null)
    {
        if (NoBlock(config, "backups-list", output)) return 1;
        try
        {
            var all = Backups(store ?? new R2BackupStore(config!.Store));
            foreach (var o in all)
                output.WriteLine($"{o.Key}  {o.Length} bytes  {o.ModifiedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}  md5 {o.Md5 ?? "?"}");
            output.WriteLine($"{all.Count} objects, {all.Sum(o => o.Length)} bytes");
            return 0;
        }
        catch (Exception e) when (e is R2Exception or IOException)
        {
            error.WriteLine($"backups-list: FAILED: {Why(e)}");
            return 2;
        }
    }

    /// <summary>`<yyyymmdd> [--key <key>] [--to <folder>]`; null for anything else.</summary>
    public static BackupPull? ParsePull(string[] args)
    {
        string? day = null, key = null, folder = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--key" or "--to")
            {
                if (i + 1 >= args.Length) return null;
                ref var slot = ref args[i] == "--key" ? ref key : ref folder;
                if (slot is not null) return null;
                slot = args[++i];
            }
            else if (day is null && args[i].Length == 8 && DateTime.TryParseExact(args[i], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) day = args[i];
            else return null;
        }
        return day is null ? null : new BackupPull(day, key, folder ?? "/backups");
    }

    /// <summary>The free bytes of the file system that holds the folder: the mount with the longest path that is the folder's or a parent of it (`/backups` is not a parent of `/backupsX`).</summary>
    public static long FreeSpace(string folder) => FreeSpace(folder, DriveInfo.GetDrives().Select(d => (d.Name, d.AvailableFreeSpace)));

    internal static long FreeSpace(string folder, IEnumerable<(string Mount, long Free)> mounts)
    {
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var compare = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var inside = mounts.Select(m => (Root: m.Mount.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), m.Free))
            .Where(m => full.Equals(m.Root, compare) || full.StartsWith(m.Root + Path.DirectorySeparatorChar, compare) || full.StartsWith(m.Root + Path.AltDirectorySeparatorChar, compare));
        return inside.Count() > 0 ? inside.MaxBy(m => m.Root.Length).Free : throw new IOException("no file system found for the folder");
    }

    /// <summary>Downloads the day's newest backup (or `--key`'s) to `<folder>/<file name>`: refused (exit 1) when the file exists or the folder has less than the object's size plus 1 GiB free; otherwise written as a part, checked against the object's
    /// length and MD5 and renamed. The part is `<file name>.<random>.part`, so a rename only publishes bytes this run hashed; before the download the leftovers of earlier pulls of this file (that name's `.part` files and the store's hidden `.<file name>.*.part` temps)
    /// are deleted. The store streams the object to the part, so the MD5 is computed in one streaming pass over the finished part (not while writing). Any error or mismatch deletes the part and exits 2.
    /// `freeSpace` is the check's source (tests inject it).</summary>
    public static int Pull(BackupStoreConfig? config, BackupPull pull, TextWriter output, TextWriter error, IBackupStore? store = null, Func<string, long>? freeSpace = null)
    {
        if (NoBlock(config, "backups-pull", output)) return 1;
        if (pull.Key is not null && Day(pull.Key) != pull.Day)
        {
            error.WriteLine($"backups-pull: the key is not a backup of {pull.Day}: backups/<name>-{pull.Day}-<6 digits>.db");
            return 1;
        }
        string part = "";
        try
        {
            var that = Backups(store ??= new R2BackupStore(config!.Store)).Where(o => Day(o.Key) == pull.Day).ToList();
            var chosen = pull.Key is null ? that.LastOrDefault() : that.Find(o => o.Key == pull.Key);
            if (chosen is null)
            {
                error.WriteLine(pull.Key is null ? $"backups-pull: no backup of {pull.Day} in the bucket (admin backups-list shows what it holds)" : "backups-pull: no such backup in the bucket (admin backups-list shows what it holds)");
                return 1;
            }
            foreach (var other in that.Where(o => o != chosen))
                output.WriteLine($"backups-pull: also of {pull.Day}, not pulled: {other.Key} ({other.Length} bytes; --key pulls it)");
            if (!Directory.Exists(pull.Folder))
            {
                error.WriteLine("backups-pull: the folder does not exist");
                return 1;
            }
            var target = Path.Combine(pull.Folder, chosen.Key["backups/".Length..]);
            if (File.Exists(target) || Directory.Exists(target))
            {
                error.WriteLine($"backups-pull: {target} exists: nothing is overwritten");
                return 1;
            }
            var name = Path.GetFileName(target);
            foreach (var left in Directory.GetFiles(pull.Folder, "*.part").Where(f => Path.GetFileName(f) is var n && (n.StartsWith(name + ".", StringComparison.Ordinal) || n.StartsWith("." + name + ".", StringComparison.Ordinal))))
                File.Delete(left);  // what an interrupted pull left, its store temp (about the size of the backup) too; before the space check, so it never causes a refusal
            var free = (freeSpace ?? FreeSpace)(pull.Folder);
            if (free < chosen.Length + Spare)
            {
                error.WriteLine($"backups-pull: {free} bytes free in the folder, the backup needs {chosen.Length} bytes and 1 GiB more");
                return 1;
            }
            part = $"{target}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.part";
            store.Get(chosen.Key, part);
            using (var file = File.OpenRead(part))
            {
                if (file.Length != chosen.Length) throw new R2Exception($"the file has {file.Length} bytes, the bucket says {chosen.Length}");
                if (chosen.Md5 is null) throw new R2Exception("the bucket holds no MD5 for it (a multipart upload): nothing to check it against");
                if (!Convert.ToHexStringLower(MD5.HashData(file)).Equals(chosen.Md5, StringComparison.OrdinalIgnoreCase)) throw new R2Exception("the file's MD5 is not the bucket's");
            }
            File.Move(part, target, overwrite: false);
            output.WriteLine($"backups-pull: {target} {chosen.Length} bytes md5 ok");
            return 0;
        }
        catch (Exception e) when (e is R2Exception or IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"backups-pull: FAILED: {Why(e)}");
            return 2;
        }
        finally
        {
            if (part.Length > 0) try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }  // the part of a pull that failed or was renamed
        }
    }
}
