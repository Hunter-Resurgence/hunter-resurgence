using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>An event's daily templates (`event` of a template) are offered only on the days the event runs, to the players who play it, and its daily trophy (`daily_missions.event_trophies`) is given at the Nth day completed while it runs (#1986).</summary>
public class EventDailyTests : StateTestBase
{
    // the event runs from 13:00 of the 14th to 23:00 of the 24th: its whole days are the 15th to the 23rd; the trophy counts by the instant
    static readonly DateTimeOffset Start = new(2031, 3, 14, 13, 0, 0, TimeSpan.Zero), End = new(2031, 3, 24, 23, 0, 0, TimeSpan.Zero);
    static readonly DateOnly D0 = new(2031, 3, 10);

    // easy: 11 spots a male deer, 12 and the event's 15 track a wolf; medium: 13 and the event's 16 harvest a female deer; hard: 14. `easy` lists the easy templates, so a pool can hold the event's alone.
    static Facts FactsOf(string cycle, string easy, string hard = Hard, string extra = "", string root = "") => Facts.Parse($$"""
        {"format": 1,{{root}}
         "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}, {"id": 1, "name": "Alpha Reserve", "species": [1, 56]}],
         "daily_missions": {
          "cycle": {{cycle}},
          "difficulties": [
           {"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100},
           {"id": 2, "title": "Medium", "alias": "MEDIUM", "cooldown": 20, "color": "blue", "reward_id": 131, "reward": 500},
           {"id": 3, "title": "Hard", "alias": "HARD", "cooldown": 10, "color": "red", "reward_id": 132, "reward": 1000}],
          "templates": [{{easy}},
           {"id": 13, "difficulty": 2, "title": "Harvest a female Test Deer", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["Harvest a female Test Deer"]},
           {{hard}}{{extra}},
           {"id": 16, "difficulty": 2, "title": "Event Female Deer", "event": "xmas", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["Harvest a female Test Deer"]}],
          "event_trophies": {"xmas": {"count": 10, "name": "Xmas Daily", "image": "xmas_daily"} } } }
        """);

    const string Global = """
        {"id": 11, "difficulty": 1, "title": "Spot a male Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot a male Test Deer"]},
        {"id": 12, "difficulty": 1, "title": "ID tracks from a Test Wolf", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["ID tracks from a Test Wolf"]},
        """;

    const string EventEasy = """{"id": 15, "difficulty": 1, "title": "Event Wolf Prints", "event": "xmas", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["ID tracks from a Test Wolf"]}""";

    const string Hard = """{"id": 14, "difficulty": 3, "title": "Hunt a Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["ID 2 tracks from a Test Deer", "Then spot a Test Deer"]}""";

    const string EventHard = """{"id": 17, "difficulty": 3, "title": "Event Deer Hunt", "event": "xmas", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["ID 2 tracks from a Test Deer", "Then spot a Test Deer"]}""";

    const string CoatEasy = """{"id": 18, "difficulty": 1, "title": "Event Coat Prints", "event": "xmas", "needs_content": true, "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["ID tracks from a Test Wolf"]}""";

    const string Full = "[1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 3]";

    int individual = 100;

    string db = "";

