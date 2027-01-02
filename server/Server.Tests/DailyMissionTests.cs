using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Daily missions on a community server, with made-up templates and dates (`State.Clock`): the rotation, the calendar, the streak, the pay and the statistics.</summary>
public class DailyMissionTests : StateTestBase
{
    // easy: 11 spots a male deer, 12 tracks a wolf; medium: 13 harvests a female deer; hard: 14 two tracks of a deer, then spots a deer
    internal static readonly Facts DailyFacts = Facts.Parse("""
        {"format": 1,
         "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}, {"id": 1, "name": "Alpha Reserve", "species": [1, 56]}],
         "daily_missions": {
          "cycle": [1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 2, 1, 1, 1, 3],
          "difficulties": [
           {"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100},
           {"id": 2, "title": "Medium", "alias": "MEDIUM", "cooldown": 20, "color": "blue", "reward_id": 131, "reward": 500},
           {"id": 3, "title": "Hard", "alias": "HARD", "cooldown": 10, "color": "red", "reward_id": 132, "reward": 1000}],
          "templates": [
           {"id": 11, "difficulty": 1, "title": "Spot a male Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot a male Test Deer"]},
           {"id": 12, "difficulty": 1, "title": "ID tracks from a Test Wolf", "giver": {"id": 16, "alias": "OTHER_GIVER", "image": "sheriff_other_giver.jpg"}, "objectives": ["ID tracks from a Test Wolf"]},
           {"id": 13, "difficulty": 2, "title": "Harvest a female Test Deer", "giver": {"id": 16, "alias": "OTHER_GIVER", "image": "sheriff_other_giver.jpg"}, "objectives": ["Harvest a female Test Deer"]},
           {"id": 14, "difficulty": 3, "title": "Hunt a Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["ID 2 tracks from a Test Deer", "Then spot a Test Deer"]}]}}
        """);

    static readonly DateOnly D0 = new(2031, 3, 10);

    int individual = 100;

    public DailyMissionTests()
    {
        state = New("state.db");
        On(D0);
    }

    State New(string name, bool offline = false, JsonObject? connect = null, Facts? facts = null) =>
        new(Path.Combine(tmp, name), Py.DumpBytes(connect ?? CONNECT), BASE, ICON, Application(), LOCALE, TEXTURES, offline: offline, facts: facts ?? DailyFacts);

    internal static JsonObject Application()
    {
        var app = APP;
        app["reserves"]!.AsArray().Add(O("""{"id": 1, "name": "Alpha Reserve"}"""));
        app["species"]!.AsArray().Add(O("""{"id": 2, "name": "Test Goose", "define": "TEST_GOOSE"}"""));
        // the original's Resume Streak service: a store item of the services category, 200 em$ or 3400 gm$, any number of copies
        app["items"]!.AsArray().Add(O("""
            {"id": 1051, "name": "Test Resume", "cat": 10, "type": 46, "client_type": 46, "price": 200, "silver_price": 3400, "notbuyable": 0, "hidden": 0, "ownMultiple": true, "ownLimit": null,
             "inventory": {"slots": [], "inbackpack": true, "weight": 0, "capacity": 0, "slotUnlock": null}, "fit": {}}
            """));
        return app;
    }

