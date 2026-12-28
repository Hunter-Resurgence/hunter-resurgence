using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Restore;

/// <summary>The caps of a backup zip read for restore, all in one place. A zip over any of them is refused.
/// MaxRatio applies to entries of at least RatioMinBytes (uncompressed bytes per compressed byte). JsonTotalBytes (manifest.json included) and JsonEntryBytes cap the
/// .json entries that are parsed (a long-played profile's hunt details alone can be 36.6 MB, and grow with every hunt; pictures are bounded by EntryBytes and TotalBytes only).
/// A JSON entry is read whole and its parsed form stays in memory until the restore is mapped, so the JSON caps are what the server's memory has to carry:
/// an 82 MB zip of a long-played profile peaked near 300 MB of working set, about 8 times its JSON, so weigh that before raising a JSON cap.</summary>
public sealed record Limits(int Entries = 100_000, long TotalBytes = 1L << 30, int EntryBytes = 64 << 20, int ManifestBytes = 32 << 20, int JsonDepth = 64,
    int MaxRatio = 100, int RatioMinBytes = 1 << 20, long JsonTotalBytes = 128L << 20, int JsonEntryBytes = 64 << 20)
{
    public static readonly Limits Default = new();
}

/// <summary>A saved JSON reply that passed the checks. Endpoint: from the manifest, else mapped back from the file name ("" when unknown).</summary>
sealed record SavedFile(string Path, string Endpoint, IReadOnlyDictionary<string, string> Params, int? Status, JsonNode? Json, DateTime? At = null);

/// <summary>A saved file that is no JSON reply (a picture, a score sheet page) and passed the checks: Path as the manifest lists it, Entry its name in the zip. The bytes stay in the zip: the server reads them when it stores them.</summary>
public sealed record MediaFile(string Path, string Entry);

sealed record BackupContent(JsonObject Manifest, string Uid, int Format, IReadOnlyList<SavedFile> Files, IReadOnlyList<MediaFile> Media,
    IReadOnlyList<string> Failed, IReadOnlyList<string> Rejected, IReadOnlyList<string> Missing);

/// <summary>Reads a backup zip once, in memory (nothing is extracted; the pictures are checked and their names kept), and checks it in this order: caps and entry names, manifest, uid, claim key,
/// then each listed file's SHA-256. A bad file is rejected and reported; a bad zip throws <see cref="RestoreException"/>.</summary>
static class BackupReader
{
    /// <summary>The newest manifest format this reader knows.</summary>
    public const int KnownFormat = 2;

