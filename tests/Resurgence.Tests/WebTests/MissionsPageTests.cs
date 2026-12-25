using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class MissionsPageTests : UiContext
{
    [Fact]
    public void ClickingAPackExpandsIt()
    {
        var cut = Render<Missions>();
        var pack = cut.Find("button.row.pack");
        Assert.Equal("false", pack.GetAttribute("aria-expanded"));

        pack.Click();

        Assert.Equal("true", cut.Find("button.row.pack").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll("li[data-pack] .more ul.rows li"));
    }

    [Fact]
    public void ADeepLinkOpensItsPackAndScrollsToIt()
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.SetupVoid("scrollToPack", 3).SetVoidResult();

        var cut = Render<Missions>(p => p.Add(m => m.Group, 3));

        cut.WaitForAssertion(() => shell.VerifyInvoke("scrollToPack"));
        Assert.Equal("true", cut.Find("li[data-pack='3'] button.row.pack").GetAttribute("aria-expanded"));
        Assert.Equal("false", cut.Find("li[data-pack='1'] button.row.pack").GetAttribute("aria-expanded"));
    }

    sealed class Answer(string body) : HttpMessageHandler
    {
        public string Body = body;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public int Reads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    // made-up: the active mission names a reserve and a species and no weapon, the available one a weapon only
    const string Server = """
        {"missions": [
          {"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": [], "reward": "", "reserve": "Test Reserve", "species": "Test Deer", "weapon": ""},
          {"id": 2, "title": "Test Two", "desc": "", "state": "available", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": "Test Rifle"},
          {"id": 3, "title": "Test Three", "desc": "", "state": "locked", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": "", "needs": ["Test Two"]},
          {"id": 4, "title": "Test Four", "desc": "", "state": "completed", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": ""}],
         "groups": [{"id": 10, "title": "Test Pack", "desc": "", "favourite": false, "missions": [1, 2, 3, 4]}],
         "completed": 0, "auto_mission_activate": false, "activate_only_favourite": false, "hide_completed_favourite": false}
        """;

    [Fact]
    public void ALockedRowShowsTheClosedPadlockAndTheOthersNoIcon()
    {
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(Server)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));

        var cut = Render<Missions>();
        cut.Find("button.row.pack").Click();

        var icons = cut.FindAll("li[data-pack] .more ul.rows button.row").Select(b => b.QuerySelector("use")?.GetAttribute("href")!.Split('#')[1] ?? "none");
        Assert.Equal(["none", "none", "lock", "none"], icons);
        // outside the packs the rows are the same: no icon for Active or Available
        var sections = cut.FindAll("section.box > ul.rows").Take(2).Select(u => u.QuerySelector("button.row use")?.GetAttribute("href")!.Split('#')[1] ?? "none");
        Assert.Equal(["none", "none"], sections);
    }

    [Fact]
    public void AnActiveMissionTicksEachDoneObjectiveAndKeepsTheEmptyBoxForTheOthers()
    {
        var body = Server.Replace("""{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": []""",
            """{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": ["A", "B", "C"], "objectives_done": [true, true, false]""");
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(body)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));

        var cut = Render<Missions>();
        cut.Find("section.box > ul.rows button.row").Click();

        Assert.Equal(2, cut.FindAll("ol.goals span.done:not(.empty)").Count);
        Assert.Single(cut.FindAll("ol.goals span.empty"));
    }

    [Theory]  // the third objective is finished
    [InlineData("""[{"count": 0, "target": 5}, null, {"count": 1, "target": 2}]""", "Progress: 0 of 5", "")]
    [InlineData("""[{"count": 3, "target": 5}]""", "Progress: 3 of 5", "")]  // shorter than the objectives
    [InlineData("""[null, {"count": 1, "target": 2}, null, {"count": 1, "target": 9}]""", "", "Progress: 1 of 2")]  // longer
    [InlineData(null, "", "")]  // no member: an earlier server, or nothing counted
    public void AnOpenCountedObjectiveShowsHowFarItIs(string? counts, string first, string second)
    {
        var body = Server.Replace("""{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": []""",
            """{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": ["A", "B", "C"], "objectives_done": [false, false, true]"""
            + (counts is null ? "" : $", \"objective_counts\": {counts}"));
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(body)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));

        var cut = Render<Missions>();
        cut.Find("section.box > ul.rows button.row").Click();

        Assert.Equal([first, second, ""], cut.FindAll("ol.goals > li").Select(l => l.QuerySelector(".progress")?.TextContent ?? ""));
    }

    [Fact]
    public async Task AGamesEndReadsTheMissionsAgainAndKeepsWhatIsOpen()
    {
        static string Body(int count) => Server.Replace("""{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": []""",
            """{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": ["A"], "objective_counts": [{"count": COUNT, "target": 5}]""".Replace("COUNT", $"{count}"));
        var server = new Answer(Body(3));
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(server) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));
        var cut = Render<Missions>();
        cut.Find("section.box > ul.rows button.row").Click();
        var game = Services.GetRequiredService<RunningGame>();

        server.Body = Body(4);
        var run = game.Started();
        Assert.Equal(1, server.Reads);  // nothing to read at a start
        game.Ended(run);
        cut.WaitForAssertion(() => Assert.Equal("Progress: 4 of 5", cut.Find("ol.goals .progress").TextContent));
        Assert.Equal(2, server.Reads);

        server.Status = HttpStatusCode.ServiceUnavailable;
        game.Ended(game.Started());
        cut.WaitForAssertion(() => Assert.Equal(3, server.Reads));
        Assert.Equal("Progress: 4 of 5", cut.Find("ol.goals .progress").TextContent);  // no answer: the page keeps what it has

        await DisposeComponentsAsync();
        game.Ended(game.Started());
        Assert.Equal(3, server.Reads);
    }

    [Fact]
    public void AnObjectiveThatNamesWeaponsListsThemUnderWeaponsThatCountAndTheOthersListNothing()
    {
        var body = Server.Replace("""{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": []""",
            """{"id": 1, "title": "Test One", "desc": "", "state": "active", "objectives": ["A", "B"], "objective_weapons": [[], ["Test Bow \"Falcon\"", "Test Rifle (Camo)"]]""");
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(body)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));

        var cut = Render<Missions>();
        cut.Find("section.box > ul.rows button.row").Click();

        var goals = cut.FindAll("ol.goals > li");
        Assert.Empty(goals[0].QuerySelectorAll(".weapons"));
        var disclose = goals[1].QuerySelector(".weapons button.disclose")!;
        Assert.Equal("Weapons that count:", disclose.TextContent);
        Assert.Equal("false", disclose.GetAttribute("aria-expanded"));
        Assert.Null(disclose.GetAttribute("aria-controls"));  // the list is there only once opened: nothing to point at while collapsed
        Assert.Empty(goals[1].QuerySelectorAll(".weapons li"));  // collapsed by default
        disclose.Click();
        Assert.Equal("true", cut.FindAll("ol.goals > li")[1].QuerySelector("button.disclose")!.GetAttribute("aria-expanded"));
        goals = cut.FindAll("ol.goals > li");
        Assert.Equal(["Test Bow \"Falcon\"", "Test Rifle (Camo)"], goals[1].QuerySelectorAll(".weapons li").Select(l => l.TextContent));  // one line per weapon
        Assert.Equal("weapons-active-1-1", goals[1].QuerySelector(".weapons ul")!.Id);
        Assert.Equal("weapons-active-1-1", goals[1].QuerySelector(".weapons button.disclose")!.GetAttribute("aria-controls"));  // points at the list that exists now
    }

    const string Solo = "This mission counts in solo hunts only.";

    [Theory]  // the row's mark: only before the mission is done; a locked row keeps its padlock alone
    [InlineData("Test One", true)]  // active
    [InlineData("Test Two", true)]  // available
    [InlineData("Test Three", false)]  // locked, lists what to finish first
    [InlineData("Test Four", false)]  // completed
    public void ASinglePlayerMissionSaysItCountsInSoloHuntsOnly(string title, bool marked)
    {
        var body = Server.Replace($"\"title\": \"{title}\",", $"\"title\": \"{title}\", \"solo\": true,");
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(body)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));
        var cut = Render<Missions>();
        cut.Find("button.row.pack").Click();
        AngleSharp.Dom.IElement Row() => cut.FindAll("li[data-pack] ul.rows button.row").Single(b => b.TextContent.Contains(title));

        Assert.Equal(marked, Row().QuerySelector(".solo-mark") is not null);
        if (marked)
        {
            Assert.Equal(Solo, Row().QuerySelector(".solo-mark")!.GetAttribute("title"));
            Assert.Equal(Solo, Row().QuerySelector(".solo-mark .sr")!.TextContent.Trim());
        }
        Row().Click();

        Assert.Equal(title == "Test Three" ? [] : new[] { Solo }, cut.FindAll("li[data-pack] li.open .more p.solo").Select(p => p.TextContent));
    }

    [Fact]
    public void ASoloMissionWithAPlacedAnimalSaysBothAndOthersSayNothing()
    {
        var body = Server.Replace("\"title\": \"Test One\",", "\"title\": \"Test One\", \"solo\": true, \"placed\": [\"Test Reserve\"],");
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(body)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));
        var cut = Render<Missions>();
        cut.Find("section.box > ul.rows button.row").Click();

        Assert.Equal(["The animal for this mission is in Test Reserve. It appears when a hunt starts there while the mission is active.", Solo],
            cut.FindAll(".more p.placed, .more p.solo").Select(p => p.TextContent));
        Assert.Single(cut.FindAll(".solo-mark"));  // no `solo` member on the others (as an earlier server): nothing said
    }

    [Theory]
    [InlineData("\"placed\": [\"Test Reserve\"],", "The animal for this mission is in Test Reserve. It appears when a hunt starts there while the mission is active.")]
    [InlineData("\"placed\": [\"Test Reserve\", \"Other Reserve\"],", "The animal for this mission is in Test Reserve, Other Reserve. It appears when a hunt starts there while the mission is active.")]
    [InlineData("\"placed\": [],", null)]
    [InlineData("", null)]  // an earlier server
    public void AMissionWithAPlacedAnimalSaysInOneLineWhereAndWhenItAppears(string placed, string? line)
    {
        var body = Server.Replace("\"id\": 1, \"title\": \"Test One\",", "\"id\": 1, \"title\": \"Test One\", " + placed);
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(body)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));

        var cut = Render<Missions>();
        cut.Find("section.box > ul.rows button.row").Click();

        Assert.NotEmpty(cut.FindAll(".more ol.goals"));  // the mission is open
        Assert.Equal(line is null ? [] : new[] { line }, cut.FindAll(".more p.placed").Select(p => p.TextContent));
    }

    [Fact]
    public void TheMockHasAnObjectiveWithAWeaponOfSeveralMembers()
    {
        var cut = Render<Missions>();
        cut.Find("section.box > ul.rows button.row").Click();

        Assert.Empty(cut.FindAll("ol.goals .weapons li"));
        cut.Find("ol.goals button.disclose").Click();
        Assert.Equal(10, cut.FindAll("ol.goals .weapons li").Count);
        cut.Find("ol.goals button.disclose").Click();
        Assert.Empty(cut.FindAll("ol.goals .weapons li"));
    }

    [Fact]
    public void TheLiveSiteHasTheDailyTabAndHelpAndNoFilterOptionForNone()
    {
        Services.AddSingleton(new HostMode { Live = true });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new Answer(Server)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));

        var cut = Render<Missions>();

        Assert.NotEmpty(cut.FindAll("a[href='/missions/daily']"));
        Assert.Equal("/help/day-mission", cut.Find("a.help").GetAttribute("href"));
        // a locked mission says which mission to finish first and has no activation
        cut.Find("button.row.pack").Click();
        cut.FindAll("li[data-pack] .more ul.rows button.row")[2].Click();
        Assert.Equal(["Test Two"], cut.FindAll("li.open ul.rows li.open .more ul li").Select(l => l.TextContent));
        Assert.Contains("Test Three", cut.Find("li.open ul.rows li.open .more p.unlock").TextContent);
        Assert.Empty(cut.FindAll("li.open ul.rows li.open .more button.btn"));
        // the select-all entry and the one name each of the three filters has
        Assert.Equal([2, 2, 2], cut.FindAll("ul.pop").Select(u => u.QuerySelectorAll("li").Length));
    }
}

