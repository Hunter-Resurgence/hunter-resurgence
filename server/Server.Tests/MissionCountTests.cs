using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>How far an unfinished objective is (`objective_counts` of the website's two mission replies): the count the judge makes of the events, for the rules that count. Invented catalogue and events
/// (species 1 a deer, 5 a fox). A count is shown as `count/target`, `-` for an objective with none, and "" when the reply has no member.</summary>
public class MissionCountTests : MissionTestBase
{
    double now = 1_800_000_000;

    State Timed(string file, string catalogue, Facts? facts = null, string[]? items = null)
    {
        var s = New(file, catalogue, facts: facts, items: items);
        s.Clock = () => now;
        return s;
    }

    /// <summary>One mission (id 1) with these objectives (ids 0 to n).</summary>
    static string Mission(string[] objectives, bool singleHunt = false) =>
        $$"""{"missions": [{"id": 1, "title": "Counted", "dependencies": [], "rewards": [], "singleExpedition": {{(singleHunt ? "true" : "false")}}, "objectives": [{{string.Join(",",
            objectives.Select((t, i) => $$"""{"id": {{i}}, "title": {{Py.Dumps(JsonValue.Create(t))}}}"""))}}]}]}""";

    static string Far(JsonNode? counts) => counts is null ? "" : string.Join(",", counts.AsArray().Select(c => c is null ? "-" : $"{(long)c["count"]!}/{(long)c["target"]!}"));

    string Shown(State? of = null, int mission = 1) => Far((of ?? state).WebMissions(ME)!["missions"]!.AsArray().Single(m => (long)m!["id"]! == mission)!["objective_counts"]);

    void At(double seconds) => now = 1_800_000_000 + seconds;

    void Fox(int individual) => Hb(Shot(individual, species: 5));

    void Deer(int individual) => Hb(Shot(individual));

    void Sql(string sql)
    {
        using var con = state.Store.Open(ME);
        con.Exec(sql);
    }

    const string Within = "Harvest three Test Foxes within 5 minutes.", Each = "Harvest three Test Foxes within 5 minutes of each harvest.";

    [Fact]
    public void TestAHarvestWithinTheTimeRaisesTheCountOthersLeaveItAndItDropsWithItsWindow()
    {
        state = Timed("within.db", Mission([Within, "Harvest a Test Deer"]));
        Assert.Equal("", Shown());  // not activated: no count
        ActivateAll();
        Assert.Equal("0/3,-", Shown());
        At(0);
        Fox(1);
        Assert.Equal("1/3,-", Shown());
        At(100);
        Deer(2);  // finishes the other objective, and counts nothing for the foxes
        Assert.Equal("1/3,-", Shown());
        Fox(3);
        Assert.Equal("2/3,-", Shown());
        At(300 + 11);  // the first fox is past its five minutes and the grace
        Assert.Equal("1/3,-", Shown());
        At(100 + 300 + 11);
        Assert.Equal("0/3,-", Shown());
        At(1000);
        Fox(4);
        Fox(5);
        Assert.Equal("2/3,-", Shown());
        Fox(6);
        Assert.Equal("1", Completed());
        Assert.Equal("", Shown());  // completed: the counts go with the progress
    }

    [Fact]
    public void TestAChainOfHarvestsStandsAsAWholeUntilItsLastOneIsTooLongAgo()
    {
        state = Timed("each.db", Mission([Each]));
        ActivateAll();
        At(0);
        Fox(1);
        At(280);
        Fox(2);
        At(500);  // 500 s after the first: the chain goes on from the second
        Assert.Equal("2/3", Shown());
        At(280 + 311);
        Assert.Equal("0/3", Shown());
        Fox(3);
        Assert.Equal("1/3", Shown());
    }

    [Fact]
    public void TestCluesOfDifferentAnimalsCountTheAnimalsNotTheClues()
    {
        state = Timed("different.db", Mission(["Find the tracks of three different Test Deer within 5 minutes."]));
        ActivateAll();
        At(0);
        Hb(Clue(1, 2));
        At(100);
        Hb(Clue(1, 2));
        Assert.Equal("1/3", Shown());
        Hb(Clue(2, 9));  // a call: not what the objective counts
        Assert.Equal("1/3", Shown());
        Hb(Clue(3, 2));
        Assert.Equal("2/3", Shown());
        At(100 + 311);  // every clue's time is over
        Assert.Equal("0/3", Shown());
        Hb([.. Clue(4, 2), .. Clue(5, 2), .. Clue(6, 2)]);
        Assert.Equal("1", Completed());
        Assert.Equal("", Shown());
    }

    [Fact]
    public void TestHarvestsOfOneShotCountTheBestShotOfTheHunt()
    {
        state = Timed("shot.db", Mission(["Kill three Test Deer at the same time with a single shot."]));
        Launch();
        ActivateAll();
        Hb([.. MissionSequenceTests.DeerShot(1, 7), .. MissionSequenceTests.DeerShot(2, 7)]);
        Assert.Equal("2/3", Shown());
        Hb(MissionSequenceTests.DeerShot(3, 8));
        Assert.Equal("2/3", Shown());
        Sql("UPDATE missions SET counts = NULL WHERE account_id = $a");
        state.ConfirmMissions();  // counted again: the later shot's one does not hide the earlier shot's two
        Assert.Equal("2/3", Shown());
        Launch();
        Assert.Equal("0/3", Shown());
        Hb([.. MissionSequenceTests.DeerShot(4, 9), .. MissionSequenceTests.DeerShot(5, 9), .. MissionSequenceTests.DeerShot(6, 9)]);
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestCluesOfOneAnimalCountTheFurthestAnimalOfTheHunt()
    {
        state = Timed("clues.db", Mission(["ID 3 tracks from the same Test Deer"]));
        Launch();
        ActivateAll();
        Hb(Clue(1, 2));
        Hb(Clue(1, 2));
        Assert.Equal("2/3", Shown());
        Hb(Clue(2, 2));  // another deer with one clue: the first still has two
        Assert.Equal("2/3", Shown());
        Launch();
        Assert.Equal("0/3", Shown());
        Hb(Clue(1, 2));  // a new hunt's animal of the same number
        Assert.Equal("1/3", Shown());
        Hb(Clue(1, 2));
        Hb(Clue(1, 2));
        Assert.Equal("1", Completed());
        Assert.Equal("", Shown());
    }

    [Fact]
    public void TestANewHuntEndsTheCountsOfOneHuntAndKeepsTheCountOfTheMission()
    {
        state = Timed("hunts.db", Mission(["Harvest two Test Foxes within 5 minutes.", "ID footprints of a third Test Deer"]));
        Launch();
        ActivateAll();
        Fox(1);
        Hb(Clue(2, 2));
        Assert.Equal("1/2,1/3", Shown());
        Launch();
        Assert.Equal("0/2,1/3", Shown());  // the different animals of every hunt count
        Hb(Clue(2, 2));  // the next hunt's animal of the same number is another one
        Assert.Equal("0/2,2/3", Shown());

        state = Timed("single.db", Mission(["Harvest a second Test Fox"], singleHunt: true));
        Launch();
        ActivateAll();
        Fox(1);
        Assert.Equal("1/2", Shown());
        Launch();
        Assert.Equal("0/2", Shown());
    }

    [Fact]
    public void TestAnObjectiveTheEventWentPastNeverShowsItsTarget()
    {
        state = Timed("past.db", Mission(["Harvest two Test Foxes within 5 minutes.", Each.Replace("three", "two")]));
        ActivateAll();
        Fox(1);
        Fox(2);  // one event finishes one objective: the first
        Assert.Equal("-,1/2", Shown());
        Fox(3);
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestResetAllMissionsAndARestoreStartTheCountsAtNothing()
    {
        string[] reset = ["""{"id": 221, "name": "Reset All Missions", "define": "MISSION_RESET", "cat": 10, "type": 23, "price": 1, "silver_price": 1, "hidden": 0, "ownMultiple": true, "inventory": {}, "fit": {}}"""];
        state = Timed("reset.db", Mission([Within]), items: reset);
        ActivateAll();
        Fox(1);
        Assert.Equal("1/3", Shown());
        Assert.True((bool)Reply(state.BuyReply(ME, Encoding.ASCII.GetBytes("item_id=221&amount=1&wallet=GOLD")))["success"]!);
        ActivateAll();
        Assert.Equal("0/3", Shown());

        state = Timed("restore.db", Mission([Within]));
        Fox(1);
        Assert.Equal("", Shown());
        ActivateAll();
        Fox(2);
        Assert.Equal("1/3", Shown());
        using (var con = state.Store.Open(ME))  // as a restore does: the profile rows are written again from the saved files
        {
            con.Begin();
            PlayerRows.ClearModel(con, keepPrizes: true);
            PlayerRows.SetExtra(con, "Mission_missions.json", O("""{"active": [1]}"""));
            con.Commit();
        }
        Assert.Equal("0/3", Shown());
        state.ConfirmMissions();
        Assert.Equal("0/3", Shown());
    }

    /// <summary>The next harvest is flagged by a check (no weight is in its bounds); then the checks are off again. Its kill id.</summary>
    long Flagged(Action harvest)
    {
        var off = state.HarvestRules;
        state.HarvestRules = new(HarvestRules.Normalize(JsonNode.Parse("""{"range": "flag"}"""),
            new JsonObject(Enumerable.Range(0, 100).Select(i => KeyValuePair.Create($"{i}", (JsonNode?)JsonNode.Parse("""{"weight_kg": [0, 0]}"""))))));
        harvest();
        state.HarvestRules = off;
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT MAX(kill_id) FROM harvest_flags WHERE account_id = $a")!;
    }

    [Fact]
    public void TestAFlaggedHarvestCountsOnceClearedAndLeavesTheCountWhenVoided()
    {
        state = Timed("flag.db", Mission([Within]));
        Launch();
        ActivateAll();
        Fox(1);
        var kill = Flagged(() => Fox(2));
        Assert.Equal("1/3", Shown());
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, true).Ok);
        Assert.Equal("2/3", Shown());
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, false).Ok);
        Assert.Equal("1/3", Shown());
    }

    [Fact]
    public void TestAVoidedHarvestLeavesTheDailyMissionsCount()
    {
        state = Timed("flag-daily.db", Catalogue([]), facts: DailyDeer);
        state.DailyActivate(ME);
        Launch();
        Deer(1);
        var kill = Flagged(() => Deer(2));
        Assert.Equal("1/3", Daily());
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, true).Ok);
        Assert.Equal("2/3", Daily());
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, false).Ok);
        Assert.Equal("1/3", Daily());
    }

    [Fact]
    public void TestTheDaysFirstHarvestCountsOnceItsFlagIsCleared()
    {
        state = Timed("flag-first.db", Catalogue([]), facts: DailyDeer);
        state.DailyActivate(ME);
        Launch();
        var kill = Flagged(() => Deer(1));
        Assert.Equal("0/3", Daily());
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, true).Ok);
        Assert.Equal("1/3", Daily());
        Deer(2);
        Assert.Equal("2/3", Daily());
    }

    [Fact]
    public void TestARuleWithTwoCountsShowsNone()
    {
        state = Timed("two-counts.db", Mission(["ID 3 tracks from a second Test Deer", Within]));
        ActivateAll();
        Hb(Clue(1, 2));
        Assert.Equal("-,0/3", Shown());
    }

    [Fact]
    public void TestABackfillCountsTheMissionItActivates()
    {
        const string two = """
            {"missions": [
              {"id": 9001, "title": "First", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}, {"id": 1, "title": "Harvest a Test Deer from over 100 meters"}]},
              {"id": 9002, "title": "Second", "dependencies": [9001], "rewards": [], "objectives": [{"id": 0, "title": "Harvest three Test Foxes within 30 minutes."}]}]}
            """;
        state = Timed("backfill.db", two);
        state.MissionCall(ME, "update_automatic_activation", Encoding.ASCII.GetBytes("auto_mission_activate=true"));
        ActivateAll();
        Hb(Shot(1, distance: 15000));  // finishes the first objective only
        Fox(2);
        state = New("backfill.db", two, rules: new JsonObject { ["9001"] = new JsonObject { ["finish_all"] = true } });
        state.Clock = () => now;
        state.RecheckMissions(backfill: true, apply: true).ToList();
        Assert.Equal("9001", Completed());
        Assert.Equal("1/3", Shown(mission: 9002));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TestARowThatChangesBetweenTheStartsReadAndItsWriteIsCountedAgain(bool heartbeat)
    {
        state = Timed($"race-{heartbeat}.db", Mission([Within]));
        Launch();
        ActivateAll();
        Fox(1);
        Sql("UPDATE missions SET counts = NULL WHERE account_id = $a");
        var reads = 0;
        state.AfterRecountRead = _ =>
        {
            if (reads++ > 0)
                return;
            if (heartbeat)
                Fox(2);  // the heartbeat's count is the newer one: the read's is not written over it
            else
                Sql("UPDATE missions SET counts = '{}' WHERE account_id = $a");  // a change that leaves the count wrong: the next round writes it
        };
        state.ConfirmMissions();
        Assert.Equal(heartbeat ? "2/3" : "1/3", Shown());
    }

    static readonly Facts DailyDeer = Facts.Parse("""
        {"format": 1,
         "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}],
         "daily_missions": {
          "cycle": [1],
          "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
          "templates": [{"id": 21, "difficulty": 1, "title": "Harvest three Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Harvest three Test Deer within 5 minutes"]}]}}
        """);

    /// <summary>The count of today's daily mission.</summary>
    string Daily()
    {
        var reply = state.WebDaily(ME)!;
        var today = reply["days"]!.AsArray().Select((d, i) => (d, i)).Single(x => (long)x.d!["number"]! == (long)reply["today"]!).i;
        return Far(reply["missions"]![today]!["objective_counts"]);
    }

    [Fact]
    public void TestTheStartCountsAgainFromTheStoredEvents()
    {
        state = Timed("start.db", Mission([Within, "ID 3 tracks from the same Test Deer", "Spot another Test Deer", "Spot a third Test Deer"]));
        Launch();
        ActivateAll();
        Fox(1);
        Fox(2);
        Hb(Clue(3, 2));
        Hb(Spot(4));  // finishes the first spot
        var live = Shown();
        Assert.Equal("2/3,1/3,-,1/3", live);
        Sql("UPDATE missions SET counts = NULL WHERE account_id = $a");  // the rows of an older server
        Assert.Equal("0/3,0/3,-,0/3", Shown());
        state.ConfirmMissions();
        Assert.Equal(live, Shown());
        Sql("""UPDATE missions SET counts = '{"0": {"n": 2, "h": 99999}, "1": {"n": 2, "h": 99999}}' WHERE account_id = $a""");  // left by a version that counted otherwise
        state.ConfirmMissions();
        Assert.Equal(live, Shown());
        Assert.Equal("", Completed());
    }

    [Fact]
    public void TestARollbackCountsTheReopenedObjective()
    {
        state = Timed("rollback.db", Mission(["Harvest a Test Fox."]));  // the earlier, laxer reading
        ActivateAll();
        Fox(1);
        Assert.Equal("1", Completed());
        var strict = New("rollback.db", Mission(["Harvest two Test Foxes within 5 minutes."]));
        strict.Clock = () => now;
        strict.RollbackMissions(apply: false).ToList();
        Assert.Equal("", Shown(strict));
        strict.RollbackMissions(apply: true).ToList();
        Assert.Equal("1/2", Shown(strict));
    }

    [Fact]
    public void TestTheDailyMissionCountsItsDayAndTheGameReplyHasNoCounts()
    {
        state = Timed("daily.db", Catalogue([]), facts: DailyDeer);
        state.DailyActivate(ME);
        Assert.Equal("0/3", Daily());
        Deer(1);
        Deer(2);
        Assert.Equal("2/3", Daily());
        var game = Encoding.UTF8.GetString(state.DailyCalendarReply(ME)!);
        Assert.DoesNotContain("counts", game);
        At(311);
        Assert.Equal("0/3", Daily());
        Deer(3);
        Assert.Equal("1/3", Daily());
        At(86400);  // the next day, after a day not done: the streak is protected and the mission starts over
        Assert.Equal("0/3", Daily());
        Deer(4);
        Deer(5);
        Deer(6);
        Assert.Equal("", Daily());
    }
}
