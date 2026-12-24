// The event campaign's count of each hunter (docs/server.md#per-player-aggregates), kept in the table `event_counts` by the aggregate mechanism (Aggregates.cs): the panel reads the standing from it and never recounts.
// The rule of what counts is State.CampaignCount (EventCampaign.cs), the one source of every row.
using System.Diagnostics;

namespace Resurgence.Server;

/// <summary>`event_counts` (#1141): one row per (account, event) with the number of the account's harvests that count for the campaign of that event, none for a count of 0. A banned account has no rows. The row is written by the one rule of
/// <see cref="State.CampaignCount"/>, through <see cref="Db.Campaign"/>. A store opened without a server state leaves the table alone (no fingerprint, and a rebuild writes and deletes nothing, except that a banned or deleted account has no rows). A rebuild touches only the running event's row; the rows of an
/// earlier event stay until the next fill.</summary>
sealed class EventCountsTable : IAggregate
{
    public static readonly EventCountsTable Instance = new();

    public string Table => "event_counts";

    public string Schema => """
        CREATE TABLE IF NOT EXISTS event_counts (
            account_id INTEGER NOT NULL, event TEXT NOT NULL, count INTEGER NOT NULL, own INTEGER,
            PRIMARY KEY (account_id, event)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS event_counts_board ON event_counts (event, count DESC);
        """;

    public string? Fingerprint(Db con) => con.Campaign is { } campaign ? campaign.Rule + (con.Filtering ? ";counted" : "") : null;

    /// <summary>Old rows stand in for the same campaign (counting version, event, start, animal), whose end, coats or ammunition moved; another event has no rows yet, and would show an empty board.</summary>
    public bool StandsIn(string filledUnder, string fingerprint)
    {
        string[] was = filledUnder.Split(';'), now = fingerprint.Split(';');
        return was.Length == now.Length && now.Length > 4 && (was[0], was[1], was[2], was[4]) == (now[0], now[1], now[2], now[4]);
    }

    public void OnHarvest(Db con, long kill)
    {
        if (con.Campaign is not { Event: { } e } campaign || campaign.Count(con, kill, own: true) == 0) return;
        if (State.Withholds(con))
            Rebuild(con);  // the two views differ: both are counted again
        else
            con.Exec("INSERT INTO event_counts (account_id, event, count) VALUES (?, ?, 1) ON CONFLICT (account_id, event) DO UPDATE SET count = count + 1", con.Account, e);
        con.Campaigned = (kill, e);
    }

    public void Rebuild(Db con)
    {
        var account = con.Account!.Value;
        if (con.Scalar("SELECT banned FROM accounts WHERE id = ?", account) is not 0L)  // deleted or banned: no rows at all
        {
            con.Exec("DELETE FROM event_counts WHERE account_id = ?", account);
            return;
        }
        if (con.Campaign is not { Event: { } e } campaign) return;  // no counter or no campaign: what is there stays
        con.Exec("DELETE FROM event_counts WHERE account_id = ? AND event = ?", account, e);
        if (campaign.Count(con, null, own: true) is > 0 and var own)
        {
            var count = State.Withholds(con) ? campaign.Count(con, null, own: false) : own;
            con.Exec("INSERT INTO event_counts (account_id, event, count, own) VALUES (?, ?, ?, ?)", account, e, count, own == count ? null : own);
        }
    }
}

