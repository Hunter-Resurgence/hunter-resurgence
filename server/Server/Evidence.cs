// The evidence archive (#1792): what a held or banned account leaves for the operator when it is deleted, and `admin evidence`.
// It exists so that a delete cannot destroy what the operator held or banned the account for. The daily `backup` copies only state.db, not `evidence/`: the volume's folder is the only copy
// of an archive (losing the volume loses it), and nothing but the operator deletes one (`admin evidence list`, `admin evidence delete <file>`): old archives are personal data.
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace Resurgence.Server;

/// <summary>The delete cannot go on and the account stays whole (the callers answer an error and the erasure is tried again): its evidence archive could not be written, or a picture could not be deleted.</summary>
public class DeleteRefusedException(string message, Exception inner) : Exception(message, inner);

/// <summary>The archive could not be written: the delete it guards does not run.</summary>
public sealed class EvidenceException(string message, Exception inner) : DeleteRefusedException(message, inner);

public static class Evidence
{
    public const string Folder = "evidence";

    public const string Usage = "usage: admin evidence list | admin evidence delete <file>";

    // the account's folders under data_dir, each as <folder>/<account id>; its pictures (`photos/<name>` entries) come from the photo store,
    // and its trophy shots that wait for review (`shots/<sha>.jpg`, one folder for all accounts) from its `local_shots` rows
    static readonly string[] Folders = ["reports", "restores", "refused"];

    // The columns that name an account by its id, in any table (a negative id: rows a ban moved). The tables are read from the schema at run time,
    // so a new table is kept when it uses one of these names; EvidenceTests fails for a table that names an account some other way, until it is added here.
    static readonly string[] AccountColumns = ["account_id", "other_id", "host_id", "banned_id", "sender", "recipient", "blocker", "blocked", "reporter", "recruiter_id", "recruit_id", "owner", "taker"];

    // Login secrets, never archived: the whole table `tokens`, and these columns (the cookie sessions' hashes, Discord's sealed tokens).
    static readonly HashSet<string> SecretColumns = ["web_sessions.hash", "discord_links.access_token", "discord_links.refresh_token"];

    /// <summary>"banned" (the flag, or an active ban of the Steam id), else "held" (a hold on the Steam id), else null: the account leaves no archive.</summary>
    // A lock alone (`banned = 2`) keeps none: hold an account before it can delete itself, if its data must be kept.
    public static string? Kind(Store store, long account)
    {
        using var con = store.Open();
        return con.Scalar("SELECT CASE WHEN a.banned = 1 OR EXISTS (SELECT 1 FROM banned_steam b WHERE b.steam_id64 = a.steam_id64 AND b.lifted_ts IS NULL) THEN 'banned' "
                          + "WHEN EXISTS (SELECT 1 FROM held_accounts h WHERE h.steam_id64 = a.steam_id64) THEN 'held' END FROM accounts a WHERE a.id = ?", account) as string;
    }

    /// <summary>The columns of <paramref name="table"/> that name an account by id (<c>accounts.id</c> is its own).</summary>
    // `messages.sender` is the notice sender (State.SYSTEM_SENDER), not an account: a restored account may hold that id, and the notices of others are not its own.
    internal static List<string> NamedBy(string table, IEnumerable<string> columns) =>
        table == "accounts" ? ["id"] : [.. columns.Where(c => AccountColumns.Contains(c) && !(table == "messages" && c == "sender"))];

    /// <summary>The name of an account's archive of that time.</summary>
    public static string Name(long account, DateTimeOffset at) => $"{account}-{at.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.zip";

    /// <summary>Does the account have a picture, a waiting shot's file or a file of its folders that the archive does not hold (or there is no such archive)?</summary>
    public static bool Lacks(Store store, IPhotoStore photos, string dataDir, long account, string name)
    {
        var path = Path.Combine(dataDir, Folder, name);
        if (!File.Exists(path)) return true;
        using var zip = ZipFile.OpenRead(path);
        var held = zip.Entries.ToDictionary(e => e.FullName);
        return photos.List(account).Any(p => !held.TryGetValue($"photos/{p.Name}", out var e) || !Same(e, p.Length, EntryTime(p.ModifiedUtc).DateTime))
               || ShotRecords(store, account).Any(s => s.Waits && !held.ContainsKey($"shots/{s.Sha}.jpg") && File.Exists(Path.Combine(dataDir, "shots", s.Sha + ".jpg")))
               || FolderFiles(dataDir, account).Any(f => !held.TryGetValue(f.Entry, out var e) || !Same(e, new FileInfo(f.File).Length, File.GetLastWriteTime(f.File)));
    }

