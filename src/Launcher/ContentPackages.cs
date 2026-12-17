using System.ComponentModel;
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
/// resumed with a Range request), checks every file's size and SHA-256, and only then swaps the folders with renames (<c>content</c> to a retired name of its own, <c>content.new</c> to <c>content</c>), so the folder is always the old set or the new one, never a mix. Any failure leaves the old folder as it was, is logged, and the game starts anyway.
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

    CancellationTokenSource? running;
    /// <summary>Tests only: called at "hash" (before each file is hashed), at "remove" (before each entry of a cleanup is looked at), at "swap" (right before the last look at the time limit) and at "release" (the checked folders are let go, the renames follow) with the source of the one token that bounds the whole sync.</summary>
    internal Action<string, CancellationTokenSource>? Reached { get; set; }

    /// <summary>Brings the folder to the signed list. Null: it is in step (or the server publishes no list: the folder is left alone); else why it was left as it was. <paramref name="progress"/> gets the bytes done and the bytes to download when a download starts and then about once per MiB.
    /// <paramref name="gameRunning"/> is asked at the start and again at the commit boundary, after the last hash.</summary>
    public async Task<string?> SyncAsync(Func<bool> gameRunning, Action<long, long>? progress = null)
    {
        // the game keeps its archives open for the whole session
        if (gameRunning()) { log?.LogInformation("The content packages are not checked: a game runs"); return "a game runs"; }
        if (!Path.IsPathFullyQualified(live)) { log?.LogWarning("The content packages are not checked: {Folder} is not an absolute path", folder); return "the content folder is not an absolute path"; }
        using var limit = new CancellationTokenSource(within ?? TimeSpan.FromMinutes(5));
        running = limit;
        HeldFolder? parentDir = null, stagingDir = null, liveDir = null;
        var held = new List<FileStream>();
        try
        {
            var ct = limit.Token;
            // a junction or symbolic link as the folder or its parent would let the sync read, replace and prune the link's target; the profile's folder is held open (no rename, no replacement) until the sync ends
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(live)!);
                parentDir = OpenDirectory(Path.GetDirectoryName(live)!, shared: 3);
                if (Directory.Exists(live)) OpenDirectory(live, shared: 7).Dispose();
            }
            catch (InvalidDataException e) { log?.LogWarning("The content packages are not checked: {Why}, nothing in it is touched", e.Message); return "the content folder is a link"; }
            Sweep(ct);
            var liveId = IdOf(live);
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
                if (Directory.Exists(Staging) || IsLink(Staging)) Remove(Directory.Exists(Staging) ? new DirectoryInfo(Staging) : new FileInfo(Staging), ct, defer: true);
                return null;
            }

            // the complete new set is built beside the folder
            if (IsLink(Staging)) Remove(new DirectoryInfo(Staging), ct, defer: false);
            Directory.CreateDirectory(Staging);
            stagingDir = OpenDirectory(Staging, shared: 3);
            var staged = Entries(Staging);
            var stagedOk = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
                if (staged.GetValueOrDefault(f.Name!) is FileInfo { LinkTarget: null } s && await Matches(s, f, ct)) stagedOk.Add(f.Name!);
            var download = files.Where(f => !stagedOk.Contains(f.Name!) && !liveOk.Contains(f.Name!)).ToList();
            // what stays in the staging folder: the files that are right, and a part only for a file that still has to be downloaded (a part of any other is dead weight that would fail the final membership check every time)
            var keep = stagedOk.Concat(download.Select(f => f.Name + ".part")).ToHashSet(StringComparer.Ordinal);
            foreach (var e in staged.Values.Where(e => e is DirectoryInfo || !keep.Contains(e.Name)).ToList()) Remove(e, ct, defer: false);
            foreach (var f in files.Where(f => !stagedOk.Contains(f.Name!) && liveOk.Contains(f.Name!)))
                await Copy(Path.Combine(live, f.Name!), Path.Combine(Staging, f.Name!), ct);
            var estimates = download.Select(f => PartLength(Path.Combine(Staging, f.Name + ".part"), f.Size)).ToList();
            var (done, total) = (estimates.Sum(), download.Sum(f => f.Size));
            if (total > 0) progress?.Invoke(done, total);
            for (var n = 0; n < download.Count; n++)
            {
                await Download(download[n], estimates[n], ct, d => { done += d; if (done == total || (done - d) >> 20 != done >> 20) progress?.Invoke(done, total); });
                File.Move(Path.Combine(Staging, download[n].Name + ".part"), Path.Combine(Staging, download[n].Name!));
            }

            // the commit boundary: every staged file is held (no writer, no delete) while it is hashed and until the renames, then the membership, the folders' identities and the game are looked at once more, after the last hash
            foreach (var f in files)
            {
                if (new FileInfo(Path.Combine(Staging, f.Name!)) is not { LinkTarget: null, Exists: true } info || info.Length != f.Size) throw new InvalidDataException($"{f.Name} changed in the staging folder");
                var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                held.Add(stream);
                if (!(await Hash(stream, ct)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"{f.Name} changed in the staging folder");
            }
            // in this order, with nothing between them and the renames: the game (a process list is the slow one), then what the renames would act on: the staging folder's exact members, its identity, and the content folder itself, held open (nobody can rename it) until just before our own rename
            if (gameRunning()) throw new InvalidDataException("a game started during the update");
            var now = Entries(Staging);
            if (now.Count != files.Count || files.Any(f => now.GetValueOrDefault(f.Name!) is not FileInfo { LinkTarget: null })) throw new InvalidDataException("the staging folder does not hold exactly the listed files");
            if (IdOf(Staging) != stagingDir.Id) throw new InvalidDataException("the staging folder was replaced");
            liveDir = Directory.Exists(live) ? OpenDirectory(live, shared: 3) : null;
            if (liveDir?.Id != liveId) throw new InvalidDataException("the content folder was replaced");
            Reached?.Invoke("swap", limit);
            ct.ThrowIfCancellationRequested();  // the last place the time limit stops the sync: from here the swap is finished or undone
            foreach (var h in held) h.Dispose();
            held.Clear();
            stagingDir.Dispose();
            liveDir?.Dispose();
            Reached?.Invoke("release", limit);
            Swap(liveId, ct);
            log?.LogInformation("The content packages are up to date: {Count} file(s) downloaded, {Total} in the list", download.Count, files.Count);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException or OperationCanceledException)
        {
            // what was built in the staging folder stays (a part that was cut short is resumed at the next start); a failure before the swap leaves the folder as it was, one during it says in its message what it left
            var why = e is OperationCanceledException ? "it took too long" : e.Message;
            log?.LogWarning("The content packages were not updated and the game starts: {Why}", why);
            return why;
        }
        finally
        {
            foreach (var h in held) h.Dispose();
            stagingDir?.Dispose();
            liveDir?.Dispose();
            parentDir?.Dispose();
            running = null;
        }
    }

    /// <summary>The identity of a folder itself, null when there is none (a link or any other reparse point is <see cref="InvalidDataException"/>).</summary>
    static DirId? IdOf(string path) => Directory.Exists(path) ? OpenDirectory(path, shared: 7).Use(d => d.Id) : null;

    /// <summary>
    /// The event content is optional: a missing or empty content folder only means the game has none until a sync brings it, so an old set is never restored. At the start of every sync what earlier swaps left is deleted, best effort and never blocking (a link as a link): the retired
    /// folders, which are directories named exactly <c>content.old-</c> and eight lower-case hex digits (the form <see cref="Swap"/> makes, different every time so that a leftover can never stand in the way of a later swap); no other entry of the profile's folder is looked at, however its name starts.
    /// The staging folder is kept: its files and parts are what a sync builds on.
    /// </summary>
    void Sweep(CancellationToken ct)
    {
        var name = new Regex(@"\A" + Regex.Escape(Path.GetFileName(live)) + @"\.old-[0-9a-f]{8}\z", RegexOptions.CultureInvariant);
        foreach (var leftover in new DirectoryInfo(Path.GetDirectoryName(live)!).EnumerateDirectories().Where(d => name.IsMatch(d.Name)).ToList())
            Remove(leftover, ct, defer: true);
    }

    /// <summary>
    /// The swap, for the content folder that was checked (<paramref name="checkedLive"/>: its identity, null when there was none): two renames on one volume. With none, only <c>content.new</c> becomes <c>content</c> (a folder that appeared meanwhile makes that fail, nothing is retired or deleted).
    /// With one, <c>content</c> is renamed to a retired name of its own and the folder that was retired must be the checked one (its identity, on a handle): any other is put back, or kept under a name the sweep does not touch, and never deleted. Then <c>content.new</c> becomes <c>content</c>; when that fails the retired folder is put
    /// back once. A file that a game (or anything) holds open without delete sharing makes the first rename fail with nothing changed. The exception says what the state is. The retired folder is then deleted as far as it can be; what stays is deleted at a later start.
    /// </summary>
    void Swap(DirId? checkedLive, CancellationToken ct)
    {
        if (checkedLive is null)
        {
            Directory.Move(Staging, live);
            return;
        }
        var retired = live + ".old-" + Guid.NewGuid().ToString("N")[..8];
        Directory.Move(live, retired);
        bool same;
        try { same = IdOf(retired) == checkedLive; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { same = false; }
        if (!same)
        {
            var outcome = PutBack(retired, live) ? "it was put back"
                : PutBack(retired, live + ".kept-" + Guid.NewGuid().ToString("N")[..8]) ? "it was kept beside the content folder, which is missing until the next start"
                : "it stays as " + Path.GetFileName(retired);
            throw new InvalidDataException($"the content folder was replaced during the swap, nothing was deleted and {outcome}");
        }
        try { Directory.Move(Staging, live); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException(PutBack(retired, live)
                ? $"the new content folder could not be put in place and the old one was put back: {e.Message}"
                : $"the new content folder could not be put in place and the old one could not be put back, so the content folder is missing until the next start: {e.Message}", e);
        }
        Remove(new DirectoryInfo(retired), ct, defer: true);
    }

    static bool PutBack(string from, string to)
    {
        try { Directory.Move(from, to); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Deletes a file or a folder with everything in it; true when it is gone. A link is only ever deleted as a link, and nothing below it is looked at. An attribute is never changed on a file that has another name too (a hard link): clearing the read-only flag there would clear it on the other file as well,
    /// so such a file stays when it cannot be deleted. What cannot be removed is logged and left. The time limit is looked at between entries: <paramref name="defer"/> (after a committed swap, or on the no-change path) leaves the rest for the next start, else the sync stops.
    /// </summary>
    bool Remove(FileSystemInfo entry, CancellationToken ct, bool defer)
    {
        Reached?.Invoke("remove", running!);
        if (ct.IsCancellationRequested)
        {
            if (!defer) ct.ThrowIfCancellationRequested();
            return false;
        }
        try
        {
            if (entry.LinkTarget is not null)
            {
                if (entry is DirectoryInfo) Directory.Delete(entry.FullName); else File.Delete(entry.FullName);
                return true;
            }
            if (entry is DirectoryInfo dir)
            {
                var all = true;
                foreach (var inside in dir.EnumerateFileSystemInfos().ToList()) all &= Remove(inside, ct, defer);
                if (!all) return false;
                dir.Delete();
            }
            else
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly) && IsOwnFile(entry.FullName)) entry.Attributes &= ~FileAttributes.ReadOnly;
                entry.Delete();
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning("The content folder keeps {File}: could not remove it: {Why}", entry.Name, e.Message);
            return false;
        }
    }

    /// <summary>Whether <paramref name="path"/> is a junction or a symbolic link (not any other reparse point, such as a cloud placeholder).</summary>
    static bool IsLink(string path) => (Directory.Exists(path) ? new DirectoryInfo(path) : (FileSystemInfo)new FileInfo(path)).LinkTarget is not null;

    /// <summary>The entries of a folder by their stored names; none for a folder that does not exist.</summary>
    static Dictionary<string, FileSystemInfo> Entries(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFileSystemInfos().ToDictionary(e => e.Name, StringComparer.Ordinal) : [];

    /// <summary>The bytes of a part the progress counts at first: those of a part that is shorter than its file (a whole or longer one is checked or emptied first, and counted when it is known to be right).</summary>
    static long PartLength(string part, long size) => File.Exists(part) && !IsLink(part) && new FileInfo(part).Length is var n && n < size ? n : 0;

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

    /// <summary>The SHA-256 of what is left of a stream (from its position), read in blocks that each look at the time limit.</summary>
    async Task<string> Hash(Stream s, CancellationToken ct)
    {
        Reached?.Invoke("hash", running!);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        for (int n; (n = await s.ReadAsync(buffer, ct)) > 0;) hash.AppendData(buffer, 0, n);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    async Task<bool> Matches(FileInfo file, ListedFile f, CancellationToken ct)
    {
        try
        {
            if (file.Length != f.Size) return false;
            await using var s = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            return (await Hash(s, ct)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);
        }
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
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    const uint ReadWrite = (1u << 31) | (1u << 30), Overlapped = 1u << 30, BackupSemantics = 1u << 25, OpenReparsePoint = 1u << 21, NormalFile = 128;
    const uint CreateNewFile = 1, OpenExisting = 3;
    const int ErrorFileExists = 80;

    /// <summary>The place of a folder on its volume: the same folder has the same one for as long as it lives.</summary>
    readonly record struct DirId(uint Volume, uint High, uint Low);

    /// <summary>A folder held open without following links; while it is held (shared without delete) it can neither be renamed nor replaced.</summary>
    sealed class HeldFolder(SafeFileHandle handle, DirId id) : IDisposable
    {
        public DirId Id => id;
        public void Dispose() => handle.Dispose();
        public T Use<T>(Func<HeldFolder, T> read) { using (this) return read(this); }
    }

    /// <summary>Opens a folder itself (a link is not followed): <see cref="InvalidDataException"/> when it is a link or any other reparse point.</summary>
    static HeldFolder OpenDirectory(string path, uint shared)
    {
        var handle = CreateFileW(path, 0, shared, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (handle.IsInvalid) throw new IOException($"{Path.GetFileName(path)}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
        if (!GetFileInformationByHandle(handle, out var info)) { handle.Dispose(); throw new IOException($"{Path.GetFileName(path)}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}"); }
        if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || (info.Attributes & (uint)FileAttributes.Directory) == 0) { handle.Dispose(); throw new InvalidDataException($"{Path.GetFileName(path)} (or its parent) is a link"); }
        return new(handle, new(info.Volume, info.IndexHigh, info.IndexLow));
    }

    /// <summary>Opens <paramref name="path"/> itself, never the target of a link, for read and write with no sharing; null when <paramref name="disposition"/> is create-new and the file exists.</summary>
    static SafeFileHandle? OpenFile(string path, uint disposition)
    {
        var handle = CreateFileW(path, ReadWrite, 0, 0, disposition, Overlapped | OpenReparsePoint | NormalFile, 0);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastPInvokeError();
        if (disposition == CreateNewFile && error == ErrorFileExists) return null;
        throw new IOException($"{Path.GetFileName(path)}: {new Win32Exception(error).Message}");
    }

    /// <summary>A file that has only this name and is no reparse point, read from the open handle.</summary>
    static bool IsOwn(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info) && info.Links == 1 && (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;

    /// <summary>The same for a path, without following a link (it is opened itself, for no access).</summary>
    static bool IsOwnFile(string path)
    {
        using var handle = CreateFileW(path, 0, 7, 0, OpenExisting, OpenReparsePoint, 0);
        return !handle.IsInvalid && IsOwn(handle);
    }

    /// <summary>
    /// The part file of a download, held open exclusively for the whole of the check, the read of its prefix and the append: opened itself (a link is never followed), and a link, a file with another name too or a directory in its place is removed and replaced by a new file.
    /// </summary>
    static FileStream OpenPart(string part)
    {
        for (var attempt = 0; ; attempt++)
        {
            var handle = OpenFile(part, CreateNewFile) ?? OpenFile(part, OpenExisting)!;
            if (IsOwn(handle)) return new FileStream(handle, FileAccess.ReadWrite, 81920, isAsync: true);
            handle.Dispose();
            if (attempt > 0) throw new IOException($"{Path.GetFileName(part)} cannot be replaced by a file of its own");
            File.Delete(part);  // a link is deleted as a link; a file that has another name too only loses this name
        }
    }

    /// <summary>
    /// Downloads <paramref name="f"/> into its part file in the staging folder, continuing the bytes of it that are there (<paramref name="estimate"/> is what the progress counted; a Range request, a server that answers the whole file starts it over). The part is held open from the check to the end:
    /// nothing can put a link in its place meanwhile, and a part that is wrong is emptied and deleted. <paramref name="read"/> gets the change of the bytes done.
    /// </summary>
    async Task Download(ListedFile f, long estimate, CancellationToken ct, Action<long> read)
    {
        var part = Path.Combine(Staging, f.Name + ".part");
        var fs = OpenPart(part);
        var bad = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var have = fs.Length;
            var reported = estimate;
            void Report(long to) { read(to - reported); reported = to; }
            var buffer = new byte[81920];

            async Task Start(long upTo)
            {
                fs.Position = 0;
                for (long left = upTo; left > 0;)
                {
                    var n = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
                    if (n == 0) throw new InvalidDataException($"{f.Name} is shorter than it was");
                    hash.AppendData(buffer, 0, n);
                    left -= n;
                }
            }

            void Empty()
            {
                fs.SetLength(0);
                hash.GetHashAndReset();
                have = 0;
                Report(0);
            }

            if (have > f.Size) Empty();
            else if (have > 0) await Start(have);
            if (have == f.Size)
            {
                if (Convert.ToHexString(hash.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) { Report(have); return; }  // whole and right
                Empty();
            }
            else Report(have);

            while (true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/content/files/" + f.Name);
                if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
                using var answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                // 416: the part is not a start of this file any more
                if (answer.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0) { Empty(); continue; }
                answer.EnsureSuccessStatusCode();
                var resumed = have > 0 && answer.StatusCode == HttpStatusCode.PartialContent && answer.Content.Headers.ContentRange?.From == have;
                if (have > 0 && !resumed) Empty();
                var total = have;
                fs.Position = have;
                await using var body = await answer.Content.ReadAsStreamAsync(ct);
                for (int n; (n = await body.ReadAsync(buffer, ct)) > 0;)
                {
                    total += n;
                    if (total > f.Size) throw new InvalidDataException($"{f.Name} is longer than the list says");
                    hash.AppendData(buffer, 0, n);
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                    Report(total);
                }
                if (total != f.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"{f.Name} does not match the list (size or SHA-256)");
                log?.LogInformation("Downloaded {File}, {Size} bytes{Resumed}", f.Name, total, resumed ? $" (resumed at {have})" : "");
                return;
            }
        }
        catch (InvalidDataException)
        {
            bad = true;
            fs.SetLength(0);
            throw;
        }
        finally
        {
            await fs.DisposeAsync();
            if (bad) File.Delete(part);
        }
    }
}
