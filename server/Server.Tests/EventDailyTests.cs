using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>An event's daily templates (`event` of a template) are offered only on the days the event runs, to the players who play it, and its daily trophy (`daily_missions.event_trophies`) is given at the Nth day completed while it runs (#1986).</summary>
public class EventDailyTests : StateTestBase
{
    // the event runs from 13:00 of the 14th to 23:00 of the 24th; the streak's cycle and the shipped pay are the real ones unless `cycle` says otherwise
    static readonly DateTimeOffset Start = new(2031, 3, 14, 13, 0, 0, TimeSpan.Zero), End = new(2031, 3, 24, 23, 0, 0, TimeSpan.Zero);
    static readonly DateOnly D0 = new(2031, 3, 10);

    // easy: 11 spots a male deer, 12 and the event's 15 track a wolf; medium: 13 and the event's 16 harvest a female deer; hard: 14. `easy` lists the easy templates, so a pool can hold the event's alone.
    static Facts FactsOf(string cycle, string easy) => Facts.Parse($$"""
        {"format": 1,
         "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}, {"id": 1, "name": "Alpha Reserve", "species": [1, 56]}],
         "daily_missions": {
          "cycle": {{cycle}},
          "difficulties": [
           {"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100},
           {"id": 2, "title": "Medium", "alias": "MEDIUM", "cooldown": 20, "color": "blue", "reward_id": 131, "reward": 500},
           {"id": 3, "title": "Hard", "alias": "HARD", "cooldown": 10, "color": "red", "reward_id": 132, "reward": 1000}],
          "templates": [{{easy}},
           {"id": 13, "difficulty": 2, "title": "Harvest a female Test Deer", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["Harvest a female Test Deer"]},
           {"id": 14, "difficulty": 3, "title": "Hunt a Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["ID 2 tracks from a Test Deer", "Then spot a Test Deer"]},
           {"id": 16, "difficulty": 2, "title": "Event Female Deer", "event": "xmas", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["Harvest a female Test Deer"]}],
          "event_trophies": {"xmas": {"count": 10, "name": "Xmas Daily", "image": "xmas_daily"} } } }
        """);

    const string Global = """
        {"id": 11, "difficulty": 1, "title": "Spot a male Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot a male Test Deer"]},
        {"id": 12, "difficulty": 1, "title": "ID tracks from a Test Wolf", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["ID tracks from a Test Wolf"]},
        """;

    const string EventEasy = """{"id": 15, "difficulty": 1, "title": "Event Wolf Prints", "event": "xmas", "giver": {"id": 16, "alias": "OTHER_GIVER"}, "objectives": ["ID tracks from a Test Wolf"]}""";

    const string Full = "[1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 3]";

    int individual = 100;

    State New(Facts facts)
    {
        state = new State(Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".db"), Py.DumpBytes(CONNECT), BASE, ICON, DailyMissionTests.Application(), LOCALE, TEXTURES, offline: false, facts: facts,
                          seasonal: new("xmas", "XMAS", [], Start, End));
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
    public void TestAnEventTemplateIsOfferedOnlyOnTheDaysTheEventRunsAndOnlyToThoseWhoPlayIt()
    {
        New(FactsOf(Full, Global + EventEasy));
        var days = Enumerable.Range(0, 21).Select(i => D0.AddDays(i)).ToList();  // 03-10 to 03-30
        var offered = new List<DateOnly>();
        foreach (var (date, i) in days.Select((d, i) => (d, i)))
        {
            At(date, 43200);
            state.CreateAccount(100 + i, "player" + i);
            state.CreateAccount(200 + i, "quiet" + i);
            state.Store.SetPlaysEvents(200 + i, false);
            if ((long)Today(100 + i)["mission"]!["id"]! == 15)
                offered.Add(date);
            Assert.NotEqual(15, (long)Today(200 + i)["mission"]!["id"]!);  // an account that opted out of events never gets one
        }
        Assert.NotEmpty(offered);
        Assert.All(offered, d => Assert.InRange(d, new DateOnly(2031, 3, 14), new DateOnly(2031, 3, 24)));  // from the day the event starts on to the day it ends on, never the day after
        Assert.True(offered.Count >= 3);  // it comes up in turn with the two year-round ones, so at least every third day of the eleven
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

    static JsonNode TodayOf(JsonNode calendar) => calendar["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!;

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
    public void TestAnAccountThatOptedOutOfEventsGetsNoTrophy()
    {
        New(FactsOf("[1]", Global + EventEasy));
        state.Store.SetPlaysEvents(ME, false);
        for (var d = 14; d <= 24; d++)
            Assert.Equal(0, DoDay(new DateOnly(2031, 3, d), 50000));
    }
}