    // the times a zip can hold
    static DateTimeOffset EntryTime(DateTime at) => new(at.Year is >= 1980 and <= 2107 ? at.Ticks : new DateTime(1980, 1, 1).Ticks, TimeSpan.Zero);

    // the same file: its length, and its time as near as a zip keeps one
    static bool Same(ZipArchiveEntry entry, long length, DateTime time) => entry.Length == length && Math.Abs((entry.LastWriteTime.DateTime - time).TotalSeconds) < 2;

    // what the entry holds, when it can be read and has its checksum (the zip reader does not check it); null otherwise
    static byte[]? Intact(ZipArchiveEntry entry)
    {
        try
        {
            var bytes = new byte[entry.Length];
            using var from = entry.Open();
            from.ReadExactly(bytes);
            return Crc32(bytes) == entry.Crc32 ? bytes : null;
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return null;
        }
    }

    // the CRC-32 a zip entry has: a gzip stream of the same bytes ends with it, before the length
    static uint Crc32(byte[] bytes)
    {
        if (bytes.Length == 0) return 0;  // gzip writes nothing for no bytes
        using var gzip = new MemoryStream(bytes.Length + 1024);
        using (var to = new GZipStream(gzip, CompressionLevel.NoCompression, leaveOpen: true)) to.Write(bytes);
        return BinaryPrimitives.ReadUInt32LittleEndian(gzip.GetBuffer().AsSpan((int)gzip.Length - 8));
    }

    // what the archive being replaced holds and this one does not (deleted since): the archive only grows. Its first `db.json` is kept as `db-first.json`: rows may have gone since.
    static void CarryOver(ZipArchive zip, ZipArchive old, HashSet<string> written, Dictionary<string, (long Length, DateTime Time)> versions)
    {
        var first = old.GetEntry("db-first.json") is not null;
        foreach (var entry in old.Entries)
        {
            var name = entry.FullName == "db.json" && !first ? "db-first.json" : entry.FullName;
            if (name == "db.json") continue;
            if (!written.Add(name))
            {
                // a file changed under the same name: its first version stays, under `first/`
                if (old.GetEntry("first/" + name) is not null || !versions.TryGetValue(name, out var now) || Same(entry, now.Length, now.Time)) continue;
                name = "first/" + name;
                written.Add(name);
            }
            var copy = zip.CreateEntry(name, CompressionLevel.Fastest);
            copy.LastWriteTime = entry.LastWriteTime;
            using var from = entry.Open();
            using var to = copy.Open();
            from.CopyTo(to);
        }
    }