    /// <summary>Opens the zip once and checks what every format shares, in this order: the entries counted in the central directory, then the entry cap and the entry names. The caller disposes it.</summary>
    public static ZipArchive Open(Stream stream, Limits lim)
    {
        if (stream.CanSeek) CheckEntries(stream, lim.Entries);
        ZipArchive zip;
        try { zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException) { throw new RestoreException("not a zip"); }
        try
        {
            if (zip.Entries.Count > lim.Entries) throw new RestoreException($"too many entries: {zip.Entries.Count} (cap {lim.Entries})");
            foreach (var e in zip.Entries)
                if (!SafeName(e.FullName)) throw new RestoreException($"unsafe entry name: {e.FullName}");
            return zip;
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    /// <summary>The zip's list of entries at most: a real backup's is about 100 bytes per entry.</summary>
    const int MaxDirectoryBytes = 64 << 20;

    /// <summary>Count the central directory's headers the way the zip library finds them, and add up their size, before it loads them all: it reads every header there is,
    /// whatever the end record says, so a zip of millions of tiny entries would take gigabytes of memory before the entry cap is checked.</summary>
    static void CheckEntries(Stream s, int cap)
    {
        static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
        static ushort U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
        var at = s.Position;
        var tail = new byte[(int)Math.Min(s.Length, 22 + ushort.MaxValue)];
        s.Position = s.Length - tail.Length;
        s.ReadExactly(tail);
        var end = tail.AsSpan().LastIndexOf("PK\x05\x06"u8);
        if (end < 0 || end + 22 > tail.Length) throw new RestoreException("not a zip");
        long start = U32(tail, end + 16);
        if ((U16(tail, end + 4) == ushort.MaxValue || start == uint.MaxValue || U16(tail, end + 10) == ushort.MaxValue)
            && end >= 20 && tail.AsSpan(end - 20, 4).SequenceEqual("PK\x06\x07"u8))  // zip64: the library reads its record
        {
            var z = new byte[56];
            var record = BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(end - 12));
            if (s.Length < z.Length || record > (ulong)(s.Length - z.Length)) throw new RestoreException("not a zip");
            s.Position = (long)record;
            s.ReadExactly(z);
            if (!z.AsSpan(0, 4).SequenceEqual("PK\x06\x06"u8)) throw new RestoreException("not a zip");
            start = (long)BinaryPrimitives.ReadUInt64LittleEndian(z.AsSpan(48));
        }
        if (start < 0 || start > s.Length) throw new RestoreException("not a zip");
        s.Position = start;
        var h = new byte[46];
        var n = 0;
        long size = 0;
        while (s.ReadAtLeast(h, h.Length, throwOnEndOfStream: false) == h.Length && h.AsSpan(0, 4).SequenceEqual("PK\x01\x02"u8))
        {
            if (++n > cap) throw new RestoreException($"too many entries: over {cap}");
            var skip = U16(h, 28) + U16(h, 30) + U16(h, 32);
            if ((size += h.Length + skip) > MaxDirectoryBytes) throw new RestoreException($"central directory over {MaxDirectoryBytes} bytes");
            s.Seek(skip, SeekOrigin.Current);
        }
        s.Position = at;
    }

    /// <summary>Ours: a manifest.json at the root or one folder down.</summary>
    // One folder down is accepted too: players zip the folder instead of its content.
    public static bool IsOne(ZipArchive zip) => zip.Entries.Any(e => IsAt(e, "manifest.json"));

    /// <summary>A user id as an id: digits only, small enough for a long. <paramref name="where"/> names the file it came from in the message.</summary>
    internal static string CheckUid(string? uid, string where)
    {
        if (uid is null) throw new RestoreException($"{where} has no uid");
        if (uid.Length == 0 || !uid.All(char.IsAsciiDigit)) throw new RestoreException($"{where} uid is not digits only");
        if (!long.TryParse(uid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)) throw new RestoreException($"{where} uid is too large for an id");
        return uid;
    }

    /// <summary>Called once <see cref="IsOne"/> holds and the shared checks (<see cref="Open"/>) passed.</summary>
    internal static BackupContent Read(ZipArchive zip, Limits lim)
    {
        var entries = zip.Entries.Where(e => !e.FullName.EndsWith('/')).ToList();
        long total = 0;

        // the tool zips the folder's content; a zip made by hand may keep the folder as one level
        var mEntry = entries.First(e => IsAt(e, "manifest.json"));
        var prefix = mEntry.FullName[..^"manifest.json".Length];
        var mBytes = Bytes(mEntry, lim.ManifestBytes, lim, ref total, null) ?? throw new RestoreException($"manifest.json is over {lim.ManifestBytes} bytes");
        long jsonTotal = mBytes.Length; // the manifest is parsed JSON too
        if (jsonTotal > lim.JsonTotalBytes) throw new RestoreException($"JSON content over {lim.JsonTotalBytes} bytes");
        var m = Parse(mBytes, lim) as JsonObject ?? throw new RestoreException("manifest.json is not a JSON object (or nested too deep, or has a duplicate key)");

        var uid = CheckUid(Text(m["uid"]), "manifest");
        var format = 1; // no format: every release before format 2
        if (m["format"] is { } f)
        {
            format = f is JsonValue fv && fv.TryGetValue<int>(out var n) ? n : throw new RestoreException("manifest format is not a number");
            if (format > KnownFormat) throw new RestoreException($"made by a newer backup tool (format {format}); this reader knows formats up to {KnownFormat}");
            if (format < 1) throw new RestoreException($"unknown manifest format {format}");
        }

        var hash = Text(m["claim_hash"]) ?? throw new RestoreException("manifest has no claim_hash");
        var kEntry = entries.FirstOrDefault(e => e.FullName == prefix + "claim.key") ?? throw new RestoreException("no claim.key");
        var key = Bytes(kEntry, 1024, lim, ref total, null);
        if (key is null || !Convert.ToHexStringLower(SHA256.HashData(key)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new RestoreException("claim.key does not match the manifest's claim_hash");

        var failed = new List<string>();
        var rejected = new List<string>();
        var missing = new List<string>();
        var files = new List<SavedFile>();
        var listed = new HashSet<string>(StringComparer.Ordinal) { mEntry.FullName, kEntry.FullName };
        var byName = entries.GroupBy(e => e.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var media = new List<MediaFile>();
        foreach (var fe in (m["files"] as JsonArray ?? []).OfType<JsonObject>().OrderBy(x => Text(x["path"]), StringComparer.Ordinal))
        {
            if (Text(fe["path"]) is not { Length: > 0 } path) continue;
            listed.Add(prefix + path);
            if (Text(fe["error"]) is { } err) { failed.Add($"{path}: {err}"); continue; }
            if (Text(fe["sha256"]) is not { } sha) { failed.Add($"{path}: no sha256"); continue; }
            if (!byName.TryGetValue(prefix + path, out var ze)) { missing.Add($"{path} (listed in the manifest, not in the zip)"); continue; }
            var json = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var cap = json ? Math.Min(lim.EntryBytes, lim.JsonEntryBytes) : lim.EntryBytes;
            var bytes = Bytes(ze, cap, lim, ref total, h) ?? throw new RestoreException($"{(json ? "JSON entry" : "entry")} over {cap} bytes: {path}");
            if (json && (jsonTotal += bytes.Length) > lim.JsonTotalBytes) throw new RestoreException($"JSON content over {lim.JsonTotalBytes} bytes");
            if (!Convert.ToHexStringLower(h.GetHashAndReset()).Equals(sha, StringComparison.OrdinalIgnoreCase)) { rejected.Add($"{path}: sha256 does not match the manifest"); continue; }
            if (fe["derived"] is JsonValue d && d.TryGetValue<bool>(out var isDerived) && isDerived) continue; // made by the tool: the raw replies decide
            if (!json) { media.Add(new(path, ze.FullName)); continue; }
            if (!TryParse(bytes, lim, out var node)) { rejected.Add(NotJson(path, lim)); continue; }
            var (ep, ps) = Text(fe["endpoint"]) is { } e && e.StartsWith('/')
                ? (e, (fe["params"] as JsonObject ?? []).ToDictionary(p => p.Key, p => Text(p.Value) ?? "", StringComparer.Ordinal))
                : Endpoints.FromName(path) ?? ("", new Dictionary<string, string>());
            files.Add(new(path, ep, ps, fe["status"] is JsonValue s && s.TryGetValue<int>(out var st) ? st : null, node,
                fe["date"] is JsonValue at && at.TryGetValue<DateTime>(out var said) ? said.ToUniversalTime() : null));
        }
        foreach (var e in entries.Where(e => !listed.Contains(e.FullName)).OrderBy(e => e.FullName, StringComparer.Ordinal))
            rejected.Add($"{e.FullName}: not listed in the manifest");
        return new(m, uid, format, files, media, failed, rejected, missing);
    }

    /// <summary>Zip-slip: no "..", no rooted path, no drive letter, no backslash.</summary>
    static bool SafeName(string n) =>
        n.Length > 0 && !n.Contains('\\') && !n.Contains(':') && !n.StartsWith('/') && n.Split('/').All(p => p != ".." && p != ".");

    /// <summary>name at the root or one folder down.</summary>
    internal static bool IsAt(ZipArchiveEntry e, string name) =>
        e.FullName == name || (e.FullName.EndsWith("/" + name, StringComparison.Ordinal) && e.FullName.Count(c => c == '/') == 1);

    static JsonNode? Parse(byte[] b, Limits lim) => TryParse(b, lim, out var node) ? node : null;

    /// <summary>The one way a saved reply is parsed: depth capped, no duplicate key. False when it is no such JSON.</summary>
    internal static bool TryParse(byte[] b, Limits lim, out JsonNode? node)
    {
        try
        {
            node = JsonNode.Parse(b, documentOptions: new() { MaxDepth = lim.JsonDepth, AllowDuplicateProperties = false });
            return true;
        }
        catch (JsonException)
        {
            node = null;
            return false;
        }
    }

    internal static string NotJson(string path, Limits lim) => $"{path}: not JSON, nested deeper than {lim.JsonDepth} or with a duplicate key";

    /// <summary>A string or a number as text; null for anything else.</summary>
    internal static string? Text(JsonNode? n) => n is JsonValue v ? v.TryGetValue<string>(out var s) ? s : v.GetValueKind() == JsonValueKind.Number ? v.ToJsonString() : null : null;

    /// <summary>The entry's bytes (hashed into h when given), or null over the cap. The declared sizes are not trusted: the bytes are counted as they come.</summary>
    internal static byte[]? Bytes(ZipArchiveEntry e, int cap, Limits lim, ref long total, IncrementalHash? h)
    {
        using var s = e.Open();
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = s.Read(buf)) > 0)
        {
            if (ms.Length + n > cap) return null;
            if ((total += n) > lim.TotalBytes) throw new RestoreException($"zip content over {lim.TotalBytes} bytes");
            ms.Write(buf, 0, n);
            if (ms.Length >= lim.RatioMinBytes && ms.Length > Math.Max(1, e.CompressedLength) * lim.MaxRatio)
                throw new RestoreException($"entry compressed more than {lim.MaxRatio}:1: {e.FullName}");
        }
        h?.AppendData(ms.GetBuffer(), 0, (int)ms.Length);
        return ms.ToArray();
    }
}
