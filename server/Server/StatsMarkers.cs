// The operator's markers of the hunting statistics (table `stats_markers`, `admin stats-marker`): the changes that alter what a hunt pays and that nothing else records.
// The daily series draws them with the bonus periods and the sales (docs/server.md#server-playtime-and-hunting-statistics).
using System.Globalization;

namespace Resurgence.Server;

/// <summary>A row of `stats_markers`: <paramref name="Ts"/> in Unix seconds.</summary>
public sealed record StatsMarkerRow(long Id, long Ts, string Kind, string Title, long? Species, long? Reserve, long? Issue);

public static class StatsMarkers
{
    // not in PlayerTables: it belongs to no account. Run at every start, guarded by IF NOT EXISTS only (no schema number): an older server ignores the table
    public static void Migrate(Db con) => con.Script("""
        CREATE TABLE IF NOT EXISTS stats_markers (id INTEGER PRIMARY KEY AUTOINCREMENT, ts INTEGER NOT NULL, kind TEXT NOT NULL, title TEXT NOT NULL, species INTEGER, reserve INTEGER, issue INTEGER)
        """);

    public static readonly string[] Kinds = ["payout", "behaviour", "missions", "store", "other"];

    public const int MaxTitle = 200;

    public static readonly string Usage = $"""
        Usage: admin stats-marker add <YYYY-MM-DD[THH:MM]> <kind> "<title>" [--species <id>] [--reserve <id>] [--issue <number>]
               admin stats-marker list
               admin stats-marker remove <id>
        A marker on the hunting statistics' timeline for a change that alters what a hunt pays. The time is UTC (no time: 00:00; with another time the day itself counts neither before nor after the change).
        <kind>: {string.Join(", ", Kinds)} (payout also covers base rewards and a new reward source).
        The title (English, up to {MaxTitle} characters) is shown to players as written. --species and --reserve limit it to that species or reserve. A running server shows it at once.
        """;

    /// <summary>The markers with a time in [<paramref name="from"/>, <paramref name="to"/>), oldest first; none in a database from before the table (`admin hunting daily` reads an older copy).</summary>
    public static List<StatsMarkerRow> Read(Db con, long from, long to) =>
        con.Scalar("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'stats_markers'") is null ? []
        : [.. con.Rows("SELECT id, ts, kind, title, species, reserve, issue FROM stats_markers WHERE ts >= ? AND ts < ? ORDER BY ts, id", from, to)
            .Select(r => new StatsMarkerRow((long)r[0], (long)r[1], (string)r[2], (string)r[3], r[4] as long?, r[5] as long?, r[6] as long?))];

    /// <summary>Runs the command (the words after `admin stats-marker`); 0 when it did what was asked. <paramref name="open"/> is called only once the words are accepted, so a usage error never opens the database;
    /// <paramref name="catalogue"/> only for a species or reserve id.</summary>
    public static int Run(string[] a, Func<Store> open, Func<State> catalogue, TextWriter output, TextWriter error)
    {
        int Fail(string message)
        {
            error.WriteLine(message);
            return 1;
        }
        switch (a)
        {
            case ["list"]:
            {
                using var con = open().Open();
                var rows = Read(con, long.MinValue, long.MaxValue);
                foreach (var m in rows)
                    output.WriteLine($"{m.Id} | {Iso(m.Ts)} | {m.Kind} | {State.Printable(m.Title, int.MaxValue, '?')}{(m.Species is { } s ? $" | species {s}" : "")}{(m.Reserve is { } r ? $" | reserve {r}" : "")}{(m.Issue is { } i ? $" | issue #{i}" : "")}");
                if (rows.Count == 0) output.WriteLine("no markers");
                return 0;
            }
            case ["remove", var word] when long.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var id):
            {
                using var con = open().Open();
                if (con.Exec("DELETE FROM stats_markers WHERE id = ?", id) == 0) return Fail($"no marker {id}");
                output.WriteLine($"marker {id} removed");
                return 0;
            }
            case ["add", var when, var kind, var title, .. var options]:
            {
                if (!DateTime.TryParseExact(when, ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
                    return Fail($"{when}: a UTC date as YYYY-MM-DD or YYYY-MM-DDTHH:MM");
                if (!Kinds.Contains(kind)) return Fail($"{kind}: the kind is one of {string.Join(", ", Kinds)}");
                title = title.Trim();
                if (title.Length is 0 or > MaxTitle) return Fail($"the title has 1 to {MaxTitle} characters");
                long? species = null, reserve = null, issue = null;
                for (var i = 0; i < options.Length; i += 2)
                {
                    if (i + 1 >= options.Length || !long.TryParse(options[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return Fail(Usage);
                    if (options[i] == "--species" && species is null) species = n;
                    else if (options[i] == "--reserve" && reserve is null) reserve = n;
                    else if (options[i] == "--issue" && issue is null) issue = n;
                    else return Fail(Usage);
                }
                if (issue > int.MaxValue) return Fail($"--issue {issue}: an issue number is at most {int.MaxValue}");
                if (species is not null || reserve is not null)
                {
                    var state = catalogue();
                    if (species is { } sp && !state.CataloguesSpecies(sp)) return Fail($"--species {sp}: the server's catalogue has no species with this id");
                    if (reserve is { } rv && !state.CataloguesReserve(rv)) return Fail($"--reserve {rv}: the server's catalogue has no reserve with this id");
                }
                using var con = open().Open();
                var ts = new DateTimeOffset(time, TimeSpan.Zero).ToUnixTimeSeconds();
                var id = con.Insert("INSERT INTO stats_markers (ts, kind, title, species, reserve, issue) VALUES (?, ?, ?, ?, ?, ?)", ts, kind, title, species, reserve, issue);
                output.WriteLine($"marker {id} added: {Iso(ts)} {kind}");
                return 0;
            }
            default: return Fail(Usage);
        }
    }

    static string Iso(long unix) => RewardEvents.Iso(unix);
}