/// <summary>`admin campaign-check`: the campaign's standing from `event_counts` against the recount of every account's harvests it replaced.</summary>
public static class CampaignCheck
{
    /// <summary>Makes the standing <paramref name="runs"/> times each way and the whole panel answer three ways (<see cref="State.PanelTimes"/>), prints the median times, then the lines on which they differ (<see cref="State.CampaignLines"/>). 0: none differ (or no campaign: it says so, 1).</summary>
    public static int Run(State state, int runs, TextWriter output)
    {
        if (state.CampaignLines(false) is not { } stored)
        {
            output.WriteLine("the event of settings.json has no campaign: nothing to check");
            return 1;
        }
        long Median(Func<List<string>?> make)
        {
            var times = new List<long>();
            for (var i = 0; i < runs; i++)
            {
                var timer = Stopwatch.StartNew();
                make();
                times.Add(timer.ElapsedTicks * 1000000 / Stopwatch.Frequency);
            }
            return times.Order().ElementAt(times.Count / 2);
        }
        var table = Median(() => state.CampaignLines(false));
        var recount = Median(() => state.CampaignLines(true));
        var counted = state.CampaignLines(true)!;
        output.WriteLine($"standing recounted from every account's harvests (before event_counts): {recount / 1000.0:F1} ms (median of {runs})");
        output.WriteLine($"standing read from event_counts: {table / 1000.0:F2} ms (median of {runs})");
        // the whole panel answer (missions, items and the campaign) for the first hunter of the board, the three ways
        if (stored.FirstOrDefault(l => l.StartsWith("board 1 ")) is { } first && long.Parse(first.Split(' ')[2]) is var account)
            if (state.PanelTimes(account, runs) is { } panel)
            {
                output.WriteLine($"whole panel answer, account {account}, before event_counts with the standing kept: {panel.Kept:F1} ms (median of {runs})");
                output.WriteLine($"whole panel answer, before event_counts right after the standing expired (a recount): {panel.Expired:F1} ms (median of {runs})");
                output.WriteLine($"whole panel answer, from event_counts: {panel.Table:F1} ms (median of {runs})");
            }
            else
                output.WriteLine("no panel is answered for that account now (no event is running at this time): the whole answer is not timed");
        else
            output.WriteLine("no hunter on the board: the whole panel answer is not timed");
        Survey(state, output, false);
        Survey(state, output, true);
        var different = counted.Except(stored).Select(l => "only in the recount: " + l).Concat(stored.Except(counted).Select(l => "only in event_counts: " + l)).ToList();
        output.WriteLine($"{counted.Count} lines recounted, {stored.Count} from event_counts, {different.Count} differ");
        foreach (var line in different.Take(20))
            output.WriteLine(line);
        return different.Count == 0 ? 0 : 1;
    }

    /// <summary>The whole panel answer for every account that gets one, once each (the first answer also makes the account's mission rows, as a first visit does), in parts (<see cref="State.PanelSurvey"/>): the median, p90 and
    /// slowest of the whole and of each part over the accounts, then the five slowest accounts with the size of their history (#1156: no account is over 100 ms).</summary>
    static void Survey(State state, TextWriter output, bool writer)
    {
        // a long heartbeat or harvest holds the one write lock for a while: another connection holds it 200 ms of every 250
        using var stop = new CancellationTokenSource();
        var holder = !writer ? null : Task.Run(() =>
        {
            using var con = state.Store.Open();
            while (!stop.IsCancellationRequested)
            {
                con.Begin();
                Thread.Sleep(200);
                con.Rollback();
                Thread.Sleep(50);
            }
        });
        var samples = state.PanelSurvey(1);
        stop.Cancel();
        holder?.Wait();
        var label = writer ? "panel survey, a writer holding the write lock 200 ms of every 250" : "panel survey";
        if (samples.Count == 0) { output.WriteLine($"{label}: no account gets a panel now"); return; }
        string Row(string name, IEnumerable<double> values)
        {
            var sorted = values.Order().ToList();
            return $"  {name,-9} median {sorted[sorted.Count / 2]:F2} ms, p90 {sorted[(int)((sorted.Count - 1) * 0.9)]:F2} ms, max {sorted[^1]:F2} ms";
        }
        output.WriteLine($"{label}: {samples.Count} accounts, each answered once");
        output.WriteLine(Row("whole", samples.Select(s => s.Total)));
        foreach (var part in samples[0].Parts.Keys)
            output.WriteLine(Row(part, samples.Select(s => s.Parts[part])));
        foreach (var s in samples.OrderByDescending(s => s.Total).Take(5))
            output.WriteLine($"  slowest: account {s.Account} {s.Total:F1} ms ({string.Join(", ", s.Parts.Select(p => $"{p.Key} {p.Value:F1}"))}); {s.Harvests} harvests, {s.Events} events");
    }
}
