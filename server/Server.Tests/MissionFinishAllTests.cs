using System.Text.Json.Nodes;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>An operator's `"<mission id>": {"finish_all": true}` (#2054): one event finishes every open objective of that mission it meets (the live heartbeat), the start's check keeps finishing the first one, and
/// `missions-backfill` finishes what the stored events met, once.</summary>
public class MissionFinishAllTests : MissionTestBase
{
    // mission 1: objectives 0 and 2 ask any deer, 1 and 3 a deer from over 100 meters (a Shot of distance 2000 is at 20 m, one of 15000 at 150 m)
    const string Four = "{\"missions\": [{\"id\": 1, \"title\": \"Four\", \"dependencies\": [], \"rewards\": [{\"text\": \"10 gm$\"}], \"species\": [1], \"reserves\": [2], \"objectives\": ["
        + "{\"id\": 0, \"title\": \"Harvest a Test Deer\"}, {\"id\": 1, \"title\": \"Harvest a Test Deer from over 100 meters\"}, {\"id\": 2, \"title\": \"Harvest a Test Deer\"}, {\"id\": 3, \"title\": \"Harvest a Test Deer from over 100 meters\"}]}]}";

    static JsonObject On(bool on = true) => new() { ["1"] = new JsonObject { ["finish_all"] = on } };

    string Done(State? of = null)
    {
        using var con = (of ?? state).Store.Open(ME);
        return string.Join(",", JsonNode.Parse((string)con.Scalar("SELECT objectives FROM missions WHERE account_id = $a AND mission_id = 1")!)!.AsArray());
    }

    State Hunted(string file, JsonObject? rules)
    {
        state = New(file, Four, rules: rules);
        ActivateAll();
        Launch();
        Hb(Shot(1, distance: 2000));
        return state;
    }

    [Fact]
    public void TestOneKillFinishesEveryOpenObjectiveItMeetsWhenTheSwitchIsOn()
    {
        Hunted("fa-on.db", On());
        Assert.Equal("0,2", Done());  // the two objectives a deer at 20 m meets
        Hb(Shot(2, distance: 15000));
        Assert.Equal("1", Completed());  // the far deer finishes 1 and 3: the mission is complete
    }

    [Fact]
    public void TestOneKillFinishesTheFirstOnlyWhenTheSwitchIsOffOrFalse()
    {
        Assert.Equal("0", Done(Hunted("fa-off.db", null)));
        Assert.Equal("0", Done(Hunted("fa-false.db", On(false))));
    }

    [Fact]
    public void TestTheStartKeepsTheFirstOnlyAndTheBackfillFinishesTheRestOnce()
    {
        Hunted("fa-fill.db", null);
        Hb(Shot(2, distance: 15000));  // finishes 1 (the first it meets)
        var later = New("fa-fill.db", Four, rules: On());
        Assert.Equal(0, later.ConfirmMissions());  // the start never finishes more than the first

        var dry = later.RecheckMissions(backfill: true).ToList();
        Assert.Equal($"account {ME}: mission 1 finishes objectives 2, 3 and completes (pays 10 gm$, 0 em$)", dry[0]);  // the first deer also met 2, the far deer 3
        Assert.Equal("mission 1: 2 objectives in 1 accounts", dry[1]);
        Assert.Equal("would finish 2 objectives in 1 accounts, complete 1 missions and pay 10 gm$ and 0 em$; would reopen 0 (the start never reopens); dry run: nothing written", dry[2]);
        Assert.Equal("0,1", Done(later));  // the dry run wrote nothing

        var gm = Gm(later);
        var applied = later.RecheckMissions(backfill: true, apply: true).ToList();
        Assert.Equal(gm + 10, Gm(later));  // the mission's reward, paid once
        Assert.Equal(dry[..2], applied[..2]);  // the same list
        Assert.Equal("1", Completed(of: later));
        Assert.Equal("finish", applied[^1][..6]);
        Assert.Equal(["finished 0 objectives in 0 accounts, complete 0 missions and pay 0 gm$ and 0 em$; applied"], later.RecheckMissions(backfill: true, apply: true).ToList());
        Assert.Equal(gm + 10, Gm(later));  // a second apply pays nothing
    }

    // the shapes of the issue: one male animal at 100 % close by meets 4 of 5 (reindeer 4, 9, 15, 29), and a close male meets two (grouse 5, 25)
    const string Shapes = "{\"missions\": [{\"id\": 1, \"title\": \"Shapes\", \"dependencies\": [], \"rewards\": [{\"text\": \"10 gm$\"}], \"species\": [1], \"reserves\": [2], \"objectives\": ["
        + "{\"id\": 0, \"title\": \"Harvest a Test Deer\"}, {\"id\": 1, \"title\": \"Harvest a male Test Deer\"}, {\"id\": 2, \"title\": \"Harvest a female Test Deer\"}, {\"id\": 3, \"title\": \"Harvest a Test Deer from over 100 meters\"},"
        + " {\"id\": 4, \"title\": \"Harvest a Test Deer at 100% harvest value\"}, {\"id\": 5, \"title\": \"Harvest a male Test Deer from less than 100 meters\"}]}]}";

