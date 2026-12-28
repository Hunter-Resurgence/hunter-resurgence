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
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>
/// The content packages (docs/launcher.md#content-packages): archive pairs published by the community server in a list its operator signed offline. Before a start, while no game runs, the launcher reads <c>/content/list</c> and
/// <c>/content/list.sig</c>, checks the signature against <c>content_key</c> of settings.json (ECDSA P-256, SHA-256, DER), builds the complete new set in <c>content.new</c> next to the content folder (a file that already matches is copied, any other is downloaded to a <c>.part</c>, a part left by an interrupted download is
/// resumed with a Range request; of an archive with a block list only the blocks this PC lacks are downloaded, <c>ContentBlocks.cs</c>), checks every file's size and SHA-256, and only then swaps the folders with renames (<c>content</c> to a retired name of its own, <c>content.new</c> to <c>content</c>), so the folder is always the old set or the new one, never a mix. Any failure leaves the old folder as it was, is logged, and the game starts anyway.
/// The package <see cref="FlocksPackage"/> belongs to an add-on the player can switch off: it is brought to the list the same way in <c>content.flocks</c> beside the content folder, where the game does not look, and moved into the content folder, as a folder of its own, only for a start with the add-on on.
/// </summary>
public sealed partial class ContentPackages(string folder, ECDsa key, HttpClient http, ILogger? log = null, TimeSpan? stall = null)
{
    /// <summary>Most packages a list may name (the game orders more of them unstably), and most files in all.</summary>
    public const int MaxPackages = 32, MaxFiles = 64;
    /// <summary>The longest list, signature and file the launcher takes.</summary>
    const long MaxList = 64 * 1024, MaxSignature = 256;
    /// <summary>The largest file a list may name. A bound against a broken list; the disk is checked for room before a download.
    /// Launchers up to v0.82.1 refuse the whole list for one file above 512 MiB: stay below that while they are around.</summary>
    const long MaxFile = 4L << 30;
    /// <summary>A download is given up after this many broken connections in a row that did not get at least <see cref="Headway"/> further.</summary>
    const int Attempts = 4;
    const long Headway = 1 << 20;
    /// <summary>A request that has brought nothing for this long is broken off: connecting, waiting for the answer, or between two reads. Nothing bounds the time of a file that keeps arriving; the small requests have a limit in all.</summary>
    readonly TimeSpan stall = stall ?? TimeSpan.FromSeconds(30);
    /// <summary>How long the list, and its signature, may take in all: they are a few KB.</summary>
    TimeSpan ListWithin => stall * 1.5;
    const string P256 = "1.2.840.10045.3.1.7";
    /// <summary>The permanent package, whose version the server is told, and the package of the add-on <see cref="FlocksAddon"/>, which the game mounts only while that add-on is on: both are recognised by these names in the list.</summary>
    public const string CommunityPackage = "community", FlocksPackage = "mandarin_flocks", FlocksAddon = "mandarin_duck";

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