    /// <summary>Set the clock at the second of the UTC day (0 is 00:00:00, 86399 is 23:59:59).</summary>
    void At(DateOnly date, int second, State? s = null) => (s ?? state).Clock = () => (date.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0 + second;

    /// <summary>Set the clock at noon (UTC) of the date.</summary>
    void On(DateOnly date, State? s = null) => (s ?? state).Clock = () => (date.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0 + 43200;

    JsonNode Calendar(long account = ME, State? s = null) => Reply((s ?? state).DailyCalendarReply(account)!);

    static JsonNode TodayOf(JsonNode calendar) => calendar["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!;

    static long MissionOf(JsonNode calendar) => (long)TodayOf(calendar)["mission"]!["id"]!;

    JsonNode Spawn(long species, long gender) => O($$"""{"event": 7, "individual": {{++individual}}, "species": {{species}}, "gender": {{gender}}, "weight_grams": 50000, "texture": 0}""");

    JsonNode SpotOf() => O($$"""{"event": 11, "individual": {{individual}}, "milliseconds_viewed": 3000, "percentage": 80}""");

    int tracks;  // each track lies somewhere else, as in the game: a heartbeat equal to the one before is that one sent again (#2375)
    JsonNode Track() => O($$"""{"event": 12, "individual": {{individual}}, "track_type": 2, "x": {{++tracks}}}""");

    /// <summary>The events that finish today's easy mission, whichever it is: a male deer spotted and a wolf's tracks.</summary>
    JsonNode[] Easy() => [Spawn(1, 0), SpotOf(), Spawn(56, 0), Track()];

    JsonNode[] FemaleKill()
    {
        var events = AccountIsolationTests.Harvest(++individual, 72270);
        events[0]["species"] = 1;
        events[0]["gender"] = 1;
        events[^1]["extended_species"] = 1;
        return events;
    }

    bool[] Completed() => [.. JsonNode.Parse((string)TodayOf(Calendar())["objectives"]!)!.AsArray().Select(o => o!["objective_data"]!["completed"] is not null)];

    static JsonNode? Update(JsonArray updates, int kind) => updates.LastOrDefault(u => (long)u!["update"]! == kind);

    double Gm(long account = ME) => state.Wallet(account)["gm"]!.GetValue<double>();

    long Days(string difficulty, long account = ME) =>
        Reply(state.StatisticsReply(account, Encoding.UTF8.GetBytes($"user_id={account}"))!)["data"]!["daily_missions"]![difficulty] is { } d ? (long)d["days"]! : 0;

    [Fact]
    public void TestWithoutTemplatesOrOnALocalServerThereAreNoDailyMissions()
    {
        var none = new State(Path.Combine(tmp, "none.db"), Py.DumpBytes(CONNECT), BASE, ICON, Application(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse("""{"format": 1}"""));
        Assert.Null(none.DailyCalendarReply(ME));
        Assert.Null(none.DailyActivate(ME));
        Assert.Null(New("local.db", offline: true).DailyCalendarReply(ME));
    }

    [Fact]
    public void TestANewAccountsStreakIsActiveFromItsFirstReadAndHoldsTodaysMissionAmongSevenDays()
    {
        var calendar = Calendar();
        Eq("[0, 0, false]", T(calendar["is_frozen"], calendar["broken_streak_info"]!["streak_larger"], calendar["broken_streak_info"]!["has_broken_streak"]));
        Assert.Equal((D0.DayNumber - new DateOnly(1970, 1, 1).DayNumber + 1) * 86400L - 1, (long)calendar["mission_end"]!);
        var days = calendar["calendar"]!.AsArray();
        Eq("[1, 2, 3, 4, 5, 6, 7]", new JsonArray(days.Select(d => d!["day_number"]!.DeepClone()).ToArray()));
        Eq("""["EASY", "EASY", "EASY", "MEDIUM", "EASY", "EASY", "EASY"]""", new JsonArray(days.Select(d => d!["difficulty"]!["alias"]!.DeepClone()).ToArray()));
        Eq("[100, 100, 100, 500, 100, 100, 100]", new JsonArray(days.Select(d => d!["rewards"]![0]!["amount"]!.DeepClone()).ToArray()));
        Assert.Equal(1, days.Count(d => (bool)d!["today"]!));
        Assert.Equal(1, days.Count(d => d!["mission"] is not null));  // only today's has one
        var today = TodayOf(calendar);
        Eq("""[1, "2031-03-10", "Easy", 30, "green", 130, "SILVER"]""", T(today["day_number"], today["date"], today["difficulty"]!["title"], today["difficulty"]!["mission_cooldown"],
                                                                      today["difficulty"]!["color"], today["rewards"]![0]!["id"], today["rewards"]![0]!["reward_type"]));
        Eq("""[{"text": "100 gm$"}]""", today["rewards_translations"]);
        Assert.Equal(today["objectives"]!.ToString(), today["mission"]!["objectives"]!.ToString());
    }

    [Fact]
    public void TestTheMissionIsTheDatesForEveryoneAndFollowsTheDateInTurn()
    {
        state.CreateAccount(8, "second");
        state.DailyActivate(ME);
        state.DailyActivate(8);
        var first = MissionOf(Calendar());
        Assert.Equal(first, MissionOf(Calendar(8)));
        Assert.Contains(first, new[] { 11L, 12 });
        Hb(Easy());  // a completed day is followed by the next date's mission
        state.HeartbeatReply(8, Events(Easy()));
        On(D0.AddDays(1));
        var second = MissionOf(Calendar());
        Assert.NotEqual(first, second);  // the two easy templates in turn
        Assert.Equal(second, MissionOf(Calendar(8)));
        Hb(Easy());
        On(D0.AddDays(2));
        Assert.Equal(first, MissionOf(Calendar()));
    }

    Facts Named(string title, params string[] objectives) => Facts.Parse($$"""
        {"format": 1,
         "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}, {"id": 1, "name": "Alpha Reserve", "species": [1, 56]}],
         "daily_missions": {
          "cycle": [1],
          "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
          "templates": [{
            "id": 31, "difficulty": 1, "title": {{Py.Dumps(JsonValue.Create(title))}}, "giver": {"id": 15, "alias": "TEST_GIVER"},
            "objectives": [{{string.Join(", ", objectives.Select(o => Py.Dumps(JsonValue.Create(o))))}}]
          }]
        }
        }
        """);

    [Fact]
    public void TestADailyMissionThatNamesAReserveShowsOnlyThatReserve()
    {
        var s = New("daily-named.db", facts: Named("Spot a male Test Deer in Test Reserve", "Spot a male Test Deer in Test Reserve"));
        On(D0, s);
        Assert.Equal("Test Reserve", (string)TodayOf(Calendar(s: s))["mission"]!["reserves"]!);
        Assert.Equal("Test Reserve", (string)s.WebDaily(ME)!["missions"]![0]!["reserve"]!);
    }

    [Fact]
    public void TestADailyMissionThatNamesAReserveTheFactsFileLacksShowsItsCatalogueName()
    {
        var facts = Facts.Parse("""
            {"format": 1,
             "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}],
             "daily_missions": {
              "cycle": [1],
              "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
              "templates": [{
                "id": 32, "difficulty": 1, "title": "Spot a male Test Deer in Alpha Reserve", "giver": {"id": 15, "alias": "TEST_GIVER"},
                "objectives": ["Spot a male Test Deer in Alpha Reserve"]
              }]
             }
            }
            """);
        var s = New("daily-catalogue-reserve.db", facts: facts);
        On(D0, s);
        Assert.Equal("Alpha Reserve", (string)TodayOf(Calendar(s: s))["mission"]!["reserves"]!);
        Assert.Equal("Alpha Reserve", (string)s.WebDaily(ME)!["missions"]![0]!["reserve"]!);
    }

    [Fact]
    public void TestADailyMissionThatNamesNoReserveKeepsItsSpeciesReserves()
    {
        var s = New("daily-unnamed.db", facts: Named("Spot a male Test Deer", "Spot a male Test Deer"));
        On(D0, s);
        Assert.Equal("Alpha Reserve, Test Reserve", (string)TodayOf(Calendar(s: s))["mission"]!["reserves"]!);
        Assert.Equal("Alpha Reserve, Test Reserve", (string)s.WebDaily(ME)!["missions"]![0]!["reserve"]!);
    }

    [Fact]
    public void TestADailyMissionOfTwoObjectivesWithDifferentReservesShowsEachOnceInTheirOrder()
    {
        var s = New("daily-two.db", facts: Named("Hunt a Test Deer",
            "ID tracks from a Test Deer in Test Reserve", "Spot a Test Deer in Alpha Reserve", "Harvest a Test Deer in Test Reserve"));
        On(D0, s);
        Assert.Equal("Test Reserve, Alpha Reserve", (string)TodayOf(Calendar(s: s))["mission"]!["reserves"]!);
        Assert.Equal("Test Reserve, Alpha Reserve", (string)s.WebDaily(ME)!["missions"]![0]!["reserve"]!);
    }

    [Fact]
    public async Task TestTheGameAndTheWebsiteShowTheSameReserveOfANamedDailyMission()
    {
        var s = New("daily-named-web.db", facts: Named("ID tracks from a Test Deer in Test Reserve", "ID tracks from a Test Deer in Test Reserve"));
        On(D0, s);
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, s, tmp), tmp);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={s.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var page = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/missions/daily", [cookie])).Body)!;
        var game = JsonNode.Parse((await server.SendAsync("POST", "api.test", Replay.DAILY_CALENDAR, [("Content-Type", "application/x-www-form-urlencoded")],
            Encoding.ASCII.GetBytes("oauth_access_token=" + s.Store.CreateToken(ME)))).Body)!;
        var gameReserve = (string)game["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!["mission"]!["reserves"]!;
        Assert.Equal(("Test Reserve", "Test Reserve"), ((string)page["missions"]![0]!["reserve"]!, gameReserve));
    }

    [Fact]
    public void TestTheMissionIsDescribedAsThePageReadsIt()
    {
        var first = TodayOf(Calendar());  // a frozen account keeps the date it was made on
        state.CreateAccount(8, "second");
        On(D0.AddDays(1));
        var second = TodayOf(Calendar(8));
        var (spot, tracks) = (long)first["mission"]!["id"]! == 11 ? (first, second) : (second, first);
        var mission = spot["mission"]!;
        Eq("""[11, "Spot a male Test Deer", 0, "MULE_DEER", "Alpha Reserve, Test Reserve", "MULE_DEER"]""",
           T(mission["id"], mission["title"], mission["gender"], mission["species"], mission["reserves"], spot["species"]));
        Eq("""{"id": 15, "name": "Test Giver", "alias": "TEST_GIVER", "description": "Test Giver", "image": "test_giver.jpg"}""", spot["character"]);
        Eq("""[{"objective_data": {"id": 1, "title": "Spot a male Test Deer", "update_message": "", "conditions": "a.species() == c.species.MULE_DEER and a.gender() == c.gender.MALE"}, "event_type": "SPOT"}]""",
           JsonNode.Parse((string)spot["objectives"]!));
        var clue = JsonNode.Parse((string)tracks["objectives"]!)![0]!;
        Eq("""["CLUE", "a.species() == c.species.WOLF and e.trackType() == c.clue.FOOTSTEPS"]""", T(clue["event_type"], clue["objective_data"]!["conditions"]));
    }

    [Fact]
    public void TestActivatingStartsTheFirstDayAndAnActiveStreakIsKept()
    {
        Assert.True(state.DailyActivate(ME));
        Assert.Equal(0, (long)Calendar()["is_frozen"]!);
        Hb(Easy());
        Assert.Equal(1, Days("1"));
        On(D0.AddDays(1));
        Assert.Equal(2, (long)TodayOf(Calendar())["day_number"]!);
        state.DailyActivate(ME);  // not frozen: nothing starts again
        Assert.Equal(2, (long)TodayOf(Calendar())["day_number"]!);
    }

    [Fact]
    public void TestANewAccountsFirstHuntCompletesTheDayWithoutActivatingAnything()
    {
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, location_id, start_ts, first_event) VALUES ($a, 100, ?, 0)", state.Clock());  // the launch: the hunt is open at the first event
        var before = Gm();
        var updates = Hb(Easy());  // the first thing the account does
        Assert.Equal(before + 100, Gm());
        Assert.Equal(1, Days("1"));
        Assert.NotNull(Update(updates, 17));
        Assert.Equal(0, (long)Calendar()["is_frozen"]!);
        Assert.True((bool)state.WebDaily(ME)!["missions"]![0]!["done"]!);
    }

    // the events of a hunt that a server without daily missions stored, then the server restarted with them: the account starts by itself in the running hunt
    JsonNode HuntBeforeTheStart(string db, DateOnly day, bool ended = false, Facts? facts = null, JsonNode[]? events = null, int silent = 0, bool ready = false)
    {
        var old = New(db, facts: Facts.Parse("""{"format": 1, "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}, {"id": 1, "name": "Alpha Reserve", "species": [1, 56]}]}"""));
        On(day, old);
        using (var con = old.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, location_id, start_ts, first_event) VALUES ($a, 100, ?, 0)", old.Clock());  // the launch
        old.HeartbeatReply(ME, Events(events ?? Easy()));
        if (ended)
        {
            using var con = old.Store.Open(ME);
            con.Exec("UPDATE expeditions SET end_ts = start_ts + 1 WHERE account_id = $a");
        }
        state = New(db, facts: facts);
        if (silent > 0)
            At(D0, 43200 + silent);  // the hunt's heartbeats stopped that long before the account's first contact
        else
            On(D0);
        if (ready)
            state.MarkReady();  // the server just started (#2114)
        return Calendar();
    }

    // an easy mission that counts: two tracks of a deer
    static readonly Facts TwoTracks = Facts.Parse("""
        {"format": 1,
         "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}, {"id": 1, "name": "Alpha Reserve", "species": [1, 56]}],
         "daily_missions": {
          "cycle": [1],
          "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
          "templates": [{"id": 21, "difficulty": 1, "title": "ID 2 tracks from a Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["ID 2 tracks from a Test Deer"]}]}}
        """);

    JsonNode[] DeerTrack() => [Spawn(1, 0), Track()];

    void Launch()
    {
        using var con = state.Store.Open(ME);
        con.Exec("INSERT INTO expeditions (account_id, location_id, start_ts, first_event) VALUES ($a, 100, ?, (SELECT COALESCE(MAX(id), 0) FROM events WHERE account_id = $a))", state.Clock());
    }

    [Fact]
    public void TestAClueCountOfTheStartDayCountsFromTheFirstContactNotFromAHuntThatEndedBefore()
    {
        HuntBeforeTheStart("d.db", D0, ended: true, facts: TwoTracks, events: DeerTrack());  // one clue, in a hunt that was over before the first contact
        Launch();
        Hb(DeerTrack());
        Assert.Equal(0, Days("1"));
        Hb(DeerTrack());
        Assert.Equal(1, Days("1"));
    }

    [Fact]
    public void TestAnAccountWhoseFirstContactIsAClueCountsThatClue()
    {
        state = New("e.db", facts: TwoTracks);  // no read, no launch: the first thing the account does is a clue
        On(D0);
        Hb(DeerTrack());
        Assert.Equal(0, Days("1"));
        Hb(DeerTrack());
        Assert.Equal(1, Days("1"));
    }

    [Fact]
    public void TestAHuntWhoseHeartbeatsStoppedIsNotRunningAndItsEventsDoNotCountWhenTheAccountStarts()
    {
        HuntBeforeTheStart("f.db", D0, silent: 300);  // a crashed hunt keeps no end: 300 s of silence is over HEARTBEAT_TIMEOUT
        Hb(SpotOf());
        Assert.Equal(0, Days("1"));
    }

    [Fact]
    public void TestAHuntSilentOverTheServersDowntimeIsStillRunningWhenTheAccountStartsRightAfterTheStart()
    {
        HuntBeforeTheStart("k.db", D0, silent: 300, ready: true);  // 300 s of silence, but the server was down for it
        var before = Gm();
        Assert.Equal(0, Days("1"));
        Assert.NotNull(Update(Hb(SpotOf()), 17));  // the hunt's events of today count at the next event, as in a running hunt
        Assert.Equal((1, before + 100), (Days("1"), Gm()));
    }

    [Fact]
    public void TestAnAccountThatStartsByItselfInARunningHuntCountsTheHuntsEventsOfTodayAtItsNextEvent()
    {
        HuntBeforeTheStart("a.db", D0);
        var before = Gm();
        Assert.Equal(0, Days("1"));  // the read only started the streak
        var updates = Hb(SpotOf());
        Assert.NotNull(Update(updates, 17));
        Assert.Equal((1, before + 100), (Days("1"), Gm()));
        Hb();  // answered: the next spot is a second one, not this heartbeat sent again
        Hb(SpotOf());
        Assert.Equal((1, before + 100), (Days("1"), Gm()));  // once
    }

    [Fact]
    public void TestTheEventsOfAHuntThatEndedOrOfAnEarlierDayAreNotCountedWhenTheAccountStarts()
    {
        HuntBeforeTheStart("b.db", D0, ended: true);  // the hunt is over: only what comes after the start counts
        Hb(SpotOf());
        Assert.Equal(0, Days("1"));
        HuntBeforeTheStart("c.db", D0.AddDays(-1));  // a hunt still open, whose events are of yesterday
        Hb(SpotOf());
        Assert.Equal(0, Days("1"));
    }

    [Fact]
    public void TestAHuntWaitingToBeJudgedAfterAFirstPageReadIsJudgedWhenTheGameEndsItAndOnlyOnce()
    {
        HuntBeforeTheStart("g.db", D0);  // the page read started the streak in the running hunt, which has earned the day already
        var before = Gm();
        Assert.Equal(0, Days("1"));
        state.Disconnect(ME, "{}"u8.ToArray());
        Assert.Equal((1, before + 100), (Days("1"), Gm()));
        Assert.NotNull(Update(Hb(), 17));  // the game is told at its next heartbeat
        state.Disconnect(ME, "{}"u8.ToArray());
        Calendar();
        Assert.Equal((1, before + 100), (Days("1"), Gm()));
    }

    [Fact]
    public void TestAHuntWhoseHeartbeatsStopFollowsTheSameRuleAtItsLastHeartbeat()
    {
        HuntBeforeTheStart("i.db", D0);
        var before = Gm();
        state.CloseStaleHunts();  // still running: nothing is judged
        Assert.Equal((0, before), (Days("1"), Gm()));
        At(D0, 43200 + 300);
        state.CloseStaleHunts();
        state.CloseStaleHunts();
        Assert.Equal((1, before + 100), (Days("1"), Gm()));
    }

    [Fact]
    public void TestAHuntsEndStartsNoStreakForAnAccountWithoutADailyRow()
    {
        long Rows() { using var con = state.Store.Open(ME); return (long)con.Scalar("SELECT COUNT(*) FROM daily_missions WHERE account_id = $a")!; }
        Assert.Equal(0, Rows());
        Launch();
        state.Disconnect(ME, "{}"u8.ToArray());  // the game ends the hunt
        Assert.Equal(0, Rows());
        Launch();
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE expeditions SET last_seen = start_ts WHERE account_id = $a AND end_ts IS NULL");
        At(D0, 43200 + 300);
        state.CloseStaleHunts();  // the timer ends the next one at its last heartbeat
        Assert.Equal(0, Rows());
    }

    [Fact]
    public void TestTheDateChangingWhileARunningHuntWaitsToBeJudgedCreditsTheDayItEarned()
    {
        HuntBeforeTheStart("h.db", D0);
        var before = Gm();
        At(D0.AddDays(1), 5);  // no event and no end: the first thing after midnight is a page read
        var calendar = Calendar();
        Assert.Equal((1, before + 100), (Days("1"), Gm()));
        Eq("[0, 2]", T(calendar["is_frozen"], TodayOf(calendar)["day_number"]));  // the streak went on at its second day
        Calendar();
        Assert.Equal((1, before + 100), (Days("1"), Gm()));
    }

    [Fact]
    public void TestTheDateChangingUnderAWaitingHuntDoesNotGiveTheOldDayTheEventsOfTheNewOne()
    {
        HuntBeforeTheStart("j.db", D0, events: [Spawn(1, 0)]);  // nothing of the day's mission yet
        var before = Gm();
        At(D0.AddDays(1), 5);
        Hb(Easy());
        Assert.Equal((1, before + 100), (Days("1"), Gm()));  // the new day's, not both
    }

    [Theory]
    [InlineData(true, 200, "mission_bonus")]  // the harvest was made inside the period, which is over when the day is judged
    [InlineData(false, 100, null)]  // the period starts after the harvest and runs when the day is judged
    public void TestADayJudgedAfterTheFactIsPaidByTheTimeOfItsHarvestNotOfTheJudging(bool harvestInside, long gm, string? bonus)
    {
        HuntBeforeTheStart("k.db", D0);  // the harvest at noon of D0, found at the first contact; the day is judged at the date change
        var noon = state.Clock();
        state.SetMissionBonuses(harvestInside ? [new(2, noon - 60, noon + 3600)] : [new(2, noon + 7200, noon + 3 * 86400)]);
        var before = Gm();
        At(D0.AddDays(1), 5);
        Calendar();
        Assert.Equal(before + gm, Gm());
        Assert.Equal([((double)gm, (double?)100, bonus)], MissionBonusTests.Paid(state, ME, "Reward for Daily Mission"));
    }

    [Fact]
    public void TestAPastDayAndADoneDayShowTheCatalogueAmountAndOnlyTodayAndLaterShowTheBonus()
    {
        var noon = state.Clock();
        state.SetMissionBonuses([new(2, noon - 60, noon + 3 * 86400)]);
        state.DailyActivate(ME);
        Hb(Easy());  // day 1 done under the bonus
        On(D0.AddDays(1));
        var days = Calendar()["calendar"]!.AsArray();
        Eq("[100, 200, 200, 1000, 100, 100, 100]", new JsonArray(days.Select(d => d!["rewards"]![0]!["amount"]!.DeepClone()).ToArray()));  // day 1 is past, day 2 is today, the medium day 4 pays 500 x2; the period ends at noon of D0+3, so the days from the 5th start after it
    }

    [Fact]
    public void TestADailiesOnlyPeriodDoublesADailyAndItsPageButNotAMission()
    {
        var noon = state.Clock();
        state.SetMissionBonuses([new(2, noon - 60, noon + 3 * 86400, DailiesOnly: true)]);
        state.DailyActivate(ME);
        var before = Gm();
        Hb(Easy());
        Assert.Equal(before + 200, Gm());
        var amounts = Calendar()["calendar"]!.AsArray().Select(d => (long)d!["rewards"]![0]!["amount"]!).ToArray();
        Assert.Equal([100, 200, 200, 1000], amounts[..4]);  // day 1 is done (paid 200, shown as catalogued), the days to come show the doubled amount
        Assert.Equal(1, state.MissionAt(noon).Multiplier);
    }

    [Fact]
    public void TestADayToComeShowsTheBonusOfItsOwnDateNotTheOneRunningNow()
    {
        var noon = state.Clock();  // the period covers D0 and D0+1 and ends at the start of D0+2 (D0 + 2 days, 00:00)
        state.SetMissionBonuses([new(2, noon - 60, noon + 43200 + 86400)]);
        var amounts = Calendar()["calendar"]!.AsArray().Select(d => (long)d!["rewards"]![0]!["amount"]!).ToArray();
        Assert.Equal([200, 200, 100, 500, 100, 100, 100], amounts);  // days 1 and 2 are covered; day 3 starts when the period is over, though the bonus runs now
    }

    [Fact]
    public void TestTheDayAfterABreakANewStreakRunsAndCountsTodaysHarvest()
    {
        Hb(Easy());
        On(D0.AddDays(3));  // two dates missed: broken
        Hb(Easy());  // the first contact after the break is the hunt itself: it counts for the new streak's first day
        Assert.Equal(2, Days("1"));
        var calendar = Calendar();
        Eq("[0, false, 0, 1]", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], calendar["broken_streak_info"]!["streak_larger"], TodayOf(calendar)["day_number"]));
        Assert.Equal([true], Completed());
        Eq("""[1, "2031-03-26"]""", Kept());
    }


    [Fact]
    public void TestAnAccountFrozenBeforeTheUpdateStartsByItselfAndItsBrokenStreakCanBeResumed()
    {
        void Row(long account, string body)
        {
            using var con = state.Store.Open(account);
            con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, ?1) ON CONFLICT (account_id) DO UPDATE SET body = ?1", body);
        }
        state.CreateAccount(8, "second");
        Row(ME, """{"frozen": true, "day": 0, "date": "2031-02-01", "done": false, "objectives": [], "has_broken": false, "larger": 0, "days": {"1": 3}}""");
        Row(8, """{"frozen": true, "day": 0, "date": "2031-02-01", "done": false, "objectives": [], "has_broken": true, "larger": 12, "days": {"1": 3}, "mission": 13}""");
        foreach (var account in new long[] { ME, 8 })
        {
            var started = Calendar(account);
            Eq("""[0, "2031-03-10", 1]""", T(started["is_frozen"], TodayOf(started)["date"], TodayOf(started)["day_number"]));
        }
        Assert.Equal(MissionOf(Calendar()), MissionOf(Calendar(8)));  // today's mission, not the one of the day it froze on
        Assert.Null(Kept());
        Eq("""[12, "2031-03-23"]""", Kept(8));  // the 14 dates start at this first contact, however long it was frozen
        state.HeartbeatReply(8, Events(Easy()));
        Assert.Equal(4, Days("1", 8));  // the days counted before stay
        Assert.True(state.GrantItems(8, 1051, 1));
        Assert.True(state.DailyResume(8));
        Assert.Equal(13, (long)TodayOf(Calendar(8))["day_number"]!);  // 12 days and today's
    }