    [Fact]
    public void TestOneMaleKillAt100PercentFinishesEveryObjectiveItMeets()
    {
        state = New("fa-shapes.db", Shapes, rules: On());
        ActivateAll();
        Launch();
        Hb(Shot(1, distance: 2000));
        Assert.Equal("0,1,4,5", Done());  // not the female, not the far one
    }

    [Fact]
    public void TestAnOrderedObjectiveNeverFinishesWithTheOneBeforeIt()
    {
        const string Then = "{\"missions\": [{\"id\": 1, \"title\": \"Then\", \"dependencies\": [], \"rewards\": [{\"text\": \"10 gm$\"}], \"species\": [1], \"reserves\": [2], \"objectives\": ["
            + "{\"id\": 0, \"title\": \"Harvest a Test Deer\"}, {\"id\": 1, \"title\": \"Then harvest a Test Deer\"}, {\"id\": 2, \"title\": \"Harvest a male Test Deer\"}]}]}";
        state = New("fa-then.db", Then, rules: On());
        ActivateAll();
        Launch();
        Hb(Shot(1));
        Assert.Equal("0,2", Done());  // objective 1 waits for the next kill
        Hb(Shot(2));
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestTheBackfillLeavesAMissionWithoutTheSwitchAlone()
    {
        Hunted("fa-none.db", null);
        Assert.Equal(["finished 0 objectives in 0 accounts, complete 0 missions and pay 0 gm$ and 0 em$; applied"], state.RecheckMissions(backfill: true, apply: true).ToList());
        Assert.Equal("0", Done());
    }

    const string Spotting = "{\"missions\": [{\"id\": 1, \"title\": \"Spotting\", \"dependencies\": [], \"rewards\": [{\"text\": \"10 gm$\"}], \"species\": [1], \"reserves\": [2], \"objectives\": ["
        + "{\"id\": 0, \"title\": \"Harvest a Test Deer\"}, {\"id\": 1, \"title\": \"Spot a Test Deer (male)\"}]}]}";

    static JsonObject SpotCoats(string coats, bool finishAll) => new() { ["1"] = new JsonObject { ["finish_all"] = finishAll }, ["1/1"] = $"spot; species: Test Deer; male; coat: {coats}" };

    [Theory]  // #2600: the operator adds a coat to a spot rule, and only the spot is left open; texture 86 is the Royal coat
    [InlineData(0, true, false, true, true)]
    [InlineData(0, false, false, true, false)]  // the animal only came near
    [InlineData(1, true, false, true, false)]  // a female
    [InlineData(0, true, true, true, false)]  // spotted before the mission was activated
    [InlineData(0, true, false, false, false)]  // a mission without finish_all
    public void TestTheBackfillCountsAStoredSightingAndTheStartNone(int gender, bool spotted, bool early, bool finishAll, bool counts)
    {
        var file = $"fa-spot-{gender}-{spotted}-{early}-{finishAll}.db";
        state = New(file, Spotting, rules: SpotCoats("frost", finishAll));
        Launch();
        var seen = Spot(1, gender: gender, texture: 86);
        if (!spotted)
            seen = seen[..1];  // the animal near, never spotted
        if (early)
            Hb(seen);
        ActivateAll();
        if (!early)
            Hb(seen);
        Hb(Shot(2));
        Assert.Equal("0", Done());

        var later = New(file, Spotting, rules: SpotCoats("frost, royal", finishAll));
        Assert.Equal(0, later.ConfirmMissions());  // the start reads no sightings
        var gm = Gm(later);
        var dry = later.RecheckMissions(backfill: true).ToList();
        var applied = later.RecheckMissions(backfill: true, apply: true).ToList();
        Assert.Equal(dry[..^1], applied[..^1]);
        Assert.Equal(counts ? [$"account {ME}: mission 1 finishes objectives 1 and completes (pays 10 gm$, 0 em$)", "mission 1: 1 objectives in 1 accounts"] : [], dry[..^1]);
        Assert.Equal(counts ? "1" : "", Completed(of: later));
        Assert.Equal(gm + (counts ? 10 : 0), Gm(later));
        Assert.StartsWith("finished 0 objectives", Assert.Single(later.RecheckMissions(backfill: true, apply: true)));
        Assert.Equal(gm + (counts ? 10 : 0), Gm(later));  // paid once
    }

    [Fact]
    public void TestAMissionEntryIsASingleBooleanOfAMissionTheCatalogueHas()
    {
        Assert.Contains("\"1\"", Assert.Throws<InvalidDataException>(() => New("fa-bad1.db", Four, rules: new() { ["1"] = "yes" })).Message);
        Assert.Contains("\"1\"", Assert.Throws<InvalidDataException>(() => New("fa-bad2.db", Four, rules: new() { ["1"] = new JsonObject { ["finish_all"] = 1 } })).Message);
        Assert.Contains("no mission 9", Assert.Throws<InvalidDataException>(() => New("fa-bad3.db", Four, rules: new() { ["9"] = new JsonObject { ["finish_all"] = true } })).Message);
    }
}
