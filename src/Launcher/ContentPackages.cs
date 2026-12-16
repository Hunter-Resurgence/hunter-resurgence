using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>
/// The content packages (docs/launcher.md#content-packages): archive pairs the community server publishes in a list its operator signed offline. Before each start, while no game runs, the launcher reads <c>/content/list</c> and
/// <c>/content/list.sig</c>, checks the signature against <c>content_key</c> of settings.json (ECDSA P-256, SHA-256, DER), downloads every listed file that is missing or differs under the name <c>&lt;name&gt;.part</c>, checks its size and SHA-256,
/// and only when all of them match renames them into place and deletes every other file of the folder. Any failure leaves the folder as it was, is logged, and the game starts anyway.
/// </summary>
public sealed partial class ContentPackages(string folder, ECDsa key, HttpClient http, ILogger? log = null, TimeSpan? within = null)
{
    /// <summary>Most packages a list may name (the game orders more of them unstably), and most files in all.</summary>
    public const int MaxPackages = 32, MaxFiles = 64;
    /// <summary>The longest list, signature and file the launcher takes.</summary>
    const long MaxList = 64 * 1024, MaxSignature = 256, MaxFile = 512L * 1024 * 1024;

    /// <summary>The per-user folder outside the game's: <c>%LOCALAPPDATA%\hunter-resurgence\content</c> (the staging profile's own beside it).</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LauncherProfile.Current.Folder, "content");

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")] private static partial Regex PackageName();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}\.(arc|tab)$")] private static partial Regex FileName();
    [GeneratedRegex(@"^[0-9A-Fa-f]{64}$")] private static partial Regex Hex();

    public sealed record ListedFile(string? Name, long Size, string? Sha256);
    public sealed record ListedPackage(string? Name, int Version, List<ListedFile>? Files);
    sealed record Listing(List<ListedPackage>? Packages);
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The public key of <c>content_key</c> (base64 of a SubjectPublicKeyInfo); null when it is not one.</summary>
    public static ECDsa? ParseKey(string? text)
    {
        try
        {
            var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(text ?? ""), out _);
            return key;
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return null; }
    }

    /// <summary>The files of a list, refused (<see cref="InvalidDataException"/>) unless every name, size and hash is well formed, no name repeats and there are at most <see cref="MaxPackages"/> packages.</summary>
    public static List<ListedFile> Parse(byte[] list)
    {
        var packages = JsonSerializer.Deserialize<Listing>(list, Web)?.Packages ?? throw new InvalidDataException("the list has no packages");
        if (packages.Count > MaxPackages) throw new InvalidDataException($"the list has {packages.Count} packages, at most {MaxPackages} are allowed");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ListedFile>();
        foreach (var p in packages)
        {
            if (p.Name is not { } name || !PackageName().IsMatch(name) || p.Version < 0 || p.Files is not { Count: > 0 } || !names.Add("package " + name)) throw new InvalidDataException("a package of the list is not valid");
            foreach (var f in p.Files)
                if (f.Name is not { } file || !FileName().IsMatch(file) || f.Size is < 1 or > MaxFile || f.Sha256 is not { } sha || !Hex().IsMatch(sha) || !names.Add(file)) throw new InvalidDataException("a file of the list is not valid");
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
        var parts = new List<string>();
        try
        {
            var ct = limit.Token;
            if (await Get("/content/list", MaxList, ct) is not { } list) { log?.LogInformation("The server publishes no content list: the content folder is left as it is"); return null; }
            var signature = await Get("/content/list.sig", MaxSignature, ct) ?? throw new InvalidDataException("the list has no signature");
            if (!key.VerifyData(list, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) throw new CryptographicException("the list's signature is not valid");
            var files = Parse(list);
            Directory.CreateDirectory(folder);
            var missing = files.Where(f => !Matches(Path.Combine(folder, f.Name!), f)).ToList();
            var (done, total) = (0L, missing.Sum(f => f.Size));
            if (total > 0) progress?.Invoke(0, total);
            foreach (var f in missing)
            {
                parts.Add(Path.Combine(folder, f.Name + ".part"));
                await Download(f, parts[^1], ct, n => { done += n; if (done == total || (done - n) >> 20 != done >> 20) progress?.Invoke(done, total); });
            }
            // every file has been checked: now they take their places
            foreach (var part in parts) File.Move(part, part[..^".part".Length], overwrite: true);
            var wanted = files.Select(f => f.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(folder).Where(p => !wanted.Contains(Path.GetFileName(p))))
            {
                File.Delete(path);
                log?.LogInformation("Removed from the content folder: {File}", Path.GetFileName(path));
            }
            if (parts.Count > 0) log?.LogInformation("The content packages are up to date: {Count} file(s) downloaded, {Total} in the list", parts.Count, files.Count);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException or OperationCanceledException)
        {
            foreach (var part in parts) try { File.Delete(part); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            var why = e is OperationCanceledException ? "it took too long" : e.Message;
            log?.LogWarning("The content packages were not updated, the old files stay and the game starts: {Why}", why);
            return why;
        }
    }

    /// <summary>The body of <paramref name="path"/>, null for a 404, never longer than <paramref name="max"/>.</summary>
    async Task<byte[]?> Get(string path, long max, CancellationToken ct)
    {
        using var answer = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null;
        answer.EnsureSuccessStatusCode();
        if (answer.Content.Headers.ContentLength > max) throw new InvalidDataException(path + " is too long");
        var body = await answer.Content.ReadAsByteArrayAsync(ct);
        return body.Length > max ? throw new InvalidDataException(path + " is too long") : body;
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

    async Task Download(ListedFile f, string part, CancellationToken ct, Action<int> read)
    {
        using var answer = await http.GetAsync("/content/files/" + f.Name, HttpCompletionOption.ResponseHeadersRead, ct);
        answer.EnsureSuccessStatusCode();
        await using var body = await answer.Content.ReadAsStreamAsync(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            for (int n; (n = await body.ReadAsync(buffer, ct)) > 0;)
            {
                total += n;
                read(n);
                if (total > f.Size) throw new InvalidDataException($"{f.Name} is longer than the list says");
                hash.AppendData(buffer, 0, n);
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
            }
        }
        if (total != f.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"{f.Name} does not match the list (size or SHA-256)");
        log?.LogInformation("Downloaded {File}, {Size} bytes", f.Name, total);
    }
}