    [Fact]
    public void TestCompletingTheDayPaysTellsTheGameAndCountsTheDay()
    {
        state.DailyActivate(ME);
        var before = Gm();
        var updates = Hb(Easy());
        var paid = Update(updates, 15)!;
        Assert.Equal("gm", (string)paid["type"]!);
        Eq(state.Wallet(ME)["gm"], paid["amount"]);
        Assert.Equal(before + 100, Gm());
        var row = state.WalletPage(ME, "gm", 0).Single(r => (string)r!["summary"]! == "Reward for Daily Mission")!;
        Eq("""["Credit", 100.0, ""]""", T(row["type"]!["name"], row["amount"], row["mission"]));
        var done = Update(updates, 17)!;
        Assert.Single(updates, u => (long)u!["update"]! == 17);
        Assert.Equal(1, (long)done["difficulty_id"]!);
        Assert.Equal(MissionOf(Calendar()), (long)done["mission_id"]!);
        Assert.Equal(1, Days("1"));
        var objectives = JsonNode.Parse((string)TodayOf(Calendar())["objectives"]!)!;
        Assert.All(objectives.AsArray(), o => Assert.True((bool)o!["objective_data"]!["completed"]!));
        Hb(Easy());  // the day is done: no second payment
        Assert.Equal(before + 100, Gm());
        Assert.Equal(1, Days("1"));
        Assert.Equal(1, (long)TodayOf(Calendar())["day_number"]!);  // the entry stays until the day ends
    }

    [Theory]
    [InlineData(true, 200, "200 gm$ (×2)", "mission_bonus")]
    [InlineData(false, 100, "100 gm$", null)]
    public void TestADailyMissionPaysAndShowsTimesTheMissionBonusOnlyWhileItRuns(bool running, long gm, string text, string? bonus)
    {
        var noon = state.Clock();
        state.SetMissionBonuses(running ? [new(2, noon - 60, noon + 3600)] : [new(2, noon - 7200, noon - 3600)]);
        var today = TodayOf(Calendar());
        Assert.Equal((gm, text), ((long)today["rewards"]![0]!["amount"]!, (string)today["rewards_translations"]![0]!["text"]!));
        Assert.Equal(gm, (long)state.WebDaily(ME)!["days"]![0]!["gms"]!);
        state.DailyActivate(ME);
        var before = Gm();
        Hb(Easy());
        Assert.Equal(before + gm, Gm());
        Assert.Equal([((double)gm, (double?)100, bonus)], MissionBonusTests.Paid(state, ME, "Reward for Daily Mission"));
    }

    [Fact]
    public void TestCompletingTheDayAnnouncesItWithTheMissionToastInTheGamesLanguageAndTheLastObjectiveOnlyDoes()
    {
        var title = (string)TodayOf(Calendar())["mission"]!["title"]!;
        Assert.DoesNotContain(Hb([Spawn(1, 1)]), u => (long)u!["update"]! == 3);
        Assert.DoesNotContain(Hb(), u => (long)u!["update"]! == 3);  // not finished: no toast
        var updates = Hb(Easy());
        var toast = Hb();  // the announcement comes with the heartbeat after the one that finished the day, as the missions' does
        Assert.Equal($"Daily mission {title} completed.", (string)Update(toast, 3)!["text"]!);
        Assert.NotNull(Update(updates, 17));
        Assert.DoesNotContain(Hb(), u => (long)u!["update"]! == 3);  // once
        state.CreateAccount(8, "second");
        state.NoteLanguage(8, "de_DE");
        state.HeartbeatReply(8, Events(Easy()));
        var german = Reply(state.HeartbeatReply(8, Events()))["updates"]!.AsArray();
        Assert.StartsWith("Tägliche Mission ", (string)Update(german, 3)!["text"]!);
        // Czech too: its words can be drawn by the toast font (#1395, #2153)
        state.CreateAccount(9, "third");
        state.NoteLanguage(9, "cs_CZ");
        state.HeartbeatReply(9, Events(Easy()));
        Assert.Equal(MissionTexts.DailyDone("cs", title), (string)Update(Reply(state.HeartbeatReply(9, Events()))["updates"]!.AsArray(), 3)!["text"]!);
    }

