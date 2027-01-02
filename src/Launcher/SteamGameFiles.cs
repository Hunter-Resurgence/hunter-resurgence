using System.Buffers.Binary;
using System.Text;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>
/// Read-only look at Steam's files for a game the launcher did not find (docs/launcher.md#install-with-steam): the install manifests of every library (is Steam downloading it?),
/// and, for the account signed in to Steam, its licence list (userdata\&lt;account&gt;\config\licensecache) with Steam's package list (appcache\packageinfo.vdf).
/// Every doubt is <see cref="SteamGameState.Unknown"/>. Nothing of what is read is logged or sent.
/// </summary>
public sealed class SteamGameFiles
{
    // larger than any real one: not read
    const long LargestFile = 64 << 20;

    // the licence answer, read again only when one of the two files has another time or size
    volatile Tuple<string, SteamGameState>? licence;

    // StateFlags of a manifest Steam is still fetching: update required, running, paused, started, reconfiguring, validating, adding files, preallocating, downloading, staging, committing
    const long Working = 2 | 256 | 512 | 1024 | 65536 | 131072 | 262144 | 524288 | 1048576 | 2097152 | 4194304;
    const long Uninstalled = 1, Uninstalling = 2048;
    // licence flags of a licence that is in force: renews, renewal failed, low violence, from Steam 2, run restriction, region restriction over
    const ulong InForce = 1 | 2 | 64 | 128 | 256 | 512;

    public SteamGameState Read(string? steamPath, string? appId, uint account)
    {
        if (string.IsNullOrWhiteSpace(steamPath) || !uint.TryParse(appId, out var app)) return SteamGameState.Unknown;
        try
        {
            if (Manifests(steamPath, app) is { } manifest) return manifest;
            return account == 0 ? SteamGameState.Unknown : Licence(steamPath, app, account);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return SteamGameState.Unknown; // a file Steam is writing, or a format not known here
        }
    }

    // null: no library has (or should have) the game, so the licence decides
    static SteamGameState? Manifests(string steamPath, uint app)
    {
        SteamGameState? found = null;
        foreach (var library in GameFinder.Libraries(steamPath))
        {
            var path = Path.Combine(library, "steamapps", $"appmanifest_{app}.acf");
            if (!File.Exists(path)) continue;
            if (!long.TryParse(GameFinder.VdfValue(Text(path), "StateFlags"), out var flags)) found = SteamGameState.Unknown;
            else if ((flags & Uninstalling) == 0 && (flags & Working) != 0) return SteamGameState.Downloading;
            else if ((flags & ~Uninstalled) != 0) found = SteamGameState.Unknown; // Steam believes the game is there
        }
        // Steam's list of libraries names the game, but no manifest can be read: a drive that is not there now
        var list = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (found is null && File.Exists(list) && GameFinder.VdfValue(Text(list), app.ToString()) is not null
            && !GameFinder.Libraries(steamPath).Any(l => File.Exists(Path.Combine(l, "steamapps", $"appmanifest_{app}.acf")))) found = SteamGameState.Unknown;
        return found;
    }

    SteamGameState Licence(string steamPath, uint app, uint account)
    {
        var cache = Path.Combine(steamPath, "userdata", account.ToString(), "config", "licensecache");
        var packages = Path.Combine(steamPath, "appcache", "packageinfo.vdf");
        FileInfo list = new(cache), known = new(packages);
        if (!list.Exists || !known.Exists || list.Length > LargestFile || known.Length > LargestFile) return SteamGameState.Unknown;
        var key = $"{cache}|{app}|{list.Length}|{list.LastWriteTimeUtc.Ticks}|{known.Length}|{known.LastWriteTimeUtc.Ticks}";
        if (licence is { } last && last.Item1 == key) return last.Item2;
        var state = Judge(cache, packages, app, account);
        licence = Tuple.Create(key, state);
        return state;
    }

    static SteamGameState Judge(string cache, string packages, uint app, uint account)
    {
        if (Licences(Bytes(cache), account) is not { } licences) return SteamGameState.Unknown;
        var known = Packages(Bytes(packages), app);
        var listed = false;
        foreach (var l in licences)
            if (known.TryGetValue(l.Package, out var has) && has)
            {
                if ((l.Flags & ~InForce) == 0 && l.Owner == account && l.MinuteLimit == 0) return SteamGameState.Owned;
                listed = true; // borrowed, expired, cancelled or timed: neither
            }
        // "no" only when every licence's package is known; package 0 is on every account's list
        return !listed && licences.Any(l => l.Package == 0) && licences.All(l => known.ContainsKey(l.Package)) ? SteamGameState.NotOwned : SteamGameState.Unknown;
    }

