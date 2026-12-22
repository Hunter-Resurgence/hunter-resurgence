using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>
/// Files a mod put next to the game's exe (#1253, docs/launcher.md#files-moved-out-of-the-game-folder): which ones, and moving them to a backup in the launcher's data folder (<see cref="RootNextTo"/>) and back. The data folder, not one
/// next to the game: Steam's verify, an uninstall or a reinstall of the game never touches it, and it is always the player's to write. A move copies each file (never over a file that is there), checks the copy's SHA-256 and only then
/// deletes the original; every file of the set is held from the first check to its delete, so one in use (the game runs, another program holds it) refuses the whole set before anything is copied: a mod's files move together or not at all.
/// </summary>
public static class GameFolderMods
{
    /// <summary>The backup's list of its files: name, size and SHA-256, the folder they came from and when.</summary>
    public const string ListName = "moved.json";
    const string Direct3D = "d3d9.dll";

    sealed record Entry(string Name, long Size, string Sha256);
    sealed record Backup(string From, DateTimeOffset At, List<Entry> Files);

    /// <summary>The folder of the backups, next to the launcher's prefs (<c>%APPDATA%\hunter-resurgence\moved-files</c>); each backup is a folder named by its date and time.</summary>
    public static string RootNextTo(string prefsPath) => Path.Combine(Path.GetDirectoryName(prefsPath)!, "moved-files");

    /// <summary>The files of <paramref name="folder"/> that a clean install does not have (<see cref="CleanDlls.Foreign"/>, <c>.dll</c> and <c>.asi</c>), <c>d3d9.dll</c> first; null when there are none. A file that cannot be read is left out, and so is the renamed original of a changed or unreadable game DLL (<see cref="CleanDlls.State.Original"/>).</summary>
    public static ModFiles? Find(string folder, IReadOnlyDictionary<string, (long Size, string Sha256)>? clean = null)
    {
        var found = CleanDlls.Foreign(folder, clean ?? CleanDlls.Files);
        List<string> Names(CleanDlls.State state) => [.. found.Where(f => f.State == state).Select(f => f.File.Name).OrderBy(n => !n.Equals(Direct3D, StringComparison.OrdinalIgnoreCase))];
        var (extra, changed) = (Names(CleanDlls.State.Extra), Names(CleanDlls.State.Changed));
        return extra.Count + changed.Count == 0 ? null : new(extra, changed);
    }

    /// <summary>The set of extra files as "Don't ask again" knows it: <c>name:size</c> of each, in name order, joined by <c>|</c> (a character no file name has). A newer version of a mod, another size, is another set and is asked about again.</summary>
    public static string Key(string folder, IEnumerable<string> names) => string.Join('|', names.Order(StringComparer.OrdinalIgnoreCase).Select(n => $"{n}:{new FileInfo(Path.Combine(folder, n)).Length}"));

    /// <summary>Moves the extra files of the game folder (<see cref="ModFiles.Extra"/>) into a new backup under <paramref name="root"/>, named by <paramref name="now"/>, with its list; one log line per file.</summary>
    public static FileMove Move(string folder, string root, DateTimeOffset now, ILogger? log, IReadOnlyDictionary<string, (long Size, string Sha256)>? clean = null)
    {
        var names = Find(folder, clean)?.Extra ?? [];
        if (names.Count == 0) return new(false, "Mods.None");
        var stamp = now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var to = Path.Combine(root, stamp);
        for (var n = 2; Directory.Exists(to); n++) to = Path.Combine(root, stamp + "-" + n.ToString(CultureInfo.InvariantCulture));
        var done = new List<Entry>();
        // the list is written once every copy is checked, before an original is deleted: a backup never lacks it
        var refused = Transfer(folder, names, to, _ => null, done, () => WriteList(Path.Combine(to, ListName), new Backup(folder, now, done)));
        if (refused is not null)
        {
            log?.LogWarning("The files were not moved out of the game folder: {Error} {File}", refused.Error, refused.File);
            // refused before an original was deleted (nothing done): the new backup folder goes again, with a list written meanwhile
            if (done.Count == 0 && Directory.Exists(to)) Directory.Delete(to, true);
            return refused;
        }
        foreach (var e in done) log?.LogInformation("Moved out of the game folder: {File}, {Size} bytes, SHA-256 {Sha256}…, to {Folder}", e.Name, e.Size, Short(e.Sha256), to);
        return new(true, Moved: new(now, to, [.. done.Select(e => e.Name)]));
    }

