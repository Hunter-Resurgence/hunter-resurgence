using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>
/// Downloading only what changed (docs/launcher.md#content-packages). Beside <c>&lt;name&gt;.arc</c> the server may hold <c>&lt;name&gt;.blocks</c>: the first 8 bytes of the SHA-256 of every 2,048 bytes of the archive (the last block may be shorter), and nothing else. A block that an archive on this PC already has is copied from it, the others are
/// asked for with range requests. So a new version of an archive keeps unchanged entries byte for byte (same compression level) at whole multiples of 2,048 bytes, else they are downloaded again.
/// The block list is not signed and needs no trust: it only chooses what is fetched, and the finished file is used only with the size and SHA-256 of the signed list, else the whole file is downloaded.
/// </summary>
public sealed partial class ContentPackages
{
    /// <summary>The unit of reuse (the alignment of an archive's entries, so one that moved is still found), and the bytes of its hash in a block list.</summary>
    const int Block = 2048, BlockHash = 8;
    /// <summary>A run of at most this many blocks that are here, between two that are not, is downloaded with them: one request is cheaper than two.</summary>
    const int JoinGap = 32;
    /// <summary>With more requests than this the whole file is downloaded instead.</summary>
    const int MaxRanges = 200;

    /// <summary>Where a block lies on this PC; no file: it is downloaded.</summary>
    readonly record struct Source(string? File, long Offset);

    /// <summary>What a file is built from, block by block, and the bytes of it that are downloaded.</summary>
    sealed record Recipe(long Size, Source[] Blocks, long Fetch)
    {
        /// <summary>The bytes of the first <paramref name="length"/> (whole blocks, or the whole file) that are downloaded.</summary>
        public long FetchBelow(long length)
        {
            long sum = 0;
            for (var i = 0; i < Blocks.Length && (long)i * Block < length; i++)
                if (Blocks[i].File is null) sum += Math.Min(Block, Size - (long)i * Block);
            return sum;
        }
    }

    /// <summary>The files (by SHA-256) that are taken whole, at this start and later ones: their block list turned out wrong, or the server did not give their ranges. Kept beside the content folder.</summary>
    readonly HashSet<string> wholeOnly = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The files (by SHA-256) whose ranges were refused in this sync.</summary>
    readonly HashSet<string> refused = new(StringComparer.OrdinalIgnoreCase);
    string WholeOnly => live + ".whole";

