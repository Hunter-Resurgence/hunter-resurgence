using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A hunt that never had a heartbeat is closed by the timer at its start once it is clearly dead (#1861), and `admin empty-hunts` makes the old ones count 0 s.</summary>
public class NoHeartbeatCloseTests : StateTestBase
{
    const long B = 8;

    static readonly Facts Ranks = Fixtures.FactsNotJudgingAmmo("""
        {"format": 1, "ranks": {"cap": 1000, "rows": [{"id": 1, "title": "One", "category": "animal", "species": 1}]}}
        """);

    double now = Py.Now();

    public NoHeartbeatCloseTests()
    {
        state = new(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: Ranks) { Clock = () => now };
        state.CreateAccount(B, "second");
    }

    void Kill(long individual) => state.HeartbeatReply(B, Events(
        O($$"""{"event": 7, "individual": {{individual}}, "species": 1, "gender": 0, "weight_grams": 1000, "texture": 0}"""),
        O($$"""{"event": 1, "individual": {{individual}}, "weapon_id": 5, "ammunition_id": 10}"""),
        O($$"""{"event": 3, "individual": {{individual}}, "extended_species": 1}""")));

    long Stored() => state.Store.AccountJson(B)["hunterscore"] is { } h ? Py.L(h) : 0;

    /// <summary>The account's hunts, oldest first: start, end, last heartbeat, distance (null where the row has none).</summary>
    List<(double Start, double? End, double? Seen, double? Distance)> Hunts()
    {
        using var con = state.Store.Open(B);
        static double? D(object? v) => v is null or DBNull ? null : Convert.ToDouble(v);
        return [.. con.Rows("SELECT start_ts, end_ts, last_seen, distance FROM expeditions WHERE account_id = $a ORDER BY id").Select(r => (Convert.ToDouble(r[0]), D(r[1]), D(r[2]), D(r[3])))];
    }

    /// <summary>The first hunt, connected and silent; the clock at its start.</summary>
    double SilentHunt()
    {
        state.ConnectReply(B);
        return now = Hunts()[0].Start;
    }

    [Fact]
    public void TestAHuntWithNoHeartbeatIsOpenBeforeTheTimeoutAndClosedAtItsStartAfterIt()
    {
        var start = SilentHunt();
        now = start + State.NoHeartbeatTimeout - 1;
        state.CloseStaleHunts();
        Assert.Null(Hunts()[0].End);
        now = start + State.NoHeartbeatTimeout + 1;
        state.CloseStaleHunts();
        Assert.Equal((start, (double?)start, (double?)0), (Hunts()[0].Start, Hunts()[0].End, Hunts()[0].Distance));
    }

    [Fact]
    public void TestAFirstHeartbeatAfterThatCloseReopensTheHuntAndLaterOnesCountInIt()
    {
        var start = SilentHunt();
        now = start + State.NoHeartbeatTimeout + 1;
        state.CloseStaleHunts();
        Assert.Equal(start, Hunts()[0].End);
        Kill(81);  // the slow load ends: the first heartbeat
        Assert.Null(Hunts()[0].End);
        Assert.Equal(1, Stored());
        now += 30;
        Kill(82);
        Assert.Equal(2, Stored());
        now += State.HEARTBEAT_TIMEOUT + 1;
        state.CloseStaleHunts();
        Assert.Equal(Hunts()[0].Seen, Hunts()[0].End);  // a hunt with a heartbeat ends at it
        Assert.Equal(2, Stored());  // both kills, credited once
    }

    [Fact]
    public void TestAHuntWithHeartbeatsKeepsItsCloseAtTheLastOneAndItsReopen()
    {
        var start = SilentHunt();
        now = start + 40;
        Kill(81);
        now += State.HEARTBEAT_TIMEOUT + 1;
        state.CloseStaleHunts();
        var hunt = Hunts()[0];
        Assert.Equal((start + 40, start + 40), (hunt.Seen, hunt.End));
        now += 10;
        Kill(82);
        Assert.Null(Hunts()[0].End);
    }

    [Fact]
    public void TestOnlyTheLatestHuntOfTheAccountReopens()
    {
        var start = SilentHunt();
        now = start + State.NoHeartbeatTimeout + 1;
        state.CloseStaleHunts();
        state.NoteLaunch(B, "start=100&reserve=2"u8.ToArray());  // the player starts another hunt
        Kill(81);
        var hunts = Hunts();
        Assert.Equal(2, hunts.Count);
        Assert.Equal(start, hunts[0].End);  // the first stays an empty hunt
        Assert.Null(hunts[1].End);
        Assert.NotNull(hunts[1].Seen);
    }

    [Fact]
    public void TestALaunchAfterAHuntWithNoHeartbeatClosesItAtItsStart()
    {
        SilentHunt();
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE expeditions SET start_ts = start_ts - 3600 WHERE account_id = $a");  // started an hour ago, nothing since
        var start = Hunts()[0].Start;
        state.NoteLaunch(B, "start=100&reserve=2"u8.ToArray());
        Assert.Equal(start, Hunts()[0].End);
        now = Hunts()[1].Start + 50;
        Kill(81);
        state.NoteLaunch(B, "start=100&reserve=2"u8.ToArray());
        Assert.Equal(now, Hunts()[1].End);  // with a heartbeat the hunt ends at it
    }

    [Fact]
    public void TestTheHuntPagesShowAnEmptyHuntAsEndedWithNoDuration()
    {
        var start = SilentHunt();
        now = start + State.NoHeartbeatTimeout + 1;
        state.CloseStaleHunts();
        var hunt = state.PublicHunt(B, null)!;
        Eq("[%S%, 0]".Replace("%S%", ((long)start).ToString()), T(hunt["end"], hunt["seconds"]));
        Assert.Equal(0L, (long)state.PublicHunts(B, 1)["rows"]![0]!["seconds"]!);
    }

    JsonNode TotalStats() => Reply(state.StatisticsReply(B, Encoding.UTF8.GetBytes($"user_id={B}"))!);

    string Dump(int hunt)
    {
        using var con = state.Store.Open(B);
        return string.Join("|", con.Rows("SELECT * FROM expeditions WHERE account_id = $a ORDER BY id").ElementAt(hunt));
    }

    [Fact]
    public void TestTheCommandMakesOnlyTheClosedHuntsWithNoHeartbeatCountZeroAndSecondRunFindsNone()
    {
        var start = SilentHunt();
        using (var con = state.Store.Open(B))  // a hunt as the old server left it: closed by the next start, hours after its beginning
            con.Exec("UPDATE expeditions SET end_ts = start_ts + 7200, distance = 50, stats = NULL WHERE account_id = $a");
        state.NoteLaunch(B, "start=100&reserve=2"u8.ToArray());
        now = Hunts()[1].Start + 50;
        Kill(81);
        now += 60;
        state.Disconnect(B, "{}"u8.ToArray());  // a hunt with heartbeats
        state.NoteLaunch(B, "start=100&reserve=2"u8.ToArray());  // and one still open, with a heartbeat
        now += 30;
        Kill(82);
        using (var con = state.Store.Open(B))
            state.UpdateHunterscore(con, B);
        var (before, second, third) = (Dump(0), Dump(1), Dump(2));
        var account = state.Store.AccountJson(B).ToJsonString();
        var duration = (double)TotalStats()["duration"]!;
        Assert.True(duration >= 7200);

        long firstId;
        using (var con = state.Store.Open(B))
            firstId = (long)con.Scalar("SELECT MIN(id) FROM expeditions WHERE account_id = $a")!;
        var dry = state.EmptyNoHeartbeatHunts(apply: false);
        Assert.Equal(2, dry.Count);
        Eq($$"""{"account": {{B}}, "hunt": {{firstId}}, "start": {{start.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "oldEnd": {{(start + 7200).ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "oldDistance": 50, "oldStatsDuration": 7200, "oldStatsDistance": 50}""", JsonNode.Parse(dry[0]));
        Eq("""{"hunts": 1, "accounts": 1, "hoursRemoved": 2, "applied": false}""", JsonNode.Parse(dry[1]));
        Assert.Equal((before, second, third), (Dump(0), Dump(1), Dump(2)));  // a dry run changes nothing
        Assert.Equal(duration, (double)TotalStats()["duration"]!);

        var undo = new StringWriter();
        now += 600;  // the clock moves on: an open hunt's stored statistics are not made again by the command
        Eq("""{"hunts": 1, "accounts": 1, "hoursRemoved": 2, "applied": true}""", JsonNode.Parse(state.EmptyNoHeartbeatHunts(apply: true, undo: undo).Last()));
        var after = Hunts();
        Assert.Equal((start, (double?)0), (after[0].End, after[0].Distance));
        Assert.Equal((second, third), (Dump(1), Dump(2)));  // the hunt with heartbeats and the open one are byte-identical
        Assert.Equal(account, state.Store.AccountJson(B).ToJsonString());  // the hunterscore and the rest of the account are not written
        Assert.Equal(duration - 7200, (double)TotalStats()["duration"]!);  // the hunt time lost the hours
        Eq("""{"hunts": 0, "accounts": 0, "hoursRemoved": 0, "applied": false}""", JsonNode.Parse(state.EmptyNoHeartbeatHunts(apply: false).Single()));
        Assert.Equal(dry[0], undo.ToString().Trim());  // the undo record holds the listed hunt, as stored
    }

    [Fact]
    public void TestAClosedHuntWhoseStatisticsAreStillFlaggedOpenCountsZeroAtOnce()
    {
        var start = SilentHunt();
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE expeditions SET end_ts = start_ts + 7200, distance = 50, stats = json_object('duration', 7200, 'distance', 50, 'open', 1, 'data', json_object('animal', json_object())) WHERE account_id = $a");  // closed, the recount not yet made
        var duration = (double)TotalStats()["duration"]!;
        Assert.True(duration >= 7200);
        state.EmptyNoHeartbeatHunts(apply: true, undo: new StringWriter());
        Assert.Equal(duration - 7200, (double)TotalStats()["duration"]!);  // before any later close or recount
        using var check = state.Store.Open(B);
        Eq("""[0, 0, 1, "{\"animal\":{}}"]""", T(Py.FromSql(check.Scalar("SELECT json_extract(stats, '$.duration') FROM expeditions WHERE account_id = $a")), Py.FromSql(check.Scalar("SELECT json_extract(stats, '$.distance') FROM expeditions WHERE account_id = $a")),
            Py.FromSql(check.Scalar("SELECT json_extract(stats, '$.open') FROM expeditions WHERE account_id = $a")), Py.FromSql(check.Scalar("SELECT json_extract(stats, '$.data') FROM expeditions WHERE account_id = $a"))));
        Assert.Equal(start, Hunts()[0].End);
    }

    /// <summary>A writer that fails on its n-th line: the process that stopped half way.</summary>
    sealed class FailingWriter(int fails) : StringWriter
    {
        int lines;
        public override void WriteLine(string? value)
        {
            if (++lines == fails) throw new IOException("disk full");
            base.WriteLine(value);
        }
    }

    [Fact]
    public void TestARunThatStopsHalfWayLeavesTheUndoRecordOfTheAccountsItChangedAndTheRestoreGivesThemBack()
    {
        const long C = 9;
        state.CreateAccount(C, "third");
        string Row(long account) { using var con = state.Store.Open(account); return string.Join("|", con.Rows("SELECT id, start_ts, end_ts, last_seen, distance, stats FROM expeditions WHERE account_id = $a").Single()); }
        var before = new Dictionary<long, string>();
        foreach (var account in new[] { B, C })
        {
            state.ConnectReply(account);
            using var con = state.Store.Open(account);
            con.Exec("UPDATE expeditions SET end_ts = start_ts + 3600, distance = 20, stats = json_object('duration', 3600, 'distance', 20, 'data', json_object()) WHERE account_id = $a");
            before[account] = Row(account);
        }
        var undo = new FailingWriter(2);  // the second account's lines cannot be written
        Assert.Throws<IOException>(() => state.EmptyNoHeartbeatHunts(apply: true, undo: undo));
        Assert.Equal(before[C], Row(C));  // its transaction never committed
        Assert.NotEqual(before[B], Row(B));  // the first account is changed ...
        var record = undo.ToString().Trim().Split('\n');
        Assert.Single(record);  // ... and its before-image is on record
        Assert.Contains("\"oldDistance\":20", record[0]);
        Eq("""{"restored": 0, "skipped": 0, "applied": false}""", JsonNode.Parse(state.RestoreEmptyHunts([], false)));
        Eq("""{"restored": 1, "skipped": 0, "applied": false}""", JsonNode.Parse(state.RestoreEmptyHunts(record, false)));
        Assert.NotEqual(before[B], Row(B));  // a dry run writes nothing
        Eq("""{"restored": 1, "skipped": 0, "applied": true}""", JsonNode.Parse(state.RestoreEmptyHunts(record, true)));
        Assert.Equal(before[B], Row(B));  // exactly as it was
        Eq("""{"restored": 0, "skipped": 1, "applied": true}""", JsonNode.Parse(state.RestoreEmptyHunts(record, true)));  // no longer empty: not touched twice
        state.EmptyNoHeartbeatHunts(apply: true, undo: new StringWriter());  // a retry finishes the rest
        Eq("""{"hunts": 0, "accounts": 0, "hoursRemoved": 0, "applied": false}""", JsonNode.Parse(state.EmptyNoHeartbeatHunts(apply: false).Single()));
    }

    [Fact]
    public void TestARestoreOfAHuntWhoseStatisticsWereNullGivesItsTimeBackAfterTheNextRecount()
    {
        SilentHunt();
        using (var con = state.Store.Open(B))
        {
            con.Exec("UPDATE expeditions SET end_ts = start_ts + 7200, distance = 5, stats = NULL WHERE account_id = $a");
            state.UpdateHunterscore(con, B);
        }
        var expected = (double)TotalStats()["duration"]!;
        Assert.True(expected >= 7200);
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE expeditions SET stats = NULL WHERE account_id = $a");  // not counted yet when the step runs
        var undo = new StringWriter();
        state.EmptyNoHeartbeatHunts(apply: true, undo: undo);
        using (var con = state.Store.Open(B))
            state.UpdateHunterscore(con, B);  // a recount in between: the hunt now counts 0
        Assert.Equal(expected - 7200, (double)TotalStats()["duration"]!);
        state.RestoreEmptyHunts(undo.ToString().Trim().Split('\n'), true);
        using (var con = state.Store.Open(B))
            state.UpdateHunterscore(con, B);
        Assert.Equal(expected, (double)TotalStats()["duration"]!);
    }

    [Fact]
    public void TestARestoreSkipsAHuntThatReopenedSinceTheStep()
    {
        var start = SilentHunt();
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE expeditions SET end_ts = start_ts + 7200, distance = 5 WHERE account_id = $a");
        var undo = new StringWriter();
        state.EmptyNoHeartbeatHunts(apply: true, undo: undo);
        Kill(81);  // the first heartbeat arrives: the hunt reopens
        Eq("""{"restored": 0, "skipped": 1, "applied": true}""", JsonNode.Parse(state.RestoreEmptyHunts(undo.ToString().Trim().Split('\n'), true)));
        Assert.Null(Hunts()[0].End);
    }

    [Fact]
    public void TestAConnectMoreThanTheTimeoutAfterTheLaunchKeepsTheHuntTheLaunchSelected()
    {
        foreach (var tick in new[] { false, true })
        {
            long id;
            using (var last = state.Store.Open(B))
                id = (long)last.Scalar("SELECT COALESCE(MAX(id), 0) FROM expeditions WHERE account_id = $a")!;
            state.NoteLaunch(B, "start=300&reserve=4"u8.ToArray());  // a lodge of reserve 4
            var launched = Hunts()[^1].Start;
            now = launched + State.NoHeartbeatTimeout + 1;
            if (tick)
                state.CloseStaleHunts();
            state.ConnectReply(B);  // the slow start's connect
            Kill(tick ? 83 : 81);  // an animal of its own each round: an equal heartbeat would be the one before sent again (#2375)
            using var con = state.Store.Open(B);
            var rows = con.Rows("SELECT id, reserve, location_id, end_ts FROM expeditions WHERE account_id = $a AND id > ? ORDER BY id", id);
            Assert.Single(rows);  // no second hunt with the sample's lodge
            Assert.Equal((4L, 300L), (Convert.ToInt64(rows[0][1]), Convert.ToInt64(rows[0][2])));
            Assert.IsType<DBNull>(rows[0][3]);
            state.Disconnect(B, "{}"u8.ToArray());
            now += 10;
        }
    }

    [Fact]
    public void TestAConnectAfterAGameThatDiedWhileLoadingIsANewHunt()
    {
        var start = SilentHunt();
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE expeditions SET connection = 'direct' WHERE account_id = $a");  // the first connect was seen
        now = start + State.NoHeartbeatTimeout + 1;
        state.CloseStaleHunts();
        state.ConnectReply(B);
        Assert.Equal(2, Hunts().Count);  // a new hunt: the empty one stays closed
        Assert.Equal(start, Hunts()[0].End);
    }

    /// <summary>A hunt whose last heartbeat is 10 minutes old when the server becomes ready (#2114): open for a full timeout after it, continued by a heartbeat in it, closed at its last heartbeat after it; every reader agrees.</summary>
    [Fact]
    public void TestTheServersDowntimeIsNoSilence()
    {
        state.ConnectReply(B);
        state.HeartbeatReply(B, Events());
        var seen = Hunts()[0].Seen!.Value;
        now = seen + 600;
        state.MarkReady();
        state.CloseStaleHunts();
        Assert.Null(Hunts()[0].End);
        Assert.NotNull(state.RenameBlock(B));  // still in the hunt for the rename refusal
        now += State.HEARTBEAT_TIMEOUT - 1;
        state.CloseStaleHunts();
        Assert.Null(Hunts()[0].End);
        Kill(7);  // a heartbeat with a kill continues the hunt: no new hunt, the kill is credited to it
        Assert.Single(Hunts());
        Assert.Equal(1L, Stored());  // the kill counts at once, on the same open hunt
        now += State.HEARTBEAT_TIMEOUT - 1;
        state.CloseStaleHunts();
        Assert.Null(Hunts()[0].End);
        now += 2;  // the server stayed up: the usual timeout from that heartbeat
        state.CloseStaleHunts();
        Assert.Equal(Hunts()[0].Seen, Hunts()[0].End);
        Assert.Single(Hunts());
        Assert.Equal(1L, Stored());  // the kill of the window, credited by this hunt's close
    }

    [Fact]
    public void TestAHuntSilentForTheTimeoutAfterTheStartIsClosedAtItsLastHeartbeat()
    {
        state.ConnectReply(B);
        state.HeartbeatReply(B, Events());
        var seen = Hunts()[0].Seen!.Value;
        now = seen + 600;
        state.MarkReady();
        now += State.HEARTBEAT_TIMEOUT + 1;
        state.CloseStaleHunts();
        Assert.Equal(seen, Hunts()[0].End);
        Assert.Null(state.RenameBlock(B));
    }

    [Fact]
    public void TestAHuntWithNoHeartbeatGetsItsFullTimeoutAfterTheStart()
    {
        var start = SilentHunt();
        now = start + State.NoHeartbeatTimeout + 600;
        state.MarkReady();
        now += State.NoHeartbeatTimeout - 1;
        state.CloseStaleHunts();
        Assert.Null(Hunts()[0].End);
        now += 2;
        state.CloseStaleHunts();
        Assert.Equal(start, Hunts()[0].End);
    }
}
