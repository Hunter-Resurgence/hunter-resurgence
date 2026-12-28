using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>An event's missions and mission packs are hidden and cannot be activated while the event is not running (#2288), and nothing of a player's is lost. Invented catalogue and events, a moved clock.</summary>
public class EventMissionHidingTests : MissionTestBase
{
    // 1201 by the event's `missions` (in pack 6 next to the regular 11), 1202 by its pack 5, 1203 opens after the regular 12; 99 and 1301 the catalogue lacks
    const string FactsJson = """
        {"format": 1, "events": {"season": {"title": "Season", "missions": [1201, 1203], "mission_packs": [5, 99], "items": [], "community": []},
                                 "later": {"title": "Later", "missions": [1301], "items": [], "community": []}}}
        """;

    static readonly DateTimeOffset Start = new(2030, 10, 1, 0, 0, 0, TimeSpan.Zero);
    static readonly double Before = Start.ToUnixTimeSeconds() - 1, During = Start.ToUnixTimeSeconds(), After = Start.AddDays(10).ToUnixTimeSeconds();

    static JsonObject App()
    {
        var app = APP;
        app["missions"] = JsonNode.Parse("""
            [{"id": 11, "title": "Regular", "dependencies": [], "rewards": [{"text": "10 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
             {"id": 12, "title": "Opener", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Spot a Test Deer"}]},
             {"id": 1201, "title": "Pursuits", "dependencies": [], "rewards": [{"text": "100 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}, {"id": 1, "title": "Harvest a Test Deer"}]},
             {"id": 1202, "title": "Packed", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Spot a Test Deer"}]},
             {"id": 1203, "title": "Sequel", "dependencies": [12], "rewards": [], "objectives": [{"id": 0, "title": "Spot a Test Deer"}]}]
            """);
        app["mission_groups"] = JsonNode.Parse("""
            [{"id": 5, "title": "Season pack", "missions": [1202]}, {"id": 6, "title": "Mixed", "missions": [11, 1201]}, {"id": 7, "title": "Plain", "missions": [12]}]
            """);
        return app;
    }

    State New(double at, string file = "hiding.db", string facts = FactsJson, string name = "season", bool offline = false, JsonObject? app = null)
    {
        var made = new State(Path.Combine(tmp, file), Py.DumpBytes(CONNECT), BASE, ICON, app ?? App(), LOCALE, TEXTURES, offline: offline, facts: Facts.Parse(facts),
            seasonal: new SeasonalEvent(name, "SEASON", [], Start, Start.AddDays(10)));
        made.Clock = () => at;
        return state = made;
    }

    void At(double time) => state.Clock = () => time;

    bool Call(string call, string form = "") => state.MissionCall(ME, call, System.Text.Encoding.ASCII.GetBytes(form))!.Value;

    static long[] Numbers(JsonNode? list) => [.. list!.AsArray().Select(x => (long)x!)];

    JsonNode Page() => JsonNode.Parse(state.MissionsReply(ME)!)!;

    /// <summary>`missions` and `mission_groups` (as `id:missions`) of a catalogue reply.</summary>
    static (long[], string[]) Catalogue(byte[] reply)
    {
        var c = JsonNode.Parse(reply)!;
        return ([.. c["missions"]!.AsArray().Select(m => (long)m!["id"]!)], [.. c["mission_groups"]!.AsArray().Select(g => $"{(long)g!["id"]!}:{string.Join(',', Numbers(g["missions"]))}")]);
    }

