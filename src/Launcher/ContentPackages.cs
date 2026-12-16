using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Resurgence.Launcher;

/// <summary>
/// The content packages (docs/launcher.md#content-packages): archive pairs of content the community made, published by the community server in a list its operator signed offline (never the publisher's game files). Before a start, while no game runs, the launcher reads <c>/content/list</c> and
/// <c>/content/list.sig</c>, checks the signature against <c>content_key</c> of settings.json (ECDSA P-256, SHA-256, DER), builds the complete new set in <c>content.new</c> next to the content folder (a file that already matches is copied, any other is downloaded to a <c>.part</c>, a part left by an interrupted download is
/// resumed with a Range request), checks every file's size and SHA-256, and only then swaps the folders with two renames (<c>content</c> to <c>content.old</c>, <c>content.new</c> to <c>content</c>), so the folder is always the old set or the new one, never a mix. Any failure leaves the old folder as it was, is logged, and the game starts anyway.
/// </summary>
public sealed partial class ContentPackages(string folder, ECDsa key, HttpClient http, ILogger? log = null, TimeSpan? within = null)
{
    /// <summary>Most packages a list may name (the game orders more of them unstably), and most files in all.</summary>
    public const int MaxPackages = 32, MaxFiles = 64;
    /// <summary>The longest list, signature and file the launcher takes.</summary>
    const long MaxList = 64 * 1024, MaxSignature = 256, MaxFile = 512L * 1024 * 1024;
    const string P256 = "1.2.840.10045.3.1.7";

    /// <summary>The per-user folder outside the game's (<see cref="LauncherProfile.ContentDir"/>).</summary>
    public static string DefaultFolder => LauncherProfile.Current.ContentDir;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")] private static partial Regex PackageName();
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\.(arc|tab)\z")] private static partial Regex FileName();
    [GeneratedRegex(@"\A[0-9A-Fa-f]{64}\z")] private static partial Regex Hex();