    // shared for read, write and delete: Steam is never held up
    static byte[] Bytes(string path)
    {
        using var file = GameFinder.Shared(path);
        if (file.Length > LargestFile) throw new InvalidDataException("too large");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    static string Text(string path) => new FileInfo(path).Length > LargestFile ? throw new InvalidDataException("too large") : GameFinder.SharedText(path);

    readonly record struct Granted(uint Package, ulong Flags, ulong Owner, ulong MinuteLimit);

    // The file: XOR with Steam's random stream seeded with the account, then a CMsgClientLicenseList and its CRC-32. A CRC that does not fit (another account, another format): null.
    static List<Granted>? Licences(byte[] data, uint account)
    {
        if (data.Length < 8) return null;
        var random = new ValveRandom(unchecked((int)account));
        for (var i = 0; i < data.Length; i++) data[i] ^= (byte)random.Next(32, 126);
        ReadOnlySpan<byte> body = data.AsSpan(0, data.Length - 4);
        if (Crc32(body) != BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(body.Length))) return null;
        var ok = false;
        var licences = new List<Granted>();
        while (Field(ref body, out var field, out var number, out var bytes))
        {
            if (field == 1) ok = number == 1; // eresult OK
            if (field != 2) continue;
            uint? package = null;
            ulong flags = 0, owner = 0, limit = 0;
            while (Field(ref bytes, out var inner, out var value, out _))
            {
                if (inner == 1) package = checked((uint)value);
                else if (inner == 4) limit = value;
                else if (inner == 7) flags = value;
                else if (inner == 12) owner = value;
            }
            if (package is not { } p) return null;
            licences.Add(new(p, flags, owner, limit));
        }
        return ok ? licences : null;
    }

    // one protobuf field; number for a varint, bytes for a length-delimited one
    static bool Field(ref ReadOnlySpan<byte> b, out int field, out ulong number, out ReadOnlySpan<byte> bytes)
    {
        field = 0;
        number = 0;
        bytes = default;
        if (b.IsEmpty) return false;
        var key = Varint(ref b);
        field = (int)(key >> 3);
        switch (key & 7)
        {
            case 0: number = Varint(ref b); break;
            case 1: b = b[8..]; break;
            case 2:
                var length = checked((int)Varint(ref b));
                bytes = b[..length];
                b = b[length..];
                break;
            case 5: b = b[4..]; break;
            default: throw new InvalidDataException("unknown wire type");
        }
        return true;
    }

    static ulong Varint(ref ReadOnlySpan<byte> b)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var next = b[0];
            b = b[1..];
            value |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80) return value;
        }
        throw new InvalidDataException("varint too long");
    }

    // packageinfo.vdf, versions 27 and 28: per package id, SHA-1, change number, (28: access token,) binary key values; ends with id -1.
    // Answers per package whether it lists the game; a package without an app list is left out (unknown).
    static Dictionary<uint, bool> Packages(ReadOnlySpan<byte> b, uint app)
    {
        var head = BinaryPrimitives.ReadUInt32LittleEndian(b) switch { 106321191 => 28, 106321192 => 36, _ => throw new InvalidDataException("unknown package list") };
        b = b[8..];
        var packages = new Dictionary<uint, bool>();
        while (true)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(b);
            if (id == uint.MaxValue) return packages;
            b = b[head..];
            bool? lists = null;
            Map(ref b, app, false, ref lists, 0);
            if (lists is { } l) packages[id] = l;
        }
    }

    static void Map(ref ReadOnlySpan<byte> b, uint app, bool apps, ref bool? lists, int depth)
    {
        if (depth > 16) throw new InvalidDataException("package list too deep");
        while (true)
        {
            var type = b[0];
            b = b[1..];
            if (type == 8) return;
            var name = Text(ref b);
            switch (type)
            {
                case 0:
                    var isApps = name.SequenceEqual("appids"u8);
                    if (isApps) lists ??= false;
                    Map(ref b, app, isApps, ref lists, depth + 1);
                    break;
                case 1: Text(ref b); break;
                case 2:
                    if (apps && BinaryPrimitives.ReadUInt32LittleEndian(b) == app) lists = true;
                    b = b[4..];
                    break;
                case 3 or 4 or 6: b = b[4..]; break;
                case 7 or 10: b = b[8..]; break;
                default: throw new InvalidDataException("unknown value type");
            }
        }
    }

    static ReadOnlySpan<byte> Text(ref ReadOnlySpan<byte> b)
    {
        var end = b.IndexOf((byte)0);
        var text = b[..end];
        b = b[(end + 1)..];
        return text;
    }

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var x in data)
        {
            crc ^= x;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ (3988292384 & (0u - (crc & 1)));
        }
        return ~crc;
    }

    /// <summary>Valve's CUniformRandomStream (the "ran1" generator), which Steam scrambles the licence list with.</summary>
    internal sealed class ValveRandom
    {
        const int A = 16807, M = int.MaxValue, Q = 127773, R = 2836, Table = 32, Div = 1 + (M - 1) / Table;
        readonly int[] table = new int[Table];
        int seed, last;

        public ValveRandom(int start) => seed = start < 0 ? start : unchecked(-start);

        int Step(int x)
        {
            var k = x / Q;
            x = unchecked(A * (x - k * Q) - R * k);
            return x < 0 ? x + M : x;
        }

        int Generate()
        {
            if (seed <= 0 || last == 0)
            {
                seed = unchecked(-seed) < 1 ? 1 : unchecked(-seed);
                for (var j = Table + 7; j >= 0; j--)
                {
                    seed = Step(seed);
                    if (j < Table) table[j] = seed;
                }
                last = table[0];
            }
            seed = Step(seed);
            var i = last / Div;
            if (i is < 0 or >= Table) i &= Table - 1;
            last = table[i];
            table[i] = seed;
            return last;
        }

        public int Next(int low, int high)
        {
            var range = (uint)(high - low + 1);
            var max = int.MaxValue - ((1u << 31) % range);
            uint n;
            do n = (uint)Generate(); while (n > max);
            return low + (int)(n % range);
        }
    }
}
