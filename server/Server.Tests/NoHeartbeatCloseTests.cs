using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A hunt that never had a heartbeat is closed by the timer at its start once it is clearly dead (#1861), and `admin empty-hunts` makes the old ones count 0 s.</summary>
public class NoHeartbeatCloseTests : StateTestBase
{
    const long B = 8;

    static readonly Facts Ranks = Facts.Parse("""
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

        now += 600;  // the clock moves on: an open hunt's stored statistics are not made again by the command
        Eq("""{"hunts": 1, "accounts": 1, "hoursRemoved": 2, "applied": true}""", JsonNode.Parse(state.EmptyNoHeartbeatHunts(apply: true).Last()));
        var after = Hunts();
        Assert.Equal((start, (double?)0), (after[0].End, after[0].Distance));
        Assert.Equal((second, third), (Dump(1), Dump(2)));  // the hunt with heartbeats and the open one are byte-identical
        Assert.Equal(account, state.Store.AccountJson(B).ToJsonString());  // the hunterscore and the rest of the account are not written
        Assert.Equal(duration - 7200, (double)TotalStats()["duration"]!);  // the hunt time lost the hours
        Eq("""{"hunts": 0, "accounts": 0, "hoursRemoved": 0, "applied": false}""", JsonNode.Parse(state.EmptyNoHeartbeatHunts(apply: false).Single()));
    }
}