    [Fact]
    public void TestAWolfsTracksAreItsFootprintsAndNotItsDroppings()
    {
        if (MissionOf(Calendar()) != 12)
        {
            state = New("wolf.db");  // an account of the next date: the other easy template
            On(D0.AddDays(1));
        }
        Assert.Equal(12, MissionOf(Calendar()));
        state.DailyActivate(ME);
        Hb([Spawn(56, 0), O($$"""{"event": 12, "individual": {{individual}}, "track_type": 1}""")]);  // the wolf's droppings
        Assert.Equal([false], Completed());
        Hb([Spawn(56, 0), Track()]);
        Assert.Equal([true], Completed());
    }

    [Fact]
    public void TestTheStreakMovesThroughTheCycleAndEachDifficultyIsCounted()
    {
        state.DailyActivate(ME);
        for (var day = 0; day < 3; day++)
        {
            On(D0.AddDays(day));
            Hb(Easy());
        }
        On(D0.AddDays(3));
        var calendar = Calendar();
        Eq("""[4, "MEDIUM", 13, 500]""", T(TodayOf(calendar)["day_number"], TodayOf(calendar)["difficulty"]!["alias"], TodayOf(calendar)["mission"]!["id"], TodayOf(calendar)["rewards"]![0]!["amount"]));
        Eq("""[1, "MULE_DEER"]""", T(TodayOf(calendar)["mission"]!["gender"], TodayOf(calendar)["mission"]!["species"]));  // a female mission: the page draws the female picture
        var web = state.WebDaily(ME)!["missions"]!.AsArray();
        Eq("""[1, "MULE_DEER", "other_giver", 0, null, null]""", T(web[3]!["gender"], web[3]!["species"], web[3]!["giver"], web[0]!["gender"], web[0]!["species"], web[0]!["giver"]));  // only today's day has a mission
        Assert.Equal("sheriff_other_giver.jpg", (string)TodayOf(calendar)["character"]!["image"]!);  // the facts file's picture name, not one made from the alias
        var before = Gm();
        Hb(Easy());  // not the medium mission's objective
        Assert.Equal(before, Gm());
        var updates = Hb(FemaleKill());
        Assert.True(Gm() >= before + 500);
        Assert.Equal(2, (long)Update(updates, 17)!["difficulty_id"]!);
        Assert.Equal(13, (long)Update(updates, 17)!["mission_id"]!);
        Eq("[3, 1, 0]", T(Days("1"), Days("2"), Days("3")));
        On(D0.AddDays(4));
        Assert.Equal(5, (long)TodayOf(Calendar())["day_number"]!);
    }