    [Fact]
    public void TestTheMissionsAndTheirPackAreThereOnlyWhileTheEventRuns()
    {
        New(Before);
        var file = Py.DumpBytes(App());
        foreach (var (time, running) in new[] { (Before, false), (During, true), (After, false) })
        {
            At(time);
            long[] all = running ? [11, 12, 1201, 1202, 1203] : [11, 12];
            string[] packs = running ? ["5:1202", "6:11,1201", "7:12"] : ["6:11", "7:12"];
            Assert.Equal(running ? [11, 12, 1201, 1202] : [11, 12], Numbers(Page()["available"]));
            Assert.Equal(running ? ["11", "12", "1201", "1202"] : ["11", "12"], Page()["states"]!.AsObject().Select(s => s.Key).Order(StringComparer.Ordinal));
            foreach (var reply in new[] { state.ClientApplicationReply(), state.VisibleCatalogue(file) })
            {
                var (ids, groups) = Catalogue(reply);
                Assert.Equal(all, ids);
                Assert.Equal(packs, groups);
            }
            var web = state.WebMissions(ME)!;
            Assert.Equal(all, web["missions"]!.AsArray().Select(m => (long)m!["id"]!));
            Assert.Equal(packs, web["groups"]!.AsArray().Select(g => $"{(long)g!["id"]!}:{string.Join(',', Numbers(g["missions"]))}"));
        }
    }

    [Fact]
    public void TestOutsideTheEventItsMissionsCannotBeActivatedBySingleCallByActivateAllOrByTheAutomaticActivation()
    {
        New(After);
        Assert.False(Call("activate", "mission_id=1201"));
        Assert.False(Call("activate", "mission_id=1202"));
        Assert.True(Call("activate_all_available"));
        Assert.Equal([11, 12], Numbers(Page()["active"]));
        Assert.True(Call("update_automatic_activation", "auto_mission_activate=true"));
        Hb(Spot(1));  // completes 12, which opens the event's 1203
        Assert.Equal([12], Numbers(Page()["completed"]));
        Assert.Equal([11], Numbers(Page()["active"]));
        At(During);
        Assert.True(Call("activate", "mission_id=1203"));  // it was left alone, not started
    }

    [Fact]
    public void TestAHalfDoneMissionIsHiddenAfterTheEventAndComesBackAsItWas()
    {
        New(During);
        Assert.True(Call("activate", "mission_id=1201"));
        Hb(AccountIsolationTests.Harvest(71, 72270));
        string Row()
        {
            using var con = state.Store.Open(ME);
            var r = con.Rows("SELECT state, objectives, since, seen FROM missions WHERE account_id = $a AND mission_id = 1201").Single();
            return string.Join('|', r);
        }
        var (row, shown) = (Row(), Page()["states"]!["1201"]!.ToJsonString());
        At(After);
        Assert.Empty(Numbers(Page()["active"]));  // so it does not count towards the active ones
        Assert.Null(Page()["states"]!["1201"]);
        Assert.DoesNotContain(state.WebMissions(ME)!["missions"]!.AsArray(), m => (long)m!["id"]! == 1201);
        Assert.Equal(row, Row());
        state.SetSeasonal(new("season", "SEASON", [], Start.AddYears(1), Start.AddYears(1).AddDays(10)));  // the event's next run
        At(Start.AddYears(1).ToUnixTimeSeconds());
        Assert.Equal([1201], Numbers(Page()["active"]));
        Assert.Equal(shown, Page()["states"]!["1201"]!.ToJsonString());
    }

    [Fact]
    public void TestAHarvestReportedAfterTheEventCountsAndTheMissionItCompletesPaysAndIsCounted()
    {
        New(During);
        Assert.True(Call("activate", "mission_id=1201"));
        Hb(AccountIsolationTests.Harvest(71, 72270));
        At(After);
        var gm = state.Wallet(ME)["gm"]!.GetValue<double>();
        Hb(AccountIsolationTests.Harvest(72, 72270));
        Assert.True(state.Wallet(ME)["gm"]!.GetValue<double>() >= gm + 100);
        Assert.Equal([1201], Numbers(Page()["completed"]));  // the number of completed missions stays
        var web = state.WebMissions(ME)!;
        Assert.Equal(0, (int)web["completed"]!);  // the page reads it out of the listed missions
        Assert.DoesNotContain(web["missions"]!.AsArray(), m => (long)m!["id"]! == 1201);
        At(During);
        Assert.Equal(1, (int)state.WebMissions(ME)!["completed"]!);
    }

