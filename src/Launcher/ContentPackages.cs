using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>
/// The content packages (docs/launcher.md#content-packages): archive pairs of content the community made, published by the community server in a list its operator signed offline (never the publisher's game files). Before each start, while no game runs, the launcher reads <c>/content/list</c> and
/// <c>/content/list.sig</c>, checks the signature against <c>content_key</c> of settings.json (ECDSA P-256, SHA-256, DER), downloads every listed file that is missing or differs under the name <c>&lt;name&gt;.part</c> (a part left by an interrupted download is resumed with a Range request), checks its size and SHA-256,
/// and only when all of them match renames them into place and deletes everything else in the folder. Any failure leaves the files as they were, is logged, and the game starts anyway.
/// </summary>
public sealed partial class ContentPackages(string folder, ECDsa key, HttpClient http, ILogger? log = null, TimeSpan? within = null)
{
    /// <summary>Most packages a list may name (the game orders more of them unstably), and most files in all.</summary>
    public const int MaxPackages = 32, MaxFiles = 64;
    /// <summary>The longest list, signature and file the launcher takes.</summary>
    const long MaxList = 64 * 1024, MaxSignature = 256, MaxFile = 512L * 1024 * 1024;

    /// <summary>The per-user folder outside the game's (<see cref="LauncherProfile.ContentDir"/>).</summary>
    public static string DefaultFolder => LauncherProfile.Current.ContentDir;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")] private static partial Regex PackageName();
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\.(arc|tab)\z")] private static partial Regex FileName();
    [GeneratedRegex(@"\A[0-9A-Fa-f]{64}\z")] private static partial Regex Hex();

    public sealed record ListedFile(string? Name, long Size, string? Sha256);
    public sealed record ListedPackage(string? Name, int Version, List<ListedFile?>? Files);
    sealed record Listing(List<ListedPackage?>? Packages);
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The public key of <c>content_key</c> (base64 of a SubjectPublicKeyInfo); null when it is not one.</summary>
    public static ECDsa? ParseKey(string? text)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(text ?? ""), out _);
            return key;
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            key.Dispose();
            return null;
        }
    }

    /// <summary>The files of a list (a UTF-8 byte order mark in front is skipped), refused (<see cref="InvalidDataException"/>) unless every package and file is a well formed entry, no name repeats and there are at most <see cref="MaxPackages"/> packages.</summary>
    public static List<ListedFile> Parse(byte[] list)
    {
        var json = list.AsSpan(list.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
        var packages = JsonSerializer.Deserialize<Listing>(json, Web)?.Packages ?? throw new InvalidDataException("the list has no packages");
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

    /// <summary>Brings the folder to the signed list. Null: it is in step (or the server publishes no list: the folder is left alone); else why it was left as it was. <paramref name="progress"/> gets the bytes done and the bytes to download when a download starts and then about once per MiB.</summary>
    public async Task<string?> SyncAsync(Func<bool> gameRunning, Action<long, long>? progress = null)
    {
        // the game keeps its archives open for the whole session
        if (gameRunning()) { log?.LogInformation("The content packages are not checked: a game runs"); return "a game runs"; }
        using var limit = new CancellationTokenSource(within ?? TimeSpan.FromMinutes(5));
        try
        {
            var ct = limit.Token;
            if (await Get("/content/list", MaxList, ct) is not { } list) { log?.LogInformation("The server publishes no content list: the content folder is left as it is"); return null; }
            var signature = await Get("/content/list.sig", MaxSignature, ct) ?? throw new InvalidDataException("the list has no signature");
            if (!key.VerifyData(list, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) throw new CryptographicException("the list's signature is not valid");
            var files = Parse(list);
            Directory.CreateDirectory(folder);
            // every listed file is hashed in full at every start (tens of MB: well under a second)
            var missing = files.Where(f => !Matches(Path.Combine(folder, f.Name!), f)).ToList();
            var (done, total) = (missing.Sum(f => PartLength(Part(f))), missing.Sum(f => f.Size));
            if (total > 0) progress?.Invoke(done, total);
            foreach (var f in missing)
                await Download(f, ct, n => { done += n; if (done == total || (done - n) >> 20 != done >> 20) progress?.Invoke(done, total); });
            // every file has been checked: now they take their places
            foreach (var f in missing) File.Move(Part(f), Path.Combine(folder, f.Name!), overwrite: true);
            var wanted = files.Select(f => f.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos().Where(e => !wanted.Contains(e.Name)).ToList()) Remove(entry);
            if (missing.Count > 0) log?.LogInformation("The content packages are up to date: {Count} file(s) downloaded, {Total} in the list", missing.Count, files.Count);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException or OperationCanceledException)
        {
            // a part that was cut short (time limit, network, disk) stays and is resumed at the next start; one that was wrong was deleted where it was found
            var why = e is OperationCanceledException ? "it took too long" : e.Message;
            log?.LogWarning("The content packages were not updated, the old files stay and the game starts: {Why}", why);
            return why;
        }
    }

    /// <summary>Deletes a file or a folder with everything in it, read-only ones too. The new files are in place by now, so a failure (a file another program holds open) is only logged and the rest goes on.</summary>
    void Remove(FileSystemInfo entry)
    {
        try
        {
            if (entry is DirectoryInfo dir)
            {
                foreach (var inside in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })) Writable(inside);
                Writable(dir);
                dir.Delete(true);
            }
            else { Writable(entry); entry.Delete(); }
            log?.LogInformation("Removed from the content folder: {File}", entry.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogWarning("The content folder keeps {File}: could not remove it: {Why}", entry.Name, e.Message); }

        static void Writable(FileSystemInfo i) { if (i.Attributes.HasFlag(FileAttributes.ReadOnly)) i.Attributes &= ~FileAttributes.ReadOnly; }
    }

    string Part(ListedFile f) => Path.Combine(folder, f.Name + ".part");

    static long PartLength(string part) => File.Exists(part) ? new FileInfo(part).Length : 0;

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

    static bool Matches(string path, ListedFile f)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length != f.Size) return false;
            using var s = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(s)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Downloads <paramref name="f"/> into its part file, continuing the part a cut-short start left (a Range request; a server that answers the whole file starts it over). <paramref name="read"/> gets the change of the bytes done.</summary>
    async Task Download(ListedFile f, CancellationToken ct, Action<long> read)
    {
        var part = Part(f);
        var have = PartLength(part);
        if (have == f.Size && Matches(part, f)) return;  // a whole part that an earlier start finished but did not put in place
        if (have >= f.Size) { File.Delete(part); read(-have); have = 0; }
        using var request = new HttpRequestMessage(HttpMethod.Get, "/content/files/" + f.Name);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        // 416: the part is not a start of this file any more
        if (answer.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0) { File.Delete(part); read(-have); await Download(f, ct, read); return; }
        answer.EnsureSuccessStatusCode();
        var resumed = have > 0 && answer.StatusCode == HttpStatusCode.PartialContent && answer.Content.Headers.ContentRange?.From == have;
        if (!resumed && have > 0) { read(-have); have = 0; }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (resumed)
        {
            await using var old = File.OpenRead(part);
            var buffer = new byte[81920];
            for (int n; (n = await old.ReadAsync(buffer, ct)) > 0;) hash.AppendData(buffer, 0, n);
        }
        var total = have;
        try
        {
            await using var body = await answer.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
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