public sealed class DailyMissionsPageTests : UiContext
{
    sealed class Answer(string body) : HttpMessageHandler
    {
        public string Body = body;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public int Reads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    // made-up: day 1 is today and frozen with the only mission; the other days have none
    static string Server(bool broken, int gender = 1, int? cards = null, int first = 1) => """
        {"today": FIRST, "ends_in": 4000, "frozen": true, "broken": BROKEN,
         "days": [{"number": FIRST, "stars": 1, "gms": 100}, {"number": NEXT, "stars": 1, "gms": 100}],
         "missions": [{"title": "Test Daily", "desc": "Do it.", "objectives": ["Spot a Test Deer"], "reserve": "Test Reserve", "rewards": ["100 gm$"], "species": "TEST_DEER", "gender": GENDER, "giver": "test_giver", "done": false},
                      {"title": "", "desc": "", "objectives": [], "reserve": "", "rewards": [], "done": false}],
         "resume": RESUME}
        """.Replace("BROKEN", broken ? "true" : "false").Replace("GENDER", $"{gender}").Replace("FIRST", $"{first}").Replace("NEXT", $"{first + 1}")
           .Replace("RESUME", cards is { } n ? $$"""{"id": 1051, "name": "Test Resume", "owned": {{n}}}""" : "null");