    [Fact]
    public void TestARegularMissionAndARunningEventsMissionAnswerAsWithoutAnEvent()
    {
        New(During);
        var file = Py.DumpBytes(App());
        Assert.Same(file, state.VisibleCatalogue(file));  // nothing to take out: the file itself
        Assert.True(Call("activate", "mission_id=1201"));
        Assert.True(Call("activate", "mission_id=11"));
        Assert.Equal([11, 1201], Numbers(Page()["active"]));
    }

    [Fact]
    public void TestTheApplicationTokenChangesAtTheEventsStartAndEndOnly()
    {
        New(Before);
        var closed = state.CatalogueVersion();
        Assert.Equal(closed, state.CatalogueVersion());
        At(During);
        var open = state.CatalogueVersion();
        Assert.NotEqual(closed, open);
        At(During + 60);
        Assert.Equal(open, state.CatalogueVersion());
        At(After);
        Assert.Equal(closed, state.CatalogueVersion());
        Assert.Equal(open, New(During, "other.db").CatalogueVersion());  // another server, or a restart
    }

    [Fact]
    public void TestALocalServerHidesNothing()
    {
        New(After, offline: true);
        var file = Py.DumpBytes(App());
        Assert.Same(file, state.VisibleCatalogue(file));
        Assert.Equal([11, 12, 1201, 1202, 1203], Catalogue(state.ClientApplicationReply()).Item1);
        Assert.Empty(state.EventMissionLines());
    }

    [Fact]
    public void TestAMissionOfTwoEventsIsThereWhileEitherRuns()
    {
        var facts = """{"format": 1, "events": {"season": {"title": "Season", "missions": [1201], "items": [], "community": []}, "later": {"title": "Later", "missions": [1201, 1202], "items": [], "community": []}}}""";
        New(During, facts: facts);
        Assert.Equal([11, 12, 1201], Numbers(Page()["available"]));
        state.SetSeasonal(new("later", "LATER", [], Start, Start.AddDays(10)));
        Assert.Equal([11, 12, 1201, 1202], Numbers(Page()["available"]));
        At(After);
        Assert.Equal([11, 12], Numbers(Page()["available"]));
    }

    [Fact]
    public void TestARunningEventTheFactsFileLacksHidesEveryEventsMissionsAndNoOther()
    {
        New(During, name: "unlisted");
        Assert.Equal([11, 12], Numbers(Page()["available"]));
        Assert.Equal([11, 12], Catalogue(state.ClientApplicationReply()).Item1);
        Assert.Contains("event missions: WARNING the facts file has no event unlisted: the missions of every event are hidden", state.EventMissionLines());
    }

    [Fact]
    public void TestTheOperatorReadsWhatEachEventHidesAndWhichMissionOfNoEventNeedsOneOfThem()
    {
        var app = App();
        app["missions"]!.AsArray().Add(O("""{"id": 13, "title": "Follower", "dependencies": [1202], "rewards": [], "objectives": [{"id": 0, "title": "Spot a Test Deer"}]}"""));
        New(After, app: app);
        const string warning = "events.season: WARNING mission 13, which no event names, needs mission 1202 of the event: it is locked while that one is hidden";
        const string season = "events.season: missions 1201, 1202, 1203; mission packs 5, 99; ", later = "events.later: missions 1301; mission packs none; hides 0 missions now, packs left out: none";
        Assert.Equal([season + "hides 3 missions now, packs left out: 5", warning, later], state.EventMissionLines());
        At(During);
        Assert.Equal([season + "hides 0 missions now, packs left out: none", warning, later], state.EventMissionLines());
    }

    [Fact]
    public void TestIdsTheCatalogueLacksAreReportedAndIgnored()
    {
        New(During);
        Assert.Equal("events.season: mission pack 99, events.later: mission 1301", state.UnknownEventMissions);
    }
}
