// The punch-through server's list of connected clients (docs/server/multiplayer.md#multiplayer): its snapshot file, one line "guid ip port unix-time" per client, which the server reads to learn the IPv4 address of a
// host whose connect came over IPv6. Never an error: a missing, unreadable, partial or malformed file just knows nobody.
using System.Net;
using System.Net.Sockets;

namespace Resurgence.Server;

public sealed class NatClients(string path, Func<DateTime>? clock = null)
{
    /// <summary>The punch-through server rewrites the file at least every minute; one not written for this long is of a server that stopped, and knows nobody.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromMinutes(3);

    readonly Func<DateTime> clock = clock ?? (() => DateTime.UtcNow);
    readonly object gate = new();
    (DateTime Written, long Length)? read;
    Dictionary<string, (string Ip, ushort Port)> table = [];
    bool whole;  // every line of the file read is whole and well formed (<see cref="Parse"/>)

    /// <summary>The server's line at its start, and the list when the `natpt_clients_file` setting names one (<paramref name="path"/> null: off).</summary>
    public static (NatClients? Clients, string Message) Open(string? path) =>
        path is null ? (null, "punch-through addresses: off (no natpt_clients_file)") : (new NatClients(path), "punch-through addresses: from " + Path.GetFileName(path));

    /// <summary>The IPv4 address the punch-through server has for the network id `guid` (decimal text), null when it has none. The file is read again when its write time or length changed (a stat per call); a file not written for over <see cref="Stale"/> knows nobody.</summary>
    public string? Ipv4Of(string guid) => Current(out var clients) && clients.TryGetValue(guid, out var c) ? c.Ip : null;

    /// <summary>True when the list is to be believed (<see cref="IsCurrent"/>), has clients and has none of the network id `guid` (decimal text): that game is not registered with the punch-through server. False for a missing, unreadable, stale or damaged file (a line cut or not well formed; the punch-through server replaces the file whole, so this is never normal) and for an empty one (a punch-through server that just started, or that nobody can reach): they prove nothing.</summary>
    // on live data a game registers 0.6 to 81 s before its event 29 (median 14.5 s), so refusing a join on this never hits a normal host
    public bool Lacks(string guid) => Current(out var clients) && whole && clients.Count > 0 && !clients.ContainsKey(guid);

    /// <summary>Whether the punch-through server sees the network id `guid` (decimal text) from another port than `announced`; null when that is not known: the list is not to be believed (<see cref="IsCurrent"/>), is damaged or has no such id.</summary>
    public bool? PortDiffers(string guid, int announced) => Current(out var clients) && whole && clients.TryGetValue(guid, out var c) ? c.Port != announced : null;

    /// <summary>Whether the file is there, readable and written within <see cref="Stale"/>: the punch-through server is running and its list is to be believed (an empty list then is a server that just started). False for a missing, unreadable or stale file.</summary>
    public bool IsCurrent() => Current(out _);

    /// <summary>Whether the list is to be believed and says something: <see cref="IsCurrent"/> and at least one client. An empty list is a punch-through server that just started or that nobody can reach: it proves nothing about the games.</summary>
    public bool IsPopulated() => Current(out var clients) && clients.Count > 0;

    bool Current(out Dictionary<string, (string Ip, ushort Port)> clients)
    {
        lock (gate)
        {
            try
            {
                var info = new FileInfo(path);
                var stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : ((DateTime, long)?)null;
                if (stamp != read)
                {
                    (table, whole) = stamp is null ? ([], false) : Parse(File.ReadAllText(path));
                    read = stamp;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                (table, whole) = ([], false);
                read = null;  // read again next time: the writer may have been replacing the file
            }
            clients = table;
            return read is { } r && clock() - r.Written <= Stale;
        }
    }

    /// <summary>The lines that are whole (end in a newline) and well formed (`guid` digits, a dotted-quad IPv4 address, a port, a time); later lines win. `Whole`: the text has no other line (it ends in a newline and nothing in it was skipped).</summary>
    static (Dictionary<string, (string Ip, ushort Port)> Map, bool Whole) Parse(string text)
    {
        var map = new Dictionary<string, (string, ushort)>();
        var whole = text == "" || text.EndsWith('\n');
        foreach (var line in text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.Split(' ') is [var id, var ip, var port, var time] && ulong.TryParse(id, out var guid) && ushort.TryParse(port, out var seen) && long.TryParse(time, out _)
                && ip.Count(c => c == '.') == 3 && IPAddress.TryParse(ip, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
                map[guid.ToString()] = (address.ToString(), seen);
            else whole = false;
        return (map, whole);
    }
}
