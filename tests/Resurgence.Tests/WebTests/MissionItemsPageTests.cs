using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The mission items tool and the permitted ammunition tool on the mock's data: the mock player owns the Blue Test Rifle (item 0) and nothing else the missions need; its packs are Test Deer, Boar, Fox, Duck and Bear.</summary>
public sealed class MissionItemsPageTests : UiContext
{
    static string[] Texts(IEnumerable<AngleSharp.Dom.IElement> list) => [.. list.Select(e => e.TextContent.Trim())];

    static AngleSharp.Dom.IElement Item(IRenderedComponent<MissionItems> cut, string name) => cut.FindAll("button.item").Single(b => b.QuerySelector(".name")!.TextContent.Trim().TrimStart('*', ' ').StartsWith(name));

    [Fact]
    public void TheItemsAreListedA_ToZWithTheirUsesAndCostAndTheOwnedOneIsMarked()
    {
        var cut = Render<MissionItems>();

        Assert.Equal(["Test Ball", "Test Carbine", "Test Dot", "Test Longbow", "Test Muzzleloader", "Test Pistol", "Test Revolver", "Test Rifle", "Test Round", "Test Scope", "Test Shotgun", "Test Slug Shells", "Test Tracer Arrows"],
            cut.FindAll("button.item .name").Select(n => n.TextContent.Trim().TrimStart('*', ' ').Replace("Owned", "")));
        var rifle = Item(cut, "Test Rifle");
        Assert.Contains("owned", rifle.ClassList);
        Assert.True(rifle.HasAttribute("disabled"));  // owned: nothing to try
        Assert.Equal(["5", "20400", "0"], rifle.QuerySelectorAll(".num").Select(n => n.TextContent.Trim()));  // uses (Test Deer 02 to 05 and Test Bear 04), cost, earns
    }

    [Fact]
    public void ClickingAnItemTriesItAndTheSummaryFollows()
    {
        var cut = Render<MissionItems>();
        Assert.Equal("Select Essentials", cut.Find(".summary .btn").TextContent.Trim());
        Assert.Equal("0", cut.Find(".summary b").TextContent);

        Item(cut, "Test Round").Click();

        Assert.Contains("bought", Item(cut, "Test Round").ClassList);
        Assert.Equal("510", cut.Find(".summary b").TextContent);  // its gm$ price
        Assert.Equal("Reset Items", cut.Find(".summary .btn").TextContent.Trim());
        cut.Find(".summary .btn").Click();
        Assert.Equal("0", cut.Find(".summary b").TextContent);
        Assert.DoesNotContain("bought", Item(cut, "Test Round").ClassList);
    }