    /// <summary>The packages of a list (a UTF-8 byte order mark in front is skipped), refused (<see cref="InvalidDataException"/>) unless it has exactly the members described, every package and file is well formed, no name repeats and there are at most <see cref="MaxPackages"/> packages.</summary>
    public static List<ListedPackage> Parse(byte[] list)
    {
        var json = list.AsSpan(list.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
        List<ListedPackage?> packages;
        try { packages = JsonSerializer.Deserialize<Listing>(json, Strict)?.Packages ?? throw new InvalidDataException("the list has no packages"); }
        catch (JsonException e) { throw new InvalidDataException("the list is not valid: " + e.Message, e); }
        if (packages.Count > MaxPackages) throw new InvalidDataException($"the list has {packages.Count} packages, at most {MaxPackages} are allowed");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = 0;
        foreach (var p in packages)
        {
            if (p?.Name is not { } name || !PackageName().IsMatch(name) || p.Version < 0 || p.Files is not { Count: > 0 } || !names.Add("package " + name)) throw new InvalidDataException("a package of the list is not valid");
            foreach (var f in p.Files)
                if (f?.Name is not { } file || !FileName().IsMatch(file) || f.Size is < 1 or > MaxFile || f.Sha256 is not { } sha || !Hex().IsMatch(sha) || !names.Add(file)) throw new InvalidDataException("a file of the list is not valid");
                else files++;
        }
        return files > MaxFiles ? throw new InvalidDataException($"the list has {files} files, at most {MaxFiles} are allowed") : packages!;
    }

    static List<ListedFile> FilesOf(IEnumerable<ListedPackage> packages) => [.. packages.SelectMany(p => p.Files!).Select(f => f!)];

    // everything beside the content folder is a sibling in the profile's folder: it belongs to the profile and is never inside the folder the game reads
    readonly string live = Path.TrimEndingDirectorySeparator(folder);
    /// <summary>The add-on's package while the game is not to mount it.</summary>
    string Parked => live + ".flocks";
    /// <summary>The add-on's package while the game is to mount it.</summary>
    string Added => Path.Combine(live, FlocksPackage);
    /// <summary>The list the content folder was last brought to.</summary>
    string Installed => live + ".list";

    CancellationTokenSource? running;
    /// <summary>The SHA-256 of each file this sync has looked at, by its path.</summary>
    readonly Dictionary<string, string> seen = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Tests only: called at "hash" (before each file is hashed), at "remove" (before each entry of a cleanup is looked at), at "swap" (right before the last look for a cancel) and at "release" (the checked folders are let go, the renames follow) with the source of the sync's token, which a cancel ends.</summary>
    internal Action<string, CancellationTokenSource>? Reached { get; set; }

    /// <summary>The free bytes of the drive a path is on (a test replaces it).</summary>
    internal Func<string, long> FreeSpace { get; set; } = path =>
    {
        try { return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return long.MaxValue; }  // not known: the write says it
    };

    /// <summary>What the last <see cref="SyncAsync"/> left for the game to mount, from the files it saw on disk: the version of <see cref="CommunityPackage"/> (0: not there, or not known) and whether <see cref="FlocksPackage"/> is mounted for the add-on: the add-on is on for this start, and the package is in the folder with its files as the list has them. With the add-on off it is false, also when the package could not be moved out.</summary>
    public (int Version, bool Flocks) Mounted { get; private set; }

    /// <summary>The last sync or look met a 401: the server gives its content to a signed-in player only, and this one was not. The background download then waits for another sign-in.</summary>
    public bool NeedsSignIn { get; private set; }

    /// <summary>The last sync met a file that was not what the list says (a wrong one published, or one changed or removed here): trying again soon would load it whole again.</summary>
    public bool Corrupt { get; private set; }

    /// <summary>The most a background sync reads, in bytes per second: it goes on for hours beside everything else, so it takes a modest part of the line and of the server's.</summary>
    internal long BackgroundRate { get; set; } = 2 << 20;

    /// <summary>The list the last good sync finished with: with a <c>content.list</c> that cannot be written, or no folder to hold anything, it still says that nothing is new.</summary>
    byte[]? done;
    long rate, paced, pacedFrom;

    /// <summary>Brings the folder to the signed list. Null: it is in step (or the server publishes no list: the folder is left alone); else why it was left as it was. <paramref name="progress"/> gets the bytes done and the bytes to download when a download starts and then about once per MiB.
    /// <paramref name="gameRunning"/> is asked at the start and again at the commit boundary, after the last hash. <paramref name="cancel"/> ends the download: the folder stays as it was, what was loaded stays for the next sync. Nothing else limits how long a sync may take. <paramref name="session"/>: the player's sign-in as it is at each request, sent with every request over https; null when signed out. With <paramref name="flocks"/> the add-on <see cref="FlocksAddon"/> is on for the start that follows, so the game is to mount <see cref="FlocksPackage"/> too; else that package is moved out of the folder; when it cannot be (a file of it is held open) it stays mounted and a warning is logged.</summary>
    public async Task<string?> SyncAsync(Func<bool> gameRunning, Action<long, long>? progress = null, bool flocks = false, CancellationToken cancel = default, Func<string?>? session = null, Func<IDisposable?>? background = null)
    {
        Mounted = default;
        NeedsSignIn = false;
        Corrupt = false;
        (rate, paced, pacedFrom) = (background is null ? 0 : BackgroundRate, 0, Environment.TickCount64);
        seen.Clear();
        // the game keeps its archives open for the whole session
        if (gameRunning()) { log?.LogInformation("The content packages are not checked: a game runs"); return "a game runs"; }
        if (!Path.IsPathFullyQualified(live)) { log?.LogWarning("The content packages are not checked: {Folder} is not an absolute path", folder); return "the content folder is not an absolute path"; }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        running = limit;
        signedIn = session;
        refused.Clear();
        HeldFolder? parentDir = null;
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
            // before the server is asked anything: whatever happens next, the add-on's package is mounted only when this start puts it back
            using (Turn(background)) Park(ct);
            Sweep(live, ct);  // only retired folders nothing uses: not worth the start lock
            Sweep(Parked, ct);
            if (signedIn?.Invoke() is { } now && now == bannedSession) throw new HttpRequestException("the server refused this account");
            ReadWholeOnly();
            if (await Get("/content/list", MaxList, ListWithin, ct) is not { } list)
            {
                log?.LogInformation("The server publishes no content list: the content folder is left as it is");
                if (background is null) await UseInstalled(flocks, gameRunning, ct);
                return null;
            }
            var signature = await Get("/content/list.sig", MaxSignature, ListWithin, ct) ?? throw new InvalidDataException("the list has no signature");
            if (!key.VerifyData(list, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) throw new CryptographicException("the list's signature is not valid");
            var packages = Parse(list);
            var add = FilesOf(packages.Where(p => p.Name == FlocksPackage));
            if (Directory.Exists(Added) && !gameRunning())
                using (Turn(background)) Park(ct);  // once more: what held a file may have let go
            // a package that still cannot be moved is left where it is: a swap would fail on the same file, so it alone is no reason for one
            await Bring(live, FilesOf(packages.Where(p => p.Name != FlocksPackage)), gameRunning, progress, ct, keep: Directory.Exists(Added) ? FlocksPackage : null, background);
            Record(list);
            if (!Directory.Exists(Added))
            {
                if (add.Count > 0) await Bring(Parked, add, gameRunning, progress, ct, background: background);
                else if (Directory.Exists(Parked))
                    using (Turn(background)) Remove(new DirectoryInfo(Parked), ct, defer: true);
            }
            KeepWholeOnly(packages.SelectMany(p => p.Files!).Select(f => f!.Sha256!));
            done = list;
            if (background is not null) return null;  // nothing is mounted for a start
            var version = packages.Find(p => p.Name == CommunityPackage)?.Version ?? 0;
            Mounted = (version, false);
            Mounted = (version, await Place(flocks && version > 0, add, gameRunning, ct));
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException or OperationCanceledException)
        {
            // what was built in a staging folder stays (a part that was cut short is resumed at the next start); a failure before the swap leaves the folder as it was, one during it says in its message what it left
            var why = e is OperationCanceledException ? "it was cancelled" : e.Message;
            if (background is not null) log?.LogInformation("The background download of the content packages stopped: {Why}", why);
            else
            {
                log?.LogWarning("The content packages were not updated and the game starts: {Why}", why);
                await UseInstalled(flocks, gameRunning, CancellationToken.None);  // also after a cancel: the game starts with what is there
            }
            return why;
        }
        finally
        {
            parentDir?.Dispose();
            running = null;
        }
    }

    /// <summary>The list the server publishes now when the folder was not brought to it: what a background download has to do; null when there is nothing (no list, or the recorded one). Only the list and its signature are asked for, so asking often costs next to nothing.
    /// Throws as a failed sync would (<see cref="NeedsSignIn"/> says when a sign-in is what is missing).</summary>
    public async Task<byte[]?> PublishedIsNewAsync(Func<string?>? session, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        running = limit;
        signedIn = session;
        NeedsSignIn = false;
        rate = 0;
        try
        {
            if (signedIn?.Invoke() is { } now && now == bannedSession) throw new HttpRequestException("the server refused this account");
            if (await Get("/content/list", MaxList, ListWithin, limit.Token) is not { } list) return null;
            if (done is not null && done.AsSpan().SequenceEqual(list)) return null;
            if (Directory.Exists(live) && File.Exists(Installed) && FileSwap.ReadAll(Installed).AsSpan().SequenceEqual(list) && HasAddon(list)) return null;
            var signature = await Get("/content/list.sig", MaxSignature, ListWithin, limit.Token) ?? throw new InvalidDataException("the list has no signature");
            if (!key.VerifyData(list, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) throw new CryptographicException("the list's signature is not valid");
            return list;
        }
        finally { running = null; }
    }

    /// <summary>The add-on's package is loaded after the list is recorded, so a sync that stopped in it left the recorded list without it: by names and sizes, without a hash.</summary>
    bool HasAddon(byte[] list)
    {
        try
        {
            var files = FilesOf(Parse(list).Where(p => p.Name == FlocksPackage));
            var folder = Directory.Exists(Added) ? Added : Parked;
            return files.Count == 0 || files.All(f => new FileInfo(Path.Combine(folder, f.Name!)) is { Exists: true } i && i.Length == f.Size);
        }
        catch (InvalidDataException) { return true; }  // the sync that recorded it took it
    }

    /// <summary>The file whose holder downloads (<see cref="ContentBackground"/>): one download at a time across every launcher of this profile.</summary>
    public string LockPath => live + ".lock";

    /// <summary>What the background download keeps over a restart.</summary>
    public string StatePath => live + ".background";

    /// <summary>For a background sync: the game-start lock around what changes the folder, so that no start runs meanwhile; a start of this launcher (<paramref name="background"/> null) already holds it.</summary>
    static IDisposable? Turn(Func<IDisposable?>? background) =>
        background is null ? null : background() ?? throw new InvalidDataException("a game start is in progress");

    /// <summary>Moves the add-on's package out of the content folder, in one rename of its folder (a link in either place is removed as a link). When it cannot be moved (a file of it is held open) that is logged and it stays where it is.</summary>
    void Park(CancellationToken ct)
    {
        if (IsLink(Parked)) Remove(At(Parked), ct, defer: false);
        if (IsLink(Added)) { Remove(At(Added), ct, defer: false); return; }
        if (!Directory.Exists(Added)) return;
        if (Directory.Exists(Parked) && !Remove(new DirectoryInfo(Parked), ct, defer: false)) return;
        try { Directory.Move(Added, Parked); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogWarning("The content folder keeps {Package}, which could not be moved out: {Why}", FlocksPackage, e.Message); }
    }

    /// <summary>Moves the add-on's package into the content folder, in one rename: it is there whole or not at all. False when a game runs or the rename fails: it stays outside and the start goes on.</summary>
    bool Mount(Func<bool> gameRunning)
    {
        if (gameRunning()) return false;
        try
        {
            if (IdOf(live) is null || IdOf(Parked) is null) return false;  // a link in either place throws
            Directory.Move(Parked, Added);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log?.LogWarning("The content folder does not get {Package}: {Why}", FlocksPackage, e.Message);
            return false;
        }
    }

    /// <summary>Puts the add-on's package where this start wants it and says whether it is mounted for the add-on (<paramref name="on"/>). One that could not be moved out counts when its files are as <paramref name="add"/> lists them; with the add-on off, or other files, it stays mounted all the same, the add-on is not reported and a warning is logged.</summary>
    async Task<bool> Place(bool on, List<ListedFile> add, Func<bool> gameRunning, CancellationToken ct)
    {
        var stayed = Directory.Exists(Added);
        var from = stayed ? Added : Parked;
        var usable = on && add.Count > 0 && Entries(from).Count == add.Count && await Holds(from, add, ct);
        if (!stayed) return usable && Mount(gameRunning);
        if (!usable) log?.LogWarning("The game mounts {Package} although {Why}: {Addon} is not reported as on", FlocksPackage, on ? "it is not the listed one" : "the add-on is off or the content's version is not known", FlocksAddon);
        return usable;
    }

    /// <summary>For a start that did not bring the folder to the server's list (none published, or a failure): the folder by the last list it was brought to. <see cref="Mounted"/> gets that list's version only when the permanent package's files are there, and the add-on's package is mounted only together with them. The files are looked at under <paramref name="ct"/> (a hash this start already made is not made again).</summary>
    async Task UseInstalled(bool flocks, Func<bool> gameRunning, CancellationToken ct)
    {
        try
        {
            if (!flocks && Directory.Exists(Added) && !gameRunning()) Park(CancellationToken.None);  // once more; a rename takes no time
            if (!File.Exists(Installed)) return;
            var packages = Parse(FileSwap.ReadAll(Installed));
            if (packages.Find(p => p.Name == CommunityPackage) is not { } community || !await Holds(live, FilesOf([community]), ct)) return;
            Mounted = (community.Version, false);
            Mounted = (community.Version, await Place(flocks && community.Version > 0, FilesOf(packages.Where(p => p.Name == FlocksPackage)), gameRunning, ct));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            log?.LogWarning("The content in the folder could not be checked: {Why}", e is OperationCanceledException ? "it was cancelled" : e.Message);
        }
    }

    /// <summary>Keeps the list the content folder was just brought to, beside it. It is written only when it changes, to a temporary file that then takes its place: when that fails (a full disk, a held file) the old one stays and the sync goes on.</summary>
    void Record(byte[] list)
    {
        try
        {
            if (IsLink(Installed)) File.Delete(Installed);  // a link is deleted as a link, never written through
            else if (File.Exists(Installed) && FileSwap.ReadAll(Installed).AsSpan().SequenceEqual(list)) return;
            File.Delete(Installed + ".part");
            FileSwap.Replace(Installed, list);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogWarning("The list of the content folder was not saved: {Why}", e.Message); }
    }

    /// <summary>Makes <paramref name="target"/> hold exactly <paramref name="files"/>: nothing to do when it does, else the new set is built complete in its <c>.new</c> sibling and swapped in. Throws when it cannot. An entry named <paramref name="keep"/> does not count against the folder being in step.</summary>
    async Task Bring(string target, List<ListedFile> files, Func<bool> gameRunning, Action<long, long>? progress, CancellationToken ct, string? keep = null, Func<IDisposable?>? background = null)
    {
        IDisposable? turn = null;
        var staging = target + ".new";
        HeldFolder? stagingDir = null, liveDir = null;
        var held = new List<FileStream>();
        try
        {
            var liveId = IdOf(target);
            // what the folder holds now, by its stored names (a name that differs in case only is another file: the game reads the exact one); every listed file is hashed in full at every start
            var current = Entries(target);
            var liveOk = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
                if (current.GetValueOrDefault(f.Name!) is FileInfo { LinkTarget: null } i && await Matches(i, f, ct)) liveOk.Add(f.Name!);
            if (current.Count - (keep is not null && current.ContainsKey(keep) ? 1 : 0) == files.Count && liveOk.Count == files.Count)
            {
                if (Directory.Exists(staging) || IsLink(staging)) Remove(At(staging), ct, defer: true);
                return;
            }

            // the complete new set is built beside the folder
            if (IsLink(staging)) Remove(new DirectoryInfo(staging), ct, defer: false);
            Directory.CreateDirectory(staging);
            stagingDir = OpenDirectory(staging, shared: 3);
            var staged = Entries(staging);
            var stagedOk = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
                if (staged.GetValueOrDefault(f.Name!) is FileInfo { LinkTarget: null } s && await Matches(s, f, ct)) stagedOk.Add(f.Name!);
            var download = files.Where(f => !stagedOk.Contains(f.Name!) && !liveOk.Contains(f.Name!)).ToList();
            // what stays in the staging folder: the files that are right, and a part only for a file that still has to be downloaded (a part of any other is dead weight that would fail the final membership check every time). An archive or a part of one that
            // an interrupted update to another list left is a source of blocks, so it goes only after the downloads
            var wanted = stagedOk.Concat(download.Select(f => f.Name + ".part")).ToHashSet(StringComparer.Ordinal);
            var listed = files.Select(f => f.Name!).ToHashSet(StringComparer.Ordinal);
            var spare = new List<FileInfo>();
            foreach (var e in staged.Values.Where(e => e is DirectoryInfo || !wanted.Contains(e.Name)).ToList())
            {
                var archive = e.Name.EndsWith(".part", StringComparison.Ordinal) ? e.Name[..^5] : e.Name;
                if (e is FileInfo { LinkTarget: null } left && archive.EndsWith(".arc", StringComparison.Ordinal) && !listed.Contains(archive)) spare.Add(left);
                else Remove(e, ct, defer: false);
            }
            void DropSpare() { foreach (var s in spare) Remove(s, ct, defer: false); spare.Clear(); }

            // old and new lie side by side until the swap: said before anything is downloaded, not by the write that fails
            var needed = files.Where(f => !stagedOk.Contains(f.Name!)).Sum(f => f.Size) - download.Sum(f => new FileInfo(Path.Combine(staging, f.Name + ".part")) is { Exists: true, LinkTarget: null } p ? Math.Min(f.Size, p.Length) : 0);
            if (FreeSpace(staging) < needed) DropSpare();
            if (FreeSpace(staging) is var free && free < needed) throw new IOException($"not enough free space on the drive: {needed / 1e6:F0} MB are needed, {free / 1e6:F0} MB are free");

            foreach (var f in files.Where(f => !stagedOk.Contains(f.Name!) && liveOk.Contains(f.Name!)))
                await Copy(Path.Combine(target, f.Name!), Path.Combine(staging, f.Name!), ct);
            var recipes = await Recipes([.. download.Where(f => !wholeOnly.Contains(f.Sha256!))], [.. Sources(target), .. spare.Select(s => s.FullName)], ct);
            var estimates = download.Select(f =>
            {
                var have = PartLength(Path.Combine(staging, f.Name + ".part"), f.Size);
                return recipes.TryGetValue(f.Name!, out var r) ? r.FetchBelow(have - have % Block) : have;
            }).ToList();
            // the progress counts what is downloaded, not the size of the files
            var (done, total) = (estimates.Sum(), download.Sum(f => recipes.GetValueOrDefault(f.Name!)?.Fetch ?? f.Size));
            if (total > 0) progress?.Invoke(done, total);
            void Count(long more, long longer)
            {
                done += more;
                total += longer;
                if (longer != 0 || done == total || (done - more) >> 20 != done >> 20) progress?.Invoke(done, total);
            }
            for (var n = 0; n < download.Count; n++)
            {
                var file = download[n];
                var had = estimates[n];  // the bytes of this file the progress counts
                Task Load() => Retrying(() => Download(file, staging, recipes, had, ct, (more, longer) => { had += more; Count(more, longer); }), () => had, ct);
                try { await Load(); }
                // the attempts are used up: ranges that the server answers with an error, or that never brought anything, are given up for the whole file; a resume likewise on an error answer
                catch (Broken e) when (!refused.Contains(file.Sha256!) && (recipes.ContainsKey(file.Name!) ? e.Answered || had <= estimates[n] : e.Answered && had > 0))
                {
                    log?.LogInformation("{File}: the ranges do not come, the whole file is downloaded: {Why}", file.Name, e.Message);
                    if (recipes.Remove(file.Name!, out var recipe)) Count(0, file.Size - recipe.Fetch);
                    refused.Add(file.Sha256!);
                    await Load();
                }
                File.Move(Path.Combine(staging, file.Name + ".part"), Path.Combine(staging, file.Name!));
            }
            DropSpare();

            // the commit boundary: every staged file is held (no writer, no delete) while it is hashed and until the renames, then the membership, the folders' identities and the game are looked at once more, after the last hash
            foreach (var f in files)
            {
                if (new FileInfo(Path.Combine(staging, f.Name!)) is not { LinkTarget: null, Exists: true } info || info.Length != f.Size) throw Bad($"{f.Name} changed in the staging folder");
                var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                held.Add(stream);
                if (!(await Hash(stream, ct)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw Bad($"{f.Name} changed in the staging folder");
            }
            // in this order, with nothing between them and the renames: the game (a process list is the slow one), then what the renames would act on: the staging folder's exact members, its identity, and the content folder itself, held open (nobody can rename it) until just before our own rename
            turn = Turn(background);  // released on the same thread: no await from here to the end of the swap
            if (gameRunning()) throw new InvalidDataException("a game started during the update");
            var now = Entries(staging);
            if (now.Count != files.Count || files.Any(f => now.GetValueOrDefault(f.Name!) is not FileInfo { LinkTarget: null })) throw new InvalidDataException("the staging folder does not hold exactly the listed files");
            if (IdOf(staging) != stagingDir.Id) throw new InvalidDataException("the staging folder was replaced");
            liveDir = Directory.Exists(target) ? OpenDirectory(target, shared: 3) : null;
            if (liveDir?.Id != liveId) throw new InvalidDataException("the content folder was replaced");
            Reached?.Invoke("swap", running!);
            ct.ThrowIfCancellationRequested();  // the last place a cancel stops the sync: from here the swap is finished or undone
            foreach (var h in held) h.Dispose();
            held.Clear();
            stagingDir.Dispose();
            liveDir?.Dispose();
            Reached?.Invoke("release", running!);
            var retired = Swap(target, staging, liveId, ct);
            turn?.Dispose();  // the renames are done: a start need not wait for the cleanup
            turn = null;
            if (retired is not null) Remove(new DirectoryInfo(retired), ct, defer: true);
            foreach (var f in files) seen[new FileInfo(Path.Combine(target, f.Name!)).FullName] = f.Sha256!;
            log?.LogInformation("The content packages are up to date in {Folder}: {Count} file(s) downloaded, {Total} in it", Path.GetFileName(target), download.Count, files.Count);
        }
        finally
        {
            turn?.Dispose();
            foreach (var h in held) h.Dispose();
            stagingDir?.Dispose();
            liveDir?.Dispose();
        }
    }

    /// <summary>The identity of a folder itself, null when there is none (a link or any other reparse point is <see cref="InvalidDataException"/>).</summary>
    static DirId? IdOf(string path) => Directory.Exists(path) ? OpenDirectory(path, shared: 7).Use(d => d.Id) : null;

    /// <summary>
    /// The event content is optional: a missing or empty content folder only means the game has none until a sync brings it, so an old set is never restored: a signed empty list is a real update, and restoring would bring back content the operator withdrew. At the start of every sync what earlier swaps left is deleted, best effort and never blocking (a link as a link): the retired
    /// folders of <paramref name="target"/>, which are directories named exactly after it with <c>.old-</c> and eight lower-case hex digits (the form <see cref="Swap"/> makes, different every time so that a leftover can never stand in the way of a later swap); no other entry of the profile's folder is looked at, however its name starts.
    /// The staging folder is kept: its files and parts are what a sync builds on.
    /// </summary>
    void Sweep(string target, CancellationToken ct)
    {
        var name = new Regex(@"\A" + Regex.Escape(Path.GetFileName(target)) + @"\.old-[0-9a-f]{8}\z", RegexOptions.CultureInvariant);
        foreach (var leftover in new DirectoryInfo(Path.GetDirectoryName(target)!).EnumerateDirectories().Where(d => name.IsMatch(d.Name)).ToList())
            Remove(leftover, ct, defer: true);
    }

    /// <summary>
    /// The swap of <paramref name="staging"/> into <paramref name="target"/> (described here for the content folder), for the folder that was checked (<paramref name="checkedLive"/>: its identity, null when there was none): two renames on one volume. With none, only <c>content.new</c> becomes <c>content</c> (a folder that appeared meanwhile makes that fail, nothing is retired or deleted).
    /// With one, <c>content</c> is renamed to a retired name of its own and the folder that was retired must be the checked one (its identity, on a handle): any other is put back, or kept under a name the sweep does not touch, and never deleted. Then <c>content.new</c> becomes <c>content</c>; when that fails the retired folder is put
    /// back once. A file that a game (or anything) holds open without delete sharing makes the first rename fail with nothing changed. The exception says what the state is. The retired folder is then deleted as far as it can be; what stays is deleted at a later start.
    /// </summary>
    /// <returns>The retired folder the caller deletes; null when there was none.</returns>
    string? Swap(string target, string staging, DirId? checkedLive, CancellationToken ct)
    {
        if (checkedLive is null)
        {
            Directory.Move(staging, target);
            return null;
        }
        var retired = target + ".old-" + Guid.NewGuid().ToString("N")[..8];
        Directory.Move(target, retired);
        bool same;
        try { same = IdOf(retired) == checkedLive; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { same = false; }
        if (!same)
        {
            var outcome = PutBack(retired, target) ? "it was put back"
                : PutBack(retired, target + ".kept-" + Guid.NewGuid().ToString("N")[..8]) ? "it was kept beside the content folder, which is missing until the next start"
                : "it stays as " + Path.GetFileName(retired);
            throw new InvalidDataException($"the content folder was replaced during the swap, nothing was deleted and {outcome}");
        }
        try { Directory.Move(staging, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException(PutBack(retired, target)
                ? $"the new content folder could not be put in place and the old one was put back: {e.Message}"
                : $"the new content folder could not be put in place and the old one could not be put back, so the content folder is missing until the next start: {e.Message}", e);
        }
        return retired;
    }

    static bool PutBack(string from, string to)
    {
        try { Directory.Move(from, to); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Deletes a file or a folder with everything in it; true when it is gone. A link is only ever deleted as a link, and nothing below it is looked at. An attribute is never changed on a file that has another name too (a hard link): clearing the read-only flag there would clear it on the other file as well,
    /// so such a file stays when it cannot be deleted. What cannot be removed is logged and left. A cancel is looked at between entries: <paramref name="defer"/> (after a committed swap, or on the no-change path) leaves the rest for the next start, else the sync stops.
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

    /// <summary>What stands at <paramref name="path"/>, as a folder or a file.</summary>
    static FileSystemInfo At(string path) => Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);

    /// <summary>Whether <paramref name="path"/> is a junction or a symbolic link (not any other reparse point, such as a cloud placeholder).</summary>
    static bool IsLink(string path) => At(path).LinkTarget is not null;

    /// <summary>The entries of a folder by their stored names; none for a folder that does not exist.</summary>
    static Dictionary<string, FileSystemInfo> Entries(string path) =>
        Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFileSystemInfos().ToDictionary(e => e.Name, StringComparer.Ordinal) : [];

    /// <summary>The bytes of a part the progress counts at first: those of a part that is shorter than its file (a whole or longer one is checked or emptied first, and counted when it is known to be right).</summary>
    static long PartLength(string part, long size) => File.Exists(part) && !IsLink(part) && new FileInfo(part).Length is var n && n < size ? n : 0;

    /// <summary>A request that brought nothing for the stall limit, or whose connection failed or ended early. What was loaded stays, and another attempt may go on from there.</summary>
    sealed class Broken(string message, Exception? inner = null, bool answered = false) : IOException(message, inner)
    {
        /// <summary>The server said so: it answered with a status that may pass.</summary>
        public bool Answered => answered;
    }

    /// <summary>The answer to <paramref name="request"/> as soon as its headers are there, within the stall limit. <paramref name="quiet"/> is the request's own token, linked to <paramref name="ct"/> and armed anew before every read (<see cref="Read"/>).</summary>
    async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationTokenSource quiet, CancellationToken ct)
    {
        var path = request.RequestUri!.OriginalString;
        // the one place every content request passes: the player's sign-in goes to the configured server only, over https (its client follows no redirect), and into no message
        var sent = signedIn?.Invoke();
        if (sent is not null && http.BaseAddress?.Scheme == Uri.UriSchemeHttps) request.Headers.TryAddWithoutValidation("Cookie", $"{ServerSessionApi.Cookie}={sent}");
        quiet.CancelAfter(stall);
        HttpResponseMessage answer;
        try { answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token); }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw Break(path, e); }
        if (answer.StatusCode == HttpStatusCode.Unauthorized) NeedsSignIn = true;
        if (answer.StatusCode == HttpStatusCode.Forbidden && sent is not null && await SaysBanned(answer, quiet.Token)) bannedSession = sent;
        if (answer.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests) && (int)answer.StatusCode < 500) return answer;
        using (answer) throw new Broken($"{path}: the server answered {(int)answer.StatusCode}", answered: true);
    }

    /// <summary>Whether a refusal is the server's <c>{"error":"banned"}</c> and not another 403, such as a page of the bot protection.</summary>
    static async Task<bool> SaysBanned(HttpResponseMessage answer, CancellationToken ct)
    {
        try
        {
            await answer.Content.LoadIntoBufferAsync(1024, ct);
            using var body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct));
            return body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String && error.ValueEquals("banned");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException) { return false; }
    }

    /// <summary>The sign-in of the sync that runs now, and the one the server refused as banned: it is not asked again with that.</summary>
    Func<string?>? signedIn;
    string? bannedSession;

    InvalidDataException Bad(string why)
    {
        Corrupt = true;
        return new(why);
    }

    /// <summary>One read of an answer's body, within the stall limit; a background sync's reads are spaced to <see cref="rate"/>.</summary>
    async Task<int> Read(string path, Stream body, byte[] buffer, CancellationTokenSource quiet, CancellationToken ct)
    {
        if (rate > 0 && paced * 1000 / rate - (Environment.TickCount64 - pacedFrom) is > 0 and var early) await Task.Delay(TimeSpan.FromMilliseconds(early), ct);
        quiet.CancelAfter(stall);
        try
        {
            var n = await body.ReadAsync(buffer, quiet.Token);
            paced += n;
            return n;
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw Break(path, e); }
    }

    Broken Break(string path, Exception e) => new($"{path}: {(e is OperationCanceledException ? $"no data for {stall.TotalSeconds:0.#} s" : e.Message)}", e);

    /// <summary>Runs <paramref name="attempt"/> again after a broken connection, a little later each time; it goes on from where the last one stopped. <paramref name="done"/> says how far it is.</summary>
    async Task Retrying(Func<Task> attempt, Func<long> done, CancellationToken ct)
    {
        var mark = done();  // the furthest point that counted: a server that starts over must get past it again
        for (var failed = 0; ;)
        {
            try
            {
                await attempt();
                return;
            }
            catch (Broken e)
            {
                if (done() - mark >= Headway) (mark, failed) = (done(), 1);
                else failed++;
                if (failed >= Attempts) throw;
                log?.LogInformation("The download broke off and is tried again: {Why}", e.Message);
                await Task.Delay(stall / 30 * failed, ct);
            }
        }
    }

    /// <summary>The body of <paramref name="path"/>, null for a 404, never longer than <paramref name="max"/> (also when the answer has no length) and there within <paramref name="within"/> however it trickles.</summary>
    async Task<byte[]?> Get(string path, long max, TimeSpan within, CancellationToken ct)
    {
        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);
        all.CancelAfter(within);
        try { return await GetAll(path, max, all.Token, ct); }
        catch (Broken) when (all.IsCancellationRequested && !ct.IsCancellationRequested) { throw new Broken($"{path}: not there after {within.TotalSeconds:0.#} s"); }
    }

    async Task<byte[]?> GetAll(string path, long max, CancellationToken until, CancellationToken ct)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(until);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var answer = await Send(request, quiet, ct);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null;
        answer.EnsureSuccessStatusCode();
        if (answer.Content.Headers.ContentLength > max) throw new InvalidDataException(path + " is too long");
        await using var body = await answer.Content.ReadAsStreamAsync(quiet.Token);
        using var all = new MemoryStream();
        var buffer = new byte[8192];
        for (int n; (n = await Read(path, body, buffer, quiet, ct)) > 0;)
        {
            if (all.Length + n > max) throw new InvalidDataException(path + " is too long");
            all.Write(buffer, 0, n);
        }
        return all.ToArray();
    }

    /// <summary>The SHA-256 of what is left of a stream (from its position), read in blocks that each look for a cancel.</summary>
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
            var sha = seen[file.FullName] = await Hash(s, ct);
            return sha.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether every one of <paramref name="files"/> is in <paramref name="target"/> as listed. A file this sync already hashed (or put there, checked) is not read again.</summary>
    async Task<bool> Holds(string target, List<ListedFile> files, CancellationToken ct)
    {
        var there = Entries(target);
        foreach (var f in files)
        {
            if (there.GetValueOrDefault(f.Name!) is not FileInfo { LinkTarget: null } i) return false;
            if (seen.TryGetValue(i.FullName, out var sha) ? i.Length != f.Size || !sha.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase) : !await Matches(i, f, ct)) return false;
        }
        return true;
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
    /// Downloads <paramref name="f"/> into its part file in the staging folder <paramref name="staging"/>, continuing the bytes of it that are there (<paramref name="estimate"/> is what the progress counted; a Range request, a server that answers the whole file starts it over). The part is held open from the check to the end:
    /// nothing can put a link in its place meanwhile, and a part that is wrong is emptied and deleted. With a recipe for it in <paramref name="recipes"/> the file is built from what is on this PC and the ranges it lacks (<see cref="Assemble"/>); when that does not give the listed file, the recipe is dropped and the whole file is downloaded.
    /// <paramref name="count"/> gets the change of the bytes done and of the bytes to download.
    /// </summary>
    async Task Download(ListedFile f, string staging, Dictionary<string, Recipe> recipes, long estimate, CancellationToken ct, Action<long, long> count)
    {
        var recipe = recipes.GetValueOrDefault(f.Name!);
        var part = Path.Combine(staging, f.Name + ".part");
        var fs = OpenPart(part);
        var bad = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var have = fs.Length;
            var reported = estimate;
            var planned = recipe?.Fetch ?? f.Size;
            void Report(long to) { count(to - reported, 0); reported = to; }
            // what a part of this length counts as done: with a recipe, only what of it had to be downloaded
            long Counted(long length) => recipe?.FetchBelow(length) ?? length;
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

            if (recipe is not null && have < f.Size && have % Block != 0) fs.SetLength(have -= have % Block);
            if (have > f.Size) Empty();
            else if (have > 0) await Start(have);
            if (have == f.Size)
            {
                if (Convert.ToHexString(hash.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) { Report(planned); return; }  // whole and right
                Empty();
            }
            else Report(Counted(have));

            if (recipe is not null)
            {
                var before = Counted(have);
                var built = await Assemble(f, recipe, fs, hash, buffer, got => Report(before + got), ct);
                if (built == Built.Done) return;
                log?.LogInformation("{File} could not be built ({Why}), the whole file is downloaded", f.Name, built);
                count(0, f.Size - planned);
                recipes.Remove(f.Name!);  // a later attempt goes on with the whole file
                recipe = null;
                have = fs.Length;
                Report(have);
                if (built == Built.Refused) refused.Add(f.Sha256!);
                else
                {
                    // what was built may hold wrong blocks (a wrong list; a file on this PC that changed under the build): it goes
                    if (built == Built.WrongList) TakeWhole(f.Sha256!);
                    Empty();
                }
            }

            while (true)
            {
                // ranges that were refused once are not asked for again in this sync; what is loaded stays until the whole file comes
                var ranged = have > 0 && !refused.Contains(f.Sha256!);
                using var request = new HttpRequestMessage(HttpMethod.Get, "/content/files/" + f.Name);
                if (ranged) request.Headers.Range = new RangeHeaderValue(have, null);
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var answer = await Send(request, quiet, ct);  // 408, 429 and 5xx are tried again like a broken connection
                // a lasting refusal: any other status but the asked range or the whole file (416: the part is not a start of this file any more)
                if (ranged && (!answer.IsSuccessStatusCode || (answer.StatusCode == HttpStatusCode.PartialContent && answer.Content.Headers.ContentRange?.From != have))) { refused.Add(f.Sha256!); continue; }
                answer.EnsureSuccessStatusCode();
                if (refused.Contains(f.Sha256!)) TakeWhole(f.Sha256!);  // the server gives the file but not its ranges: also at the next start
                var resumed = have > 0 && answer.StatusCode == HttpStatusCode.PartialContent && answer.Content.Headers.ContentRange?.From == have;
                if (have > 0 && !resumed) Empty();
                var total = have;
                fs.Position = have;
                await using var body = await answer.Content.ReadAsStreamAsync(ct);
                for (int n; (n = await Read(f.Name!, body, buffer, quiet, ct)) > 0;)
                {
                    total += n;
                    if (total > f.Size) throw Bad($"{f.Name} is longer than the list says");
                    hash.AppendData(buffer, 0, n);
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                    Report(total);
                }
                // an answer with a length that ends early fails in the read; one without says nothing, so it is taken for a cut connection
                if (total < f.Size && answer.Content.Headers.ContentLength is null) throw new Broken($"{f.Name}: the answer ended early");
                if (total != f.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw Bad($"{f.Name} does not match the list (size or SHA-256)");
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
