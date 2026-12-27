using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class CompetitionPagesTests : UiPageContext
{
    sealed class CompetitionsFake : ICompetitionsService
    {
        public List<Enrolled> Mine = [];
        public List<Species> Species = [];
        public List<Competition> Upcoming = [];
        public Page<Competition> Previous = new([], 1, 1);
        public CompetitionDetails? Details;
        public Page<Participant> Participants = new([], 1, 1);
        public Dictionary<int, Page<Participant>> ParticipantPages = [];  // a page asked for by number, else Participants
        public List<HistoryMonth> History = [];
        public List<Competition> League = [];
        public List<Enrolled> LeagueMine = [];
        public bool Auto;
        public bool Automatic => Auto;
        public Result Answer = Result.Success;
        public readonly List<string> Calls = [];

        public Task<IReadOnlyList<Enrolled>> EnrolledAsync() => Task.FromResult<IReadOnlyList<Enrolled>>(Mine);
        public Task<IReadOnlyList<Species>> SpeciesAsync() => Task.FromResult<IReadOnlyList<Species>>(Species);
        public Task<IReadOnlyList<Competition>> UpcomingAsync(int? species) { Calls.Add("upcoming " + species); return Task.FromResult<IReadOnlyList<Competition>>(Upcoming); }
        public Task<Page<Competition>> PreviousAsync(int page) { Calls.Add("previous " + page); return Task.FromResult(Previous); }
        public Task<CompetitionDetails?> DetailsAsync(long id) => Task.FromResult(Details);
        public Task<Page<Participant>> ParticipantsAsync(long id, int page) { Calls.Add("participants " + page); return Task.FromResult(ParticipantPages.GetValueOrDefault(page) ?? Participants); }
        public Task<IReadOnlyList<HistoryMonth>> HistoryAsync(long id) => Task.FromResult<IReadOnlyList<HistoryMonth>>(History);
        public Task<Result> JoinAsync(long id) { Calls.Add("join " + id); return Task.FromResult(Answer); }
        public Task<Result> LeaveAsync(long id) { Calls.Add("leave " + id); return Task.FromResult(Answer); }
        public Task<IReadOnlyList<Competition>> LeagueAsync() => Task.FromResult<IReadOnlyList<Competition>>(League);
        public Task<IReadOnlyList<Enrolled>> LeagueEnrolledAsync() => Task.FromResult<IReadOnlyList<Enrolled>>(LeagueMine);
        public Task<IReadOnlyList<Ranked>> LeagueBoardAsync(bool season) => Task.FromResult<IReadOnlyList<Ranked>>([new(1, season ? "SeasonLeader" : "MonthLeader", 10)]);
    }

    static readonly DateTime Soon = DateTime.UtcNow.AddHours(5), Later = DateTime.UtcNow.AddDays(3);

    static Competition Comp(int id, string name, bool joinable = true, bool enrolled = false, string? status = "Signup", string? req = "Needs 10 kills", DateTime? start = null) =>
        new(id, name, "board", ["Test Deer", "Single player"], "Shoot the deer.", req, 7, start ?? Soon, Later, status, joinable, enrolled);

    CompetitionsFake Fake(Action<CompetitionsFake>? set = null)
    {
        var f = new CompetitionsFake();
        set?.Invoke(f);
        Services.AddSingleton<ICompetitionsService>(f);
        return f;
    }

    [Fact]
    public void TheListShowsMyCompetitionsAndTheUpcomingOnesWithTheirButtons()
    {
        var f = Fake(f =>
        {
            f.Mine = [new(Comp(1, "Mine One", enrolled: true, status: "Started"), 2, 5, 3), new(Comp(2, "Mine Two", enrolled: true, status: "Finished"), 0, 5, null)];
            f.Species = [new(5, "Test Deer", 2), new(6, "Test Moose", 0), new(ICompetitionsService.Multispecies, "Multispecies", 1)];
            f.Upcoming = [Comp(10, "Open Hunt"), Comp(11, "Closed Hunt", joinable: false, req: null), Comp(12, "Joined Hunt", enrolled: true)];
        });

        var cut = Render<Competitions>();

        Assert.Equal($"{T("Comp.Enrolled")} (2)", cut.Find("h4.enrolled").TextContent);
        var mine = cut.Find("table.enrolled tbody").QuerySelectorAll("tr");
        Assert.Equal(2, mine.Length);
        Assert.Contains("Mine One", mine[0].TextContent);
        Assert.Contains("2 / 5", mine[0].TextContent);
        Assert.Contains("3", mine[0].QuerySelectorAll("td")[2].TextContent);
        Assert.Contains(T("Comp.StatusStarted"), mine[0].TextContent);
        Assert.Equal(T("Comp.NA"), mine[1].QuerySelectorAll("td")[2].TextContent);
        Assert.Contains(T("Comp.StatusFinished"), mine[1].TextContent);
        Assert.Equal("/competitions/details/1", mine[0].QuerySelector("a")!.GetAttribute("href"));

        var all = cut.Find("table.all tbody").QuerySelectorAll("tr");
        Assert.Equal(3, all.Length);
        Assert.Contains(T("Comp.StatusSignup"), all[0].TextContent);
        Assert.Contains(T("Comp.Requirements"), all[0].TextContent);
        Assert.Contains("Needs 10 kills", all[0].TextContent);
        Assert.Contains("Shoot the deer.", all[0].TextContent);
        Assert.Equal(T("Comp.Activate"), all[0].QuerySelector("button")!.TextContent);
        var closed = all[1].QuerySelector("button")!;
        Assert.Equal(T("Comp.CantJoin"), closed.TextContent);
        Assert.True(closed.HasAttribute("disabled"));
        Assert.DoesNotContain(T("Comp.Requirements"), all[1].TextContent);
        Assert.Equal(T("Comp.Deactivate"), all[2].QuerySelector("button")!.TextContent);

        // a species without competitions is a greyed chip, one with competitions a link, and the synthetic one says Multispecies
        Assert.Single(cut.FindAll(".species span.chip.off"));
        var links = cut.FindAll(".species a.chip");
        Assert.Equal(2, links.Count);
        Assert.Equal("/competitions/upcoming/5", links[0].GetAttribute("href"));
        Assert.Contains(T("Comp.Multispecies"), links[1].TextContent);
        Assert.Contains(("upcoming "), f.Calls[0]);
    }

    [Fact]
    public void AChosenSpeciesAsksForItsCompetitionsAndItsChipClearsTheFilter()
    {
        var f = Fake(f => f.Species = [new(5, "Test Deer", 2)]);

        var cut = Render<Competitions>(p => p.Add(c => c.Species, 5));

        Assert.Contains("upcoming 5", f.Calls);
        var chip = cut.Find(".species a.chip");
        Assert.Contains("on", chip.ClassList);
        Assert.Equal("/competitions/upcoming", chip.GetAttribute("href"));
    }

    [Fact]
    public void WithNoCompetitionTheListSaysSo()
    {
        Fake();
        var cut = Render<Competitions>();
        Assert.Equal(T("Comp.NoneFound"), cut.Find("p.none").TextContent);
        Assert.Single(cut.FindAll("table"));
    }

    [Fact]
    public void ActivatingAndDeactivatingCallTheServiceAndReadTheListsAgain()
    {
        var f = Fake(f =>
        {
            f.Mine = [new(Comp(1, "Mine One", enrolled: true), 0, 5, 1)];
            f.Upcoming = [Comp(10, "Open Hunt")];
        });
        var cut = Render<Competitions>();

        Click(cut, "table.all button.btn-primary");
        f.Mine = [.. f.Mine, new(Comp(10, "Open Hunt", enrolled: true), 0, 5, null)];
        Click(cut, "table.enrolled button.leave");

        Assert.Equal(["join 10", "leave 1"], f.Calls.Where(c => c.StartsWith("join") || c.StartsWith("leave")));
        Assert.Equal(3, f.Calls.Count(c => c.StartsWith("upcoming"))); // opened, then read again after each answer
    }

    [Fact]
    public void ARefusedActivationShowsTheReasonAndKeepsTheList()
    {
        var f = Fake(f => f.Upcoming = [Comp(10, "Open Hunt")]);
        f.Answer = Result.Fail("Comp.Failed");
        var cut = Render<Competitions>();

        Click(cut, "table.all button.btn-primary");

        Assert.Equal(T("Comp.Failed"), AlertText);
        Assert.Equal(1, f.Calls.Count(c => c.StartsWith("upcoming")));
    }

    [Fact]
    public void ThePreviousCompetitionsArePagedAndHaveNoFilter()
    {
        var f = Fake(f => f.Previous = new([Comp(20, "Old Hunt", joinable: false, status: null, req: null, start: null) with { Start = null, End = null }], 2, 4));
        Nav.NavigateTo("/competitions/previous/2");

        var cut = Render<Competitions>(p => p.Add(c => c.PageNo, 2));

        Assert.Contains("previous 2", f.Calls);
        Assert.Empty(cut.FindAll(".filter"));
        Assert.Contains("Old Hunt", cut.Find("table.all").TextContent);
        var pager = cut.Find("nav.pager");
        Assert.Equal("/competitions/previous/1", pager.QuerySelector("a[aria-label]")!.GetAttribute("href"));
        Assert.Equal("/competitions/previous/3", pager.QuerySelectorAll("a[aria-label]")[1].GetAttribute("href"));
        Assert.Equal("2", pager.QuerySelector("a.active")!.TextContent);
    }

    [Fact]
    public void TheLeaguePageListsItsCompetitionsAndBoardsAndSaysWhenIAmInNone()
    {
        var f = Fake(f => f.League = [Comp(30, "Weekly One"), Comp(31, "Weekly Two", joinable: false)]);

        var cut = Render<CommunityLeague>();

        Assert.Equal(T("League.NotEnrolled"), cut.Find("p.notice").TextContent);
        Assert.Contains("(0)", cut.Find("h4.enrolled").TextContent);
        var rows = cut.Find("table.all tbody").QuerySelectorAll("tr");
        Assert.Equal(2, rows.Length);
        Assert.Equal("/community-league/30", rows[0].QuerySelector("a")!.GetAttribute("href"));
        var boards = cut.FindAll("table.board");
        Assert.Equal(2, boards.Count);
        Assert.Contains("MonthLeader", boards[0].TextContent);
        Assert.Contains("SeasonLeader", boards[1].TextContent);
        Assert.Equal(["/profile/MonthLeader"], boards[0].QuerySelectorAll("a").Select(a => a.GetAttribute("href")!));
        Assert.Equal([T("League.Monthly"), T("League.Season")], cut.FindAll("h4.part").Select(h => h.TextContent));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public void TheLeagueJoinsAndLeavesAndReadsItsListsAgain()
    {
        var f = Fake(f =>
        {
            f.League = [Comp(30, "Weekly One")];
            f.LeagueMine = [new(Comp(31, "Weekly Two", enrolled: true), 1, 4, 2)];
        });
        var cut = Render<CommunityLeague>();
        Assert.Empty(cut.FindAll("p.notice"));
        Assert.Contains("Weekly Two", cut.Find("table.enrolled").TextContent);
        Assert.Equal("/community-league/31", cut.Find("table.enrolled a").GetAttribute("href"));

        Click(cut, "table.all button.btn-primary");
        f.LeagueMine = [];
        Click(cut, "table.enrolled button.leave");

        Assert.Equal(["join 30", "leave 31"], f.Calls);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("p.notice")));

        f.Answer = Result.Fail("Comp.Failed");
        Click(cut, "table.all button.btn-primary");
        Assert.Equal(T("Comp.Failed"), AlertText);
    }

    CompetitionDetails Details(Competition c, bool active = false, IReadOnlyList<Prize>? prizes = null) =>
        new(c, active, "A short line.", active ? 4 : null, "160.0", 2, 5, prizes ?? [], "Test Deer", "Reserve 01", "The description", "Any weapon", "Highest score", "None", "Single player");

    [Fact]
    public void TheOverviewShowsTheStateTheCountdownThePrizesAndTheRules()
    {
        Fake(f => f.Details = Details(Comp(40, "Big Hunt"), false,
            [new(100, 0, true), new(0, 50, true), new(20, 0, false), new(0, 10, false), new(0, 0, true)]));

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 40));

        Assert.Equal("Big Hunt", cut.Find("h1").TextContent);
        Assert.Contains(T("Comp.ChipStatus", T("Comp.StateSignUp")), cut.Find(".chips").TextContent);
        Assert.Equal(T("Comp.Join"), cut.Find("button.leave").TextContent);
        Assert.Contains(T("Comp.StartsIn"), cut.Find("dl.stats").TextContent);
        Assert.Contains(T("Comp.NA"), cut.Find("dl.stats").TextContent); // no position yet
        Assert.Equal(
            [T("Comp.PrizeEmsTrophy", 100), T("Comp.PrizeGmsTrophy", 50), T("Comp.PrizeEms", 20), T("Comp.PrizeGms", 10), T("Comp.Trophy")],
            cut.FindAll("ul.prizes li").Select(li => li.TextContent.Trim()[1..].Trim()));
        Assert.Contains("The description", cut.Markup);
        Assert.Contains("Any weapon", cut.Markup);
        Assert.Contains(T("Comp.Reserves", "Reserve 01"), cut.Markup);
        Assert.Equal(3, cut.FindAll("ul.tabs.pills li").Count); // overview, leaderboard and history
    }

    [Fact]
    public void TheButtonFollowsTheStateOfTheCompetition()
    {
        var f = Fake(f => f.Details = Details(Comp(41, "Joined Hunt", enrolled: true, status: "Started"), true, [new(0, 0, true)]));
        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 41));
        Assert.Equal("4", cut.Find("dl.stats div:nth-child(3) dd").TextContent);

        Click(cut, "button.leave");

        Assert.Equal(["leave 41"], f.Calls.Where(c => c.StartsWith("leave")));
        f.Details = Details(Comp(41, "Joined Hunt", joinable: false), false);
        f.Answer = Result.Fail("Comp.Failed");
        Click(cut, "button.leave");
        Assert.Equal(T("Comp.Failed"), AlertText);
    }

    [Fact]
    public void JoiningReadsThePageAgainAndShowsTheLeaveButton()
    {
        var f = Fake(f => f.Details = Details(Comp(42, "Open Hunt"), false));
        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 42));
        Assert.Equal(T("Comp.Join"), cut.Find("button.leave").TextContent);

        f.Details = Details(Comp(42, "Open Hunt", enrolled: true), true);
        Click(cut, "button.leave");

        Assert.Contains("join 42", f.Calls);
        Assert.Equal(T("Comp.Leave"), cut.Find("button.leave").TextContent);
    }

    [Fact]
    public void ASharedPlaceMarksOnlyTheOwnRowLinksToItsPageAndShowsTheSentPodium()
    {
        var f = Fake(f =>
        {
            f.Details = new(Live(1000003, "Closest Cat", "Started", new(2, "20 m", 2)), false, "", 2, "20 m", 0, 0, [], "", "", "", "", "", "", "", "30 m");
            f.Participants = new([new(2, "Ann", "20 m"), new(2, "Me", "20 m")], 1, 1, 2);
        });
        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000003));
        Assert.Equal("Me", cut.Find("tr.own td.who").TextContent.Trim());
        Assert.Single(cut.FindAll("tr.own"));
        Assert.Empty(cut.FindAll("p.mine"));

        f.Details = new(Live(1000004, "Far Cat", "Started", new(4, "40 m", 25)), false, "", 4, "40 m", 0, 0, [], "", "", "", "", "", "", "", "30 m");
        var far = Render<CompetitionView>(p => p.Add(c => c.Id, 1000004));
        Assert.Equal(T("Comp.PodiumAt", "30 m"), far.Find("p.note").TextContent);
        Assert.EndsWith("1000004/leaderboard/2", far.Find("p.mine a").GetAttribute("href"));
        Assert.Empty(far.FindAll("tr.own"));
    }

    [Fact]
    public void ACompetitionThatCannotBeJoinedHasADisabledButton()
    {
        Fake(f => f.Details = Details(Comp(42, "Shut Hunt", joinable: false), false));
        var button = Render<CompetitionView>(p => p.Add(c => c.Id, 42)).Find("button.leave");
        Assert.Equal(T("Comp.CantJoin"), button.TextContent);
        Assert.True(button.HasAttribute("disabled"));
    }

    [Fact]
    public void AnEndedCompetitionAndOneWithoutDatesSayEnded()
    {
        var ended = Comp(43, "Old Hunt", status: null) with { Start = DateTime.UtcNow.AddDays(-5), End = DateTime.UtcNow.AddDays(-1) };
        var f = Fake(f => f.Details = Details(ended));
        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 43));
        Assert.Contains(T("Comp.ChipStatus", T("Comp.StateEnded")), cut.Find(".chips").TextContent);
        Assert.Contains(T("Comp.StateEnded"), cut.Find("dl.stats .wide dd").TextContent);

        var running = Comp(44, "Running Hunt", status: "Started") with { Start = DateTime.UtcNow.AddHours(-2), End = DateTime.UtcNow.AddHours(3) };
        f.Details = Details(running);
        var cut2 = Render<CompetitionView>(p => p.Add(c => c.Id, 44));
        Assert.Contains(T("Comp.ChipStatus", T("Comp.StateOngoing")), cut2.Find(".chips").TextContent);
        Assert.Contains(T("Comp.EndsIn"), cut2.Find("dl.stats").TextContent);

        var undated = Comp(45, "Undated") with { Start = null, End = null };
        f.Details = Details(undated);
        var cut3 = Render<CompetitionView>(p => p.Add(c => c.Id, 45));
        Assert.Contains(T("Comp.ChipStatus", T("Comp.StateEnded")), cut3.Find(".chips").TextContent);
    }

    [Fact]
    public void TheLeaderboardTabListsTheEntrantsAndPagesThem()
    {
        var f = Fake(f =>
        {
            f.Details = Details(Comp(46, "Board Hunt"), true);
            f.Participants = new([new(21, "AnnaTest", "150.0000"), new(22, "BoTest", "149.0000")], 2, 3, 45);
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 46).Add(c => c.PageNo, 2));

        Assert.Contains("participants 2", f.Calls);
        Assert.Equal(T("Comp.Participants", 45), cut.Find("h3").TextContent);
        var rows = cut.Find("table.board tbody").QuerySelectorAll("tr");
        Assert.Equal(2, rows.Length);
        Assert.Equal(["21", "AnnaTest", "150.0000"], rows[0].QuerySelectorAll("td").Select(td => td.TextContent));
        Assert.Equal("/profile/AnnaTest", rows[0].QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal("/competitions/details/46/leaderboard/3", cut.Find("nav.pager a[aria-label]:last-child").GetAttribute("href"));
        Assert.Contains("active", cut.FindAll("ul.tabs.pills li")[1].ClassList);
    }

    [Fact]
    public void ALeaderboardWithNoEntrantsSaysSo()
    {
        Fake(f => f.Details = Details(Comp(47, "Empty Hunt")));
        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 47).Add(c => c.Tab, "leaderboard"));
        Assert.Equal(T("Comp.NoResults"), cut.Find("h3 + p").TextContent);
        Assert.Empty(cut.FindAll("table"));
    }

    [Fact]
    public void TheHistoryTabGroupsTheEarlierRunsByYear()
    {
        Fake(f =>
        {
            f.Details = Details(Comp(48, "Monthly Hunt"));
            f.History = [new(2026, "September", [(29, 4801), (5, 4802)]), new(2026, "August", [(8, 4803)]), new(2025, "December", [(1, 4804)])];
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 48).Add(c => c.Tab, "history"));

        Assert.Equal(["2026", "2025"], cut.FindAll("h5.year").Select(h => h.TextContent));
        var months = cut.FindAll("p.month");
        Assert.Equal(3, months.Count);
        Assert.Equal(["/competitions/details/4801", "/competitions/details/4802"], months[0].QuerySelectorAll("a").Select(a => a.GetAttribute("href")!));
        Assert.Equal(["29", "5"], months[0].QuerySelectorAll("a").Select(a => a.TextContent));
        Assert.Contains("active", cut.FindAll("ul.tabs.pills li")[2].ClassList);
    }

    [Fact]
    public void TheLeaguePageHasNoHistoryAndItsLinksStayInTheLeague()
    {
        Fake(f =>
        {
            f.Details = Details(Comp(49, "Weekly Hunt"));
            f.Participants = new([new(1, "AnnaTest", "9")], 1, 2, 30);
            f.History = [new(2026, "September", [(29, 4901)])];
        });
        Nav.NavigateTo("/community-league/49");

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 49).Add(c => c.Tab, "leaderboard"));

        Assert.Equal(2, cut.FindAll("ul.tabs.pills li").Count);
        Assert.Equal("/community-league/49/leaderboard/2", cut.Find("nav.pager a[aria-label]").GetAttribute("href"));

        // the history tab does not exist in the league: its address shows the overview
        var other = Render<CompetitionView>(p => p.Add(c => c.Id, 49).Add(c => c.Tab, "history"));
        Assert.Empty(other.FindAll("p.month, h5.year"));
        Assert.DoesNotContain(T("Comp.History"), other.FindAll("h3").Select(h => h.TextContent));
        Assert.Single(other.FindAll("h3.prizes-title")); // the overview
    }

    static CompetitionRule Rule(bool lowest = false, string metric = "score", long? client = null) => new(18, client, "Reindeer", [new(90, "Clarice")], "male", [new(6, "Hemmeldal")], ["bow"], ["crossbow"], metric, lowest, 1);

    static Competition Live(long id, string name, string status, Standing? own = null, CompetitionRule? rule = null) =>
        new(id, name, "board", ["Reindeer"], "", null, 0, status == "Upcoming" ? Soon : DateTime.UtcNow.AddDays(-1), Later, status, false, Rule: rule ?? Rule(), Own: own);

    [Fact]
    public void TheServersListShowsThePlaceInsteadOfPlayersAndButtonsAndHasNoEnrolledBlockFilterOrLeagueTab()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Upcoming = [Live(1000001, "Top Reindeer", "Started", new(4, "812.34")), Live(1000002, "Clarice", "Started", rule: Rule(lowest: true)), Live(1000003, "Yule Cat", "Upcoming")];
        });

        var cut = Render<Competitions>();

        Assert.Empty(cut.FindAll("h4.enrolled, .filter"));
        Assert.Equal([T("Comp.StateOngoing"), T("Comp.StatusUpcoming")], cut.FindAll("h3.group").Select(h => h.TextContent));  // running first, the upcoming after
        Assert.Empty(cut.FindAll("p.intro"));  // entry is a property of each competition, not of the page
        Assert.Equal([T("Comp.OpenEntryTag"), T("Comp.OpenEntryTag"), T("Comp.OpenEntryTag")], cut.FindAll(".tags .open").Select(t => t.TextContent));
        Assert.DoesNotContain(T("Comp.Tab.League"), cut.Markup);
        Assert.Contains(T("Comp.Current"), cut.Find("ul.tabs").TextContent);
        var heads = cut.FindAll("table.all thead th").Select(h => h.TextContent).Distinct();
        Assert.DoesNotContain(T("Comp.Players"), heads);
        Assert.DoesNotContain(T("Comp.Action"), heads);
        Assert.Equal(T("Comp.YourPosition"), heads.Last());
        Assert.Empty(cut.FindAll("table.all button"));
        var rows = cut.FindAll("table.all tbody tr");
        Assert.Equal("4 (812.34)", rows[0].QuerySelectorAll("td").Last().TextContent);
        Assert.Equal(T("Comp.NotRanked"), rows[1].QuerySelectorAll("td").Last().TextContent);  // running, not ranked
        Assert.Equal("", rows[2].QuerySelectorAll("td").Last().TextContent);                   // upcoming
        Assert.Contains(T("Comp.Starts"), rows[2].TextContent);
        Assert.Contains(T("Comp.Ends"), rows[0].TextContent);
        Assert.Contains(T("Comp.Scoring.score.lowest"), rows[1].TextContent);
        Assert.Equal("/competitions/details/1000001", rows[0].QuerySelector("a")!.GetAttribute("href"));
    }

    [Fact]
    public void TheServersDetailsHaveRulesPrizesWithTrophiesAndNoButtonAttemptsOrHistory()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Live(1000003, "Closest Cat", "Started", new(3, "13 m"), Rule(lowest: true, metric: "distance")), false, "", 3, "13 m", 0, 0,
                [new(400, 0, true, "trophy-gold", 1), new(200, 0, false, null, 2), new(0, 0, false, null, 3)], "", "", "", "", "", "", "");
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000003));

        Assert.Empty(cut.FindAll("button.leave, .hero .art"));
        Assert.DoesNotContain(T("Comp.Attempts"), cut.Markup);
        Assert.DoesNotContain(T("Comp.Disclaimer"), cut.Markup);
        Assert.Equal([T("Comp.Leaderboard"), T("Comp.Rules")], cut.FindAll("ul.tabs.pills li").Select(li => li.TextContent.Trim()));  // no history, the board first
        Assert.Contains(T("Comp.Scoring.distance.lowest"), cut.Find(".hero").TextContent);
        var stats = cut.Find("dl.stats").TextContent;
        Assert.Contains("13 m", stats);
        Assert.Contains(T("Comp.YourResult"), stats);
        Assert.DoesNotContain(T("Comp.Players"), stats);
        Assert.Single(cut.FindAll("ul.prizes img, ul.prizes .asset-slot"));  // one place has a trophy
        Assert.DoesNotContain(T("Comp.Species", "Reindeer"), cut.Markup);   // the rules are on their own tab
        cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000003).Add(c => c.Tab, "rules"));
        Assert.Contains(T("Comp.Species", "Reindeer"), cut.Markup);
        Assert.Contains(T("Comp.Reserves", "Hemmeldal"), cut.Markup);
        Assert.Contains(T("Comp.Coats", "Clarice"), cut.Markup);
        Assert.Contains(T("Comp.Gender", T("Comp.Male")), cut.Markup);
        Assert.Contains(T("Comp.WeaponsOnly", T("Comp.Weapon.bow")) + " " + T("Comp.WeaponsNot", T("Comp.Weapon.crossbow")), cut.Markup);
    }

    [Fact]
    public void TheServersLeaderboardSaysWhenTheLowestWinsMarksTheOwnRowAndLinksTheKill()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Live(1000003, "Closest Cat", "Started", new(2, "20 m"), Rule(lowest: true, metric: "distance")), false, "", 2, "20 m", 0, 0, [], "", "", "", "", "", "", "");
            f.Participants = new([new(1, "Ann", "10 m", "avatar-3", 99, DateTimeOffset.UtcNow), new(2, "Me", "20 m", Avatars.Default, 0, null)], 1, 1, 2);
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000003).Add(c => c.Tab, "leaderboard"));

        Assert.Contains(T("Comp.ResultLowest"), cut.Find("table.board thead").TextContent);
        var rows = cut.FindAll("table.board tbody tr");
        Assert.Equal(["", "own"], rows.Select(r => r.ClassName ?? ""));
        Assert.Equal([null, "true"], rows.Select(r => r.GetAttribute("aria-current")));
        Assert.Equal("/profile/Ann/score/99", rows[0].QuerySelectorAll("a")[1].GetAttribute("href"));
        Assert.Equal("10 m", rows[0].QuerySelectorAll("a")[1].TextContent);
        Assert.Empty(rows[1].QuerySelectorAll("a").Where(a => a.GetAttribute("href")!.Contains("/score/")));  // no kill, no link
    }

    [Fact]
    public void ThePrizeSaysEveryCurrencyPaidAndTheMedalIsThePlaceNotTheListPosition()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Live(1000001, "Top Reindeer", "Started", null, Rule(client: 62)), false, "", null, "", 0, 0,
                [new(600, 100, true, "trophy-gold", 1), new(0, 0, false, null, 2), new(0, 250, false, null, 3)], "", "", "", "", "", "", "");
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000001).Add(c => c.Tab, "rules"));

        var items = cut.FindAll("ul.prizes li");
        Assert.Equal(2, items.Count);  // the place that wins nothing is not listed
        Assert.Equal(["1", "3"], items.Select(li => li.QuerySelector(".medal")!.TextContent));
        Assert.Equal(["m1", "m3"], items.Select(li => li.QuerySelector(".medal")!.ClassList.Last()));
        Assert.Equal(T("Comp.PrizeEmsGmsTrophy", 600, 100), items[0].TextContent.Trim()[1..].Trim());
        Assert.Equal(T("Comp.PrizeGms", 250), items[1].TextContent.Trim()[1..].Trim());
        Assert.Contains(T("Comp.Variant"), cut.Find("p.rule").TextContent);  // the variant of the species only
    }

    [Fact]
    public void AnUpcomingServerCompetitionHasNoBoardAndOpensOnItsRulesWithTheEntryNote()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Live(1000004, "Yule Cat", "Upcoming"), false, "", null, "", 0, 0, [new(100, 0, false, null, 1)], "", "", "", "", "", "", "");
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000004).Add(c => c.Tab, "leaderboard"));

        Assert.Empty(cut.FindAll("ul.tabs.pills, table.board"));
        Assert.Contains(T("Comp.StartsIn"), cut.Find("dl.stats").TextContent);
        Assert.Equal(T("Comp.OpenEntry"), cut.Find("p.note").TextContent);
        Assert.Contains(T("Comp.Species", "Reindeer"), cut.Markup);  // the rules
    }

    [Fact]
    public void ARankedPlayerOutsideThePodiumSeesWhereTheThirdPlaceIsAndWhereTheirOwnPageIs()
    {
        var rows = Enumerable.Range(1, 3).Select(n => new Participant(n, "P" + n, (900 - n * 10).ToString())).ToArray();
        Fake(f =>
        {
            f.Auto = true;
            f.Participants = new(rows, 1, 3, 60);
            f.Details = new(Live(1000001, "Top Reindeer", "Started", new(45, "500")), false, "", 45, "", 0, 0, [], "", "", "", "", "", "", "");
        });

        var far = Render<CompetitionView>(p => p.Add(c => c.Id, 1000001).Add(c => c.PageNo, 1));

        Assert.Equal(T("Comp.PodiumAt", "870"), far.Find("p.note").TextContent);
        Assert.Equal("/competitions/details/1000001/leaderboard/3", far.Find("p.mine a").GetAttribute("href"));  // place 45 is on page 3 of 20 a page
    }

    [Fact]
    public void ARunningCompetitionWithNoRankedPlayerTellsHowToEnterAndHasAnEmptyBoard()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Live(1000002, "Clarice", "Started"), false, "", null, "", 0, 0, [], "", "", "", "", "", "", "");
        });
        var none = Render<CompetitionView>(p => p.Add(c => c.Id, 1000002));

        Assert.Equal(T("Comp.NotRankedHint"), none.Find("p.note").TextContent);
        Assert.Equal(T("Comp.BoardEmpty"), none.Find("p.empty").TextContent);
        Assert.DoesNotContain(T("Comp.Participants", 0), none.Markup);
    }

    static Competition Over(long id, string name, Standing? own = null) =>
        new(id, name, "board", ["Reindeer"], "", null, 0, DateTime.UtcNow.AddDays(-10), DateTime.UtcNow.AddDays(-1), "Finished", false, Rule: Rule(), Own: own);

    [Fact]
    public void AnEndedCompetitionShowsItsEndDateAndTheFinisherOnThePodium()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Over(1000006, "Fox Cup", new(2, "700")), false, "", 2, "700", 0, 0, [new(100, 0, false, null, 2)], "", "", "", "", "", "", "");
        });
        var podium = Render<CompetitionView>(p => p.Add(c => c.Id, 1000006));

        Assert.Equal(T("Comp.FinishedOnPodium"), podium.Find("p.note").TextContent);
        Assert.DoesNotContain(T("Comp.EndsIn"), podium.Find("dl.stats").TextContent);
        Assert.Contains(T("Comp.StateEnded"), podium.Find("dl.stats dt").TextContent);
        Assert.Equal("true", podium.Find("ul.prizes li.own").GetAttribute("aria-current"));
        Assert.Equal(T("Comp.You"), podium.Find("ul.prizes li.own .you").TextContent);
    }

    [Fact]
    public void AnEndedCompetitionTheNonEntrantDidNotTakePartInHasAnEndedEmptyBoardAndNoOwnPrize()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Over(1000009, "Moose Cup"), false, "", null, "", 0, 0, [new(100, 0, false, null, 1)], "", "", "", "", "", "", "");
        });
        var none = Render<CompetitionView>(p => p.Add(c => c.Id, 1000009));

        Assert.Equal(T("Comp.DidNotTake"), none.Find("p.note").TextContent);
        Assert.Equal(T("Comp.BoardEmptyEnded"), none.Find("p.empty").TextContent);
        Assert.Empty(none.FindAll("ul.prizes li.own, ul.prizes .you"));
    }

    [Fact]
    public void ARankedPlayerOnPageTwoSeesThePodiumFromPageOneAndNoLinkToThePageTheyAreOn()
    {
        var first = Enumerable.Range(1, 20).Select(n => new Participant(n, "P" + n, (900 - n * 10).ToString())).ToArray();
        var second = Enumerable.Range(21, 5).Select(n => new Participant(n, n == 23 ? "Me" : "P" + n, (900 - n * 10).ToString())).ToArray();
        var f = Fake(f =>
        {
            f.Auto = true;
            f.ParticipantPages = new() { [1] = new(first, 1, 2, 25), [2] = new(second, 2, 2, 25) };
            f.Details = new(Live(1000007, "Fox Sprint", "Started", new(23, "670")), false, "", 23, "670", 0, 0, [], "", "", "", "", "", "", "");
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000007).Add(c => c.PageNo, 2));

        Assert.Equal(T("Comp.PodiumAt", "870"), cut.Find("p.note").TextContent);
        Assert.Equal(["participants 1", "participants 2"], f.Calls);  // two reads, the first of them the cached podium page
        Assert.Empty(cut.FindAll("p.mine"));
        Assert.Equal("own", cut.Find("table.board tr[aria-current]").ClassName);
    }

    [Fact]
    public void AnUnknownTabOpensTheServersDefaultTabAndHighlightsIt()
    {
        Fake(f =>
        {
            f.Auto = true;
            f.Details = new(Live(1000001, "Top Reindeer", "Started"), false, "", null, "", 0, 0, [], "", "", "", "", "", "", "");
        });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, 1000001).Add(c => c.Tab, "nonsense"));

        Assert.Equal(T("Comp.Leaderboard"), cut.Find("ul.tabs.pills li.active").TextContent);
        Assert.Contains(T("Comp.BoardEmpty"), cut.Markup);
    }

    [Fact]
    public void LargeIdsOpenThePage()
    {
        const long id = 3_000_000_000;
        Fake(f => { f.Auto = true; f.Details = new(Live(id, "Big Id", "Started"), false, "", null, "", 0, 0, [], "", "", "", "", "", "", ""); });

        var cut = Render<CompetitionView>(p => p.Add(c => c.Id, id));

        Assert.Equal("Big Id", cut.Find("h1").TextContent);
    }
}