    State New(Facts facts, DateTimeOffset? end = null, string? file = null)
    {
        db = file ?? Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".db");
        state = new State(db, Py.DumpBytes(CONNECT), BASE, ICON, DailyMissionTests.Application(), LOCALE, TEXTURES, offline: false, facts: facts,
                          seasonal: new("xmas", "XMAS", [], Start, end ?? End));
        At(D0, 43200);
        return state;
    }

    void At(DateOnly date, int second) => state.Clock = () => (date.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0 + second;

    JsonNode Today(long account = ME) => Reply(state.DailyCalendarReply(account)!)["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!;

    JsonNode Spawn(long species, long gender) => O($$"""{"event": 7, "individual": {{++individual}}, "species": {{species}}, "gender": {{gender}}, "weight_grams": 50000, "texture": 0}""");

    JsonNode[] Easy() => [Spawn(1, 0), O($$"""{"event": 11, "individual": {{individual}}, "milliseconds_viewed": 3000, "percentage": 80}"""), Spawn(56, 0), O($$"""{"event": 12, "individual": {{individual}}, "track_type": 2}""")];

    JsonNode[] FemaleKill()
    {
        var events = AccountIsolationTests.Harvest(++individual, 72270);
        events[0]["species"] = 1;
        events[0]["gender"] = 1;
        events[^1]["extended_species"] = 1;
        return events;
    }

    List<JsonNode> Trophies(long account = ME)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT node FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'").Select(r => JsonNode.Parse((string)r[0])!)];
    }

    /// <summary>The day's mission is read and done at `second` of the date; the trophies the account has then.</summary>
    int DoDay(DateOnly date, int second)
    {
        At(date, second);
        Today();
        Hb(Easy());
        return Trophies().Count;
    }

    [Fact]
    public void TestOnEveryWholeDayOfTheEventEveryAccountGetsTheEventsTemplateAndTheDayBeforeAndAfterTheYearRoundOnes()
    {
        New(FactsOf(Full, Global + EventEasy));
        foreach (var (date, i) in Enumerable.Range(0, 21).Select(i => D0.AddDays(i)).Select((d, i) => (d, i)))
        {
            At(date, 43200);
            state.CreateAccount(100 + i, "player" + i);
            state.CreateAccount(200 + i, "quiet" + i);
            state.Store.SetPlaysEvents(200 + i, false);
            var inside = date >= new DateOnly(2031, 3, 15) && date <= new DateOnly(2031, 3, 23);  // the whole days inside the window (13:00 of the 14th to 23:00 of the 24th), never a day it cuts
            foreach (var account in new[] { 100 + i, 200 + i })  // an account that opted out of events gets it too
                Assert.Equal(inside, (long)Today(account)["mission"]!["id"]! == 15);
        }
    }

    [Fact]
    public void TestAnEventTemplateIsNotKeptPastTheEventByAnAccountFrozenOnIt()
    {
        New(FactsOf(Full, EventEasy));  // the event's template is the only easy one
        var march = (int d) => new DateOnly(2031, 3, d);
        At(march(16), 50000);
        Assert.Equal(15, (long)Today()["mission"]!["id"]!);
        Hb(Easy());
        At(march(19), 43200);  // two dates missed: the streak breaks and the account waits, showing the mission of the day
        var frozen = Reply(state.DailyCalendarReply(ME)!);
        Assert.Equal((1, 15), ((int)frozen["is_frozen"]!, (int)(long)TodayOf(frozen)["mission"]!["id"]!));
        At(march(27), 43200);  // the event is over: no easy template is left, so none is shown
        Assert.Null(Today()["mission"]);
    }

    [Fact]
    public void TestAnAccountFrozenOnAYearRoundMissionBeforeTheEventGetsTheEventsOneAfterActivatingOnAnEventDay()
    {
        New(FactsOf(Full, Global + EventEasy));
        Assert.Equal(0, DoDay(new DateOnly(2031, 3, 10), 43200));  // a year-round day done: a streak to break
        At(new DateOnly(2031, 3, 13), 43200);  // two dates missed before the event: the account waits on a year-round mission
        var frozen = Reply(state.DailyCalendarReply(ME)!);
        Assert.Equal((1, true), ((int)frozen["is_frozen"]!, (long)TodayOf(frozen)["mission"]!["id"]! is 11 or 12));
        At(new DateOnly(2031, 3, 17), 43200);  // the event runs now
        Assert.Equal(1, (int)Reply(state.DailyCalendarReply(ME)!)["is_frozen"]!);
        state.DailyActivate(ME);
        Assert.Equal(15, (long)Today()["mission"]!["id"]!);
    }

    static JsonNode TodayOf(JsonNode calendar) => calendar["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!;

    bool[] Completed() => [.. JsonNode.Parse((string)Today()["objectives"]!)!.AsArray().Select(o => o!["objective_data"]!["completed"] is not null)];

    [Fact]
    public void TestTheObjectivesDoneOfAnEventTemplateGoWithItWhenTheEventIsCutShortUnderTheRunningDay()
    {
        var facts = FactsOf("[3]", Global + EventEasy, Hard, "," + EventHard);  // the hard pool: the year-round 14 and the event's 17, one per date in turn
        New(facts);
        var day = Enumerable.Range(15, 8).Select(d => new DateOnly(2031, 3, d)).First(d => d.DayNumber % 2 == 1);
        At(day, 43200);
        Assert.Equal(17, (long)Today()["mission"]!["id"]!);
        Hb(Spawn(1, 0), O($$"""{"event": 12, "individual": {{individual}}, "track_type": 2}"""), O($$"""{"event": 12, "individual": {{individual}}, "track_type": 2}"""));
        Assert.Equal(new[] { true, false }, Completed());
        New(facts, end: new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero), file: db);  // the operator ended the event at the start of this very day
        At(day, 50000);
        Assert.Equal((14L, false), ((long)Today()["mission"]!["id"]!, Completed()[0]));
        Hb(Spawn(1, 0), O($$""" {"event": 12, "individual": {{individual}}, "track_type": 2}"""), O($$""" {"event": 12, "individual": {{individual}}, "track_type": 2}"""), O($$""" {"event": 11, "individual": {{individual}}, "milliseconds_viewed": 3000, "percentage": 80}"""));
        Hb(O($$""" {"event": 11, "individual": {{individual}}, "milliseconds_viewed": 3000, "percentage": 80}"""));
        Assert.Equal([1000.0], MissionBonusTests.Paid(state, ME, "Reward for Daily Mission").Select(p => p.Amount));  // the replacement pays once; the cut event counts nothing
        Assert.Equal(0, EventDays());
    }

    [Fact]
    public void TestAnEventCutOnADayTheAccountFinishedKeepsItsTemplateAndPaysAndCountsNothingMore()
    {
        var facts = FactsOf("[3]", Global + EventEasy, Hard, "," + EventHard);
        New(facts);
        var day = Enumerable.Range(15, 8).Select(d => new DateOnly(2031, 3, d)).First(d => d.DayNumber % 2 == 1);
        At(day, 43200);
        Assert.Equal(17, (long)Today()["mission"]!["id"]!);
        Hb(Spawn(1, 0), O($$""" {"event": 12, "individual": {{individual}}, "track_type": 2}"""), O($$""" {"event": 12, "individual": {{individual}}, "track_type": 2}"""), O($$""" {"event": 11, "individual": {{individual}}, "milliseconds_viewed": 3000, "percentage": 80}"""));
        Assert.Equal([1000.0], MissionBonusTests.Paid(state, ME, "Reward for Daily Mission").Select(p => p.Amount));
        Assert.Equal(1, EventDays());
        New(facts, end: new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero), file: db);
        At(day, 50000);
        Assert.Equal(17, (long)Today()["mission"]!["id"]!);  // the page does not show the finished day as not done
        Hb(Easy());
        Assert.Equal([1000.0], MissionBonusTests.Paid(state, ME, "Reward for Daily Mission").Select(p => p.Amount));
        Assert.Equal(1, EventDays());
    }

    [Fact]
    public void TestADayJudgedAfterTheEventEndedCountsByTheTimeOfItsHarvest()
    {
        New(Facts.Parse("""{"format": 1, "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}, {"id": 1, "name": "Alpha Reserve", "species": [1, 56]}]}"""));  // a server without daily missions stores a hunt
        At(new DateOnly(2031, 3, 23), 43200);
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, location_id, start_ts, first_event) VALUES ($a, 100, ?, 0)", state.Clock());
        Hb(Easy());
        New(FactsOf("[1]", Global + EventEasy), file: db);
        At(new DateOnly(2031, 3, 23), 43200);
        Today();  // the first contact in the running hunt: its harvests wait to be judged
        At(new DateOnly(2031, 3, 25), 5);  // after the event's end
        Today();
        Assert.Equal((1, 1), (MissionBonusTests.Paid(state, ME, "Reward for Daily Mission").Count, EventDays()));
    }

    long EventDays()
    {
        using var con = state.Store.Open(ME);
        return Convert.ToInt64(con.Scalar("SELECT COALESCE(json_extract(body, '$.events.xmas'), 0) FROM daily_missions WHERE account_id = $a"));
    }

    [Fact]
    public void TestAProfileRestoreKeepsTheEventDaysAndGivesTheEarnedTrophyBackAlsoAfterTheEvent()
    {
        New(FactsOf("[1]", Global + EventEasy));
        for (var d = 14; d <= 23; d++)
            DoDay(new DateOnly(2031, 3, d), d == 14 ? 50000 : 43200);
        Assert.Single(Trophies());
        using (var con = state.Store.Open(ME))
            PlayerRows.ClearModel(con);  // a restore or claim
        At(new DateOnly(2031, 3, 26), 43200);  // the event is over
        Today();
        Assert.Equal((1, 10), (Trophies().Count, EventDays()));
        Today();
        Assert.Single(Trophies());
    }

    [Fact]
    public void TestATemplateThatNeedsTheEventsContentIsOfferedOnlyToAnAccountWhoseGameReportedIt()
    {
        New(FactsOf("[1]", CoatEasy));
        At(new DateOnly(2031, 3, 16), 43200);
        Assert.Null(Today()["mission"]);  // no report: no template of the easy pool is left
        var session = state.Store.CreateToken(ME, launch: Store.NewLaunch());
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ME, session, true));
        Assert.Equal(18, (long)Today()["mission"]!["id"]!);
        New(FactsOf("[1]", CoatEasy));
        At(new DateOnly(2031, 3, 16), 43200);
        Assert.Equal(State.SpeciesReport.Taken, state.SetSpeciesContent(ME, state.Store.CreateToken(ME, launch: Store.NewLaunch()), false));
        Assert.Null(Today()["mission"]);  // a game that reported it has none
        New(FactsOf("[1]", CoatEasy));
        At(new DateOnly(2031, 3, 16), 43200);
        state.SetSpeciesContent(ME, state.Store.CreateToken(ME, launch: Store.NewLaunch()), true);
        state.Store.SetPlaysEvents(ME, false);
        Assert.Null(Today()["mission"]);  // a game with the content, a player who does not play events
        New(FactsOf("[1]", CoatEasy));
        At(new DateOnly(2031, 3, 16), 43200);
        state.SetSpeciesContent(ME, state.Store.CreateToken(ME, launch: Store.NewLaunch()), true);
        state.Store.CreateToken(ME, launch: Store.NewLaunch());  // a later start that reports nothing: the content was withdrawn, or it is a second PC without it
        Assert.Null(Today()["mission"]);  // the older report offers nothing that needs the content
        // withdrawal, then a pick, then the next start: the server cannot tell which package is the event's, so the pick made in between stands for its day (docs/deploy.md)
        New(FactsOf("[1]", CoatEasy));
        At(new DateOnly(2031, 3, 16), 43200);
        state.SetSpeciesContent(ME, state.Store.CreateToken(ME, launch: Store.NewLaunch()), true);
        Assert.Equal(18, (long)Today()["mission"]!["id"]!);
        state.Store.CreateToken(ME, launch: Store.NewLaunch());
        Assert.Equal(18, (long)Today()["mission"]!["id"]!);
        At(new DateOnly(2031, 3, 17), 43200);
        Assert.Null(Today()["mission"]);  // from the next pick on, nothing that needs the content
    }

    [Theory]
    [InlineData(16, null)]  // older
    [InlineData(0, null)]  // none reported
    [InlineData(17, 19L)]
    public void ATemplateOfACoatOfALaterPackageIsOfferedOnlyToAGameThatHasIt(int version, long? mission)
    {
        const string coat = """{"id": 19, "difficulty": 1, "title": "Blonde Deer", "event": "xmas", "needs_content": true, "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["Spot a blonde Test Deer"]}""";
        New(FactsOf("[1]", coat, root: """ "content_coats": {"1": {"event": "xmas", "base_texture": "plain.dds", "coats": [6], "min_content_version": {"6": 17}}},"""));
        At(new DateOnly(2031, 3, 16), 43200);
        state.SetSpeciesContent(ME, state.Store.CreateToken(ME, launch: Store.NewLaunch()), true, new(version, ""));
        Assert.Equal(mission, (long?)Today()["mission"]?["id"]);
        state.SetSpeciesContent(ME, state.Store.CreateToken(ME, launch: Store.NewLaunch()), true);  // a later start without the version: the day's mission stays
        Assert.Equal(mission, (long?)Today()["mission"]?["id"]);
    }

    [Fact]
    public void TestTheTrophyIsGivenFromTheThresholdOnWhenTheAccountHasNone()
    {
        New(FactsOf("[1]", Global + EventEasy));
        for (var d = 14; d <= 23; d++)
            DoDay(new DateOnly(2031, 3, d), d == 14 ? 50000 : 43200);
        Assert.Single(Trophies());  // the 10th day
        using (var con = state.Store.Open(ME))
            con.Exec("DELETE FROM trophies WHERE account_id = $a");  // a restore or an operator took it
        Assert.Equal(1, DoDay(new DateOnly(2031, 3, 24), 43200));  // the 11th day gives it again
        Assert.Equal(1, DoDay(new DateOnly(2031, 3, 24), 43200 + 60));
        Assert.Equal(11, MissionBonusTests.Paid(state, ME, "Reward for Daily Mission").Count);  // the second read paid nothing more
    }

    [Fact]
    public void TestTheStreakCycleAndTheDifficultyPayAreTheSameWhileTheEventRuns()
    {
        New(FactsOf(Full, Global + EventEasy));
        var march = (int d) => new DateOnly(2031, 3, d);
        At(march(15), 50000);
        Today();
        var difficulties = new List<long>();
        for (var day = 0; day < 4; day++)
        {
            At(march(15 + day), 50000);
            var today = Today();
            difficulties.Add((long)today["difficulty"]!["id"]!);
            Hb(day == 3 ? FemaleKill() : Easy());
        }
        Assert.Equal(new long[] { 1, 1, 1, 2 }, difficulties);
        Assert.Equal(new[] { 100.0, 100, 100, 500 }, MissionBonusTests.Paid(state, ME, "Reward for Daily Mission").Select(p => p.Amount));
    }

    [Fact]
    public void TestTheTenthDayDoneWhileTheEventRunsGivesTheTrophyOnceAndTheEleventhGivesNothing()
    {
        New(FactsOf("[1]", Global + EventEasy));
        var counts = Enumerable.Range(14, 12).Select(d => DoDay(new DateOnly(2031, 3, d), d == 14 ? 50000 : 43200)).ToList();  // 03-14 to 03-25: the last day is after the event
        Assert.Equal(new[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1 }, counts);
        var trophy = Trophies().Single();
        Assert.Equal(("Xmas Daily", 1), ((string)trophy["name"]!, (int)(long)trophy["id"]!));
        Assert.EndsWith("/content/trophies/xmas_daily.png", (string)trophy["image"]!);
        Assert.Null(trophy["trophy_id"]);
    }

    [Fact]
    public void TestDaysDoneBeforeTheStartOrAfterTheEndDoNotCount()
    {
        New(FactsOf("[1]", Global + EventEasy));
        for (var d = 8; d <= 13; d++)
            Assert.Equal(0, DoDay(new DateOnly(2031, 3, d), 43200));
        Assert.Equal(0, DoDay(new DateOnly(2031, 3, 14), 8 * 3600));  // the start's day, before the start at 13:00
        for (var d = 15; d <= 23; d++)
            DoDay(new DateOnly(2031, 3, d), 43200);  // nine days inside
        Assert.Empty(Trophies());
        Assert.Equal(0, DoDay(new DateOnly(2031, 3, 24), 23 * 3600 + 1800));  // the end's day, after the end at 23:00
        Assert.Equal(0, DoDay(new DateOnly(2031, 3, 25), 43200));
        Assert.Equal(0, DoDay(new DateOnly(2031, 3, 26), 43200));
    }

    [Fact]
    public void TestAnAccountThatOptedOutOfEventsIsCountedAndGetsTheTrophyToo()
    {
        New(FactsOf("[1]", Global + EventEasy));
        state.Store.SetPlaysEvents(ME, false);
        for (var d = 14; d <= 22; d++)
            Assert.Equal(0, DoDay(new DateOnly(2031, 3, d), 50000));
        Assert.Equal(1, DoDay(new DateOnly(2031, 3, 23), 50000));
    }
}
