using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public class ServerMissionsServiceTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, bool Ajax)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct), request.Headers.Contains("X-Requested-With")));
            return answer(request);
        }
    }

    static ServerMissionsService Make(HttpMessageHandler handler, string? cookie = "abc") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = cookie, Host = "site.test" }, NullLogger<ServerMissionsService>.Instance);

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    // made-up missions: 1 active, 2 available, 3 locked, 4 completed; the pack holds 3 and 4, the other one 1 and 2
    const string Page = """
        {"missions": [
          {"id": 1, "title": "Test One", "desc": "First.", "state": "active", "objectives": ["Harvest a Test Deer"], "objectives_done": [true], "reward": "100 gm$", "reserve": "Test Reserve", "species": "Test Deer", "weapon": ""},
          {"id": 2, "title": "Test Two", "desc": "Second.", "state": "available", "objectives": ["Spot a Test Deer", "Then, harvest it"], "reward": "200 gm$", "reserve": "", "species": "", "weapon": "Test Rifle"},
          {"id": 3, "title": "Test Three", "desc": "", "state": "locked", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": "", "needs": ["Test Two"]},
          {"id": 4, "title": "Test Four", "desc": "", "state": "completed", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": ""}],
         "groups": [{"id": 10, "title": "Test Pack", "desc": "Both.", "favourite": true, "missions": [3, 4]}, {"id": 11, "title": "Other Pack", "desc": "", "favourite": false, "missions": [1, 2, 99]}],
         "completed": 1, "auto_mission_activate": true, "activate_only_favourite": false, "hide_completed_favourite": true}
        """;

    [Fact]
    public async Task TheMissionsAndTheirPacksAreTheServers()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Page));
        var data = await Make(fake).RegularAsync();
        Assert.Equal(("GET", "/account/missions"), (fake.Seen[0].Method.Method, fake.Seen[0].Path));
        Assert.Equal(["Test One", "Test Two"], data.Missions.Select(m => m.Name));  // the active and the available
        Assert.Equal(("Test Reserve", "Test Deer", "", "active"), (data.Missions[0].Reserve, data.Missions[0].Species, data.Missions[0].Weapon, data.Missions[0].State));
        Assert.Equal(["Spot a Test Deer", "Then, harvest it"], data.Missions[1].Objectives.Select(o => o.Title));
        Assert.True(data.Missions[0].Objectives.Single().Done);  // from `objectives_done`
        Assert.All(data.Missions[1].Objectives, o => Assert.False(o.Done));  // no `objectives_done` (an earlier server): none done
        Assert.Equal([("Test Pack", 1, 2, true), ("Other Pack", 0, 2, false)], data.Packs.Select(p => (p.Name, p.Done, p.Total, p.Favourite)));  // 99 has no definition
        Assert.Equal(["Test Three", "Test Four"], data.Packs[0].Missions.Select(m => m.Name));
        Assert.Equal(["Test Two"], data.Packs[0].Missions[0].Needs);  // why it is locked
        Assert.Equal((1, 4, 0, 2, true, false, true), (data.Completed, data.Total, data.PacksDone, data.PacksTotal, data.Auto, data.OnlyFavourite, data.HideCompletedFavourite));
        Assert.Equal(["Test One"], (await Make(fake).ActiveAsync()).Select(m => m.Name));
    }

    [Fact]
    public async Task ACompletedMissionInNoPackIsHandedOnBesideThePacks()
    {
        const string page = """
            {"missions": [
              {"id": 1, "title": "Test One", "desc": "", "state": "completed", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": ""},
              {"id": 2, "title": "Test Two", "desc": "", "state": "completed", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": ""},
              {"id": 3, "title": "Test Three", "desc": "", "state": "active", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": ""}],
             "groups": [{"id": 10, "title": "Test Pack", "desc": "", "favourite": false, "missions": [1]}], "completed": 2, "auto_mission_activate": false, "activate_only_favourite": false, "hide_completed_favourite": false}
            """;
        var data = await Make(new Fake(_ => Json(HttpStatusCode.OK, page))).RegularAsync();
        Assert.Equal([2], data.DoneUnpacked!.Select(m => m.Id));  // 1 is in a pack, 3 is not completed
    }

    [Fact]
    public async Task TheWeaponsThatCountForAnObjectiveAreTheServersAndAnEarlierServerHasNone()
    {
        const string page = """
            {"missions": [
              {"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": ["Harvest a Test Deer with the Test Bow", "Harvest a Test Fox"], "objective_weapons": [["Test Bow", "Test Bow Twin"], []], "reward": "", "reserve": "", "species": "", "weapon": ""},
              {"id": 2, "title": "Test Two", "desc": "", "state": "available", "objectives": ["Spot a Test Deer"], "reward": "", "reserve": "", "species": "", "weapon": ""}],
             "groups": [], "completed": 0, "auto_mission_activate": false, "activate_only_favourite": false, "hide_completed_favourite": false}
            """;
        var data = await Make(new Fake(_ => Json(HttpStatusCode.OK, page))).RegularAsync();
        Assert.Equal(["Test Bow", "Test Bow Twin"], data.Missions[0].Objectives[0].Weapons);
        Assert.Empty(data.Missions[0].Objectives[1].Weapons!);
        Assert.Null(data.Missions[1].Objectives[0].Weapons);
    }

    [Fact]
    public async Task TheReservesOfThePlacedAnimalsAreTheServersAndAnEarlierServerHasNone()
    {
        var page = Page.Replace("\"state\": \"active\",", "\"state\": \"active\", \"placed\": [\"Test Reserve\"],");
        var data = await Make(new Fake(_ => Json(HttpStatusCode.OK, page))).RegularAsync();
        Assert.Equal(["Test Reserve"], data.Missions[0].Placed!);
        Assert.Null(data.Missions[1].Placed);  // no `placed` in the reply
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"status":"signed_out"}""")]
    [InlineData(HttpStatusCode.NotFound, """{"status":"invalid"}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task NoAnswerIsAnEmptyPageNotTheMocks(HttpStatusCode code, string body)
    {
        var data = await Make(new Fake(_ => Json(code, body))).RegularAsync();
        Assert.Empty(data.Missions);
        Assert.Empty(data.Packs);
        Assert.Empty(await Make(new Fake(_ => Json(code, body))).ActiveAsync());
    }

    [Fact]
    public async Task NoCookieAsksNothingAndFailsTheWrites()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Page));
        var missions = Make(fake, cookie: null);
        Assert.Empty((await missions.RegularAsync()).Packs);
        Assert.False((await missions.ActivateAsync(2)).Ok);
        Assert.Empty(fake.Seen);
    }

    [Fact]
    public async Task ActivatingSendsTheMissionOrAllOfThemFromOurPage()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"status":"ok"}"""));
        var missions = Make(fake);
        Assert.True((await missions.ActivateAsync(2)).Ok);
        Assert.True((await missions.ActivateAsync(0)).Ok);
        Assert.Equal([("POST", "/account/missions/activate", "mission_id=2", true), ("POST", "/account/missions/activate_all_available", "", true)],
            fake.Seen.Select(s => (s.Method.Method, s.Path, s.Body, s.Ajax)));
        Assert.True((await missions.ActivateAsync(-1)).Ok);  // the daily streak
        Assert.Equal(("POST", "/account/missions/daily/activate", "", true), (fake.Seen[2].Method.Method, fake.Seen[2].Path, fake.Seen[2].Body, fake.Seen[2].Ajax));
    }

    [Fact]
    public async Task TheMissionsAndTheDailyPageAreAskedInTheReadersLanguage()
    {
        var asked = new List<string>();
        var fake = new Fake(r => { asked.Add(r.RequestUri!.PathAndQuery); return Json(HttpStatusCode.OK, r.RequestUri.AbsolutePath.EndsWith("daily", StringComparison.Ordinal) ? Daily : Page); });
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
            await Make(fake).RegularAsync();
            await Make(fake).DailyAsync();
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
            await Make(fake).RegularAsync();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
        Assert.Equal(["/account/missions?lang=pt-BR", "/account/missions/daily?lang=pt-BR", "/account/missions"], asked);  // no culture: no language, the server answers English
    }

    // made-up: day 2 is today, frozen, and holds the only mission; the other days have none
    const string Daily = """
        {"today": 2, "ends_in": 4000, "frozen": true,
         "days": [{"number": 1, "stars": 1, "gms": 100}, {"number": 2, "stars": 1, "gms": 100}, {"number": 3, "stars": 2, "gms": 500}],
         "missions": [{"title": "", "desc": "", "objectives": [], "reserve": "", "rewards": [], "done": false},
                      {"title": "Test Daily", "desc": "Do it.", "objectives": ["Spot a Test Deer"], "objectives_done": [true], "reserve": "Test Reserve", "rewards": ["100 gm$"], "species": "TEST_DEER", "gender": 1, "giver": "test_giver", "done": true},
                      {"title": "", "desc": "", "objectives": [], "reserve": "", "rewards": [], "done": false}]}
        """;

    [Fact]
    public async Task TheDailyCalendarIsTheServersAndOnlyTodayIsFrozen()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Daily));
        var d = await Make(fake).DailyAsync();
        Assert.Equal(("GET", "/account/missions/daily"), (fake.Seen[0].Method.Method, fake.Seen[0].Path));
        Assert.Equal((2, 4000, null), (d.Today, d.EndsIn, d.Resume));  // no card in this server's catalogue: none is offered
        Assert.Equal([(1, 1, 100), (2, 1, 100), (3, 2, 500)], d.Days.Select(x => (x.Number, x.Stars, x.Gms)));
        Assert.Equal([("", false, false), ("Test Daily", true, true), ("", false, false)], d.Missions.Select(m => (m.Title, m.Frozen, m.Done)));
        Assert.Equal([(null, false, null), ("TEST_DEER", true, "test_giver"), (null, false, null)], d.Missions.Select(m => (m.Species, m.Female, m.Giver)));
        Assert.Equal(("Do it.", "Test Reserve", "Spot a Test Deer", "100 gm$"), (d.Missions[1].Description, d.Missions[1].Reserve, d.Missions[1].Objectives.Single(), d.Missions[1].Rewards.Single()));
        Assert.Equal([true], d.Missions[1].ObjectivesDone);
        Assert.Null(d.Missions[0].ObjectivesDone);  // a server that sends none
    }

    [Fact]
    public async Task TheStreakDaysAreTheServersNumbersAndTodaysMissionIsFoundByThem()
    {
        var day9 = Daily.Replace("\"today\": 2", "\"today\": 9").Replace("\"number\": 1", "\"number\": 8").Replace("\"number\": 2", "\"number\": 9").Replace("\"number\": 3", "\"number\": 10");
        var d = await Make(new Fake(_ => Json(HttpStatusCode.OK, day9))).DailyAsync();
        Assert.Equal(9, d.Today);
        Assert.Equal([8, 9, 10], d.Days.Select(x => x.Number));
        Assert.Equal([false, true, false], d.Missions.Select(m => m.Frozen));
        Assert.Equal("Test Daily", d.TodayMission!.Title);
    }

    [Fact]
    public async Task AProtectedDayAndTheDateTheProtectionIsReadyAgainAreTheServers()
    {
        var protectedDay = Daily.Replace("\"number\": 1, \"stars\": 1, \"gms\": 100", "\"number\": 1, \"stars\": 1, \"gms\": 100, \"protected\": true").Replace("\"frozen\"", "\"protection_from\": \"2031-03-25\", \"frozen\"");
        var d = await Make(new Fake(_ => Json(HttpStatusCode.OK, protectedDay))).DailyAsync();
        Assert.Equal([true, false, false], d.Days.Select(x => x.Protected));
        Assert.Equal(new DateOnly(2031, 3, 25), d.ProtectionFrom);
        Assert.Null((await Make(new Fake(_ => Json(HttpStatusCode.OK, Daily))).DailyAsync()).ProtectionFrom);  // ready
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"status":"signed_out"}""")]
    [InlineData(HttpStatusCode.NotFound, """{"status":"invalid"}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task NoDailyAnswerIsAnEmptyCalendarThatAsksAgainInAMinute(HttpStatusCode code, string body)
    {
        var d = await Make(new Fake(_ => Json(code, body))).DailyAsync();
        Assert.Equal((0, 0, 60), (d.Days.Count, d.Missions.Count, d.EndsIn));
    }

    [Fact]
    public async Task TheResumeCardIsTheServersAndResumingPostsFromOurPage()
    {
        var fake = new Fake(r => Json(HttpStatusCode.OK, r.Method == HttpMethod.Get ? Daily.Replace("\"missions\"", "\"resume\": {\"id\": 1051, \"name\": \"Test Resume\", \"owned\": 2}, \"missions\"") : """{"status":"ok"}"""));
        var missions = Make(fake);
        Assert.Equal(new ResumeItem(1051, "Test Resume", 2), (await missions.DailyAsync()).Resume);
        Assert.True((await missions.ResumeStreakAsync()).Ok);
        Assert.Equal(("POST", "/account/missions/daily/resume", "", true), (fake.Seen[1].Method.Method, fake.Seen[1].Path, fake.Seen[1].Body, fake.Seen[1].Ajax));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]  // no broken streak or no card: nothing used
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AResumeTheServerRefusesFailsWithTheGamesMessage(HttpStatusCode code)
    {
        var result = await Make(new Fake(_ => Json(code, """{"status":"refused"}"""))).ResumeStreakAsync();
        Assert.Equal((false, "Mis.Failed"), (result.Ok, result.Error));
    }

    [Fact]
    public async Task ARefusedActivationFailsWithTheGamesMessage()
    {
        var result = await Make(new Fake(_ => Json(HttpStatusCode.Conflict, """{"status":"refused"}"""))).ActivateAsync(3);
        Assert.Equal((false, "Mis.Failed"), (result.Ok, result.Error));
    }

    [Fact]
    public async Task TheSwitchesAndFavouritesAreStoredAndOneAutomaticSettingTurnsTheOtherOff()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"status":"ok"}"""));
        var missions = Make(fake);
        await missions.SetFavouriteAsync(10, true);
        await missions.SetHideCompletedFavouriteAsync(false);
        await missions.SetAutomaticAsync("onlyfavourite", true);
        await missions.SetAutomaticAsync("auto", false);
        Assert.Equal([("update_favourite", "group_id=10&is_favourite=true"), ("update_hide_completed_favourite", "hide_completed_favourite=false"),
                      ("update_activate_only_favourite", "activate_only_favourite=true"), ("update_automatic_activation", "auto_mission_activate=false"),  // the first turned the other off
                      ("update_automatic_activation", "auto_mission_activate=false")],
            fake.Seen.Select(s => (s.Path["/account/missions/".Length..], s.Body)));
    }
}