    /// <summary>Put the account on the day of its streak (0 is the first) of the date (D0 unless said), not frozen, done or not.</summary>
    void SetDay(long day, bool done = false, DateOnly? date = null)
    {
        using var con = state.Store.Open(ME);
        con.Begin();
        con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, ?1) ON CONFLICT (account_id) DO UPDATE SET body = ?1",
                 """{"frozen": false, "day": DAY, "date": "DATE", "done": DONE, "objectives": [], "has_broken": false, "larger": 0, "days": {}}"""
                     .Replace("DAY", day.ToString()).Replace("DATE", (date ?? D0).ToString("yyyy-MM-dd")).Replace("DONE", done ? "true" : "false"));
        con.Commit();
    }

    [Fact]
    public void TestTheHardDayFinishesWithItsLastObjectiveInOrder()
    {
        SetDay(15);
        var today = TodayOf(Calendar());
        Eq("""[16, "HARD", 14, 1000]""", T(today["day_number"], today["difficulty"]!["alias"], today["mission"]!["id"], today["rewards"]![0]!["amount"]));
        var before = Gm();
        Hb(Spawn(1, 0), SpotOf());  // ordered: not before the tracks
        Assert.Equal(before, Gm());
        Hb(Track());
        Hb(Track());
        Assert.Equal(before, Gm());  // the second objective, not yet
        Assert.Equal([true, false], Completed());
        var updates = Hb(Spawn(1, 0), SpotOf());
        Assert.Equal(before + 1000, Gm());
        Assert.Equal(3, (long)Update(updates, 17)!["difficulty_id"]!);
        Assert.Equal(1, Days("3"));
    }

    [Fact]
    public void TestTheSequenceOfTheDaysMissionCountsOnlyTheHarvestsSinceTheDayBeganEvenWhenTheEarlierOneIsWithinTheTime()
    {
        state = New("sequence.db", facts: Facts.Parse("""
            {"format": 1,
             "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}],
             "daily_missions": {
              "cycle": [1],
              "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
              "templates": [{"id": 21, "difficulty": 1, "title": "Harvest two Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Harvest two Test Deer within 5 minutes"]}]}}
            """));
        var begun = (D0.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0;
        double at = begun + 60;
        state.Clock = () => at;
        SetDay(0);
        at = begun - 60;
        Hb(FemaleKill());  // a minute before the day began, in the same hunt
        at = begun + 60;
        Hb(FemaleKill());  // two minutes after the first: within the time, but the first is not of today
        Assert.Equal([false], Completed());
        at = begun + 120;
        Hb(FemaleKill());
        Assert.Equal([true], Completed());
    }

    [Fact]
    public void TestTheClueCountOfTheDaysMissionAddsUpOnlyTheCluesFoundSinceTheDayBegan()
    {
        SetDay(15);  // the hard mission: two tracks of a deer, then a spot
        On(D0.AddDays(-1));
        Hb(Spawn(1, 0), Track(), Track());  // the evening before, in the same hunt
        On(D0);
        Hb(Track());
        Assert.Equal([false, false], Completed());  // one of today's
        Hb(Track());
        Assert.Equal([true, false], Completed());
    }

    [Fact]
    public void TestEachCompletedCycleAddsATenthToTheRewardsUpToDouble()
    {
        SetDay(31);  // the 32nd day: the 16th of the second cycle, hard, 10 % more; its block is days 29 to 35
        var calendar = Calendar();
        Eq("""["EASY", "EASY", "EASY", "HARD", "EASY", "EASY", "EASY"]""", new JsonArray(calendar["calendar"]!.AsArray().Select(d => d!["difficulty"]!["alias"]!.DeepClone()).ToArray()));
        Eq("[110, 110, 110, 1100, 120, 120, 120]", new JsonArray(calendar["calendar"]!.AsArray().Select(d => d!["rewards"]![0]!["amount"]!.DeepClone()).ToArray()));
        Eq("[29, 30, 31, 32, 33, 34, 35]", new JsonArray(calendar["calendar"]!.AsArray().Select(d => d!["day_number"]!.DeepClone()).ToArray()));
        Assert.Equal(32, (long)TodayOf(calendar)["day_number"]!);
        SetDay(16 * 12);  // 12 cycles done: the bonus stops at 10
        Eq("[200, 200, 2000, 200, 200, 200, 1000]", new JsonArray(Calendar()["calendar"]!.AsArray().Select(d => d!["rewards"]![0]!["amount"]!.DeepClone()).ToArray()));
    }

    /// <summary>The broken streak the account can still resume, `[length, last date]`; null without one.</summary>
    JsonNode? Kept(long account = ME)
    {
        using var con = state.Store.Open(account);
        var kept = JsonNode.Parse((string)con.Scalar("SELECT body FROM daily_missions WHERE account_id = $a")!)!["resume"];
        return kept is null ? null : new JsonArray(kept["larger"]!.DeepClone(), kept["until"]!.DeepClone());
    }

    static string Numbers(JsonNode calendar) => string.Join(", ", calendar["calendar"]!.AsArray().Select(d => (long)d!["day_number"]!));

    [Fact]
    public void TestTheCalendarNumbersTheDaysByTheStreakAndANewStreakStartsAtDayOne()
    {
        SetDay(8);  // the 9th day of the streak: its block is the days 8 to 14, today the second of them
        var calendar = Calendar();
        Assert.Equal("8, 9, 10, 11, 12, 13, 14", Numbers(calendar));
        Eq("""[9, "EASY"]""", T(TodayOf(calendar)["day_number"], TodayOf(calendar)["difficulty"]!["alias"]));
        Assert.Equal([false, true, false, false, false, false, false], calendar["calendar"]!.AsArray().Select(d => (bool)d!["today"]!));
        Eq("""["MEDIUM", "EASY", "EASY", "EASY", "MEDIUM", "EASY", "EASY"]""", new JsonArray(calendar["calendar"]!.AsArray().Select(d => d!["difficulty"]!["alias"]!.DeepClone()).ToArray()));
        On(D0.AddDays(3));  // the 9th day was left undone and the 10th and 11th missed: the streak of 8 broke
        calendar = Calendar();
        Assert.Equal("1, 2, 3, 4, 5, 6, 7", Numbers(calendar));
        Assert.Equal(1, (long)TodayOf(calendar)["day_number"]!);
        Eq("""[8, "2031-03-26"]""", Kept());
    }


    [Fact]
    public void TestTheDayAfterTheSeventhIsTheEighthOfTheSameStreakAndTheWebsiteReadsTheSameNumbers()
    {
        state.DailyActivate(ME);
        for (var day = 0; day < 8; day++)
        {
            On(D0.AddDays(day));
            Hb(Easy());
            Hb(FemaleKill());  // the medium day's mission, whichever the day is
        }
        On(D0.AddDays(8));  // the 9th day: the days 8 to 14 with the 9th, tomorrow the 10th
        Assert.Equal("8, 9, 10, 11, 12, 13, 14", Numbers(Calendar()));
        Assert.Equal(9, (long)TodayOf(Calendar())["day_number"]!);
        var web = state.WebDaily(ME)!;
        Eq("[9, [8, 9, 10, 11, 12, 13, 14]]", T(web["today"], new JsonArray(web["days"]!.AsArray().Select(d => d!["number"]!.DeepClone()).ToArray())));
        var missions = web["missions"]!.AsArray();
        Assert.Equal([false, true, false, false, false, false, false], missions.Select(m => (string)m!["title"]! != ""));  // today's mission is the 2nd entry, found by the number and not by "number - 1"
    }

    /// <summary>Do the day's mission on the date D0 plus the offset, whichever it is (an easy or the medium one).</summary>
    void Finish(int offset)
    {
        On(D0.AddDays(offset));
        Hb(Easy());
        Hb(FemaleKill());
    }

    static string Flags(JsonNode calendar) => string.Join(", ", calendar["calendar"]!.AsArray().Select(d => (bool)d!["protected"]! ? "P" : "-"));

    [Fact]
    public void TestOneMissedDayKeepsTheStreakAndIsProtectedUnpaidAndNotCounted()
    {
        state.DailyActivate(ME);
        Finish(0);
        Finish(1);
        On(D0.AddDays(3));  // nobody read the third day's date: one date missed after a day that was done
        var calendar = Calendar();
        Eq("""[0, false, 4, "MEDIUM", 500]""", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], TodayOf(calendar)["day_number"], TodayOf(calendar)["difficulty"]!["alias"],
                                                 TodayOf(calendar)["rewards"]![0]!["amount"]));  // the next day of the streak, its reward and cycle as if the gap was not there
        Assert.Equal(13, MissionOf(calendar));
        Assert.Equal("-, -, P, -, -, -, -", Flags(calendar));  // the third day went by, protected
        Eq("""[2, 233.0]""", T(Days("1"), Gm()));  // the protected day pays nothing and is not counted: two easy days, 100 gm$ each
        Assert.Equal(2, state.WalletPage(ME, "gm", 0).Count(r => (string)r!["summary"]! == "Reward for Daily Mission"));
        Hb(FemaleKill());
        Eq("""[733.0, 2, 1]""", T(Gm(), Days("1"), Days("2")));
        Finish(4);
        Assert.Equal(5, (long)TodayOf(Calendar())["day_number"]!);
        Assert.Equal("-, -, P, -, -, -, -", Flags(Calendar()));  // still shown in its block
    }

    [Fact]
    public void TestADayLeftUndoneIsTheSameMissAsADateNobodyRead()
    {
        state.DailyActivate(ME);
        Finish(0);
        On(D0.AddDays(1));
        Assert.Equal(0, (long)Calendar()["is_frozen"]!);  // read, and left undone
        On(D0.AddDays(2));
        var calendar = Calendar();
        Eq("[0, false, 3]", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], TodayOf(calendar)["day_number"]));
        Assert.Equal("-, P, -, -, -, -, -", Flags(calendar));
        Eq("[1, 133.0]", T(Days("1"), Gm()));
    }

    [Fact]
    public void TestASecondMissWithinFourteenDaysOfTheProtectedDayBreaksTheStreak()
    {
        state.DailyActivate(ME);
        Finish(0);
        for (var day = 2; day <= 13; day++)  // the second day was missed: protected; the 3rd to the 14th done
            Finish(day);
        On(D0.AddDays(15));  // the 15th date was missed: 13 days after the protected one
        Assert.Equal(1, (long)TodayOf(Calendar())["day_number"]!);
        Eq("""[14, "2031-04-07"]""", Kept());
    }

    [Fact]
    public void TestAMissFourteenDaysAfterTheProtectedDayIsProtectedAgain()
    {
        state.DailyActivate(ME);
        Finish(0);
        for (var day = 2; day <= 14; day++)  // the second day was missed: protected; the 3rd to the 15th done
            Finish(day);
        On(D0.AddDays(16));  // the 16th date was missed: 14 days after the protected one
        var calendar = Calendar();
        Eq("[0, false, 17]", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], TodayOf(calendar)["day_number"]));
        Assert.Equal("-, P, -, -, -, -, -", Flags(calendar));  // days 15 to 21 of the streak, the protected 16th is the second
        Assert.Equal("15, 16, 17, 18, 19, 20, 21", Numbers(calendar));
    }

    [Fact]
    public void TestTwoMissedDatesInARowBreakTheStreakWhateverTheirShape()
    {
        state.CreateAccount(8, "second");
        state.DailyActivate(ME);
        state.DailyActivate(8);
        Hb(Easy());
        state.HeartbeatReply(8, Events(Easy()));
        On(D0.AddDays(1));
        Hb(Easy());  // the second day done by one; the other leaves it undone
        Assert.Equal(0, (long)Calendar(8)["is_frozen"]!);
        On(D0.AddDays(3));  // one: the 3rd date was missed; the other: its 2nd was undone and the 3rd missed
        var (one, other) = (Calendar(), Calendar(8));
        Assert.Equal((4L, 1L), ((long)TodayOf(one)["day_number"]!, (long)TodayOf(other)["day_number"]!));  // a single miss against two
        Assert.Null(Kept());
        Eq("""[1, "2031-03-26"]""", Kept(8));
        On(D0.AddDays(5));
        Assert.Equal(1, (long)TodayOf(Calendar())["day_number"]!);  // the first one then left the 4th undone and missed the 5th: its streak had 3 days, the third protected
        Eq("""[3, "2031-03-28"]""", Kept());
        Assert.Null(state.WebDaily(8)!["protection_from"]);  // the break used no protection
    }

    [Fact]
    public void TestABreakAndAnEmptyNewStreakUseNoProtection()
    {
        On(D0.AddDays(5));  // a new account's streak starts at its first read: nothing to protect yet
        Eq("""[0, "-, -, -, -, -, -, -"]""", T(Calendar()["is_frozen"], Flags(Calendar())));
        Assert.Null(state.WebDaily(ME)!["protection_from"]);
        Finish(5);
        On(D0.AddDays(8));  // two dates missed: broken
        Eq("""[1, "-, -, -, -, -, -, -"]""", T(TodayOf(Calendar())["day_number"], Flags(Calendar())));
        On(D0.AddDays(10));  // the new streak has no day done: nothing to protect, it starts over
        Eq("""[1, "-, -, -, -, -, -, -"]""", T(TodayOf(Calendar())["day_number"], Flags(Calendar())));
        Assert.Null(state.WebDaily(ME)!["protection_from"]);
        Eq("""[1, "2031-03-31"]""", Kept());
    }


    [Fact]
    public void TestTheWebsiteShowsTheProtectedDayAndWhenTheProtectionIsReadyAgain()
    {
        state.DailyActivate(ME);
        Finish(0);
        Assert.Null(state.WebDaily(ME)!["protection_from"]);  // ready
        Finish(2);  // the second date was missed
        var web = state.WebDaily(ME)!;
        Eq("""["2031-03-25", 3]""", T(web["protection_from"], web["today"]));  // 14 days after the protected 11th
        Eq("[false, true, false, false, false, false, false]", new JsonArray(web["days"]!.AsArray().Select(d => d!["protected"]!.DeepClone()).ToArray()));
        On(D0.AddDays(15));
        Assert.Null(state.WebDaily(ME)!["protection_from"]);  // ready again from the 25th
    }

    [Fact]
    public void TestAResumedStreakKeepsTheProtectionRules()
    {
        state.DailyActivate(ME);
        Finish(0);
        Finish(2);  // the second day was missed and protected
        On(D0.AddDays(5));  // the 4th and 5th dates were missed: broken at the streak's 3rd day
        Calendar();
        Eq("""[3, "2031-03-28"]""", Kept());
        Assert.True(state.GrantItems(ME, 1051, 2));
        Assert.True(state.DailyResume(ME));
        Assert.Equal("2031-03-25", (string)state.WebDaily(ME)!["protection_from"]!);  // the protection of the 11th is still spent
        Hb(FemaleKill());
        On(D0.AddDays(7));  // the 6th date was missed, 5 days after the protected one: no second protection
        Calendar();
        Eq("""[4, "2031-03-30"]""", Kept());
        Assert.Equal(1, Cards());
        Assert.True(state.DailyResume(ME));  // the second card: the streak goes on at its 5th day
        Assert.Equal(0, Cards());
    }

    [Fact]
    public void TestARestoreDropsTheProtectionWithTheStreak()
    {
        var result = Restorer.Import(state, TestZip.Own().Write(tmp, "a.zip"), null, tmp);
        var account = result.Account;
        state.DailyActivate(account);
        state.HeartbeatReply(account, Events(Easy()));
        On(D0.AddDays(2));
        state.HeartbeatReply(account, Events(Easy()));  // the second date was missed
        Assert.Equal("-, P, -, -, -, -, -", Flags(Calendar(account)));
        Assert.NotNull(state.WebDaily(account)!["protection_from"]);
        Restorer.Import(state, TestZip.Own().Write(tmp, "b.zip"), account, tmp);  // the streak is made again: no protected day, the protection is ready
        Eq("""[0, "-, -, -, -, -, -, -"]""", T(Calendar(account)["is_frozen"], Flags(Calendar(account))));
        Assert.Null(state.WebDaily(account)!["protection_from"]);
    }

    [Fact]
    public void TestARestoredStreakLengthIsBoundedAndAResumeOnItStillPaysAndRenders()
    {
        foreach (var claimed in new[] { "160", "9999999999", "1e300" })
        {
            var saved = TestZip.Own().Reply("Daily_Mission_get_daily_missions_calendar.json", "/v1/Daily_Mission/get_daily_missions_calendar", $$"""
                {"is_frozen": 1, "broken_streak_info": {"has_broken_streak": true, "streak_larger": {{claimed}}}, "calendar": [{"day_number": 1, "today": true, "date": "2031-02-01"}]}
                """);
            var account = Restorer.Import(state, saved.Write(tmp, $"s{claimed}.zip"), null, tmp).Account;
            Calendar(account);
            var larger = (long)Kept(account)![0]!;
            Assert.Equal(claimed == "160" ? 160 : 3650, larger);  // a sane claim is kept, a crafted one is bounded
            Assert.True(state.GrantItems(account, 1051, 1));
            Assert.True(state.DailyResume(account));
            var calendar = Calendar(account);
            Assert.Equal(larger + 1, (long)TodayOf(calendar)["day_number"]!);
            Assert.InRange((long)TodayOf(calendar)["rewards"]![0]!["amount"]!, 100, 2000);  // at most the double of the base reward
            Assert.Equal(larger + 1, (long)state.WebDaily(account)!["today"]!);  // within the website's int
        }
    }

    [Fact]
    public void TestARestoredBrokenStreakOfNoDaysIsNotOneToResumeAndOnlyLodgeCardsAreCounted()
    {
        var saved = TestZip.Own().Reply("Daily_Mission_get_daily_missions_calendar.json", "/v1/Daily_Mission/get_daily_missions_calendar", """
            {"is_frozen": 1, "broken_streak_info": {"has_broken_streak": true, "streak_larger": 0}, "calendar": [{"day_number": 1, "today": true, "date": "2031-02-01"}]}
            """);
        var account = Restorer.Import(state, saved.Write(tmp, "zero.zip"), null, tmp).Account;
        Assert.True(state.GrantItems(account, 1051, 2));
        var web = state.WebDaily(account)!;
        Eq("[null, 2]", T(web["resume_until"], web["resume"]!["owned"]));  // nothing was broken
        Assert.False(state.DailyResume(account));  // a card is never spent to restart at day 1
        Assert.Equal(2, state.MeReply(account, new JsonObject())!["items"]!["1051"]![0]!.GetValue<long>());
        using (var con = state.Store.Open(account))
            con.Exec("UPDATE items SET slot = 1 WHERE account_id = $a AND item_id = 1051");
        Eq("0", state.WebDaily(account)!["resume"]!["owned"]);  // copies outside the lodge are not usable, so not counted: the page offers BUY
        Assert.Null(state.MeReply(account, new JsonObject())!["items"]!["1051"]);
    }

    [Fact]
    public void TestAReadAcrossMidnightIsOneDays()
    {
        state.DailyActivate(ME);
        var first = (D0.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0 + 86398.5;
        var calls = 0;
        state.Clock = () => calls++ == 0 ? first : first + 3;  // the first reading is before midnight, any later one after it
        var web = state.WebDaily(ME)!;
        Eq("[1, 1]", T(web["today"], web["ends_in"]));  // the first day, with its own second left, not a new day's countdown
        calls = 0;
        Assert.Equal((long)first / 86400 * 86400 + 86399, (long)Reply(state.DailyCalendarReply(ME)!)["mission_end"]!);
    }

    [Fact]
    public void TestOnlyACardInTheLodgeIsUsed()
    {
        BreakAfterThreeDays(1);
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET slot = 1 WHERE account_id = $a AND item_id = 1051");
        Assert.False(state.DailyResume(ME));  // a copy anywhere but the lodge is not used
        Assert.Equal(1, Cards());
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET slot = 0 WHERE account_id = $a AND item_id = 1051");
        Assert.True(state.DailyResume(ME));
        Assert.Equal(0, Cards());
    }

    [Fact]
    public void TestTheGamesUseButtonWorksWhileTheGameIsConnectedToAHunt()
    {
        BreakAfterThreeDays(2);
        state.ConnectReply(ME);  // the in-game page exists only while the game is connected: a hunt is open
        Hb(Easy());  // and its heartbeat keeps it alive; it finishes the new streak's first day
        Eq("""{"success": true}""", Reply(state.ActivateItemReply(ME, "item_id=1051&oauth_access_token=x"u8.ToArray())));
        Assert.Equal(1, Cards());  // exactly one card is used
        Assert.Equal(4, (long)TodayOf(Calendar())["day_number"]!);
    }

    [Fact]
    public void TestASkippedDayBreaksTheStreakAndANewOneStartsOnTheDateItIsNoticed()
    {
        state.CreateAccount(8, "second");
        Hb(Easy());
        On(D0.AddDays(1));
        Hb(Easy());  // day 2 done
        On(D0.AddDays(2));
        Assert.Equal(3, (long)TodayOf(Calendar())["day_number"]!);
        On(D0.AddDays(5));  // the third day was missed
        var calendar = Calendar();
        Eq("""[0, false, 0, 1, "2031-03-15"]""", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], calendar["broken_streak_info"]!["streak_larger"],
                                                    TodayOf(calendar)["day_number"], TodayOf(calendar)["date"]));
        Assert.Equal(MissionOf(Calendar(8)), MissionOf(calendar));  // the date's mission, as for everyone
        Eq("""[2, "2031-03-28"]""", Kept());
        Hb(Easy());
        Assert.Equal(3, Days("1"));
    }


    [Fact]
    public void TestAnEmptyStreakThatLapsesStartsAgainByItselfWithoutBreakingAnything()
    {
        state.DailyActivate(ME);
        On(D0.AddDays(1));  // day 1 was never done
        var calendar = Calendar();
        Eq("""[0, false, 0, 1, "2031-03-11"]""", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], calendar["broken_streak_info"]!["streak_larger"],
                                                  TodayOf(calendar)["day_number"], TodayOf(calendar)["date"]));
    }

    [Fact]
    public void TestATemplateThatNamesNoSpeciesOrKindIsLeftOut()
    {
        var facts = Facts.Parse("""
            {"format": 1, "daily_missions": {
              "cycle": [1],
              "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
              "templates": [
               {"id": 21, "difficulty": 1, "title": "Spot a male Unknown Beast", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot a male Unknown Beast"]},
               {"id": 22, "difficulty": 1, "title": "Wander", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Wander about"]},
               {"id": 23, "difficulty": 1, "title": "Spot a Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot a Test Deer"]}]}}
            """);
        Assert.Equal(23, MissionOf(Calendar(s: New("only.db", facts: facts))));  // the unreadable ones are never the day's
        var none = New("none.db", facts: Facts.Parse("""
            {"format": 1, "daily_missions": {"cycle": [1], "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
              "templates": [{"id": 21, "difficulty": 1, "title": "Spot an Unknown Beast", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Spot an Unknown Beast"]}]}}
            """));
        Assert.Null(none.DailyCalendarReply(ME));
    }

    static readonly JsonObject WebCfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    [Fact]
    public async Task TestTheWebsiteReadsTheOwnersStreak()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, state, tmp), tmp);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/missions/daily", [])).Status);

        async Task<JsonNode> Page() => JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/missions/daily", [cookie])).Body)!;
        var page = await Page();
        Eq("[1, 43200, null]", T(page["today"], page["ends_in"], page["resume_until"]));
        Eq("[[1, 1, 100], [2, 1, 100], [3, 1, 100], [4, 2, 500], [5, 1, 100], [6, 1, 100], [7, 1, 100]]",
           new JsonArray(page["days"]!.AsArray().Select(d => (JsonNode?)new JsonArray((long)d!["number"]!, (long)d["stars"]!, (long)d["gms"]!)).ToArray()));
        var missions = page["missions"]!.AsArray();
        Assert.Equal(7, missions.Count);
        Assert.Equal(1, missions.Count(m => (string)m!["title"]! != ""));  // only today's
        var today = missions[0]!;
        Assert.Equal(1, today["objectives"]!.AsArray().Count);
        Eq("""["Alpha Reserve, Test Reserve", ["100 gm$"], false]""", T(today["reserve"], today["rewards"], today["done"]));
        Assert.Contains((string)today["species"]!, new[] { "MULE_DEER", "WOLF" });
        Assert.Equal(0, (long)today["gender"]!);
        Assert.Contains((string)today["giver"]!, new[] { "test_giver", "other_giver" });
        Assert.All(missions.Skip(1), m => Assert.Null(m!["species"] ?? m["giver"]));  // the other days have no mission to open

        Eq("[false]", today["objectives_done"]);
        Hb(Easy());
        page = await Page();
        Eq("[true]", page["missions"]![0]!["objectives_done"]);
        Assert.True((bool)page["missions"]![0]!["done"]!);
        Assert.Equal(0, missions.Skip(1).Sum(m => m!["objectives_done"]!.AsArray().Count));

        On(D0.AddDays(4));  // the streak broke: a new one runs, and the old one can be resumed
        page = await Page();
        Eq("""["2031-03-27", false]""", T(page["resume_until"], page["missions"]![0]!["done"]));
        Hb(Easy());
        Assert.True((bool)(await Page())["missions"]![0]!["done"]!);
    }

    [Fact]
    public async Task TestWithoutDailyMissionsTheWebsiteGetsNone()
    {
        var none = new State(Path.Combine(tmp, "web-none.db"), Py.DumpBytes(CONNECT), BASE, ICON, Application(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse("""{"format": 1}"""));
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, none, tmp), tmp);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={none.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        Assert.Equal(404, (await server.SendAsync("GET", "web.test", "/account/missions/daily", [cookie])).Status);
        Assert.Equal(404, (await server.SendAsync("POST", "web.test", "/account/missions/daily/activate", [cookie, ("X-Requested-With", "x")])).Status);
    }

    [Fact]
    public void TestTheSchemaOfVersion15GetsTheExpeditionsStartTime()
    {
        var file = Path.Combine(tmp, "v15.db");
        var store = new Store(file);
        using (var con = store.Open())
        {
            con.Exec("ALTER TABLE expeditions DROP COLUMN start_time");
            con.Exec("DROP TABLE claim_lookups");
            con.Exec("DROP TABLE claims");
            con.Exec("PRAGMA user_version = 15");
        }
        using var migrated = new Store(file).Open();
        Assert.Equal(1L, migrated.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'start_time'"));
        Assert.Equal((long)Store.Version, migrated.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void TestTheSchemaOfVersion14GetsTheDailyMissionsTable()
    {
        var file = Path.Combine(tmp, "v14.db");
        var store = new Store(file);
        using (var con = store.Open())
        {
            con.Exec("DROP TABLE daily_missions");
            con.Exec("DROP TABLE claim_lookups");
            con.Exec("DROP TABLE claims");
            con.Exec("PRAGMA user_version = 14");
        }
        using var migrated = new Store(file).Open();
        Assert.Equal(1L, migrated.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'daily_missions'"));
        Assert.Equal((long)Store.Version, migrated.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void TestTheDaysCountedHereAddToTheRestoredBaseAndAwardTheAchievements()
    {
        var connect = CONNECT;
        connect["achievements"] = JsonNode.Parse("""[{"id": 169, "category": 4, "group": 127, "group_title": "Easy", "value": "daily_missions.EASY.days", "triggers": [1, 7, 25]}]""");
        state = New("achievements.db", connect: connect);
        On(D0);
        state.CreateAccount(8, "second");
        using (var con = state.Store.Open(8))
        {
            PlayerRows.SetStatistics(con, O("""{"daily_missions": {"1": {"days": 6}, "3": {"days": 3}}}"""), 0, 0, null, null);
        }
        state.DailyActivate(8);
        state.HeartbeatReply(8, Events(Easy()));
        Eq("""{"1": {"days": 7}, "3": {"days": 3}}""", Reply(state.StatisticsReply(8, "user_id=8"u8.ToArray())!)["data"]!["daily_missions"]);
        using var db = state.Store.Open(8);
        state.UpdateHunterscore(db, 8);
        var row = RestoredReads.AchievementStats(db).AsArray().Single(a => (long)a!["id"]! == 169)!;
        Eq("[169, 7, [\"1\", \"7\"]]", T(row["id"], row["value"], new JsonArray(row["triggers"]!.AsObject().Select(t => (JsonNode?)t.Key).ToArray())));
    }

    [Fact]
    public void TestARestoredBrokenStreakCanBeResumedAndTheNextRestoreReplacesIt()
    {
        var saved = TestZip.Own().Reply("Daily_Mission_get_daily_missions_calendar.json", "/v1/Daily_Mission/get_daily_missions_calendar", """
            {"is_frozen": 1, "mission_end": 1948000000.5, "broken_streak_info": {"has_broken_streak": true, "streak_larger": 6},
             "calendar": [{"day_number": 1, "today": true, "date": "2031-02-01", "mission": {"id": 99, "title": "Another pool's"}}]}
            """);
        var result = Restorer.Import(state, saved.Write(tmp, "a.zip"), null, tmp);
        var calendar = Calendar(result.Account);
        Eq("""[0, 1, "2031-03-10"]""", T(calendar["is_frozen"], TodayOf(calendar)["day_number"], TodayOf(calendar)["date"]));
        Assert.Contains(MissionOf(calendar), new[] { 11L, 12 });  // ours, for today
        Eq("""[6, "2031-03-23"]""", Kept(result.Account));
        Restorer.Import(state, TestZip.Own().Write(tmp, "b.zip"), result.Account, tmp);  // a zip without a calendar
        Calendar(result.Account);
        Assert.Null(Kept(result.Account));
    }


    [Fact]
    public void TestARestoredCalendarThatIsNotFrozenStartsToday()
    {
        var saved = TestZip.Own().Reply("Daily_Mission_get_daily_missions_calendar.json", "/v1/Daily_Mission/get_daily_missions_calendar", """
            {"is_frozen": 0, "broken_streak_info": {"has_broken_streak": false, "streak_larger": 0}, "calendar": [{"day_number": 1, "today": true, "date": "2031-02-01"}]}
            """);
        var result = Restorer.Import(state, saved.Write(tmp, "a.zip"), null, tmp);
        var calendar = Calendar(result.Account);
        Eq("[0, 1, \"2031-03-10\"]", T(calendar["is_frozen"], TodayOf(calendar)["day_number"], TodayOf(calendar)["date"]));
        var before = Gm(result.Account);
        state.HeartbeatReply(result.Account, Events(Easy()));
        Assert.Equal(before + 100, Gm(result.Account));
        Restorer.Import(state, TestZip.Own().Write(tmp, "b.zip"), result.Account, tmp);  // the calendar is made again, the days counted here stay
        Assert.Equal(0, (long)Calendar(result.Account)["is_frozen"]!);
        Assert.Equal(1, Days("1", result.Account));
        state.HeartbeatReply(result.Account, Events(Easy()));
        Assert.Equal(2, Days("1", result.Account));
    }

    [Fact]
    public void TestTheDayChangesAtExactlyMidnightUtc()
    {
        state.DailyActivate(ME);
        At(D0, 86399);  // 23:59:59: still the first day, whose mission this event finishes
        Assert.Equal("2031-03-10", (string)TodayOf(Calendar())["date"]!);
        Hb(Easy());
        Assert.Equal(1, Days("1"));
        At(D0.AddDays(1), 0);  // 00:00:00: the second day
        Assert.Equal("2031-03-11", (string)TodayOf(Calendar())["date"]!);
        Assert.Equal(0, (long)Calendar()["is_frozen"]!);
        Hb(Easy());  // an event at 00:00:00 is the new day's
        Assert.Equal(2, Days("1"));
    }

    [Fact]
    public void TestAHuntThatRunsAcrossMidnightCountsItsLaterEventsOnlyForTheNewDay()
    {
        SetDay(14, done: true);  // the 15th day is done; the next date is the 16th, the hard mission: two tracks of a deer, then a spot
        At(D0, 86398);
        Hb(Spawn(1, 0), Track(), Track());  // two seconds before midnight, in the same hunt: the day is over, they are no part of the new one
        At(D0.AddDays(1), 2);
        Hb(Track());
        Assert.Equal([false, false], Completed());  // one of the new day's
        At(D0.AddDays(1), 3);
        Hb(Track());
        Assert.Equal([true, false], Completed());
    }

    [Fact]
    public void TestADayDoneAt2359ContinuesTheStreakAtMidnightAndADayLeftUndoneBreaksIt()
    {
        state.CreateAccount(8, "second");
        state.DailyActivate(ME);
        state.DailyActivate(8);
        Hb(Easy());
        state.HeartbeatReply(8, Events(Easy()));  // day 1 done by both
        At(D0.AddDays(1), 86399);
        Hb(Easy());  // day 2: 23:59:59, done by one
        At(D0.AddDays(2), 0);
        var kept = Calendar();
        Eq("[0, 3]", T(kept["is_frozen"], TodayOf(kept)["day_number"]));  // the streak went on at its third day
        At(D0.AddDays(3), 0);  // the other account is read a day later: its second day was left undone, and then the third was missed
        Assert.Equal(1, (long)TodayOf(Calendar(8))["day_number"]!);
        Eq("""[1, "2031-03-26"]""", Kept(8));
    }

    [Fact]
    public void TestTheDaysEndIsTheLastSecondOfTheUtcDayAndTheWebsiteCountsDownToIt()
    {
        var firstSecond = (D0.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400L;
        At(D0, 0);
        Eq($"[{firstSecond + 86399}, 86400]", T(Calendar()["mission_end"], state.WebDaily(ME)!["ends_in"]));
        At(D0, 86399);
        Eq($"[{firstSecond + 86399}, 1]", T(Calendar()["mission_end"], state.WebDaily(ME)!["ends_in"]));
        At(D0.AddDays(1), 0);
        Eq($"[{firstSecond + 86400 + 86399}, 86400]", T(Calendar()["mission_end"], state.WebDaily(ME)!["ends_in"]));
    }

    [Fact]
    public void TestSeveralMissedDaysBreakTheStreakOnceAndItStaysResumableForFourteenDates()
    {
        for (var day = 0; day < 3; day++)
        {
            On(D0.AddDays(day));
            Hb(Easy());
        }
        foreach (var late in new[] { 6, 7, 19 })  // the 4th day and the ones after it were all missed; the new streak starts on the first of these
        {
            On(D0.AddDays(late));
            Assert.Equal(1, (long)TodayOf(Calendar())["day_number"]!);
            Eq("""[3, "2031-03-29"]""", Kept());
        }
        On(D0.AddDays(20));
        Calendar();
        Assert.Null(Kept());  // let go
        Assert.Null(state.WebDaily(ME)!["resume_until"]);
    }


    long Cards()
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = 1051")!;
    }

    /// <summary>A streak of three days done on D0..D2 and left on the 4th: broken when read on D5.</summary>
    void BreakAfterThreeDays(int cards)
    {
        state.DailyActivate(ME);
        for (var day = 0; day < 3; day++)
        {
            On(D0.AddDays(day));
            Hb(Easy());
        }
        On(D0.AddDays(5));
        Calendar();
        Eq("""[3, "2031-03-28"]""", Kept());
        if (cards > 0)
            Assert.True(state.GrantItems(ME, 1051, cards));
    }

    [Fact]
    public void TestTheResumeCardIsBoughtWithGmAndResumingContinuesTheStreakAtItsNextDayWithOneCardUsed()
    {
        BreakAfterThreeDays(0);
        using (var con = state.Store.Open(ME))
            State.AddCurrency(con, "gm", 8000, "test");  // 33 + 8000
        var bought = Reply(state.BuyReply(ME, "item_id=1051&amount=2&wallet=SILVER"u8.ToArray()));
        Eq("[6800.0, true]", T(bought["price"], bought["success"]));
        Assert.Equal(2, Cards());
        Assert.True(state.DailyResume(ME));
        Assert.Equal(1, Cards());  // exactly one is used
        var calendar = Calendar();
        Eq("[0, false, 0, \"2031-03-15\", 4, \"MEDIUM\", 500]", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], calendar["broken_streak_info"]!["streak_larger"], TodayOf(calendar)["date"],
                                                                  TodayOf(calendar)["day_number"], TodayOf(calendar)["difficulty"]!["alias"], TodayOf(calendar)["rewards"]![0]!["amount"]));  // the 4th day, the medium one, from today
        Assert.Equal(13, MissionOf(calendar));
        var before = Gm();
        var updates = Hb(FemaleKill());
        Assert.True(Gm() >= before + 500);  // the reward of the day it went on at
        Assert.Equal(2, (long)Update(updates, 17)!["difficulty_id"]!);
        Eq("[3, 1]", T(Days("1"), Days("2")));
    }

    [Fact]
    public void TestTheWebsiteIsToldOnceTheNewStreakIsLongerThanTheBrokenOne()
    {
        BreakAfterThreeDays(0);  // 3 days done; the new streak starts on D5
        bool Longer() => (bool)state.WebDaily(ME)!["streak_longer"]!;
        Finish(5);
        Finish(6);
        Assert.False(Longer());  // 2 days: shorter
        Finish(7);
        Assert.False(Longer());  // 3: equal
        On(D0.AddDays(8));
        Assert.False(Longer());  // the 4th day is not done yet
        Finish(8);
        Assert.True(Longer());  // 4: longer
        On(D0.AddDays(9));
        Assert.True(Longer());
    }

    [Fact]
    public void TestAResumedStreakAdvancesAndBreaksLikeAnyOther()
    {
        BreakAfterThreeDays(2);
        Assert.True(state.DailyResume(ME));
        Hb(FemaleKill());  // the 4th day
        On(D0.AddDays(6));
        Assert.Equal(5, (long)TodayOf(Calendar())["day_number"]!);  // the next date continues
        On(D0.AddDays(9));  // the 5th day was missed
        Assert.Equal(1, (long)TodayOf(Calendar())["day_number"]!);
        Eq("""[4, "2031-04-01"]""", Kept());
        Assert.True(state.DailyResume(ME));  // the second card: the streak goes on at its 5th day
        Assert.Equal(5, (long)TodayOf(Calendar())["day_number"]!);
        Assert.Equal(0, Cards());
    }


    [Fact]
    public void TestResumingIsRefusedWithoutACardOrWithoutABrokenStreakAndNothingIsUsed()
    {
        Assert.False(state.DailyResume(ME));  // a new account: nothing broken
        Assert.True(state.GrantItems(ME, 1051, 1));
        Assert.False(state.DailyResume(ME));  // a streak with nothing broken before it
        Assert.Equal(1, Cards());
        Hb(Easy());
        On(D0.AddDays(3));  // broken: one day done
        Calendar();
        using (var con = state.Store.Open(ME))
            con.Exec("DELETE FROM items WHERE account_id = $a AND item_id = 1051");
        Assert.False(state.DailyResume(ME));  // no card
        Eq("""[1, "2031-03-26"]""", Kept());
        Assert.Null(New("none-resume.db", facts: Facts.Parse("""{"format": 1}""")).DailyResume(ME));
    }


    [Fact]
    public void TestTheBrokenStreakIsResumedOnItsFourteenthDateAndTheGamesPageCountsTheCardsFromMeMe()
    {
        BreakAfterThreeDays(1);  // the new streak starts on D5: the old one can be resumed up to D18
        On(D0.AddDays(18));
        Eq("""{"1051": [1]}""", state.MeReply(ME, new JsonObject())!["items"]);  // the in-game page's USE
        Eq("""{"success": true}""", Reply(state.ActivateItemReply(ME, "item_id=1051&oauth_access_token=x"u8.ToArray())));
        Eq("""{"success": false}""", Reply(state.ActivateItemReply(ME, "item_id=1051&oauth_access_token=x"u8.ToArray())));  // nothing left to resume
        Eq("{}", state.MeReply(ME, new JsonObject())!["items"]);
        var calendar = Calendar();
        Eq($"[0, \"{D0.AddDays(18):yyyy-MM-dd}\", 4]", T(calendar["is_frozen"], TodayOf(calendar)["date"], TodayOf(calendar)["day_number"]));
        Eq("""{"success": false}""", Reply(state.ActivateItemReply(ME, "item_id=5&oauth_access_token=x"u8.ToArray())));  // no other item is one to use
    }

    [Fact]
    public void TestAfterFourteenDatesTheBrokenStreakIsGoneAndTheCardStays()
    {
        BreakAfterThreeDays(1);
        On(D0.AddDays(19));
        Assert.False(state.DailyResume(ME));
        Assert.Equal(1, Cards());
        Assert.Null(Kept());
    }

    [Theory]
    [InlineData(false, false, 5, 3)]  // today's mission of the new streak still open
    [InlineData(true, false, 5, 3)]  // half done: the same difficulty keeps the mission and its finished objectives
    [InlineData(false, true, 5, 4)]  // done: today counts once
    public void TestResumingSomeDaysLaterAddsTheNewStreaksDaysAndPaysNoDayTwice(bool half, bool done, long day, long counted)
    {
        BreakAfterThreeDays(1);  // the old streak: 3 days; the new one starts on D5
        foreach (var offset in new[] { 5, 6 })
        {
            On(D0.AddDays(offset));
            Hb(Easy());
        }
        On(D0.AddDays(7));  // the new streak's 3rd day, the resumed one's 6th
        if (done)
            Hb(Easy());
        else
            Calendar();
        var (gm, days) = (Gm(), Days("1"));
        Assert.Equal(done ? 6 : 5, days);
        if (half)
        {
            using var con = state.Store.Open(ME);
            con.Exec("UPDATE daily_missions SET body = json_set(body, '$.day', 4, '$.objectives', json('[1]')) WHERE account_id = $a");  // a medium day: the same difficulty after the resume
        }
        Assert.True(state.DailyResume(ME));
        var calendar = Calendar();
        Assert.Equal(half ? 8 : day + 1, (long)TodayOf(calendar)["day_number"]!);
        Assert.Equal((gm, days), (Gm(), Days("1")));  // the resume itself pays and counts nothing
        Assert.Equal(done, Completed().All(c => c));
        Hb(Easy());
        Hb(FemaleKill());
        Assert.Equal(done, Gm() == gm);  // a day done before the resume is not paid again; an open one is paid once
        On(D0.AddDays(8));
        Assert.Equal((half ? 8 : day + 1) + 1, (long)TodayOf(Calendar())["day_number"]!);
    }

    [Fact]
    public void TestAProtectedDayOfTheNewStreakStaysADayOfTheResumedOne()
    {
        BreakAfterThreeDays(1);
        On(D0.AddDays(5));
        Hb(Easy());
        On(D0.AddDays(7));  // D6 was missed: protected, the new streak's 2nd day
        Eq("""[3, "-, P, -, -, -, -, -"]""", T(TodayOf(Calendar())["day_number"], Flags(Calendar())));
        Assert.True(state.DailyResume(ME));  // 3 old days and the new streak's 2 before today
        Eq("""[6, "-, -, -, -, P, -, -"]""", T(TodayOf(Calendar())["day_number"], Flags(Calendar())));
        Assert.Equal("2031-03-30", (string)state.WebDaily(ME)!["protection_from"]!);
    }

    /// <summary>A row as a server before #2521 froze it, the broken streak `larger` days long.</summary>
    void Frozen(int larger)
    {
        using var con = state.Store.Open(ME);
        con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, ?1) ON CONFLICT (account_id) DO UPDATE SET body = ?1",
                 """{"frozen": true, "day": 0, "date": "2031-02-01", "done": false, "objectives": [], "has_broken": true, "larger": LENGTH, "days": {}}""".Replace("LENGTH", larger.ToString()));
    }

    [Fact]
    public void TestAResumeAfterTodaysMissionWasDoneKeepsItShownAsItWasPaid()
    {
        BreakAfterThreeDays(1);
        var gm = Gm();
        Hb(Easy());  // the new streak's first day: easy, 100 gm$
        Assert.True(state.DailyResume(ME));  // streak day 4, a medium one of 500 gm$
        var today = TodayOf(Calendar());
        Eq("""[4, "EASY", 100]""", T(today["day_number"], today["difficulty"]!["alias"], today["rewards"]![0]!["amount"]));
        Assert.Equal(gm + 100, Gm());
        On(D0.AddDays(6));
        Eq("""[5, "EASY"]""", T(TodayOf(Calendar())["day_number"], TodayOf(Calendar())["difficulty"]!["alias"]));  // the count goes on from the 4th day
    }

    [Fact]
    public void TestADayShieldedInTheBrokenStreakKeepsItsShieldWhenResumed()
    {
        state.DailyActivate(ME);
        Hb(Easy());  // D0
        On(D0.AddDays(2));  // D1 was missed: protected
        Hb(Easy());
        On(D0.AddDays(5));  // two dates missed: broken
        Calendar();
        Assert.True(state.GrantItems(ME, 1051, 1));
        Assert.True(state.DailyResume(ME));
        Eq("""[4, "-, P, -, -, -, -, -"]""", T(TodayOf(Calendar())["day_number"], Flags(Calendar())));
    }

    [Fact]
    public void TestAResumeJudgesTheRunningHuntOnTheMissionItsEventsWereMadeOn()
    {
        state.DailyActivate(ME);
        state.ConnectReply(ME);
        Hb(Easy());  // a running hunt with a spot of today; then the row as if an older server had it frozen all along
        Frozen(3);
        Assert.True(state.GrantItems(ME, 1051, 1));
        var gm = Gm();
        Assert.True(state.DailyResume(ME));  // the first contact: the hunt's events count for the new streak's mission, then the streak day moves
        Assert.Equal(gm + 100, Gm());
        Eq("""[4, "EASY"]""", T(TodayOf(Calendar())["day_number"], TodayOf(Calendar())["difficulty"]!["alias"]));
    }

    [Fact]
    public void TestAResumeToACountedMissionShowsWhatWasTrackedToday()
    {
        Frozen(15);
        Assert.True(state.GrantItems(ME, 1051, 1));
        Hb(Spawn(1, 0), Track());  // the new streak's first day: a deer's track counts for nothing there
        Assert.True(state.DailyResume(ME));  // streak day 16: two tracks of a deer
        var counts = state.WebDaily(ME)!["missions"]!.AsArray()[(16 - 1) % 7]!["objective_counts"]!.AsArray();
        Eq("[1, 2]", T(counts[0]!["count"], counts[0]!["target"]));
    }

    [Fact]
    public void TestABrokenStreakOfNoDaysIsNotKeptAndNoCardIsUsedOnIt()
    {
        Frozen(0);
        Assert.True(state.GrantItems(ME, 1051, 1));
        Assert.False(state.DailyResume(ME));
        Assert.Null(state.WebDaily(ME)!["resume_until"]);
        Assert.Equal(1, Cards());
    }

    [Theory]
    [InlineData(2, 3, "2031-03-28")]  // the new streak was shorter: the old one stays, with its own dates
    [InlineData(3, 3, "2031-04-02")]  // as long: the newer one
    [InlineData(5, 5, "2031-04-04")]  // longer: the newer one
    public void TestOfTwoBrokenStreaksTheLongerIsKept(int newDays, long kept, string until)
    {
        BreakAfterThreeDays(1);  // 3 days, resumable up to D18
        for (var offset = 5; offset < 5 + newDays; offset++)
        {
            On(D0.AddDays(offset));
            Hb(Easy());
        }
        On(D0.AddDays(5 + newDays + 2));  // two dates missed
        Calendar();
        Eq($"[{kept}, \"{until}\"]", Kept());
    }

    [Fact]
    public void TestAHuntThatBeganBeforeTheBreakCountsTheNewDaysHarvestsForTheNewStreak()
    {
        for (var day = 0; day < 3; day++)
        {
            On(D0.AddDays(day));
            Hb(Easy());
        }
        At(D0.AddDays(4), 86390);  // the 4th day was protected; the hunt starts just before the 5th ends undone
        state.ConnectReply(ME);
        Calendar();
        Hb();
        var gm = Gm();
        At(D0.AddDays(5), 0);
        Hb(Easy());
        Eq("""[4, "2031-03-28"]""", Kept());
        Assert.Equal(1, (long)TodayOf(Calendar())["day_number"]!);
        Assert.Equal([true], Completed());
        Assert.Equal(gm + 100, Gm());
    }

    [Fact]
    public void TestARestoreDropsTheResumableStreak()
    {
        BreakAfterThreeDays(1);
        Restorer.Import(state, TestZip.Own().Write(tmp, "r.zip"), ME, tmp);
        Calendar();
        Assert.Null(Kept());
    }


    [Fact]
    public async Task TestTheWebsiteOffersTheCardAndResumesWithIt()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, state, tmp), tmp);
        BreakAfterThreeDays(0);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var ours = new[] { cookie, ("X-Requested-With", "x") };
        Assert.Equal(401, (await server.SendAsync("POST", "web.test", "/account/missions/daily/resume", [("X-Requested-With", "x")])).Status);
        Assert.Equal(400, (await server.SendAsync("POST", "web.test", "/account/missions/daily/resume", [cookie])).Status);
        async Task<JsonNode> Page() => JsonNode.Parse((await server.SendAsync("GET", "web.test", "/account/missions/daily", [cookie])).Body)!;
        Eq("""["2031-03-28", {"id": 1051, "name": "Test Resume", "owned": 0}]""", T((await Page())["resume_until"], (await Page())["resume"]));
        state.LoadStoreItems(JsonNode.Parse("""{"items": {"1051": {"buyable": false}}}"""));  // the card is taken out of the store
        Assert.Null((await Page())["resume"]);  // none owned: nothing to buy
        Assert.Equal(409, (await server.SendAsync("POST", "web.test", "/account/missions/daily/resume", ours)).Status);  // no card
        state.GrantItems(ME, 1051, 2);
        Assert.Equal(2, (long)(await Page())["resume"]!["owned"]!);
        Assert.Equal(200, (await server.SendAsync("POST", "web.test", "/account/missions/daily/resume", ours)).Status);
        var page = await Page();
        Eq("[null, 1, 4]", T(page["resume_until"], page["resume"]!["owned"], page["today"]));
        Assert.Equal(409, (await server.SendAsync("POST", "web.test", "/account/missions/daily/resume", ours)).Status);  // nothing left to resume: the second card stays
        Assert.Equal(1, Cards());
    }
}

