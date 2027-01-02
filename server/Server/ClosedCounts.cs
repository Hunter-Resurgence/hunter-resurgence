// The closed part (docs/server.md#closed-part): the launcher's report of how it did in a started game (`closed` of `POST /auth/species_content`), kept as numbers only, one row per UTC day and
// launcher version in `closed_days`: no account, no address. `admin closed-counts` reads them.
using System.Globalization;

namespace Resurgence.Server;

public sealed record ClosedDay(string Day, string Launcher, long Ran, long Missing, long Failed);

public static class ClosedCounts
{
    /// <summary>Days of `closed_days` that are kept; a write drops the older ones.</summary>
    public const int KeepDays = 90;
    /// <summary>Launcher versions that get a row on one day; further ones are not counted: the version is what the sender says of itself.</summary>
    public const int MaxLaunchers = 50;

    const string Table = "CREATE TABLE IF NOT EXISTS closed_days (day INTEGER NOT NULL, launcher TEXT NOT NULL, ran INTEGER NOT NULL, missing INTEGER NOT NULL, failed INTEGER NOT NULL, PRIMARY KEY (day, launcher)) WITHOUT ROWID";

    public static void Migrate(Db con) => con.Script(Table);

    /// <summary>Counts one report of a launcher of this version; a value other than `ran`, `missing` and `failed` is ignored.</summary>
    public static void Add(State state, string launcher, string value)
    {
        var (ran, missing, failed) = (value == "ran" ? 1 : 0, value == "missing" ? 1 : 0, value == "failed" ? 1 : 0);
        if (ran + missing + failed == 0) return;
        var day = (long)state.Clock() / 86400;
        using var con = state.Store.Open();
        con.Begin();
        if (con.Scalar("SELECT 1 FROM closed_days WHERE day = ?1 AND launcher = ?2", day, launcher) is null
            && (long)con.Scalar("SELECT COUNT(*) FROM closed_days WHERE day = ?", day)! >= MaxLaunchers) return;
        con.Exec("INSERT INTO closed_days VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT (day, launcher) DO UPDATE SET ran = ran + ?3, missing = missing + ?4, failed = failed + ?5", day, launcher, ran, missing, failed);
        con.Exec("DELETE FROM closed_days WHERE day <= ?", day - KeepDays);
        con.Commit();
    }

    /// <summary>The rows of `closed_days`, newest day first, then by launcher version; none in a database no server with them has started on.</summary>
    public static List<ClosedDay> Days(Store store)
    {
        using var con = store.Open();
        if (con.Scalar("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'closed_days'") is null) return [];
        return [.. con.Rows("SELECT * FROM closed_days ORDER BY day DESC, launcher").Select(r => new ClosedDay(
            DateTimeOffset.FromUnixTimeSeconds((long)r[0]! * 86400).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), (string)r[1]!, (long)r[2]!, (long)r[3]!, (long)r[4]!))];
    }
}