    [Fact]
    public void AnAnimalNamedInAnObjectiveCanBeFocusedAndCarriesItsCardWithoutChangingTheText()
    {
        var cut = Render<MissionItems>();
        cut.FindAll(".pack")[0].QuerySelectorAll("button.box")[1].Click();  // Test Deer 02 stays open

        var name = cut.Find(".mtip li .animal");
        Assert.Equal("0", name.GetAttribute("tabindex"));
        var card = name.QuerySelector("[role=tooltip]")!;
        Assert.Equal(card.Id, name.GetAttribute("aria-describedby"));
        Assert.Equal("Test Deer", card.QuerySelector("b")!.TextContent);
        Assert.Contains("Score: 25 to 215", card.TextContent);
        Assert.Contains("Worth a taxidermy from 196", card.TextContent);
        Assert.Contains($"Harvest a {name.TextContent} animal", cut.Find(".mtip li").TextContent);  // no space lost or added around the name
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]  // also an earlier server
    public void ASinglePlayerMissionSaysInItsBoxAndInTheAgendaThatItCountsInSoloHuntsOnly(bool solo)
    {
        var mission = new NeedMission(1082, "Test Duck 02", 200, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [1])])], Solo: solo);
        Services.AddSingleton<IMissionsService>(new MockMissionsService("missionitems:many"));
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082])], [mission], [new(1, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false)])));
        var cut = Render<MissionItems>();
        string[] said = solo ? ["This mission counts in solo hunts only."] : [];

        Box(cut, "Test Duck 02").Click();
        OpenAgenda(cut);

        Assert.Equal(said, cut.FindAll(".mtip .solo").Select(e => e.TextContent));
        Assert.Equal(said, cut.FindAll(".agenda article.open .solo").Select(e => e.TextContent));
    }

    [Fact]
    public void AnAnimalTheTitleDoesNotShowIsNamedAfterItWithTheSameCard()
    {
        // an inflected name: the server marks nothing in the title and lists the rule's animal
        var mission = new NeedMission(1082, "Test Duck 02", 200, 0, [], [new(0, "Ejts el egy rókát", [new("weapon", [1])], Unnamed: [1])]);
        Services.AddSingleton<IMissionsService>(new MockMissionsService("missionitems:many"));
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082])], [mission], [new(1, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false)], [new(1, "Róka", 4, 34, 31)])));
        var cut = Render<MissionItems>();

        Box(cut, "Test Duck 02").Click();

        var chip = cut.Find(".mtip li .animal");
        Assert.Equal("0", chip.GetAttribute("tabindex"));
        var card = chip.QuerySelector("[role=tooltip]")!;
        Assert.Equal(card.Id, chip.GetAttribute("aria-describedby"));
        Assert.Contains("Score: 4 to 34", card.TextContent);
        Assert.StartsWith("Ejts el egy rókát Róka", cut.Find(".mtip li").TextContent.Trim());  // the text whole, the name after it
    }

    [Fact]
    public void AMarkedNameAndALabelForAnotherAnimalShareAnObjective()
    {
        var mission = new NeedMission(1082, "Test Duck 02", 200, 0, [], [new(0, "Erlege einen Hirsch oder Füchse", [new("weapon", [1])], Animals: [new(13, 6, 1)], Unnamed: [5])]);
        Services.AddSingleton<IMissionsService>(new MockMissionsService("missionitems:many"));
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082])], [mission], [new(1, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false)],
            [new(1, "Hirsch", 4, 34, 31), new(5, "Fuchs", 12, 24, 22.8)])));
        var cut = Render<MissionItems>();
        Box(cut, "Test Duck 02").Click();

        var names = cut.FindAll(".mtip li .animal");
        Assert.Equal(["Hirsch", "Fuchs"], names.Select(n => n.QuerySelector("[role=tooltip] b")!.TextContent));
        Assert.Equal([false, true], names.Select(n => n.ClassList.Contains("chip")));
        Assert.StartsWith("Erlege einen Hirsch", cut.Find(".mtip li").TextContent.Trim());
    }

    [Fact]
    public void HoveringAnItemMakesTheMissionsThatUseItFlash()
    {
        var cut = Render<MissionItems>();
        Assert.Empty(cut.FindAll("button.box.flash"));

        Item(cut, "Test Shotgun").MouseEnter();
        Assert.Contains("flash", Box(cut, "Test Boar 03").ClassList);
        Assert.DoesNotContain("flash", Box(cut, "Test Boar 04").ClassList);  // needs no shotgun

        Item(cut, "Test Longbow").MouseEnter();  // only Test Fox 02 and 03 need it, and the player completed them
        Assert.Empty(cut.FindAll("button.box.flash"));
    }

    [Fact]
    public void APackHidesWithoutItsItemsAndComesBack()
    {
        var cut = Render<MissionItems>();
        Assert.Equal(5, cut.FindAll(".pack").Count);
        var before = cut.FindAll("button.item").Count;

        cut.FindAll(".pack").Single(p => p.QuerySelector(".packname span")!.TextContent == "Test Bear").QuerySelector("button.hide")!.Click();

        Assert.Equal(4, cut.FindAll(".pack").Count);
        Assert.Equal(before - 1, cut.FindAll("button.item").Count);  // only Test Bear needed the Muzzleloader
        cut.Find(".hiddenpacks .btn").Click();
        Assert.Equal(5, cut.FindAll(".pack").Count);
        Assert.Equal(before, cut.FindAll("button.item").Count);
    }

    [Fact]
    public void ClickingAMissionOpensItsObjectivesWithTheItemsItNeedsAndTheReserveOutlinesTheMissionsThere()
    {
        var cut = Render<MissionItems>();
        var five = cut.FindAll("button.box").Single(b => b.GetAttribute("aria-label")!.StartsWith("Test Deer 05"));
        Assert.Contains("partlylocked", five.ClassList);  // it has the rifle, not the round or the scope

        five.Click();

        Assert.Contains("Test Rifle", cut.Find(".mtip").TextContent);
        Assert.Contains("Test Scope", cut.FindAll(".mtip .need").Last().TextContent);
        cut.FindAll(".reserves input[type=radio]").Single(r => r.ParentElement!.TextContent.Contains("Reserve 04")).Change(true);
        Assert.Equal(5, cut.FindAll("button.box.outline").Count);  // Boar 05, Duck 01 to 04
    }

    static AngleSharp.Dom.IElement Box(IRenderedComponent<MissionItems> cut, string title) => cut.FindAll("button.box").Single(b => b.GetAttribute("aria-label")!.StartsWith(title));

    [Fact]
    public void AnActiveMissionShowsItsObjectivesDoneAndWhereTheNextOneIsAndANotActivatedOneIsMarked()
    {
        var cut = Render<MissionItems>();
        var active = Box(cut, "Test Deer 02");
        Assert.Contains("act", active.ClassList);
        Assert.Contains("--p:50%", active.GetAttribute("style"));  // one of two objectives done
        Assert.Contains("avail", Box(cut, "Test Deer 01").ClassList);  // available: not activated
        Assert.DoesNotContain("act", Box(cut, "Test Deer 03").ClassList);  // locked: neither
        Assert.Contains("done", Box(cut, "Test Fox 01").ClassList);  // the third pack is completed

        active.Click();

        var tip = cut.Find(".mtip");
        Assert.Contains("Active", tip.QuerySelector(".state")!.TextContent);
        Assert.Contains("1 of 2 objectives done", tip.TextContent);
        Assert.Single(tip.QuerySelectorAll("li.ok"));  // the first objective
        Assert.Equal(["", "Progress: 3 of 5"], tip.QuerySelectorAll("li").Select(l => l.QuerySelector(".progress")?.TextContent ?? ""));
        Assert.Equal("Next objective: Reserve 01", tip.QuerySelector(".where")!.TextContent.Trim());
    }

    [Fact]
    public void TheAgendaListsTheActiveMissionsWithTheirNextObjectiveAndTheReserveNarrowsIt()
    {
        var cut = Render<MissionItems>();
        cut.FindAll("button.btn").Single(b => b.GetAttribute("aria-expanded") is not null).Click();
        Assert.Equal(2, cut.FindAll(".agenda article").Count);  // Test Deer 02 and Test Boar 02
        Assert.Equal(["Progress: 3 of 5", "Progress: 0 of 5"], cut.FindAll(".agenda .progress").Select(p => p.TextContent));

        cut.FindAll(".reserves input[type=radio]").Single(r => r.ParentElement!.TextContent.Contains("Reserve 03")).Change(true);

        Assert.Single(cut.FindAll(".agenda article"));  // the boar's is in Reserve 03
        Assert.Contains("Test Boar 02", cut.Find(".agenda article h4").TextContent);
    }

    void Crowded()
    {
        Services.AddSingleton<IMissionsService>(new MockMissionsService("missionitems:many"));  // eight packs have a mission under way
        Services.AddSingleton<IMissionItemsService>(new MockMissionItemsService("missionitems:many"));
    }

    static void OpenAgenda(IRenderedComponent<MissionItems> cut) => cut.FindAll("button.btn").Single(b => b.GetAttribute("aria-expanded") is not null).Click();

    [Fact]
    public void AnAgendaOfMoreThanFiveMissionsStartsAsOneLineEachAndCollapseAllAndExpandAllFlipThemAll()
    {
        Crowded();
        var cut = Render<MissionItems>();
        OpenAgenda(cut);
        Assert.Equal(8, cut.FindAll(".agenda article").Count);
        Assert.Empty(cut.FindAll(".agenda article ol"));  // folded: pack, number, name, gm$
        var line = cut.Find(".agenda article .fold");
        Assert.Equal("false", line.GetAttribute("aria-expanded"));
        Assert.Equal(["Test Deer", "2", "Test Deer 02", "200 gm$"], line.QuerySelectorAll(".pk, .no, .ti, .gms").Select(e => e.TextContent.Trim()));
        Assert.Equal("Expand all", cut.Find(".agendabar .btn").TextContent.Trim());

        cut.Find(".agendabar .btn").Click();
        Assert.Equal(8, cut.FindAll(".agenda article ol").Count);
        Assert.Equal("Collapse all", cut.Find(".agendabar .btn").TextContent.Trim());

        cut.Find(".agenda article .fold").Click();  // one line folds on its own, the button still offers to collapse the rest
        Assert.Equal(7, cut.FindAll(".agenda article ol").Count);
        Assert.Equal("Collapse all", cut.Find(".agendabar .btn").TextContent.Trim());
        cut.Find(".agendabar .btn").Click();
        Assert.Empty(cut.FindAll(".agenda article ol"));
    }

    [Fact]
    public void AnAgendaOfFiveOrFewerMissionsStartsOpenAndTheArrowsLookAtTheOtherMissionsOfThePack()
    {
        var cut = Render<MissionItems>();
        OpenAgenda(cut);
        Assert.Equal(2, cut.FindAll(".agenda article ol").Count);
        Assert.Equal("Collapse all", cut.Find(".agendabar .btn").TextContent.Trim());
        var deer = () => cut.FindAll(".agenda article")[0];

        deer().QuerySelector(".step button:last-child")!.Click();
        Assert.Equal(["3", "Test Deer 03", "300 gm$"], deer().QuerySelectorAll(".no, .ti, .gms").Select(e => e.TextContent.Trim()));
        deer().QuerySelector(".step button:first-child")!.Click();
        deer().QuerySelector(".step button:first-child")!.Click();
        Assert.Equal("Test Deer 01", deer().QuerySelector(".ti")!.TextContent);
        Assert.True(deer().QuerySelector(".step button:first-child")!.HasAttribute("disabled"));  // the pack's first
    }

    [Fact]
    public void TheChecklistListsWhatTheAgendaMissionsStillNeedOnTheReserveAndTicksWhatIsOwned()
    {
        Crowded();
        var cut = Render<MissionItems>();
        OpenAgenda(cut);
        Assert.Equal("Needed for these missions", cut.Find(".needed h4").TextContent);
        var all = Texts(cut.FindAll(".needed li"));

        cut.FindAll(".reserves input[type=radio]").Single(r => r.ParentElement!.TextContent.Contains("Reserve 04")).Change(true);

        Assert.Equal("Needed on this reserve", cut.Find(".needed h4").TextContent);
        var here = Texts(cut.FindAll(".needed li"));
        Assert.NotEmpty(here);
        Assert.True(here.Length < all.Length);
        Assert.Subset(all.ToHashSet(), here.ToHashSet());
    }

    [Fact]
    public void TheAgendaPageOpensOnItsOwnWithTheReserveOfTheLinkAndTheLinkCarriesTheChosenReserve()
    {
        var cut = Render<MissionItems>();
        cut.FindAll(".reserves input[type=radio]").Single(r => r.ParentElement!.TextContent.Contains("Reserve 03")).Change(true);
        Assert.Equal("/missions/items/agenda?reserve=Reserve%2003", cut.Find("a[href^='/missions/items/agenda']").GetAttribute("href"));
        Assert.Equal("_blank", cut.Find("a[href^='/missions/items/agenda']").GetAttribute("target"));  // the website: a window of its own

        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/missions/items/agenda?reserve=Reserve%2003");
        var page = Render<MissionItems>();

        Assert.Empty(page.FindAll(".tool, .packs"));  // the agenda alone
        Assert.Single(page.FindAll(".fullagenda .agenda article"));  // the boar's is in Reserve 03
        Assert.Contains("Reserve 03", page.Find(".reserves input:checked").ParentElement!.TextContent);
        Assert.Equal("/missions/items?reserve=Reserve%2003", page.Find("a.btn").GetAttribute("href"));
    }

    sealed class Fixed(MissionNeeds needs) : IMissionItemsService
    {
        public MissionNeeds? Needs = needs;  // null: the server does not answer
        public Task<MissionNeeds?> ItemsAsync() => Task.FromResult(Needs);
        public Task<PermittedAmmo?> AmmoAsync() => Task.FromResult<PermittedAmmo?>(null);
    }

    [Fact]
    public void TheChecklistTicksANeedByTheRuleOfTheMissionBoxesTheFinishItNamesAndAnUnlimitedAmmunition()
    {
        // the player owns the Blue Test Rifle (item 0); the mission needs its Camo finish and an unlimited ammunition no inventory row holds
        NeedItem[] items = [new(0, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false), new(1, "Test Rifle", "Camo", "weapon", 1300, 22100, true, false), new(40, "Test Free Round", "", "ammo", 0, 0, false, true)];
        var mission = new NeedMission(1082, "Test Duck 02", 200, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [1]), new("ammo", [40])]), new(1, "Harvest a second Duck animal", [])]);
        Services.AddSingleton<IMissionsService>(new MockMissionsService("missionitems:many"));  // its Test Duck 02 is under way, nothing done
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082])], [mission], items)));
        var cut = Render<MissionItems>();
        OpenAgenda(cut);

        var lines = cut.FindAll(".needed li");
        Assert.Equal(["Test Free Round", "Test Rifle (Camo)"], Texts(lines).Select(t => t.Replace("Owned", "")));
        Assert.Equal([true, false], lines.Select(l => l.ClassList.Contains("ok")));
        Assert.Contains("partlylocked", Box(cut, "Test Duck 02").ClassList);  // the box agrees: one need met, one not
    }

    [Fact]
    public void ItemsOfOneGroupAreOneCardWhoseTooltipNamesEach()
    {
        NeedItem[] items = [new(102, "Test Revolver", "Silver", "weapon", 400, 7000, true, false, "Test Revolver"), new(101, "Test Magnum Revolver", "Custom", "weapon", 500, 8000, true, false, "Test Revolver")];
        var mission = new NeedMission(1082, "Test Duck 02", 200, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [101, 102])])]);
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082])], [mission], items)));

        var card = Assert.Single(Render<MissionItems>().FindAll("button.item"));

        Assert.Equal("Test Revolver", card.QuerySelector(".name")!.TextContent.Trim().TrimStart('*', ' '));  // the plain gun's, though the magnum has the lower id
        Assert.Equal("Test Magnum Revolver (Custom), Test Revolver (Silver)", card.GetAttribute("title"));
        Assert.Equal(["1", "7000", "200"], card.QuerySelectorAll(".num").Select(n => n.TextContent.Trim()));  // uses, the cheaper price, what either earns
    }

    [Fact]
    public async Task AMissionTheServerNoLongerListsLeavesAPageThatStaysOpen()
    {
        NeedItem[] items = [new(0, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false)];
        NeedMission Duck(int id, string title) => new(id, title, 200, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [0])])]);
        var service = new Fixed(new MissionNeeds([new(4, "Test Duck", [1082]), new(-1301, "Test Event", [1301])], [Duck(1082, "Test Duck 02"), Duck(1301, "Test Event")], items));
        Services.AddSingleton<IMissionItemsService>(service);
        var cut = Render<MissionItems>();
        Assert.Contains("Test Event", cut.Find("section.packs").TextContent);

        service.Needs = new([new(4, "Test Duck", [1082])], [Duck(1082, "Test Duck 02")], items);
        await cut.InvokeAsync(cut.Instance.Tick);

        Assert.DoesNotContain("Test Event", cut.Find("section.packs").TextContent);
    }

    // GET /account/missions of a server: mission 1082 in a pack, the event's 1301 in none, in the given state
    sealed class AccountMissions(string state) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent($$"""
                {"missions": [
                  {"id": 1082, "title": "Test Duck 02", "desc": "", "state": "locked", "objectives": [], "reward": "", "reserve": "", "species": "", "weapon": ""},
                  {"id": 1301, "title": "Test Event", "desc": "", "state": "{{state}}", "objectives": ["Harvest a Duck animal"], "reward": "", "reserve": "", "species": "", "weapon": ""}],
                 "groups": [{"id": 4, "title": "Test Duck", "desc": "", "favourite": false, "missions": [1082]}], "completed": 0, "auto_mission_activate": false, "activate_only_favourite": false, "hide_completed_favourite": false}
                """, System.Text.Encoding.UTF8, "application/json"),
        });
    }

    [Theory]
    [InlineData("completed", "abc", true)]
    [InlineData("active", "abc", false)]
    [InlineData("completed", null, false)]  // not signed in: nothing is asked
    public void AnEventsFinishedMissionIsDoneLikeAPacksOne(string state, string? cookie, bool done)
    {
        NeedItem[] items = [new(0, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false)];
        NeedMission Duck(int id, string title, long gms) => new(id, title, gms, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [0])])]);
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082]), new(-1301, "Test Event", [1301])], [Duck(1082, "Test Duck 02", 200), Duck(1301, "Test Event", 700)], items)));
        Services.AddSingleton<IMissionsService>(new ServerMissionsService(new HttpClient(new AccountMissions(state)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = cookie, Host = "site.test" }, Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerMissionsService>.Instance));

        var cut = Render<MissionItems>();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(done, Box(cut, "Test Event").ClassList.Contains("done"));
            Assert.Equal($"Earned so far: {(done ? 700 : 0)} gm$", cut.Find(".earned").TextContent.Trim());
        });
    }

    static readonly NeedItem[] Rifle = [new(0, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false)];

    static NeedMission DuckMission(int id, string title, DateTimeOffset? until = null) => new(id, title, 20000, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [0])])], until);

    static MissionNeeds Ducks() => new([new(4, "Test Duck", [1082])], [DuckMission(1082, "Test Duck 02")], Rifle);

    static MissionNeeds DucksAndEvent(DateTimeOffset? until = null) =>
        new([new(4, "Test Duck", [1082]), new(-1301, "Test Event", [1301])], [DuckMission(1082, "Test Duck 02"), DuckMission(1301, "Test Event", until)], Rifle);

    [Fact]
    public async Task AnEventThatStartsWhileThePageIsOpenDoesNotBreakItBeforeThePlayerIsReadAgain()
    {
        var service = new Fixed(Ducks());
        var missions = new Counting(new MockMissionsService("missionitems:many"));
        Services.AddSingleton<IMissionItemsService>(service);
        Services.AddSingleton<IMissionsService>(missions);
        var cut = Render<MissionItems>();

        service.Needs = DucksAndEvent();
        var held = new TaskCompletionSource();
        missions.Hold = held.Task;
        var tick = cut.InvokeAsync(cut.Instance.Tick);
        await cut.InvokeAsync(() => cut.Find("button.box").MouseEnter());  // renders while the player is being read

        Assert.Contains("long", Box(cut, "Test Event").ClassList);
        held.SetResult();
        await tick;
    }

    [Fact]
    public async Task AnEventsMissionLeavesAtTheEventsEndAlsoWhenTheListCannotBeReadAgain()
    {
        var end = new DateTimeOffset(2031, 3, 20, 0, 0, 0, TimeSpan.Zero);
        var time = new ManualTime { Now = end.AddMinutes(-1) };
        var service = new Fixed(DucksAndEvent(end));
        Services.AddSingleton<IMissionItemsService>(service);
        var cut = Render<MissionItems>(p => p.Add(x => x.Clock, time));
        cut.FindAll("button.hide").Last().Click();  // the event's pack, hidden
        Assert.NotEmpty(cut.FindAll(".hiddenpacks"));

        service.Needs = null;
        await cut.InvokeAsync(cut.Instance.Tick);
        Assert.NotEmpty(cut.FindAll(".hiddenpacks"));  // still running
        time.Now = end;
        await cut.InvokeAsync(cut.Instance.Tick);

        Assert.Empty(cut.FindAll(".hiddenpacks"));
        Assert.DoesNotContain("Test Event", cut.Find("section.packs").TextContent);
        Assert.Contains("Test Duck", cut.Find("section.packs").TextContent);
    }

    [Fact]
    public async Task AnEventsMissionTheServerStillListsStaysOnAPcWhoseClockRunsAhead()
    {
        var end = new DateTimeOffset(2031, 3, 20, 0, 0, 0, TimeSpan.Zero);
        Services.AddSingleton<IMissionItemsService>(new Fixed(DucksAndEvent(end)));
        var cut = Render<MissionItems>(p => p.Add(x => x.Clock, new ManualTime { Now = end.AddHours(1) }));

        await cut.InvokeAsync(cut.Instance.Tick);

        Assert.Contains("Test Event", cut.Find("section.packs").TextContent);
    }

    [Fact]
    public void TheNamesOfAnEitherOrNeedAreSeparateWords()
    {
        NeedItem[] items = [new(0, "Test Rifle", "Blue", "weapon", 1200, 20400, true, false), new(1, "Test Carbine", "", "weapon", 1300, 22100, true, false), new(2, "Test Pistol", "", "weapon", 100, 2000, true, false)];
        var mission = new NeedMission(1082, "Test Duck 02", 150, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [0, 1, 2])])]);
        Services.AddSingleton<IMissionsService>(new MockMissionsService("missionitems:many"));
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082])], [mission], items)));
        var cut = Render<MissionItems>();

        Box(cut, "Test Duck 02").Click();

        // an owned item's check mark (with its screen-reader word) stays on its name, then a space and the "or"
        Assert.Equal("Test Carbine or Test PistolOwned or Test RifleOwned", cut.Find(".need span").TextContent);
    }

    [Fact]
    public void TwoNeedsThatAcceptDifferentItemsOfTheSameNameStaySeparateInTheChecklist()
    {
        // two items of one name and no variant (ids 0 and 1: the player owns 0): the missions need each of them
        NeedItem[] items = [new(0, "Test Rifle", "", "weapon", 1200, 20400, true, false), new(1, "Test Rifle", "", "weapon", 1300, 22100, true, false)];
        var mission = new NeedMission(1082, "Test Duck 02", 200, 0, [], [new(0, "Harvest a Duck animal", [new("weapon", [0]), new("weapon", [1])]), new(1, "Harvest a second Duck animal", [])]);
        Services.AddSingleton<IMissionsService>(new MockMissionsService("missionitems:many"));
        Services.AddSingleton<IMissionItemsService>(new Fixed(new MissionNeeds([new(4, "Test Duck", [1082])], [mission], items)));
        var cut = Render<MissionItems>();
        OpenAgenda(cut);

        Assert.Equal([true, false], cut.FindAll(".needed li").Select(l => l.ClassList.Contains("ok")));
    }

    [Fact]
    public void TheAgendaViewFollowsTheAddressOnOneMountedPageAndTheReserveStaysInIt()
    {
        var cut = Render<MissionItems>();
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        Assert.NotEmpty(cut.FindAll(".tool"));

        nav.NavigateTo("/missions/items/agenda");  // the launcher's link: same component, no route parameter
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".fullagenda")));
        Assert.Empty(cut.FindAll(".tool"));

        cut.FindAll(".reserves input[type=radio]").Single(r => r.ParentElement!.TextContent.Contains("Reserve 03")).Change(true);  // the address follows the choice
        cut.WaitForAssertion(() => Assert.EndsWith("/missions/items/agenda?reserve=Reserve%2003", nav.Uri));
        Assert.Single(cut.FindAll(".agenda article"));

        nav.NavigateTo("/missions/items/agenda");  // no reserve in the address: no filter
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".agenda article").Count));
        Assert.Contains("None", cut.Find(".reserves input:checked").ParentElement!.TextContent);

        nav.NavigateTo("/missions/items");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".tool")));
    }

    [Fact]
    public void ThePageAloneKeepsThePacksHiddenInThePanel()
    {
        var cut = Render<MissionItems>();
        cut.FindAll(".pack").Single(p => p.QuerySelector(".packname span")!.TextContent == "Test Boar").QuerySelector("button.hide")!.Click();
        OpenAgenda(cut);
        Assert.Single(cut.FindAll(".agenda article"));
        var href = cut.Find("a[href^='/missions/items/agenda']").GetAttribute("href")!;
        Assert.Equal("/missions/items/agenda?hide=2", href);

        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(href);  // the website's new tab: a new instance
        var page = Render<MissionItems>();

        Assert.Single(page.FindAll(".fullagenda .agenda article"));
        Assert.Contains("Test Deer", page.Find(".agenda article").TextContent);
        Assert.Equal("/missions/items?hide=2", page.Find("a.btn").GetAttribute("href"));
    }

    sealed class Counting(IMissionsService inner) : IMissionsService
    {
        public int Reads;
        public Func<RegularMissions, RegularMissions>? Change;  // what happened on the server since
        public bool Fail;  // the server does not answer: the services give no missions
        public Task Hold = Task.CompletedTask;  // the answer waits for this
        public Task<IReadOnlyList<Mission>> ActiveAsync() => inner.ActiveAsync();
        public Task<DailyCalendar> DailyAsync() => inner.DailyAsync();
        public async Task<RegularMissions> RegularAsync() { Interlocked.Increment(ref Reads); await Hold; if (Fail) return new([], [], 0, 0, 0, 0, false, false, false); var read = await inner.RegularAsync(); return Change?.Invoke(read) ?? read; }
        public Task<Result> ActivateAsync(int id) => inner.ActivateAsync(id);
        public Task<Result> SetFavouriteAsync(int pack, bool favourite) => inner.SetFavouriteAsync(pack, favourite);
        public Task<Result> SetAutomaticAsync(string setting, bool on) => inner.SetAutomaticAsync(setting, on);
        public Task<Result> SetHideCompletedFavouriteAsync(bool hide) => inner.SetHideCompletedFavouriteAsync(hide);
        public Task<Result> ResumeStreakAsync() => inner.ResumeStreakAsync();
    }

    /// <summary>The server answers late, as it does: the page is the skeleton until then.</summary>
    sealed class Slow(IMissionItemsService inner) : IMissionItemsService
    {
        public Task Hold = Task.Delay(50);
        public async Task<MissionNeeds?> ItemsAsync() { await Hold; return await inner.ItemsAsync(); }
        public Task<PermittedAmmo?> AmmoAsync() => inner.AmmoAsync();
    }

    // the loop runs on its own thread without rendering: poll what it did, up to a generous limit (the wait ends as soon as it holds)
    static void Until(Func<bool> done, string what) => Assert.True(SpinWait.SpinUntil(done, TimeSpan.FromSeconds(10)), what);

    /// <summary>A clock whose timer ticks when the test fires it.</summary>
    sealed class ManualTime : TimeProvider
    {
        public ManualTimer? Timer;  // set when the page's loop has started
        public DateTimeOffset? Now;  // the time of day, when a test sets one
        public override DateTimeOffset GetUtcNow() => Now ?? base.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => Timer = new(callback, state);
    }

    sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // a page whose catalogue comes late (the real server) and whose refresh ticks are the test's; the missions service counts its reads
    (IRenderedComponent<MissionItems> Cut, Counting Missions, ManualTime Time) Open()
    {
        var counting = new Counting(new MockMissionsService());
        var time = new ManualTime();
        Services.AddSingleton<IMissionsService>(counting);
        Services.AddSingleton<IMissionItemsService>(new Slow(new MockMissionItemsService()));
        var cut = Render<MissionItems>(p => p.Add(x => x.Clock, time));
        Until(() => time.Timer is not null, "the refresh loop started");  // it starts once the data is there, whenever the server answers
        return (cut, counting, time);
    }

    [Fact]
    public void TheProgressIsReadAgainOnEveryTickEvenWhenTheServerAnsweredLate()
    {
        var (cut, counting, time) = Open();
        Assert.Equal(1, counting.Reads);  // the page's own

        time.Timer!.Fire();
        Until(() => counting.Reads == 2, $"{counting.Reads} reads, not 2");
        time.Timer.Fire();
        Until(() => counting.Reads == 3, $"{counting.Reads} reads, not 3");
    }

    [Fact]
    public async Task WhileAGameRunsEverySecondPeriodReadsAndTheGamesEndReadsAtOnce()
    {
        var (cut, counting, _) = Open();
        var game = Services.GetRequiredService<RunningGame>();

        var run = game.Started();
        foreach (var reads in new[] { 1, 2, 2, 3 })  // every second period: a minute of the 30 s ones
        {
            await cut.InvokeAsync(cut.Instance.Tick);
            Assert.Equal(reads, counting.Reads);
        }

        game.Ended(run);  // the end reads once
        Until(() => counting.Reads == 4, "the game's end read the progress");
        await cut.InvokeAsync(cut.Instance.Tick);  // and every period reads again
        Assert.Equal(5, counting.Reads);
    }

    [Fact]
    public void AMissionMessageDuringAHuntShowsTheCompletionAndKeepsWhatThePlayerChose()
    {
        var (cut, counting, _) = Open();
        cut.FindAll(".reserves input[type=radio]").Single(r => r.ParentElement!.TextContent.Contains("Reserve 04")).Change(true);
        OpenAgenda(cut);
        var game = Services.GetRequiredService<RunningGame>();
        game.Started();
        counting.Change = r => r with { Packs = [.. r.Packs.Select(p => p with { Missions = [.. p.Missions.Select(m => m.State == "active" ? m with { State = "completed" } : m)] })] };

        game.NoteMissions();

        cut.WaitForAssertion(() => Assert.Contains("done", Box(cut, "Test Deer 02").ClassList));
        Assert.Contains("Reserve 04", cut.Find(".reserves input:checked").ParentElement!.TextContent);
        Assert.Equal("true", cut.FindAll("button.btn").Single(b => b.GetAttribute("aria-expanded") is not null).GetAttribute("aria-expanded"));  // the agenda stays open
    }

    [Fact]
    public async Task AMinimizedLaunchersPageAsksNothingInAGameAndReadsOnceWhenItIsShownAgain()
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        var hidden = shell.Setup<bool>("hidden");
        hidden.SetResult(true);  // the launcher is minimized
        var (cut, counting, _) = Open();
        var game = Services.GetRequiredService<RunningGame>();
        game.Started();

        game.NoteMissions();
        await cut.InvokeAsync(cut.Instance.Tick);
        await cut.InvokeAsync(cut.Instance.Tick);

        Assert.Equal(1, counting.Reads);  // the page's own, before the game
        Assert.Single(shell.Invocations["onceVisible"]);

        hidden.SetResult(false);
        await cut.InvokeAsync(cut.Instance.PageShown);
        Assert.Equal(2, counting.Reads);
    }

    [Fact]
    public async Task APageLeftWhileItLoadsDoesNotReadInALaterGame()
    {
        var counting = new Counting(new MockMissionsService());
        var list = new TaskCompletionSource();
        Services.AddSingleton<IMissionsService>(counting);
        Services.AddSingleton<IMissionItemsService>(new Slow(new MockMissionItemsService()) { Hold = list.Task });
        var cut = Render<MissionItems>();
        var page = cut.Instance;
        await DisposeComponentsAsync();
        list.SetResult();
        Until(() => counting.Reads == 1, "the page's load ran to its end");
        var game = Services.GetRequiredService<RunningGame>();

        game.Started();
        game.NoteMissions();

        Assert.False(SpinWait.SpinUntil(() => counting.Reads > 1, TimeSpan.FromMilliseconds(200)), "a closed page read again");
    }

    [Fact]
    public void ARefreshTheServerDoesNotAnswerKeepsTheLastProgress()
    {
        var (cut, counting, time) = Open();
        Assert.Contains("act", Box(cut, "Test Deer 02").ClassList);  // the active mission's bar
        counting.Fail = true;

        time.Timer!.Fire();
        Until(() => counting.Reads == 2, $"{counting.Reads} reads, not 2");
        time.Timer.Fire();  // a loop that reads again has finished the failed read before
        Until(() => counting.Reads == 3, $"{counting.Reads} reads, not 3");

        Assert.Contains("act", Box(cut, "Test Deer 02").ClassList);  // still there
        Assert.Contains("done", Box(cut, "Test Fox 01").ClassList);
    }

    [Fact]
    public void ThePermittedAmmunitionShowsTheAnimalsTheirReservesAndAmmunitionAndTheEventsList()
    {
        Services.AddSingleton<IMissionItemsService>(new MockMissionItemsService("missionitems:event"));
        var cut = Render<MissionAmmo>();

        Assert.Equal(["Test Event"], cut.FindAll(".modes label").Skip(1).Select(l => l.TextContent.Trim().Replace("During ", "")));
        var animals = Texts(cut.FindAll("button.animal > span:last-child"));
        Assert.Equal(animals.Alphabetical(t => t).ToArray(), animals);  // A to Z
        Assert.Equal(["Reserve 01", "Reserve 02", "Reserve 03", "Reserve 04"], Texts(cut.FindAll("button.reserve > span:last-child")));

        cut.FindAll("button.animal").Single(b => b.TextContent.Contains("Feral Hog")).MouseEnter();
        var tip = cut.Find(".animals .tip").TextContent;
        Assert.Contains("Reserve 02, Reserve 03", tip);
        Assert.Contains("Test Round, Test Slug Shells", tip);

        cut.FindAll(".modes input")[1].Change(true);  // the event's list: its two animals only
        Assert.Equal(2, cut.FindAll("button.animal").Count);
    }

    [Fact]
    public void AnAmmunitionOutlinesItsAnimalsAndTheClearButtonDropsTheSelection()
    {
        var cut = Render<MissionAmmo>();
        cut.FindAll("button.ammoitem").Single(b => b.TextContent == "Test Slug Shells").MouseEnter();
        Assert.Equal(["Feral Hog", "Grey Wolf", "Mallard", "Turkey"], Texts(cut.FindAll("button.animal.lit > span:last-child")).Order().ToArray());

        cut.FindAll("button.ammoitem").Single(b => b.TextContent == "Test Round").Click();
        Assert.NotEmpty(cut.FindAll("button.animal.inammo"));
        cut.Find("button.clear").Click();
        Assert.Empty(cut.FindAll("button.animal.inammo"));
    }
}