/// <summary>The Daily_Mission/* calls over HTTP on a community server.</summary>
public class DailyMissionApiTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    Loopback server = null!;
    string token = "";

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, DailyMissionTests.Application(), LOCALE, TEXTURES, offline: false, facts: DailyMissionTests.DailyFacts);
        token = state.Store.CreateToken(ME);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    async Task<JsonNode> Post(string path, string? oauth = null, string form = "")
    {
        var reply = await server.SendAsync("POST", "api.test", path, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes(form + "oauth_access_token=" + (oauth ?? token)));
        return JsonNode.Parse(reply.Body)!;
    }

    [Fact]
    public async Task TestTheCallsAnswerFromTheAccountsStreak()
    {
        var calendar = await Post(Replay.DAILY_CALENDAR);
        Assert.Equal(0, (long)calendar["is_frozen"]!);  // a new account's streak runs from its first read
        Assert.Equal(7, calendar["calendar"]!.AsArray().Count);
        Eq("""{"success": true}""", await Post(Replay.DAILY_ACTIVATE));
        Assert.Equal(0, (long)(await Post(Replay.DAILY_CALENDAR))["is_frozen"]!);
    }

    [Fact]
    public async Task TestTheGamesPageUsesTheResumeCardThroughInventoryActivate()
    {
        Eq("""{"success": false}""", await Post(Replay.ACTIVATE_ITEM, form: "item_id=1051&"));  // a new account: no broken streak, no card
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, ?1) ON CONFLICT (account_id) DO UPDATE SET body = ?1", """{"frozen": true, "day": 0, "date": "2031-03-10", "done": false, "objectives": [], "has_broken": true, "larger": 5, "days": {}}""");
            con.Commit();
        }
        Eq("""{"success": false}""", await Post(Replay.ACTIVATE_ITEM, form: "item_id=1051&"));  // broken, but no card
        Assert.True(state.GrantItems(ME, 1051, 1));
        Eq("""{"success": false}""", await Post(Replay.ACTIVATE_ITEM, form: "item_id=5&"));  // another item
        Eq("""{"success": true}""", await Post(Replay.ACTIVATE_ITEM, form: "item_id=1051&"));
        var calendar = await Post(Replay.DAILY_CALENDAR);
        Eq("[0, false, 6]", T(calendar["is_frozen"], calendar["broken_streak_info"]!["has_broken_streak"], calendar["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!["day_number"]));
        Eq("""{"success": false}""", await Post(Replay.ACTIVATE_ITEM, form: "item_id=1051&"));
    }
}