    void ReadWholeOnly()
    {
        wholeOnly.Clear();
        try
        {
            if (File.Exists(WholeOnly) && !IsLink(WholeOnly)) wholeOnly.UnionWith(File.ReadAllLines(WholeOnly).Where(line => Hex().IsMatch(line)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogWarning("The list of files taken whole was not read: {Why}", e.Message); }
    }

    void TakeWhole(string sha)
    {
        if (wholeOnly.Add(sha)) SaveWholeOnly();
    }

    /// <summary>Forgets the files the list no longer names.</summary>
    void KeepWholeOnly(IEnumerable<string> listed)
    {
        var before = wholeOnly.Count;
        wholeOnly.IntersectWith(listed);
        if (wholeOnly.Count != before) SaveWholeOnly();
    }

    void SaveWholeOnly()
    {
        try
        {
            if (IsLink(WholeOnly)) File.Delete(WholeOnly);  // a link is deleted as a link, never written through
            if (wholeOnly.Count == 0) File.Delete(WholeOnly);
            else
            {
                File.Delete(WholeOnly + ".part");
                FileSwap.Replace(WholeOnly, System.Text.Encoding.ASCII.GetBytes(string.Join('\n', wholeOnly)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogWarning("The list of files taken whole was not saved: {Why}", e.Message); }
    }

    /// <summary>The recipes of the archives of <paramref name="download"/> that have a block list and something to take from <paramref name="sources"/>, by file name. The sources are read once, as streams.</summary>
    async Task<Dictionary<string, Recipe>> Recipes(List<ListedFile> download, List<string> sources, CancellationToken ct)
    {
        var recipes = new Dictionary<string, Recipe>(StringComparer.Ordinal);
        if (sources.Count == 0) return recipes;
        var lists = new List<(ListedFile File, ulong[] Blocks)>();
        foreach (var f in download)
            if (f.Name!.EndsWith(".arc", StringComparison.Ordinal) && await BlockList(f, ct) is { } list) lists.Add((f, list));
        if (lists.Count == 0) return recipes;

        // only the blocks that are asked for are remembered, so the memory is bounded by the block lists, not by what lies on the PC
        var wanted = new Dictionary<ulong, Source>();
        foreach (var (_, blocks) in lists)
            foreach (var hash in blocks) wanted.TryAdd(hash, default);
        var buffer = new byte[32 * Block];
        foreach (var path in sources)
        {
            try
            {
                await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                long offset = 0;
                for (int n; (n = await s.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)) > 0; offset += n) Note(wanted, buffer.AsSpan(0, n), path, offset);
            }
            // a file that cannot be read only costs more download
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogInformation("{File} is not read for blocks: {Why}", Path.GetFileName(path), e.Message); }
        }

        foreach (var (f, list) in lists)
            if (Plan(f.Size, list, wanted) is { } recipe) recipes[f.Name!] = recipe;
        return recipes;
    }

    static void Note(Dictionary<ulong, Source> wanted, ReadOnlySpan<byte> read, string path, long offset)
    {
        Span<byte> hash = stackalloc byte[32];
        for (var at = 0; at < read.Length; at += Block)
        {
            SHA256.HashData(read.Slice(at, Math.Min(Block, read.Length - at)), hash);
            ref var place = ref CollectionsMarshal.GetValueRefOrNullRef(wanted, BinaryPrimitives.ReadUInt64LittleEndian(hash));
            if (!Unsafe.IsNullRef(ref place) && place.File is null) place = new(path, offset + at);
        }
    }

    /// <summary>Null when the whole file is the better download: nothing of it is here, or it would take more than <see cref="MaxRanges"/> requests.</summary>
    static Recipe? Plan(long size, ulong[] list, Dictionary<ulong, Source> found)
    {
        var blocks = new Source[list.Length];
        for (var i = 0; i < list.Length; i++) blocks[i] = found[list[i]];
        int ranges = 0, here = -1;  // here: where the run of local blocks behind a missing one began
        long fetch = 0;
        for (var i = 0; i < blocks.Length; i++)
        {
            if (blocks[i].File is not null)
            {
                if (here < 0) here = i;
                continue;
            }
            if (here > 0 && i - here <= JoinGap)
            {
                for (var k = here; k < i; k++)
                {
                    blocks[k] = default;
                    fetch += Block;
                }
            }
            else if (i == 0 || here >= 0) ranges++;
            here = -1;
            fetch += Math.Min(Block, size - (long)i * Block);
        }
        return fetch < size && ranges <= MaxRanges ? new(size, blocks, fetch) : null;
    }

    /// <summary>The block list of <paramref name="f"/>, null when there is none to use: none published, not there in time (20 s and a second for every 8 KiB; it is only a help: at most one second try inside that time), or not exactly as long as the listed size says (at most 16 MiB at the largest file).</summary>
    async Task<ulong[]?> BlockList(ListedFile f, CancellationToken ct)
    {
        var path = "/content/files/" + Path.GetFileNameWithoutExtension(f.Name) + ".blocks";
        var count = (int)((f.Size + Block - 1) / Block);
        try
        {
            var limit = stall * 2 / 3 + TimeSpan.FromSeconds(count * BlockHash / 8192.0);
            var asked = Stopwatch.GetTimestamp();
            byte[]? got;
            try { got = await Get(path, count * BlockHash, limit, ct); }
            // a dropped connection or a passing error early in the limit gets a second try, inside the same limit
            catch (Broken) when (Stopwatch.GetElapsedTime(asked) < limit / 2) { got = await Get(path, count * BlockHash, limit - Stopwatch.GetElapsedTime(asked), ct); }
            if (got is not { } bytes) return null;
            if (bytes.Length != count * BlockHash) throw new InvalidDataException(path + " is too short");
            var list = new ulong[count];
            for (var i = 0; i < count; i++) list[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i * BlockHash));
            return list;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException)
        {
            log?.LogInformation("{File} is downloaded whole, its block list cannot be used: {Why}", f.Name, e.Message);
            return null;
        }
    }

    /// <summary>How a build ended: the listed file; a range that was lastingly not answered as asked (another status, the whole file, another part, the file changed); a file on this PC that cannot be read or is shorter; a result with another SHA-256.</summary>
    enum Built { Done, Refused, NoSource, WrongList }

    /// <summary>
    /// Builds <paramref name="f"/> in <paramref name="part"/> from where it stands (a block boundary; <paramref name="hash"/> holds what is before it): the file is written front to back, so what an interrupted build leaves is a start of the file, resumed like that of a whole download.
    /// <paramref name="fetched"/> gets the bytes downloaded by this call so far.
    /// </summary>
    async Task<Built> Assemble(ListedFile f, Recipe recipe, FileStream part, IncrementalHash hash, byte[] buffer, Action<long> fetched, CancellationToken ct)
    {
        var at = part.Length;
        part.Position = at;
        long downloaded = 0;
        using var local = new LocalFile();
        RangeConditionHeaderValue? unchanged = null;  // what the first range was answered for, so that a file changed meanwhile is never mixed with it
        var blocks = recipe.Blocks;
        while (at < f.Size)
        {
            // the run from here on: blocks that lie one after another in one file, or that are all downloaded
            var i = (int)(at / Block);
            var from = blocks[i];
            var j = i + 1;
            while (j < blocks.Length && blocks[j].File == from.File && (from.File is null || blocks[j].Offset == from.Offset + (long)(j - i) * Block)) j++;
            var end = Math.Min((long)j * Block, f.Size);
            if (from.File is not null)
            {
                FileStream source;
                try
                {
                    source = local.Of(from.File);
                    source.Position = from.Offset;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Built.NoSource; }
                while (at < end)
                {
                    int n;
                    try { n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - at)), ct); }
                    catch (IOException) { return Built.NoSource; }
                    if (n == 0) return Built.NoSource;
                    hash.AppendData(buffer, 0, n);
                    await part.WriteAsync(buffer.AsMemory(0, n), ct);
                    at += n;
                }
                continue;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, "/content/files/" + f.Name);
            request.Headers.Range = new RangeHeaderValue(at, end - 1);
            request.Headers.IfRange = unchanged;
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var answer = await Send(request, quiet, ct);  // 408, 429 and 5xx may pass: tried again by the caller
            var range = answer.Content.Headers.ContentRange;
            if (answer.StatusCode != HttpStatusCode.PartialContent || range?.From != at || range.To != end - 1 || range.Length != f.Size) return Built.Refused;
            unchanged ??= answer.Headers.ETag is { IsWeak: false } tag ? new RangeConditionHeaderValue(tag)
                : answer.Content.Headers.LastModified is { } date ? new RangeConditionHeaderValue(date) : null;
            await using var body = await answer.Content.ReadAsStreamAsync(ct);
            for (int n; (n = await Read(f.Name!, body, buffer, quiet, ct)) > 0;)
            {
                if (n > end - at) return Built.Refused;
                hash.AppendData(buffer, 0, n);
                await part.WriteAsync(buffer.AsMemory(0, n), ct);
                at += n;
                fetched(downloaded += n);
            }
            if (at != end) throw new Broken($"{f.Name}: the answer ended early");  // the part stays
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) return Built.WrongList;
        // by the recipe, not by this call: an earlier attempt may have built a part of it
        log?.LogInformation("{File}: copied {Copied:F1} MB from this PC, downloaded {Downloaded:F1} MB", f.Name, (f.Size - recipe.Fetch) / 1e6, recipe.Fetch / 1e6);
        return Built.Done;
    }

    /// <summary>The file the last local run came from, held open: one update can have thousands of runs.</summary>
    sealed class LocalFile : IDisposable
    {
        FileStream? open;

        public FileStream Of(string path)
        {
            if (open?.Name == path) return open;
            open?.Dispose();
            open = null;
            return open = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        }

        public void Dispose() => open?.Dispose();
    }

    /// <summary>The archives a new file may take blocks from: those of the content folder and of the add-on's package wherever it stands, and of <paramref name="target"/>.</summary>
    List<string> Sources(string target) =>
        [.. new[] { target, live, Added, Parked }.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(d => Directory.Exists(d) && !IsLink(d))
            .SelectMany(d => new DirectoryInfo(d).EnumerateFiles("*.arc").Where(i => i.LinkTarget is null).Select(i => i.FullName))];
}
