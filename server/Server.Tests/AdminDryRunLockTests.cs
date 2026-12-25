using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>An admin command run beside the live server must not hold the database's write lock (#1199): a dry run reads in a deferred transaction, and the command opens the store without the start's writing passes.</summary>
public class AdminDryRunLockTests : MissionTestBase
{
    static string Missions(string reserves) =>
        "{\"missions\": [{\"id\": 11, \"title\": \"Harvest a Test Deer\", \"dependencies\": [], \"rewards\": [{\"text\": \"10 gm$\"}]" + reserves + ", \"objectives\": [{\"id\": 0, \"title\": \"Harvest a Test Deer\"}]}]}";

    /// <summary>One write by another connection, as a player's heartbeat makes it. It fails with "database is locked" while this test's own thread holds the lock: nothing can give it back meanwhile.</summary>
    static void Write(State of)
    {
        using var con = of.Store.Open(ME);
        con.Begin();
        con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, '{}')");
        con.Commit();
    }

    [Fact]
    public void TestADryRunRollbackLeavesTheWriteLockToOtherConnections()
    {
        state = New("dry-lock.db", Missions(""));
        ActivateAll();
        Launch(3);
        Hb(Shot(1));  // finished in reserve 3
        var strict = New("dry-lock.db", Missions(", \"reserves\": [2]"), upkeep: false);  // the mission now lists reserve 2: the rollback would reopen it
        using var lines = strict.RollbackMissions(apply: false).GetEnumerator();
        Assert.True(lines.MoveNext());
        Assert.Contains("mission 11 (completed, active again) objectives 0", lines.Current);  // the dry run is inside its account's transaction here
        Write(strict);  // another connection writes: the dry run, which this thread goes on with below, does not hold the lock
        Assert.True(lines.MoveNext());
        Assert.StartsWith("would reopen 1 objectives in 1 missions", lines.Current);
        Assert.Equal("11", Completed(of: strict));  // a dry run: the mission is still completed
    }

    [Fact]
    public void TestOpeningTheStoreForACommandWritesNothingAndTheServersStartDoes()
    {
        state = New("admin-open.db", Missions(""));
        state.Store.AddToken("expired", ME, TimeSpan.FromSeconds(-60));
        using var watcher = state.Store.Open();
        long Version() => (long)watcher.Scalar("PRAGMA data_version")!;  // changes when another connection commits a change
        long Expired() => (long)watcher.Scalar("SELECT COUNT(*) FROM tokens WHERE expires_ts <= ?", (long)Py.Now())!;
        var before = Version();
        Assert.Equal(1, Expired());

        New("admin-open.db", Missions(""), upkeep: false);  // an admin command's state
        Assert.Equal((before, 1), (Version(), Expired()));  // not a row written, not a row purged

        New("admin-open.db", Missions(""));  // the server's start
        Assert.Equal(0, Expired());
    }

    [Fact]
    public void TestTheRecheckDryRunWritesNothingAndSurvivesPlayersWritingWhileItRuns()
    {
        // the stored harvest is met by a title this version reads and the first version did not: the start would finish the objective
        state = New("recheck-lock.db", Missions("").Replace("Harvest a Test Deer", "Harvest a Test Deer qwertyuiop"));
        ActivateAll();
        Launch(2);
        Hb(Shot(1));
        Assert.Equal("", Completed());
        var later = New("recheck-lock.db", Missions(""), upkeep: false);
        var (gm, toasts) = (Gm(later), Toasts(later));

        var stop = false;
        var writer = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                Write(later);  // a player's commit between the dry run's reads and its judging of an account
                Thread.Sleep(1);
            }
        });
        var lines = Enumerable.Range(0, 20).SelectMany(_ => later.RecheckMissions()).ToList();  // no SQLITE_BUSY out of it, however often a commit lands in between
        Volatile.Write(ref stop, true);
        writer.GetAwaiter().GetResult();  // every write went through

        Assert.All(Enumerable.Range(0, 20), n => Assert.Contains("mission 11 finishes objectives 0 and completes", lines.Where(l => l.StartsWith("account")).ElementAt(n)));
        Assert.Equal("", Completed(of: later));  // rolled back: still open
        Assert.Equal(gm, Gm(later));  // nothing paid
        Assert.Equal(toasts, Toasts(later));  // and no toast left behind

        // and the judging, the long part, keeps no player waiting: it takes no lock. A player's write is open on this thread all through it, so a judging that needed the lock would fail with "database is locked"
        var elsewhere = New("recheck-lock.db", Missions(", \"reserves\": [3]"), upkeep: false);  // the harvest, made in reserve 2, is judged and meets nothing: there is nothing to write
        using var player = later.Store.Open(ME);
        player.Begin();
        Assert.StartsWith("would finish 0 objectives in 0 accounts", Assert.Single(elsewhere.RecheckMissions()));
        player.Rollback();
    }

    static string Chain(string arrive) =>
        "{\"missions\": [{\"id\": 11, \"title\": \"Pond\", \"dependencies\": [], \"rewards\": [{\"text\": \"10 gm$\"}], \"objectives\": [{\"id\": 0, \"title\": \"" + arrive + "\"}, {\"id\": 1, \"title\": \"Then harvest a Test Deer\"}]}]}";

    [Fact]
    public void TestTheRecheckReportsWhatTheStartFinishesWhenARoundLetsAnOrderedObjectiveBeMetByAnEarlierEvent()
    {
        // the harvest was made before the place was entered; the first version read neither title, so nothing was finished
        state = New("recheck-rounds.db", Chain("Zork at the Test Pond"));
        ActivateAll();
        Launch(2);
        Hb(Shot(1));
        Hb(Enter("TEST_RESERVE_TEST_POND"));
        Assert.Equal("", Completed());
        var later = New("recheck-rounds.db", Chain("Arrive at the Test Pond"), upkeep: false);
        var gm = Gm(later);

        var dry = later.RecheckMissions().ToList();  // round 1 finishes the arrival, round 2 the harvest that is older than it
        Assert.Contains("mission 11 finishes objectives 0; mission 11 finishes objectives 1 and completes (pays 10 gm$, 0 em$)", dry[0]);  // one entry per round, as the start finishes them
        Assert.StartsWith("would finish 2 objectives in 1 accounts, complete 1 missions and pay 10 gm$", dry[^1]);
        Assert.Equal((gm, ""), (Gm(later), Completed(of: later)));  // the dry run wrote nothing

        Assert.Equal(2, later.ConfirmMissions());  // the start does what the dry run reported
        Assert.Equal((gm + 10, "11"), (Gm(later), Completed(of: later)));
    }

    // the rows the dry run could leave behind (a toast); the concurrent writer's own rows have the body {}
    static long Toasts(State of)
    {
        using var con = of.Store.Open(ME);
        return (long)con.Scalar("SELECT COUNT(*) FROM pending WHERE account_id = $a AND body <> '{}'")!;
    }
}