    IRenderedComponent<DailyMissions> Open(bool live, bool broken, int gender = 1, int? cards = null, int first = 1) => OpenJson(live, Server(broken, gender, cards, first));

    IRenderedComponent<DailyMissions> OpenJson(bool live, string json) => OpenOn(live, new Answer(json));

    IRenderedComponent<DailyMissions> OpenOn(bool live, Answer server)
    {
        Services.AddSingleton(new HostMode { Live = live });
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(server) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMissionsService>.Instance));
        return Render<DailyMissions>();
    }

    // made-up: an active streak on its 9th day; the 8th went by protected
    static string Active(string protectionFrom) => """
        {"today": 9, "ends_in": 4000, "frozen": false, "broken": false, "protection_from": FROM,
         "days": [{"number": 8, "stars": 1, "gms": 100, "protected": true}, {"number": 9, "stars": 1, "gms": 100, "protected": false}],
         "missions": [{"title": "", "desc": "", "objectives": [], "reserve": "", "rewards": [], "done": false},
                      {"title": "Test Daily", "desc": "Do it.", "objectives": ["Spot a Test Deer"], "reserve": "Test Reserve", "rewards": ["100 gm$"], "species": "TEST_DEER", "gender": 0, "giver": "test_giver", "done": false}]}
        """.Replace("FROM", protectionFrom);

    [Fact]
    public void AProtectedDayShowsItsLabelInsteadOfARewardAndTheLineSaysWhenTheProtectionIsReadyAgain()
    {
        var cut = OpenJson(live: true, Active("\"2031-03-25\""));

        var cards = cut.FindAll(".calendar button.card");
        Assert.Equal(["Day 8", "Day 9 (today)"], cards.Select(c => c.QuerySelector("h6")!.TextContent.Trim()));
        Assert.Equal([true, false], cards.Select(c => c.ClassList.Contains("shielded")));
        Assert.Equal(["Protected", "100 gm$"], cards.Select(c => c.QuerySelector(".gms")!.TextContent));  // the protected day pays nothing
        Assert.Single(cut.FindAll("[aria-label='dm-protection']"));
        Assert.Equal("Streak protection is used. It is ready again from 2031-03-25.", cut.Find("p.protection").TextContent);
    }

    [Fact]
    public void TheLineSaysTheProtectionIsReadyWhileItIs()
    {
        var cut = OpenJson(live: true, Active("null"));

        Assert.StartsWith("Streak protection is ready", cut.Find("p.protection").TextContent);
    }

    [Fact]
    public void TheLiveSiteShowsTheServersMissionWithItsSpeciesCardAndANewStreakIsNotBroken()
    {
        var cut = Open(live: true, broken: false);

        Assert.Equal("Test Daily", cut.Find(".detail h2").TextContent);
        Assert.Single(cut.FindAll("[aria-label='mission-giver-test-giver']"));
        Assert.Single(cut.FindAll("[aria-label='mission-species-test-deer-f']"));  // the server's gender 1: the female picture
        Assert.Empty(cut.FindAll("p.broken").Where(p => p.TextContent.StartsWith("Your streak is broken")));
        Assert.NotEmpty(cut.FindAll("#activate-dm"));
        Assert.Empty(cut.FindAll(".resume"));  // a catalogue without the card offers none
    }

    [Fact]
    public void ABrokenStreakSaysSo()
    {
        var cut = Open(live: true, broken: true);

        Assert.Equal(2, cut.FindAll("p.broken").Count);  // the broken note and the notice
        Assert.Equal(2, cut.FindAll(".calendar button.card").Count);
    }

    [Fact]
    public void ABrokenStreakWithNoCardOwnedOffersBuyBeforeTheFirstDay()
    {
        var cut = Open(live: true, broken: true, cards: 0);

        Assert.Equal("resume", cut.Find(".calendar").FirstElementChild!.ClassName);  // top left, before the "Day 1" card
        var buy = cut.Find("#buy-resume-streak");
        Assert.Equal(("BUY", "/store/item/1051"), (buy.TextContent, buy.GetAttribute("href")));
        Assert.Empty(cut.FindAll("#bottom-block-resume-streak"));
    }

    [Fact]
    public void ABrokenStreakWithACardOwnedOffersUseAndItOpensTheConfirmation()
    {
        var cut = Open(live: true, broken: true, cards: 2);

        Assert.Empty(cut.FindAll("#buy-resume-streak"));
        var use = cut.Find("#bottom-block-resume-streak");
        Assert.Equal("USE", use.TextContent);
        use.Click();
        var modal = Services.GetRequiredService<ModalService>();
        Assert.Equal(typeof(ConfirmActivateModal), modal.Type);
        Assert.Equal(("Test Resume", 2), (((ResumeItem)modal.Parameters!["Item"]!).Name, ((ResumeItem)modal.Parameters["Item"]!).Owned));
    }

    [Fact]
    public void OwningACardWithNothingBrokenShowsWhatItDoesTheCountAndALineInsteadOfAButton()
    {
        var cut = Open(live: true, broken: false, cards: 1);

        Assert.Equal(("Continues your last broken streak.", "You own: 1", "Nothing to resume"), (cut.Find(".resume .what").TextContent, cut.Find(".resume .owned").TextContent, cut.Find(".resume .nothing").TextContent));
        Assert.Empty(cut.FindAll("#buy-resume-streak, #bottom-block-resume-streak"));
    }

    [Fact]
    public void OwningNoCardWithNothingBrokenOffersBuyToHaveOneInAdvance()
    {
        var cut = Open(live: true, broken: false, cards: 0);

        Assert.Equal(("You own: 0", "BUY"), (cut.Find(".resume .owned").TextContent, cut.Find("#buy-resume-streak").TextContent));
        Assert.Empty(cut.FindAll(".resume .nothing"));
    }

    [Fact]
    public void AnActiveStreakThatKeepsABrokenOneInfoOffersNoUseBecauseTheServerRefusesIt()
    {
        var cut = OpenJson(live: true, Active("null").Replace("\"broken\": false", "\"broken\": true, \"resume\": {\"id\": 1051, \"name\": \"Test Resume\", \"owned\": 2}"));

        Assert.Empty(cut.FindAll("#bottom-block-resume-streak"));
        Assert.Equal("Nothing to resume", cut.Find(".resume .nothing").TextContent);
    }

    [Fact]
    public void AnOpenMissionOfAnActiveStreakShowsActiveAndAnEmptyBox()
    {
        var cut = OpenJson(live: true, Active("null").Replace("\"done\": false}]}", "\"done\": false, \"objectives_done\": [false]}]}"));

        Assert.Equal("Active", cut.Find(".detail .ribbon").TextContent);
        Assert.Empty(cut.FindAll(".box.ticked, .detail .sr"));
        Assert.Single(cut.FindAll(".detail li .box"));
        Assert.DoesNotContain("✔", cut.FindAll(".calendar button.card h6")[1].TextContent);
    }

    [Fact]
    public void ADoneMissionShowsCompletedItsObjectiveTickedAndTodaysCardMarked()
    {
        var cut = OpenJson(live: true, Active("null").Replace("\"done\": false}]}", "\"done\": true, \"objectives_done\": [true]}]}"));

        Assert.Equal("Completed", cut.Find(".detail .ribbon").TextContent);
        Assert.Contains("done", cut.Find(".detail .ribbon").ClassList);  // its own colour, not Inactive's
        Assert.Equal("✔", cut.Find(".detail li .box.ticked").TextContent);
        Assert.StartsWith("Completed", cut.Find(".detail li .sr").TextContent);  // read out for a screen reader
        Assert.Contains("✔", cut.FindAll(".calendar button.card h6")[1].TextContent);  // today's card
        Assert.DoesNotContain("✔", cut.FindAll(".calendar button.card h6")[0].TextContent);
    }

    [Fact]
    public async Task AGamesEndReadsTodaysMissionAgain()
    {
        static string Body(int count) => Active("null").Replace("""["Spot a Test Deer"]""",
            """["A"], "objective_counts": [{"count": COUNT, "target": 3}]""".Replace("COUNT", $"{count}"));
        var server = new Answer(Body(1));
        var cut = OpenOn(live: true, server);
        var game = Services.GetRequiredService<RunningGame>();

        server.Body = Body(2);
        var run = game.Started();
        Assert.Equal(1, server.Reads);  // nothing to read at a start
        game.Ended(run);
        cut.WaitForAssertion(() => Assert.Equal("Progress: 2 of 3", cut.Find(".detail .progress").TextContent));
        Assert.Equal(2, server.Reads);

        server.Status = HttpStatusCode.ServiceUnavailable;
        game.Ended(game.Started());
        cut.WaitForAssertion(() => Assert.Equal(3, server.Reads));
        Assert.Equal("Progress: 2 of 3", cut.Find(".detail .progress").TextContent);  // no answer: the page keeps what it has

        await DisposeComponentsAsync();
        game.Ended(game.Started());
        Assert.Equal(3, server.Reads);
    }

    [Fact]
    public void AnOlderServerSendsNoObjectivesDoneAndNothingIsTicked()
    {
        var cut = OpenJson(live: true, Active("null"));

        Assert.Empty(cut.FindAll(".box.ticked"));
        Assert.Empty(cut.FindAll(".progress"));
    }

    [Fact]
    public void TodaysOpenCountedObjectiveShowsHowFarItIsAndAFinishedOneDoesNot()
    {
        var cut = OpenJson(live: true, Active("null").Replace("""["Spot a Test Deer"]""",
            """["A", "B", "C"], "objectives_done": [false, true, false], "objective_counts": [{"count": 1, "target": 3}, {"count": 1, "target": 2}]"""));

        Assert.Equal(["Progress: 1 of 3", "", ""], cut.FindAll(".detail ol > li").Select(l => l.QuerySelector(".progress")?.TextContent ?? ""));
    }

    [Fact]
    public void AFrozenStreakShowsInactiveAndNeverActive()
    {
        Assert.Equal("Inactive", Open(live: true, broken: true).Find(".detail .ribbon").TextContent);
    }

    [Fact]
    public async Task AResumeThatTheServerRefusesSaysSoAndReadsNothingAgain()
    {
        var read = false;
        var cut = Render<ConfirmActivateModal>(p => p.Add(m => m.Item, new ResumeItem(1051, "Test Resume", 1))
            .Add(m => m.Activate, () => Task.FromResult(Result.Fail("Mis.Failed"))).Add(m => m.Done, () => { read = true; return Task.CompletedTask; }));

        await cut.Find("#activate-item").ClickAsync(new());

        Assert.Contains("Something went wrong", cut.Markup);
        Assert.False(read);
    }

    [Fact]
    public void TheCardsAreNumberedByTheStreakAndTodaysMissionIsFoundByItsNumber()
    {
        var cut = Open(live: true, broken: false, first: 9);  // the 9th day of a streak: the server's block holds the days 8 to 14, here only two of them

        Assert.Equal(["Day 9 (today)", "Day 10 (tomorrow)"], cut.FindAll(".calendar button.card h6").Select(h => h.TextContent.Trim()));
        Assert.Equal("Test Daily", cut.Find(".detail h2").TextContent);  // the mission of the first entry, not of the entry "9 - 1"
        Assert.Equal([false, true], cut.FindAll(".calendar button.card").Select(c => c.HasAttribute("disabled")));
    }

    [Fact]
    public void AMaleMissionShowsTheMalePictureAndOnlyTodaysCardCanBeOpened()
    {
        var cut = Open(live: true, broken: false, gender: 0);

        Assert.Single(cut.FindAll("[aria-label='mission-species-test-deer-m']"));
        Assert.Empty(cut.FindAll("[aria-label='mission-species-test-deer-f']"));
        var cards = cut.FindAll(".calendar button.card");
        Assert.Equal([false, true], cards.Select(c => c.HasAttribute("disabled")));  // today is day 1
        Assert.Equal(["true", null], cards.Select(c => c.GetAttribute("aria-pressed")));
        Assert.Equal([null, "true"], cards.Select(c => c.GetAttribute("aria-disabled")));
        Assert.Equal("Test Daily", cut.Find(".detail h2").TextContent);
    }
}
