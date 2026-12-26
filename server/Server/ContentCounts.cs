// How the content packages are read (docs/server.md#content-packages): per UTC day, list reads and file downloads with a valid session, with a session cookie that is none and
// without one. Numbers only: no account, no address, no file name. Counted in memory and added to `content_days` once a minute and at the stop, so no request writes the database.
// `admin content-counts` reads them.
// Reading the numbers (they decide `content_sign_in`): list reads are far more than hunt starts, since an open launcher reads the list about every 10 minutes (`ContentBackground`, `every`).
namespace Resurgence.Server;

/// <summary>The three numbers of one kind of read on one day.</summary>
public sealed record ContentSessions(long SignedIn, long Stale, long None);

/// <summary>One UTC day (`yyyy-MM-dd`) of `content_days`.</summary>
public sealed record ContentDay(string Day, ContentSessions Lists, ContentSessions Files);

public sealed class ContentCounts(State state)
{
    public enum Read { List, File }

    /// <summary>Who asked: a valid session, a session cookie that is none (unknown, expired, of a banned or locked account), or no session cookie.
    /// A hint, not a number of players: requests are counted, refused and repeated ones too, and a signed-out player of a new launcher is None like an old launcher.</summary>
    // Not counted: a request the session guard answers itself. A session the guard refused but let through without its cookie counts as `none`; a partial download counts its `.blocks`
    // file, not the later ranges.
    public enum Session { SignedIn, Stale, None }

    public const int KeepDays = 90;

    // additive, an older server ignores it (the schema version does not change); `day` is Unix time / 86400
    const string Table = "CREATE TABLE IF NOT EXISTS content_days (day INTEGER PRIMARY KEY, list_signed_in INTEGER NOT NULL, list_stale INTEGER NOT NULL, list_none INTEGER NOT NULL,"
                         + " file_signed_in INTEGER NOT NULL, file_stale INTEGER NOT NULL, file_none INTEGER NOT NULL);";

    readonly Lock gate = new();
    Dictionary<long, long[]> pending = [];  // by day, the six numbers in the table's column order; under gate

    public static void Migrate(Db con) => con.Script(Table);

    public void Add(Read read, Session session)
    {
        var day = (long)state.Clock() / 86400;
        lock (gate) Of(pending, day)[(int)read * 3 + (int)session]++;
    }

    static long[] Of(Dictionary<long, long[]> days, long day) => days.TryGetValue(day, out var numbers) ? numbers : days[day] = new long[6];

    /// <summary>Adds what was counted since the last write to `content_days` and drops the days <see cref="KeepDays"/> old or older. A failed write keeps the numbers for the next one.</summary>
    public void Write()
    {
        Dictionary<long, long[]> taken;
        lock (gate)
        {
            if (pending.Count == 0) return;
            (taken, pending) = (pending, []);
        }
        try
        {
            using var con = state.Store.Open();
            con.Begin();
            foreach (var (day, n) in taken)
                con.Exec("INSERT INTO content_days VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7) ON CONFLICT (day) DO UPDATE SET list_signed_in = list_signed_in + ?2, list_stale = list_stale + ?3,"
                         + " list_none = list_none + ?4, file_signed_in = file_signed_in + ?5, file_stale = file_stale + ?6, file_none = file_none + ?7", day, n[0], n[1], n[2], n[3], n[4], n[5]);
            con.Exec("DELETE FROM content_days WHERE day <= ?", (long)state.Clock() / 86400 - KeepDays);
            con.Commit();
        }
        catch
        {
            lock (gate)
                foreach (var (day, n) in taken)
                {
                    var into = Of(pending, day);
                    for (var i = 0; i < n.Length; i++) into[i] += n[i];
                }
            throw;
        }
    }

    /// <summary><see cref="Write"/> once a minute while the server runs, and after its last request.</summary>
    public void WriteWhileRunning(IHostApplicationLifetime lifetime)
    {
        lifetime.ApplicationStopped.Register(Write);
        lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
        {
            using var minute = new PeriodicTimer(TimeSpan.FromMinutes(1));
            try
            {
                while (await minute.WaitForNextTickAsync(lifetime.ApplicationStopping))
                    try { Write(); }
                    catch (Exception e)  // logged, and tried again at the next tick
                    {
                        Console.Error.WriteLine("content counts: " + e.Message);
                        ErrorReports.Capture(e, "content counts");
                    }
            }
            catch (OperationCanceledException) { }
        }));
    }

    /// <summary>The days of `content_days`, newest first; none in a database no server with them has started on.</summary>
    public static List<ContentDay> Days(Store store)
    {
        using var con = store.Open();
        if (con.Scalar("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'content_days'") is null) return [];
        return [.. con.Rows("SELECT * FROM content_days ORDER BY day DESC").Select(r => new ContentDay(
            DateTimeOffset.FromUnixTimeSeconds((long)r[0]! * 86400).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            new((long)r[1]!, (long)r[2]!, (long)r[3]!), new((long)r[4]!, (long)r[5]!, (long)r[6]!)))];
    }
}