    /// <summary>Write <c>evidence/&lt;account&gt;-&lt;UTC time&gt;.zip</c> under <paramref name="dataDir"/> (whole or not at all) and return its file name.
    /// It holds the rows, the pictures, the folders and the files of its trophy shots: those that wait for review, and a decided one's whose removal failed. A picture that cannot be read (or is listed but gone),
    /// or a shot file that is there and cannot be read, fails the whole archive: the caller refuses the delete. A waiting shot with no file, or a shot with a file of another size than its row's (archived as it is),
    /// does not: the entry `shot_problems.json` and <paramref name="lost"/> name its id as "missing" or "damaged".
    /// A `.part` left by a process that ended is removed. A second archive of the account within one second gets `-2`, `-3`, … With <paramref name="name"/> that file is written, and one there already is replaced
    /// once the new one is whole, which keeps what the old one held.</summary>
    // A shot approved or rejected while the archive is written may still say `review` in `db.json` with no file and no problem entry (an approved one is then among `photos/`): not a lost file.
    public static string Write(Store store, IPhotoStore photos, string dataDir, long account, DateTimeOffset now, Dictionary<long, string>? lost = null, string? name = null)
    {
        var dir = Path.Combine(dataDir, Folder);
        Directory.CreateDirectory(dir);
        var replace = name is not null;
        if (name is null)
        {
            name = Name(account, now);
            var stamp = name[..^".zip".Length];
            for (var n = 2; File.Exists(Path.Combine(dir, name)); n++) name = $"{stamp}-{n}.zip";
        }
        var part = Path.Combine(dir, name + ".part");
        foreach (var stale in Directory.GetFiles(dir, $"{account}-*.zip.part"))  // of an archive whose process ended
        {
            try
            {
                using var gone = new FileStream(stale, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose);  // fails while another archive writes it
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            using (var zip = new ZipArchive(File.Create(part), ZipArchiveMode.Create))
            {
                using (var entry = zip.CreateEntry("db.json", CompressionLevel.Optimal).Open())
                using (var json = new Utf8JsonWriter(entry, new JsonWriterOptions { Indented = true }))
                    WriteDb(store, account, json);
                using var old = replace && File.Exists(Path.Combine(dir, name)) ? ZipFile.OpenRead(Path.Combine(dir, name)) : null;  // closed before the rename
                var written = new HashSet<string> { "db.json" };
                var versions = new Dictionary<string, (long Length, DateTime Time)>();  // of the pictures and folder files written, to tell a changed one
                var records = ShotRecords(store, account);
                var gone = AddShots(zip, store, dataDir, account, records, written);  // before the pictures: a shot approved meanwhile is in one of the two
                if (gone.Count > 0)
                {
                    written.Add("shot_problems.json");
                    using var list = zip.CreateEntry("shot_problems.json").Open();
                    JsonSerializer.Serialize(list, gone);
                    foreach (var (id, why) in gone) lost?.Add(id, why);
                }
                foreach (var picture in photos.List(account))  // one at a time in memory
                {
                    var path = $"photos/{picture.Name}";
                    var time = EntryTime(picture.ModifiedUtc);
                    // an unchanged picture comes from the archive being replaced, when what it holds is sound, not from the store again
                    var bytes = (old?.GetEntry(path) is { } held && Same(held, picture.Length, time.DateTime) ? Intact(held) : null)
                                ?? photos.Read(account, picture.Name) ?? throw new IOException($"picture {picture.Name} of account {account} is listed but cannot be read");
                    var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
                    entry.LastWriteTime = time;
                    using (var file = entry.Open()) file.Write(bytes);
                    written.Add(path);
                    versions[path] = (bytes.Length, time.DateTime);
                }
                foreach (var (entry, file) in FolderFiles(dataDir, account))
                {
                    zip.CreateEntryFromFile(file, entry, CompressionLevel.Fastest);
                    written.Add(entry);
                    versions[entry] = (new FileInfo(file).Length, File.GetLastWriteTime(file));
                }
                if (old is not null) CarryOver(zip, old, written, versions);
            }
            File.Move(part, Path.Combine(dir, name), overwrite: replace);
        }
        catch
        {
            File.Delete(part);
            throw;
        }
        return name;
    }

    /// <summary>The files of the account's folders (<see cref="Folders"/>) with their names in the archive.</summary>
    internal static IEnumerable<(string Entry, string File)> FolderFiles(string dataDir, long account)
    {
        foreach (var folder in Folders)
        {
            var root = Path.Combine(dataDir, folder, account.ToString(CultureInfo.InvariantCulture));
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                yield return ($"{folder}/{Path.GetRelativePath(root, file).Replace('\\', '/')}", file);
        }
    }

    // the files the delete would remove with the account (State.DropShotFiles): of every record, as the file of a decided shot stays when its removal failed
    internal static List<(long Id, string Sha, long Size, bool Waits)> ShotRecords(Store store, long account)
    {
        using var con = store.Open();
        return [.. con.Rows("SELECT min(id), sha256, size, max(state = 'review') FROM local_shots WHERE account_id = ? GROUP BY sha256", account).Select(r => ((long)r[0], (string)r[1], (long)r[2], (long)r[3] != 0))];
    }

    // adds each file of `records` that is there; returns the shots that still wait with no file ("missing") and those with a file of another size ("damaged"). A file that is there and cannot be read throws.
    internal static Dictionary<long, string> AddShots(ZipArchive zip, Store store, string dataDir, long account, IReadOnlyList<(long Id, string Sha, long Size, bool Waits)> records, ICollection<string>? written = null)
    {
        var lost = new Dictionary<long, string>();
        foreach (var (id, sha, size, waits) in records)
        {
            FileStream from;
            try { from = File.OpenRead(Path.Combine(dataDir, "shots", sha + ".jpg")); }  // not File.Exists: it says false for a file it cannot reach too
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!waits) continue;  // a decided shot's file is gone as it should be
                using var con = store.Open();  // approved or rejected since the list was read: its file went with the decision, nothing is lost
                if (con.Scalar("SELECT 1 FROM local_shots WHERE account_id = ? AND sha256 = ? AND state = 'review'", account, sha) is not null) lost.Add(id, "missing");
                continue;
            }
            using (from)
            {
                var entry = zip.CreateEntry($"shots/{sha}.jpg", CompressionLevel.NoCompression);  // a JPEG does not shrink
                var at = File.GetLastWriteTime(from.SafeFileHandle);
                entry.LastWriteTime = at.Year is >= 1980 and <= 2107 ? at : new DateTime(1980, 1, 1);  // the years a zip can hold
                written?.Add(entry.FullName);
                using var to = entry.Open();
                from.CopyTo(to);
                if (from.Position != size) lost.Add(id, "damaged");
            }
        }
        return lost;
    }

    // every row, of every table but tokens, that names the account (or, by steam_id64, its Steam id), with the column names, from one snapshot
    // So rows of other members in `harvest_links` and `photos` that name the account are in `db.json` (their picture files are not in the archive): mind their data before handing it on.
    static void WriteDb(Store store, long account, Utf8JsonWriter w)
    {
        using var con = store.Open();
        con.BeginRead();
        var steam = con.UncheckedRows($"SELECT steam_id64 FROM accounts WHERE id = {account}") is [{ } row] ? row[0] as string : null;
        w.WriteStartObject();
        w.WriteNumber("account", account);
        w.WriteString("steam_id64", steam);
        w.WriteStartObject("tables");
        foreach (var table in con.UncheckedRows("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name").Select(r => (string)r[0]))
        {
            if (table == "tokens") continue;
            var columns = con.UncheckedRows($"SELECT name FROM pragma_table_info('{table}')").Select(r => (string)r[0]).ToList();
            var named = NamedBy(table, columns).Select(c => $"\"{c}\" IN ({account}, {-account})").ToList();
            if (steam is not null && columns.Contains("steam_id64")) named.Add($"steam_id64 = '{steam.Replace("'", "''")}'");
            if (named.Count == 0) continue;
            var kept = columns.Where(c => !SecretColumns.Contains($"{table}.{c}")).ToList();
            var rows = con.UncheckedRows($"SELECT {string.Join(", ", kept.Select(c => $"\"{c}\""))} FROM \"{table}\" WHERE {string.Join(" OR ", named)}");
            if (rows.Count == 0) continue;
            w.WriteStartObject(table);
            w.WriteStartArray("columns");
            foreach (var c in kept) w.WriteStringValue(c);
            w.WriteEndArray();
            w.WriteStartArray("rows");
            foreach (var r in rows)
            {
                w.WriteStartArray();
                foreach (var v in r)
                    switch (v)
                    {
                        case long n: w.WriteNumberValue(n); break;
                        case double d: w.WriteNumberValue(d); break;
                        case string s: w.WriteStringValue(s); break;
                        case byte[] b: w.WriteStringValue(Convert.ToBase64String(b)); break;
                        default: w.WriteNullValue(); break;
                    }
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.WriteEndObject();
        con.Commit();
    }

    /// <summary>`admin evidence list` and `admin evidence delete &lt;file&gt;`: the exit code.</summary>
    public static int Run(string[] args, string dataDir, TextWriter output, TextWriter error)
    {
        var dir = Path.Combine(dataDir, Folder);
        switch (args)
        {
            case ["list"]:
                var files = Directory.Exists(dir) ? new DirectoryInfo(dir).GetFiles().OrderBy(f => f.Name, StringComparer.Ordinal).ToList() : [];
                foreach (var f in files) output.WriteLine($"{f.Name}\t{f.Length} bytes\t{new DateTimeOffset(f.LastWriteTimeUtc):u}");
                if (files.Count == 0) output.WriteLine("no evidence archives");
                return 0;
            case ["delete", var file]:
                if (file.Length == 0 || file.AsSpan().IndexOfAny('/', '\\', ':') >= 0 || file is "." or "..")
                {
                    error.WriteLine($"not a file name of {Folder}/: {file}");
                    return 1;
                }
                var path = Path.Combine(dir, file);
                if (!File.Exists(path))
                {
                    error.WriteLine($"no such file in {Folder}/: {file}");
                    return 1;
                }
                File.Delete(path);
                output.WriteLine($"deleted {file}");
                return 0;
            default:
                error.WriteLine(Usage);
                return 1;
        }
    }
}