    public sealed record ListedFile([property: JsonRequired] string? Name, [property: JsonRequired] long Size, [property: JsonRequired] string? Sha256);
    public sealed record ListedPackage([property: JsonRequired] string? Name, [property: JsonRequired] int Version, [property: JsonRequired] List<ListedFile?>? Files);
    sealed record Listing([property: JsonRequired] List<ListedPackage?>? Packages);
    /// <summary>Exactly the members the list has: a member twice, one in another case, an unknown one or a missing one refuses the list (a signed but malformed list must never read as an empty one).</summary>
    static readonly JsonSerializerOptions Strict = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false };

    /// <summary>The public key of <c>content_key</c>: the base64 of a whole SubjectPublicKeyInfo of a P-256 key, with no byte after it; null when it is not one.</summary>
    public static ECDsa? ParseKey(string? text)
    {
        var key = ECDsa.Create();
        try
        {
            var bytes = Convert.FromBase64String(text ?? "");
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            var curve = key.ExportParameters(false).Curve;
            if (read == bytes.Length && key.KeySize == 256 && (curve.Oid.Value == P256 || curve.Oid.FriendlyName == "nistP256")) return key;
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { }
        key.Dispose();
        return null;
    }

    /// <summary>The files of a list (a UTF-8 byte order mark in front is skipped), refused (<see cref="InvalidDataException"/>) unless it has exactly the members described, every package and file is well formed, no name repeats and there are at most <see cref="MaxPackages"/> packages.</summary>
    public static List<ListedFile> Parse(byte[] list)
    {
        var json = list.AsSpan(list.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
        List<ListedPackage?> packages;
        try { packages = JsonSerializer.Deserialize<Listing>(json, Strict)?.Packages ?? throw new InvalidDataException("the list has no packages"); }
        catch (JsonException e) { throw new InvalidDataException("the list is not valid: " + e.Message, e); }
        if (packages.Count > MaxPackages) throw new InvalidDataException($"the list has {packages.Count} packages, at most {MaxPackages} are allowed");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ListedFile>();
        foreach (var p in packages)
        {
            if (p?.Name is not { } name || !PackageName().IsMatch(name) || p.Version < 0 || p.Files is not { Count: > 0 } || !names.Add("package " + name)) throw new InvalidDataException("a package of the list is not valid");
            foreach (var f in p.Files)
                if (f?.Name is not { } file || !FileName().IsMatch(file) || f.Size is < 1 or > MaxFile || f.Sha256 is not { } sha || !Hex().IsMatch(sha) || !names.Add(file)) throw new InvalidDataException("a file of the list is not valid");
                else files.Add(f);
        }
        return files.Count > MaxFiles ? throw new InvalidDataException($"the list has {files.Count} files, at most {MaxFiles} are allowed") : files;
    }

    readonly string live = Path.TrimEndingDirectorySeparator(folder);
    /// <summary>Siblings of the content folder in the profile's folder (so they belong to the profile and are never inside the folder the game reads).</summary>
    string Staging => live + ".new";
    string Backup => live + ".old";

    CancellationTokenSource? running;
    /// <summary>Tests only: called at "hash" (before each file is hashed) and at "swap" (right before the last look at the time limit) with the source of the one token that bounds the whole sync.</summary>
    internal Action<string, CancellationTokenSource>? Reached { get; set; }

    /// <summary>Brings the folder to the signed list. Null: it is in step (or the server publishes no list: the folder is left alone); else why it was left as it was. <paramref name="progress"/> gets the bytes done and the bytes to download when a download starts and then about once per MiB.
    /// <paramref name="gameRunning"/> is asked at the start and again right before the swap.</summary>
    public async Task<string?> SyncAsync(Func<bool> gameRunning, Action<long, long>? progress = null)
    {
        // the game keeps its archives open for the whole session
        if (gameRunning()) { log?.LogInformation("The content packages are not checked: a game runs"); return "a game runs"; }
        if (!Path.IsPathFullyQualified(live)) { log?.LogWarning("The content packages are not checked: {Folder} is not an absolute path", folder); return "the content folder is not an absolute path"; }
        using var limit = new CancellationTokenSource(within ?? TimeSpan.FromMinutes(5));
        running = limit;
        try
        {
            // a junction or symbolic link as the folder or its parent would let the sync read, replace and prune the link's target
            if (IsLink(Path.GetDirectoryName(live)!) || IsLink(live)) { log?.LogWarning("The content packages are not checked: {Folder} or its parent is a link, nothing in it is touched", live); return "the content folder is a link"; }
            Recover();
            var ct = limit.Token;
            if (await Get("/content/list", MaxList, ct) is not { } list) { log?.LogInformation("The server publishes no content list: the content folder is left as it is"); return null; }
            var signature = await Get("/content/list.sig", MaxSignature, ct) ?? throw new InvalidDataException("the list has no signature");
            if (!key.VerifyData(list, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) throw new CryptographicException("the list's signature is not valid");
            var files = Parse(list);

            // what the folder holds now, by its stored names (a name that differs in case only is another file: the game reads the exact one); every listed file is hashed in full at every start (tens of MB: well under a second)
            var current = Entries(live);
            var liveOk = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
                if (current.GetValueOrDefault(f.Name!) is FileInfo { LinkTarget: null } i && await Matches(i, f, ct)) liveOk.Add(f.Name!);
            if (current.Count == files.Count && liveOk.Count == files.Count)
            {
                if (Directory.Exists(Staging)) Remove(new DirectoryInfo(Staging));
                return null;
            }

            // the complete new set is built beside the folder
            if (IsLink(Staging)) Delete(new DirectoryInfo(Staging));
            Directory.CreateDirectory(Staging);
            var keep = files.SelectMany(f => new[] { f.Name!, f.Name + ".part" }).ToHashSet(StringComparer.Ordinal);
            foreach (var e in Entries(Staging).Values.Where(e => e is DirectoryInfo || !keep.Contains(e.Name)).ToList()) Delete(e);
            var staged = Entries(Staging);
            var download = new List<(ListedFile File, long Have)>();
            foreach (var f in files)
            {
                var target = Path.Combine(Staging, f.Name!);
                if (staged.GetValueOrDefault(f.Name!) is { } there)
                {
                    if (there is FileInfo { LinkTarget: null } s && await Matches(s, f, ct)) continue;
                    Delete(there);
                }
                if (liveOk.Contains(f.Name!)) await Copy(Path.Combine(live, f.Name!), target, ct);
                else download.Add((f, await ExistingPart(f, ct)));
            }
            var (done, total) = (download.Sum(d => d.Have), download.Sum(d => d.File.Size));
            if (total > 0) progress?.Invoke(done, total);
            foreach (var (f, have) in download)
            {
                await Download(f, have, ct, n => { done += n; if (done == total || (done - n) >> 20 != done >> 20) progress?.Invoke(done, total); });
                File.Move(Path.Combine(Staging, f.Name + ".part"), Path.Combine(Staging, f.Name!));
            }

            // right before the swap: no game started meanwhile, and every staged file is what the list says
            if (gameRunning()) throw new InvalidDataException("a game started during the update");
            var now = Entries(Staging);
            foreach (var f in files)
                if (now.GetValueOrDefault(f.Name!) is not FileInfo { LinkTarget: null } s || !await Matches(s, f, ct)) throw new InvalidDataException($"{f.Name} changed in the staging folder");
            if (now.Count != files.Count) throw new InvalidDataException("the staging folder holds a file that is not in the list");
            Reached?.Invoke("swap", limit);
            ct.ThrowIfCancellationRequested();  // the last place the time limit stops the sync: from here the swap is finished or rolled back
            Swap();
            log?.LogInformation("The content packages are up to date: {Count} file(s) downloaded, {Total} in the list", download.Count, files.Count);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException or OperationCanceledException)
        {
            // what was built in the staging folder stays (a part that was cut short is resumed at the next start); the folder itself is as it was
            var why = e is OperationCanceledException ? "it took too long" : e.Message;
            log?.LogWarning("The content packages were not updated, the old files stay and the game starts: {Why}", why);
            return why;
        }
        finally { running = null; }
    }

    /// <summary>An interrupted swap (the old folder is renamed away and the new one is not in place): the old one comes back. Also run when the server does not answer. An old folder beside a folder that exists is the leftover of a swap that was done: it goes.</summary>
    void Recover()
    {
        if (IsLink(Backup)) { Delete(new DirectoryInfo(Backup)); return; }
        if (!Directory.Exists(Backup)) return;
        if (Directory.Exists(live)) { Remove(new DirectoryInfo(Backup)); return; }
        Directory.Move(Backup, live);
        log?.LogWarning("The content folder was missing after an interrupted update: the old one is back");
    }

    /// <summary>The swap: two renames on one volume. A file that a game (or anything) holds open without delete sharing makes the first one fail with nothing changed; a failing second one puts the old folder back.</summary>
    void Swap()
    {
        var had = Directory.Exists(live);
        if (had) Directory.Move(live, Backup);
        try { Directory.Move(Staging, live); }
        catch
        {
            if (had) Directory.Move(Backup, live);
            throw;
        }
        if (had) Remove(new DirectoryInfo(Backup));
    }

    /// <summary>Deletes a file or a folder with everything in it, read-only ones too. The new files are in place by now, so a failure (a file another program holds open) is only logged and the next start tries again.</summary>
    void Remove(FileSystemInfo entry)
    {
        try
        {
            Delete(entry);
            log?.LogInformation("Removed from the content folder: {File}", entry.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogWarning("The content folder keeps {File}: could not remove it: {Why}", entry.Name, e.Message); }
    }

    /// <summary>Whether <paramref name="path"/> is a junction or a symbolic link (not any other reparse point, such as a cloud placeholder).</summary>
    static bool IsLink(string path) => (Directory.Exists(path) ? new DirectoryInfo(path) : (FileSystemInfo)new FileInfo(path)).LinkTarget is not null;

    /// <summary>A link (junction or symbolic link) is removed as a link: its attributes are never set and nothing below it is looked at, since both would reach its target outside the folder.</summary>
    static void Delete(FileSystemInfo entry)
    {
        if (entry.LinkTarget is not null)
        {
            if (entry is DirectoryInfo) Directory.Delete(entry.FullName); else File.Delete(entry.FullName);
            return;
        }
        if (entry is DirectoryInfo dir)
        {
            foreach (var inside in dir.EnumerateFileSystemInfos()) Delete(inside);
            Writable(entry);
            dir.Delete();
        }
        else { Writable(entry); entry.Delete(); }

        static void Writable(FileSystemInfo i) { if (i.Attributes.HasFlag(FileAttributes.ReadOnly)) i.Attributes &= ~FileAttributes.ReadOnly; }
    }

    /// <summary>The entries of a folder by their stored names; none for a folder that does not exist.</summary>
    static Dictionary<string, FileSystemInfo> Entries(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFileSystemInfos().ToDictionary(e => e.Name, StringComparer.Ordinal) : [];

    /// <summary>The body of <paramref name="path"/>, null for a 404, never longer than <paramref name="max"/> (also when the answer has no length).</summary>
    async Task<byte[]?> Get(string path, long max, CancellationToken ct)
    {
        using var answer = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null;
        answer.EnsureSuccessStatusCode();
        if (answer.Content.Headers.ContentLength > max) throw new InvalidDataException(path + " is too long");
        await using var body = await answer.Content.ReadAsStreamAsync(ct);
        using var all = new MemoryStream();
        var buffer = new byte[8192];
        for (int n; (n = await body.ReadAsync(buffer, ct)) > 0;)
        {
            if (all.Length + n > max) throw new InvalidDataException(path + " is too long");
            all.Write(buffer, 0, n);
        }
        return all.ToArray();
    }

    /// <summary>The SHA-256 of a file, read in blocks that each look at the time limit.</summary>
    async Task<string> Hash(string path, CancellationToken ct)
    {
        Reached?.Invoke("hash", running!);
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        for (int n; (n = await s.ReadAsync(buffer, ct)) > 0;) hash.AppendData(buffer, 0, n);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    async Task<bool> Matches(FileInfo file, ListedFile f, CancellationToken ct)
    {
        try { return file.Length == f.Size && (await Hash(file.FullName, ct)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static async Task Copy(string from, string to, CancellationToken ct)
    {
        await using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await source.CopyToAsync(target, 81920, ct);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    /// <summary>A file that has only this name and is no reparse point: appending to anything else could change a file elsewhere.</summary>
    static bool OwnFile(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return GetFileInformationByHandle(handle, out var info) && info.Links == 1 && (info.Attributes & (uint)FileAttributes.ReparsePoint) == 0;
    }

    /// <summary>The bytes of <paramref name="f"/>'s part a cut-short start left (0: none usable: a link, a file with another name too, one that is too long or that is whole but wrong is deleted).</summary>
    async Task<long> ExistingPart(ListedFile f, CancellationToken ct)
    {
        var part = Path.Combine(Staging, f.Name + ".part");
        var info = new FileInfo(part);
        if (info.LinkTarget is not null) { File.Delete(part); return 0; }
        if (!info.Exists) return 0;
        var have = OwnFile(part) ? info.Length : 0;
        if (have > f.Size || have == f.Size && !(await Hash(part, ct)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) have = 0;
        if (have == 0) File.Delete(part);
        return have;
    }

    /// <summary>Downloads <paramref name="f"/> into its part file in the staging folder, continuing the <paramref name="have"/> bytes of it there (a Range request; a server that answers the whole file starts it over). <paramref name="read"/> gets the change of the bytes done.</summary>
    async Task Download(ListedFile f, long have, CancellationToken ct, Action<long> read)
    {
        var part = Path.Combine(Staging, f.Name + ".part");
        if (have == f.Size) return;  // whole and right: ExistingPart checked it
        using var request = new HttpRequestMessage(HttpMethod.Get, "/content/files/" + f.Name);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        // 416: the part is not a start of this file any more
        if (answer.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0) { File.Delete(part); read(-have); await Download(f, 0, ct, read); return; }
        answer.EnsureSuccessStatusCode();
        var resumed = have > 0 && answer.StatusCode == HttpStatusCode.PartialContent && answer.Content.Headers.ContentRange?.From == have;
        if (!resumed && have > 0) { File.Delete(part); read(-have); have = 0; }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (resumed)
        {
            await using var old = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var buffer = new byte[81920];
            for (int n; (n = await old.ReadAsync(buffer, ct)) > 0;) hash.AppendData(buffer, 0, n);
        }
        var total = have;
        try
        {
            await using var body = await answer.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(part, resumed ? FileMode.Append : FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            for (int n; (n = await body.ReadAsync(buffer, ct)) > 0;)
            {
                total += n;
                if (total > f.Size) throw new InvalidDataException($"{f.Name} is longer than the list says");
                hash.AppendData(buffer, 0, n);
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
                read(n);
            }
        }
        catch (InvalidDataException) { File.Delete(part); throw; }
        if (total != f.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(part);
            throw new InvalidDataException($"{f.Name} does not match the list (size or SHA-256)");
        }
        log?.LogInformation("Downloaded {File}, {Size} bytes{Resumed}", f.Name, total, resumed ? $" (resumed at {have})" : "");
    }
}