    /// <summary>The first 12 hexadecimal digits of a SHA-256, for the log: the whole hash reads as a credential to the log's scrub (<see cref="Diagnostics.Scrub(string)"/>), which would remove the line; the full one is in the backup's list.</summary>
    internal static string Short(string sha256) => sha256[..12];

    // on the disk before an original is deleted, as the copies: a backup is never left without its list
    static void WriteList(string path, Backup backup)
    {
        using var s = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(s, backup, RunHistory.Json);
        s.Flush(true);
    }

    /// <summary>
    /// Moves the files of the newest backup (<see cref="Newest"/>) back into <paramref name="folder"/>, each with the SHA-256 of the list; then the empty backup and its list go. A file that is in the game folder already with the
    /// list's size and SHA-256 is back (the launcher stopped between a move's copies and its deletes): its copy in the backup goes, it is not refused. Nothing to put back is Ok with no backup.
    /// </summary>
    public static FileMove Restore(string folder, string root, ILogger? log)
    {
        if (Read(root, folder) is not { } newest) return new(true);
        var (dir, backup) = newest;
        var back = backup.Files.Where(f => IsBack(folder, f)).ToList();
        var done = new List<Entry>();
        var refused = Transfer(dir, [.. backup.Files.Except(back).Select(f => f.Name)], folder, name => backup.Files.First(f => f.Name == name).Sha256, done, () => { });
        if (refused is not null)
        {
            log?.LogWarning("The moved files were not put back into the game folder: {Error} {File}", refused.Error, refused.File);
            return refused;
        }
        foreach (var e in done) log?.LogInformation("Put back into the game folder: {File}, {Size} bytes, SHA-256 {Sha256}…, from {Folder}", e.Name, e.Size, Short(e.Sha256), dir);
        foreach (var e in back) log?.LogInformation("Already in the game folder with the same SHA-256: {File}, its copy in {Folder} goes", e.Name, dir);
        try { Drop(dir, back); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // every file is back: the rest of the backup is dropped at the next read
        return new(true, Moved: new(backup.At, dir, [.. backup.Files.Select(e => e.Name)]));
    }

    /// <summary>The newest backup under <paramref name="root"/> whose list can be read and whose files are not all back in <paramref name="folder"/> already (such a backup is dropped: see <see cref="Read"/>); null when there is none.</summary>
    public static MovedFiles? Newest(string root, string? folder) => Read(root, folder) is var (dir, b) ? new(b.At, dir, [.. b.Files.Select(f => f.Name)]) : null;

    /// <summary>
    /// Whether the files of the game folder are judged against the clean list: the game's Steam build (<paramref name="build"/>, the manifest's) is the list's, or, unknown (a folder without a manifest), its exe is the list's build by its PE
    /// time stamp (<see cref="CleanDlls.ExeStamp"/>). Another build's own DLLs are not in the list and must never read as a mod's.
    /// </summary>
    public static bool Judges(string exe, string? build)
    {
        if (build is not null) return CleanDlls.Judges(build);
        try { return InstallChecks.ExeStamp(exe) == CleanDlls.ExeStamp; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The newest backup under <paramref name="root"/> with a readable list. One whose every file is in <paramref name="folder"/> with the list's size and SHA-256 is back already: its list and copies are removed and the next one is read.</summary>
    static (string Dir, Backup List)? Read(string root, string? folder)
    {
        if (!Directory.Exists(root)) return null;
        foreach (var dir in Directory.EnumerateDirectories(root).OrderDescending(StringComparer.Ordinal))
        {
            Backup? b;
            try { b = JsonSerializer.Deserialize<Backup>(File.ReadAllBytes(Path.Combine(dir, ListName)), RunHistory.Json); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { continue; } // a backup without a readable list is not one of ours
            if (b is not { Files.Count: > 0 }) continue;
            if (folder is null || !b.Files.All(f => IsBack(folder, f))) return (dir, b);
            try { Drop(dir, b.Files); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (dir, b); } // not removed: still offered, its restore drops it
        }
        return null;
    }

    /// <summary>Whether the file of <paramref name="entry"/> is in <paramref name="folder"/> with its size and SHA-256; a file that cannot be read is not.</summary>
    static bool IsBack(string folder, Entry entry)
    {
        var path = Path.Combine(folder, entry.Name);
        try { return File.Exists(path) && new FileInfo(path).Length == entry.Size && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Removes the copies of <paramref name="back"/> (their files are in the game folder), then the list and the backup folder when nothing else is in it.</summary>
    static void Drop(string dir, IEnumerable<Entry> back)
    {
        foreach (var e in back) File.Delete(Path.Combine(dir, e.Name));
        File.Delete(Path.Combine(dir, ListName));
        try { Directory.Delete(dir); }
        catch (IOException) { } // something else was put in it: it stays
    }

    /// <summary>
    /// Moves <paramref name="names"/> from <paramref name="from"/> to <paramref name="to"/>, all or nothing up to the deletes: every source is held (read and write, shared only for delete) before anything is copied, so a file in use refuses the
    /// set (<c>Mods.Locked</c>); a file already at the destination refuses it (<c>Mods.Exists</c>), as does a source whose SHA-256 is not <paramref name="expected"/> or a copy that reads back otherwise (<c>Mods.Failed</c>), and the copies
    /// made so far are removed. Then <paramref name="commit"/> runs and the sources are deleted. Null when done; <paramref name="done"/> has each file moved.
    /// </summary>
    static FileMove? Transfer(string from, IReadOnlyList<string> names, string to, Func<string, string?> expected, List<Entry> done, Action commit)
    {
        var held = new List<FileStream>();
        var written = new List<string>();
        try
        {
            foreach (var name in names)
            {
                if (File.Exists(Path.Combine(to, name))) return new(false, "Mods.Exists", name);
                try { held.Add(new FileStream(Path.Combine(from, name), FileMode.Open, FileAccess.ReadWrite, FileShare.Delete)); }
                catch (FileNotFoundException) { return new(false, "Mods.Failed", name); } // gone since it was listed
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, "Mods.Locked", name); }
            }
            Directory.CreateDirectory(to);
            foreach (var (name, source) in names.Zip(held))
            {
                var path = Path.Combine(to, name);
                try
                {
                    var sha = Convert.ToHexString(SHA256.HashData(source));
                    if (expected(name) is { } want && !want.Equals(sha, StringComparison.OrdinalIgnoreCase)) return new(false, "Mods.Failed", name);
                    source.Position = 0;
                    using (var copy = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        written.Add(path);
                        source.CopyTo(copy);
                        copy.Flush(true); // on the disk, not only in the cache, before the original's delete
                    }
                    using (var check = File.OpenRead(path)) if (Convert.ToHexString(SHA256.HashData(check)) != sha) return new(false, "Mods.Failed", name);
                    File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(source.Name));
                    done.Add(new(name, source.Length, sha));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, "Mods.Failed", name); }
            }
            commit();
            written.Clear(); // every copy is checked: from here on they are the files
            // each source is still held, shared for delete only: the delete takes effect as it is let go
            foreach (var source in held) File.Delete(source.Name);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, "Mods.Failed", null); } // the list or a delete failed: whatever is not deleted is still in its place
        finally
        {
            foreach (var source in held) source.Dispose();
            foreach (var path in written) File.Delete(path); // a refused move takes back its own copies: the sources are untouched
            if (written.Count > 0) done.Clear();
        }
    }
}
