using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Resurgence.Ui;
using Resurgence.Services;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The multiplayer screens against a service that answers like the server's: the games list, the host form of the launch map and a refused join. Invented players only.</summary>
public sealed class MultiplayerPagesTests : UiContext
{
    static readonly TimeSpan Slow = TimeSpan.FromSeconds(30);

    internal sealed class Fake : IServersService
    {
        public IReadOnlyList<GameServer> Games = [];
        public Func<string?, Result> Join = _ => Result.Success;
        public (NewGame Game, int Reserve, int Marker, int Minutes)? Hosted;
        public (long Server, int Marker, string? Password)? Joined;
        /// <summary>The server's join map: the starts and the host's items, or none with the message key of why (<c>Join.WrongPassword</c> for a password not given or wrong); <see cref="Asked"/> are the passwords it was asked with.</summary>
        public Func<string?, JoinMap> Answer = _ => new(Map);
        public static readonly IReadOnlyList<MapMarker> Map = [new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(102, MarkerKind.Lodge, "Lodge 2", 90, 20), new(-501, MarkerKind.Tent, "Host tent", 40, 40), new(-502, MarkerKind.TreeStand, "Host stand", 30, 30, true)];
        public List<string?> Asked = [];
        /// <summary>When set, the answer of a game's map comes from it, so a test decides when and in what order the answers arrive.</summary>
        public Func<long, Task<JoinMap>>? Late;
        public Task<JoinMap> JoinMarkersAsync(long server, int reserve, string? password) { Asked.Add(password); return Late?.Invoke(server) ?? Task.FromResult(Answer(password)); }
        public Task<IReadOnlyList<Reserve>> ReservesAsync() => Task.FromResult<IReadOnlyList<Reserve>>([new(2, "Test Reserve"), new(4, "Other Reserve")]);
        public Task<IReadOnlyList<MapMarker>> MarkersAsync(int reserve) => Task.FromResult<IReadOnlyList<MapMarker>>([new(101, MarkerKind.Lodge, "Lodge 1", 10, 80), new(102, MarkerKind.Lodge, "Lodge 2", 90, 20)]);
        public Task<IReadOnlyList<GameServer>> ServersAsync() => Task.FromResult(Games);
        public Task<IReadOnlyList<Tutorial>> TutorialsAsync() => Task.FromResult<IReadOnlyList<Tutorial>>([]);
        /// <summary>null: the server does not answer.</summary>
        public IReadOnlyList<Loadout>? Saved = [];
        /// <summary>The loadout of every join, in order.</summary>
        public List<int> JoinLoadouts = [];
        /// <summary>When set, the reads of the loadouts, answered by the test.</summary>
        public Queue<TaskCompletionSource<IReadOnlyList<Loadout>?>>? Reads;
        public Task<IReadOnlyList<Loadout>?> LoadoutsAsync() => Reads?.Dequeue().Task ?? Task.FromResult(Saved);
        public Task<Result> StartSingleAsync(int reserve, int marker, int minutes, int loadout) => Task.FromResult(Result.Success);
        /// <summary>When set, a create or join waits for it: the launch is "in flight".</summary>
        public TaskCompletionSource<Result>? Pending;
        public int Launches;
        public Task<Result> CreateAsync(NewGame game, int reserve, int marker, int minutes, int loadout) { Hosted = (game, reserve, marker, minutes); Launches++; return Pending?.Task ?? Task.FromResult(Result.Success); }
        public Task<Result> JoinAsync(long server, int marker, string? password, int loadout) { Joined = (server, marker, password); JoinLoadouts.Add(loadout); Launches++; return Pending?.Task ?? Task.FromResult(Join(password)); }
        public Task<Result> StartTutorialAsync(int id) => Task.FromResult(Result.Success);
    }

    // 10-digit ids: a network id does not fit an int
    static readonly GameServer Open = new(4000000001, "Test game", "Come and hunt.", 2, 2, 4, "HostOne", false, null, 600, 100, 2000,
        [new("HostOne", 1500, null, null), new("Guest", 300, null, null)]);
    static readonly GameServer Locked = new(4000000002, "Locked game", "", 4, 1, 8, "HostTwo", true, null, 60, 0, 99999, [new("HostTwo", 900, null, null)]);

    static GameServer At(GameServer g, string name, Distance? distance) => g with { Name = name, Distance = distance };

    [Fact]
    public void TheDotsTheLegendAndTheCreditShowWhenAGameHasADistanceAndUnknownOnesComeLast()
    {
        // the server's order is oldest first; the default order is the nearest first, the games it cannot place after the rest
        Services.AddSingleton<IServersService>(new Fake { Games = [At(Open, "Unknown", null), At(Open, "Far", Distance.Long), At(Open, "Near", Distance.Short), At(Open, "Middle", Distance.Medium), At(Open, "Unknown too", null)] });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll("table.tbl tbody tr").Count));
        var rows = cut.FindAll("table.tbl tbody tr");
        Assert.Equal(["Near", "Middle", "Far", "Unknown", "Unknown too"], rows.Select(r => r.QuerySelector("td.name")!.TextContent.Trim()));
        Assert.Equal(["short", "medium", "long", "", ""], rows.Select(r => string.Join(" ", r.QuerySelectorAll("i.dot").Select(d => d.ClassName!.Replace("dot", "").Trim()))));
        Assert.Single(cut.FindAll("p.legend"));
        Assert.Equal(3, cut.Find("p.legend").QuerySelectorAll("i.dot").Length);
        var credit = cut.Find("p.attribution a");
        Assert.Equal(("IP Geolocation by DB-IP", "https://db-ip.com"), (credit.TextContent, credit.GetAttribute("href")));
        Assert.Contains("legend", cut.Markup.Substring(0, cut.Markup.IndexOf("attribution", StringComparison.Ordinal)));  // the credit is under the legend
    }

    [Fact]
    public void QuickJoinShowsNoDotBecauseItHasNeitherTheLegendNorTheCredit()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = [At(Open, "Near", Distance.Short), At(Open, "Far", Distance.Long)] });
        var cut = Render<Dashboard>();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".servers li").Count));
        Assert.Empty(cut.FindAll("i.dot"));
        Assert.Empty(cut.FindAll("p.attribution"));
    }

    [Fact]
    public void AnEmptyListHasNoLegendAndNoCredit()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = [] });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".empty")));
        Assert.Empty(cut.FindAll("p.legend"));
        Assert.Empty(cut.FindAll("p.attribution"));
    }

    [Fact]
    public void TheListShowsEachGamesNameHostReservePlayersLockAndScoreRange()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = [Open, Locked] });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("table.tbl tbody tr").Count));
        var rows = cut.FindAll("table.tbl tbody tr");
        Assert.Equal(["Test game", "Test Reserve", "2/4", "HostOne"], rows[0].QuerySelectorAll("td").Take(4).Select(td => td.TextContent.Trim()));
        Assert.Empty(rows[0].QuerySelectorAll(".lock"));
        Assert.NotEmpty(rows[1].QuerySelectorAll(".lock"));
        // the games have no distance: no dots, no text about them (and no country column: the language column is there)
        Assert.DoesNotContain("Country", cut.Find("table.tbl thead").TextContent);
        Assert.Empty(cut.FindAll("i.dot"));
        Assert.Empty(cut.FindAll("p.legend"));
        Assert.Empty(cut.FindAll("p.attribution"));  // and no credit for a database that was not used
        // the first game's details: its HunterScore range and its players
        var preview = cut.Find("aside.preview").TextContent;
        Assert.Contains("Min HunterScore: 100", preview);
        Assert.Contains("Max HunterScore: 2000", preview);
        Assert.Contains("Guest", preview);
        // a game without a range shows none, a locked one says so
        Click(cut, "table.tbl tbody tr:nth-child(2)");
        preview = cut.Find("aside.preview").TextContent;
        Assert.DoesNotContain("Min HunterScore", preview);
        Assert.Contains("Password required", preview);
    }

    // the filter is on until the player switches it off: this lists the games it hides too
    static void ShowAll(IRenderedComponent<Servers> cut) => Change(cut, "#onlyAllowed", false);

    static string[] Listed(IRenderedComponent<Servers> cut) => [.. cut.FindAll("table.tbl tbody tr td.name").Select(td => td.ChildNodes[0].TextContent.Trim())];

    [Theory]
    [InlineData("friends", "Friends only")]
    [InlineData("full", "Full")]
    [InlineData("punch", "Not reachable yet")]
    [InlineData("network", "Host's network")]
    [InlineData("hunterscore", "HunterScore 100–2000")]
    [InlineData("own", "Your game")]
    [InlineData("banned", "Banned by the host")]
    [InlineData("starting", "Starting…")]
    [InlineData("a_later_reason", "Can't join")]  // a newer server's: never "Join Game" on a grey button
    public void ARefusedGamesJoinButtonIsGreyedOffAndNamedByItsReason(string why, string reason)
    {
        Services.AddSingleton<IPatchService>(new Resurgence.Services.Mocks.MockPatchService("patch:done"));
        Services.AddSingleton<IServersService>(new Fake { Games = [Open with { Why = why }] });
        var cut = Render<Servers>();
        ShowAll(cut);

        Assert.Equal(reason, cut.Find("table.tbl td.name .why").TextContent);
        Click(cut, "table.tbl tbody tr");  // the own game is never picked by itself
        var button = cut.Find("aside.preview .btn-block");
        Assert.True(button.HasAttribute("disabled"));
        Assert.Contains("refused", button.ClassList);
        // its text is its name for a screen reader: nothing names it otherwise or hides the text
        Assert.Equal(reason, button.TextContent.Trim());
        Assert.False(button.HasAttribute("aria-label") || button.HasAttribute("aria-labelledby"));
        Assert.Empty(button.QuerySelectorAll("[aria-hidden]"));
    }

    [Theory]
    [InlineData("patch:done", "Join Game", false)]
    [InlineData("patch:verifying", "Patching...", true)]
    public void AnOpenGameAndAPasswordGameKeepTheirButtonAlsoWhilePatching(string patch, string text, bool off)
    {
        Services.AddSingleton<IPatchService>(new Resurgence.Services.Mocks.MockPatchService(patch));
        Services.AddSingleton<IServersService>(new Fake { Games = [Open, Locked with { Why = "password" }] });
        var cut = Render<Servers>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("table.tbl tbody tr").Count));

        foreach (var row in new[] { 1, 2 })
        {
            Click(cut, $"table.tbl tbody tr:nth-child({row})");
            var button = cut.Find("aside.preview .btn-block");
            Assert.Equal((text, off), (button.TextContent.Trim(), button.HasAttribute("disabled")));
            Assert.DoesNotContain("refused", button.ClassList);
        }
    }

    [Fact]
    public void TheFilterIsOnAtTheFirstVisitAndStaysOffOnceThePlayerSwitchedItOff()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = [Open, Locked with { Why = "password" }, Open with { Id = 1, Name = "Strangers", Why = "friends" }] });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(["Test game", "Locked game"], Listed(cut)));  // a game with a password stays, with its lock
        Assert.True(cut.Find("#onlyAllowed").HasAttribute("checked"));
        Assert.Single(cut.FindAll("td.where .lock"));

        ShowAll(cut);
        Assert.Equal(3, Listed(cut).Length);
        var stored = Assert.Single(JSInterop.Invocations["localStorage.setItem"]);
        Assert.Equal(["serversOnlyAllowed", "0"], stored.Arguments.Cast<string>());

        // the next visit, as after a restart of the launcher: the browser gives back what was stored
        JSInterop.Setup<string?>("localStorage.getItem", "serversOnlyAllowed").SetResult("0");
        var again = Render<Servers>();
        again.WaitForAssertion(() => Assert.Equal(3, Listed(again).Length));
        Assert.False(again.Find("#onlyAllowed").HasAttribute("checked"));
    }

    [Fact]
    public void TheCountLineSaysHowManyGamesTheFilterHidesAlsoWhenItHidesAll()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = [Open, Open with { Id = 1, Name = "Strangers", Why = "friends" }, Open with { Id = 2, Name = "Crowded", Why = "full" }] });
        var cut = Render<Servers>();
        string Count() => cut.Find(".tools span").TextContent.Trim();

        cut.WaitForAssertion(() => Assert.Equal("Games shown: 1 · Games hidden: 2", Count()));
        Input(cut, ".search input", "strangers");  // only what the search keeps is counted
        Assert.Equal("Games shown: 0 · Games hidden: 1", Count());
        Assert.Single(cut.FindAll(".empty"));
        Assert.Empty(cut.FindAll("aside.preview"));  // no game to show
        Input(cut, ".search input", "");
        ShowAll(cut);
        Assert.Equal("Games shown: 3", Count());
    }

    [Fact]
    public void TheFilterKeepsThePlayersOwnGameWithItsNoteAndNeverPicksIt()
    {
        var own = Open with { Id = 1, Name = "My game", Why = "own", JoinsFail = true };
        Services.AddSingleton<IServersService>(new Fake { Games = [own] });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(["My game"], Listed(cut)));
        Assert.Contains("Joins often fail", cut.Find("td.name").TextContent);
        Assert.Equal("Games shown: 1", cut.Find(".tools span").TextContent.Trim());
        Assert.Empty(cut.FindAll("aside.preview"));
        Click(cut, "table.tbl tbody tr");
        Assert.Contains("more info about connections", cut.Find("aside.preview").TextContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheAutomaticPickMovesOnWhenItsGameFillsAndDoesNotComeBack(bool filter)
    {
        var first = Open with { Id = 1, Name = "First" };
        var second = Open with { Id = 2, Name = "Second" };
        var fake = new Fake { Games = [first, second] };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<Servers>();
        if (!filter) ShowAll(cut);
        string Preview() => cut.Find("aside.preview h3").TextContent;
        void Refresh(params GameServer[] games) { fake.Games = games; Click(cut, "#serverListRefresh"); }

        cut.WaitForAssertion(() => Assert.Equal("First", Preview()));
        Refresh(first with { Why = "full" }, second);
        Assert.Equal("Second", Preview());
        Refresh(first, second);
        Assert.Equal("Second", Preview());
        Refresh(first);  // ended
        Assert.Equal("First", Preview());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePlayersPickStaysWhenItsGameFillsOrReopensAndGivesWayWhenItEnds(bool filter)
    {
        var first = Open with { Id = 1, Name = "First" };
        var second = Open with { Id = 2, Name = "Second" };
        var fake = new Fake { Games = [first, second] };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<Servers>();
        if (!filter) ShowAll(cut);
        string Preview() => cut.Find("aside.preview h3").TextContent;
        string Button() => cut.Find("aside.preview .btn-block").TextContent.Trim();
        void Refresh(params GameServer[] games) { fake.Games = games; Click(cut, "#serverListRefresh"); }

        cut.WaitForAssertion(() => Assert.Equal(2, Listed(cut).Length));
        Click(cut, "table.tbl tbody tr:nth-child(2)");
        Refresh(first, second with { Why = "full" });
        Assert.Equal(("Second", "Full"), (Preview(), Button()));
        Assert.Equal(["First", "Second"], Listed(cut));
        Refresh(first, second);
        Assert.Equal("Second", Preview());
        Refresh(first);
        Assert.Equal("First", Preview());
    }

    [Fact]
    public void SwitchingTheFilterOnDropsAPickedGameItHidesAndHoldsTheReplacement()
    {
        var fake = new Fake { Games = [Open with { Distance = Distance.Medium }, Open with { Id = 1, Name = "Strangers", Why = "friends", Distance = Distance.Long }] };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<Servers>();
        ShowAll(cut);
        Click(cut, "table.tbl tbody tr:nth-child(2)");

        Change(cut, "#onlyAllowed", true);

        Assert.Equal(["Test game"], Listed(cut));
        Assert.Equal("Test game", cut.Find("aside.preview h3").TextContent);
        fake.Games = [.. fake.Games, Open with { Id = 2, Name = "Newcomer", Distance = Distance.Short }];
        Click(cut, "#serverListRefresh");
        Assert.Equal("Test game", cut.Find("aside.preview h3").TextContent);  // the nearer newcomer does not swap it
    }

    [Fact]
    public void ThePreviewOpensOnTheFirstGameThePlayerCanJoinAndKeepsItOverARefresh()
    {
        var friends = Open with { Id = 1, Name = "Strangers", Why = "friends", Distance = Distance.Short };
        var locked = Locked with { Why = "password", Distance = Distance.Short };
        var open = Open with { Name = "Open", Distance = Distance.Long };
        var fake = new Fake { Games = [friends, locked, open] };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<Servers>();
        ShowAll(cut);  // the refused game is listed first
        string Preview() => cut.Find("aside.preview h3").TextContent;
        void Refresh(params GameServer[] games)
        {
            fake.Games = games;
            Click(cut, "#serverListRefresh");
        }

        cut.WaitForAssertion(() => Assert.Equal("Open", Preview()));  // before a nearer game that asks for a password
        Refresh(friends, locked, open, Open with { Id = 2, Name = "Newcomer", Distance = Distance.Short });
        Assert.Equal("Open", Preview());  // a nearer game that came since does not swap the preview
        Refresh(friends, locked);
        Assert.Equal("Locked game", Preview());  // then the one with a password
        Refresh(friends);
        Assert.Equal("Strangers", Preview());  // none to join: the first listed, its button saying why
    }

    [Fact]
    public void ThePreviewDrawsTheGamesPlayersOnAMapAboveTheirListAndAGameWithoutPositionsHasNoMap()
    {
        var placed = Open with { Roster = [new("HostOne", 1500, 25.5, 75), new("Guest", 300, null, null)] };
        Services.AddSingleton<IServersService>(new Fake { Games = [placed, Locked with { Roster = [new("HostTwo", 900, null, null)] }] });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("table.tbl tbody tr").Count));
        Assert.Equal(["left:25.5%;top:75%"], cut.FindAll("aside.preview .preview-map span.hunter").Select(h => h.GetAttribute("style")));  // the player without a position is listed, not drawn
        Assert.Equal(2, cut.FindAll("aside.preview .player").Count);
        Assert.Empty(cut.FindAll("aside.preview .preview-map span.hunter-label"));
        cut.InvokeAsync(() => cut.Find("aside.preview .player").MouseEnter()).GetAwaiter().GetResult();  // hovering a player labels its marker; on the renderer's thread, as Click below
        Assert.Contains("HostOne", cut.Find("aside.preview .preview-map span.hunter-label").TextContent);

        Click(cut, "table.tbl tbody tr:nth-child(2)");
        Assert.Empty(cut.FindAll("aside.preview .preview-map"));
    }

    [Fact]
    public void ThePreviewMapShowsTheJoinMapsStructuresWithoutPickingThemAndAGameWithoutAMapAsksForNone()
    {
        var fake = new Fake { Games = [Open with { Roster = [new("HostOne", 1500, 25.5, 75)] }, Locked with { Roster = [new("HostTwo", 900, 10, 10)] }] };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(Fake.Map.Count, cut.FindAll("aside.preview .preview-map button.marker").Count));
        Assert.Equal(["Lodge 1", "Lodge 2", "Host tent", "Host stand"], cut.FindAll("aside.preview .preview-map button.marker").Select(b => b.GetAttribute("aria-label")));
        Assert.All(cut.FindAll("aside.preview .preview-map button.marker"), b => Assert.NotNull(b.GetAttribute("disabled")));  // the pick is the join dialog's
        Assert.Null(Assert.Single(fake.Asked));  // the preview asks without a password

        Click(cut, "table.tbl tbody tr:nth-child(2)");  // a game with a password has no map
        Assert.Empty(cut.FindAll("aside.preview .preview-map"));
        Assert.Single(fake.Asked);
    }

    [Fact]
    public async Task AnOldAnswerOfAGameYouMovedOnFromDoesNotReplaceTheShownGamesStructures()
    {
        var (first, second) = (new TaskCompletionSource<JoinMap>(), new TaskCompletionSource<JoinMap>());
        var games = new[] { Open with { Roster = [new("HostOne", 1500, 25.5, 75)] }, Open with { Id = 4000000003, Name = "Other game", Roster = [new("HostTwo", 900, 80, 20)] } };
        Services.AddSingleton<IServersService>(new Fake { Games = games, Late = id => id == games[0].Id ? first.Task : second.Task });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("table.tbl tbody tr").Count));
        Click(cut, "table.tbl tbody tr:nth-child(2)");  // the second game is shown while the first one's answer is still out
        second.SetResult(new(Fake.Map));
        cut.WaitForAssertion(() => Assert.Equal(Fake.Map.Count, cut.FindAll("aside.preview .preview-map button.marker").Count));
        first.SetResult(new([new(7, MarkerKind.Tower, "Old", 1, 1)]));
        await cut.InvokeAsync(() => { });  // the dispatcher has run the old answer's continuation

        Assert.Equal(["Lodge 1", "Lodge 2", "Host tent", "Host stand"], cut.FindAll("aside.preview .preview-map button.marker").Select(b => b.GetAttribute("aria-label")));
    }

    // #1925: the host's decoys of one spot are one marker on both maps of a game
    [Fact]
    public void TheHostsDecoySpreadIsOneMarkerOnThePreviewMapAndOnTheJoinMap()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = [Open with { Roster = [new("HostOne", 1500, 25.5, 75)] }], Answer = _ => new([new(-1, MarkerKind.Decoy, "Test Decoy", 50, 50, Only: true), new(-2, MarkerKind.Decoy, "Test Decoy", 50.05, 50, Only: true)]) });
        var preview = Render<Servers>();
        preview.WaitForAssertion(() => Assert.Equal(["Test Decoy x2"], preview.FindAll("aside.preview .preview-map button.marker").Select(b => b.GetAttribute("aria-label"))));

        var join = Render<JoinMapModal>(p => p.Add(m => m.Server, Open));
        join.WaitForAssertion(() => Assert.Equal(["Test Decoy x2"], join.FindAll("button.marker").Select(b => b.GetAttribute("aria-label"))));
    }

    [Fact]
    public void AGameWhoseMapTheServerDoesNotGiveStillShowsItsPlayersAloneOnThePreviewMap()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = [Open with { Roster = [new("HostOne", 1500, 25.5, 75)] }], Answer = _ => new(null, "Launch.Failed") });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("aside.preview .preview-map span.hunter")));
        Assert.Empty(cut.FindAll("aside.preview .preview-map button.marker"));
        Assert.Empty(cut.FindAll("aside.preview [role=alert]"));
    }

    [Fact]
    public void ThePlayersWithAPositionAreDrawnOnTheJoinMapAndTheOthersAreOnlyListed()
    {
        Services.AddSingleton<IServersService>(new Fake());
        var game = Open with { Roster = [new("HostOne", 1500, 25.5, 75), new("Guest", 300, null, null)] };
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, game));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.marker")));
        Assert.Equal(["left:25.5%;top:75%"], cut.FindAll("span.hunter").Select(h => h.GetAttribute("style")));
        Assert.Equal(2, cut.FindAll("aside .player").Count);
        cut.FindAll("aside .player")[0].MouseEnter();
        Assert.Contains("HostOne", cut.Find("span.hunter-label").TextContent);
    }

    // #1628: the loadout picked in the list's preview goes to the join map; a join that started the game puts the preview's picker and the map's back to Last used equipment, a refused join keeps both
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJoinThatStartedTheGameResetsTheLoadoutOfThePreviewAndTheMapAndARefusedOneKeepsIt(bool succeeds)
    {
        var fake = new Fake { Games = [Open], Saved = [new(4, "My hunt")], Join = _ => succeeds ? Result.Success : Result.Fail("Join.Full") };
        Services.AddSingleton<IServersService>(fake);
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<Servers>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("table.tbl tbody tr")));
        Click(cut, "table.tbl tbody tr");
        Click(cut, "#preview-loadout ~ .pop li:nth-child(2) button");
        cut.WaitForAssertion(() => Assert.Null(cut.Find("aside.preview .btn-block").GetAttribute("disabled")));
        Click(cut, "aside.preview .btn-block");
        Assert.Equal(typeof(JoinMapModal), modal.Type);
        var map = Render<JoinMapModal>(p => p.Add(m => m.Server, (GameServer)modal.Parameters![nameof(JoinMapModal.Server)]!).Add(m => m.Loadout, (int)modal.Parameters[nameof(JoinMapModal.Loadout)]!).Add(m => m.LoadoutChanged, (Microsoft.AspNetCore.Components.EventCallback<int>)modal.Parameters[nameof(JoinMapModal.LoadoutChanged)]!));
        cut.WaitForAssertion(() => Assert.NotEmpty(map.FindAll("button.marker")));
        Assert.Equal("My hunt", map.Find("#join-loadout .text").TextContent);  // the preview's pick came along

        Click(map, "button.marker");

        cut.WaitForAssertion(() => Assert.Equal([4], fake.JoinLoadouts));
        var again = succeeds ? "Last used equipment" : "My hunt";
        cut.WaitForAssertion(() => Assert.Equal(again, cut.Find("#preview-loadout .text").TextContent));
        map.WaitForAssertion(() => Assert.Equal(again, map.Find("#join-loadout .text").TextContent));
    }

    // a pick made in the join window outlives a refused join (the refusal replaces the window): the preview holds it, and the window opened again starts from it; a join that started the game resets it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALoadoutPickedInTheJoinWindowSurvivesARefusedJoinAndIsResetByASuccessfulOne(bool succeeds)
    {
        var fake = new Fake { Games = [Open], Saved = [new(4, "My hunt")], Join = _ => succeeds ? Result.Success : Result.Fail("Join.Full") };
        Services.AddSingleton<IServersService>(fake);
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<Servers>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("table.tbl tbody tr")));
        Click(cut, "table.tbl tbody tr");
        cut.WaitForAssertion(() => Assert.Null(cut.Find("aside.preview .btn-block").GetAttribute("disabled")));
        Assert.Equal("Last used equipment", cut.Find("#preview-loadout .text").TextContent);
        Click(cut, "aside.preview .btn-block");
        IRenderedComponent<JoinMapModal> OpenMap() => Render<JoinMapModal>(p => p.Add(m => m.Server, (GameServer)modal.Parameters![nameof(JoinMapModal.Server)]!).Add(m => m.Loadout, (int)modal.Parameters[nameof(JoinMapModal.Loadout)]!).Add(m => m.LoadoutChanged, (Microsoft.AspNetCore.Components.EventCallback<int>)modal.Parameters[nameof(JoinMapModal.LoadoutChanged)]!));
        var map = OpenMap();
        map.WaitForAssertion(() => Assert.NotEmpty(map.FindAll("button.marker")));

        Click(map, "#join-loadout ~ .pop li:nth-child(2) button");  // picked in the window, not in the preview
        cut.WaitForAssertion(() => Assert.Equal("My hunt", cut.Find("#preview-loadout .text").TextContent));
        Click(map, "button.marker");
        cut.WaitForAssertion(() => Assert.Equal([4], fake.JoinLoadouts));

        cut.WaitForAssertion(() => Assert.Equal(succeeds ? "Last used equipment" : "My hunt", cut.Find("#preview-loadout .text").TextContent));
        Click(cut, "aside.preview .btn-block");  // the window opened again
        Assert.Equal(succeeds ? 0 : 4, modal.Parameters![nameof(JoinMapModal.Loadout)]);
    }

    [Fact]
    public void AJoinWindowDoesNotStartWithALoadoutThatWasEmptiedSinceItWasPicked()
    {
        var fake = new Fake { Games = [Open], Saved = [new(4, "Emptied", Empty: true), new(5, "Kit")] };
        Services.AddSingleton<IServersService>(fake);

        var map = Render<JoinMapModal>(p => p.Add(m => m.Server, Open).Add(m => m.Loadout, 4));
        map.WaitForAssertion(() => Assert.NotEmpty(map.FindAll("button.marker")));
        Click(map, "button.marker");

        map.WaitForAssertion(() => Assert.Equal([0], fake.JoinLoadouts));
    }

    [Fact]
    public void AStartClickedBeforeTheLoadoutsAreReadWaitsForThem()
    {
        var read = new TaskCompletionSource<IReadOnlyList<Loadout>?>();
        var fake = new Fake { Games = [Open], Reads = new([read]) };
        Services.AddSingleton<IServersService>(fake);

        var map = Render<JoinMapModal>(p => p.Add(m => m.Server, Open).Add(m => m.Loadout, 4));
        map.WaitForAssertion(() => Assert.NotEmpty(map.FindAll("button.marker")));
        Click(map, "button.marker");
        Assert.Empty(fake.JoinLoadouts);
        read.SetResult([new(4, "Emptied", Empty: true)]);

        map.WaitForAssertion(() => Assert.Equal([0], fake.JoinLoadouts));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJoinWindowKeepsThePickWhenTheReadFails(bool fails)
    {
        var fake = new Fake { Games = [Open], Saved = fails ? null : [new(4, "Kit")] };
        Services.AddSingleton<IServersService>(fake);

        var map = Render<JoinMapModal>(p => p.Add(m => m.Server, Open).Add(m => m.Loadout, 4));
        map.WaitForAssertion(() => Assert.NotEmpty(map.FindAll("button.marker")));
        Click(map, "button.marker");

        map.WaitForAssertion(() => Assert.Equal([4], fake.JoinLoadouts));
    }

    [Fact]
    public void WithoutGamesTheListOffersToHostOne()
    {
        Services.AddSingleton<IServersService>(new Fake());
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal("/launch-map/2", cut.Find(".empty a.btn").GetAttribute("href")));
    }

    // the preview opens on the middle of the players; the refresh moves them but must not throw away the viewer's zoom and drag, only a newly selected game opens elsewhere
    [Fact]
    public void ARefreshThatMovesThePlayersKeepsTheViewOfThePreviewMapAndAnotherGameOpensOnItsOwnMiddle()
    {
        var fake = new Fake { Games = [Open with { Roster = [new("HostOne", 1500, 40, 40)] }, Open with { Id = 4000000003, Name = "Other game", Roster = [new("HostTwo", 900, 80, 20)] }] };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<Servers>();
        string Plane() => string.Join(';', cut.Find("aside.preview .preview-map .plane").GetAttribute("style")!.Split(';')[..3]);

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("table.tbl tbody tr").Count));
        Assert.Equal("--s:1;--x:0%;--y:10%", Plane());
        Click(cut, "aside.preview .preview-map .zoom button");  // zoom in
        var viewed = Plane();
        Assert.Equal("--s:1.5;--x:0%;--y:10%", viewed);

        fake.Games = [Open with { Roster = [new("HostOne", 1500, 70, 15)] }, fake.Games[1]];
        Click(cut, "#serverListRefresh");
        cut.WaitForAssertion(() => Assert.Contains("left:70%;top:15%", cut.Find("aside.preview .preview-map span.hunter").GetAttribute("style")));
        Assert.Equal(viewed, Plane());

        Click(cut, "table.tbl tbody tr:nth-child(2)");
        Assert.Equal("--s:1;--x:0%;--y:21.88%", Plane());
    }

    [Fact]
    public void TheHostFormSendsWhatWasFilledInWithTheStartOfTheMap()
    {
        using var _ = new Culture("fr");
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 2));

        cut.WaitForAssertion(() => Assert.Null(cut.Find(".start button.btn-primary").GetAttribute("disabled")));
        Change(cut, "#game-name", "Test hunt");
        Change(cut, "textarea[name=description]", "Quiet morning");
        Change(cut, "input[name=publicGame]", true);  // the first radio: friends only
        Change(cut, "#game-password", "letmein");
        Change(cut, "#limitHunterscore", true);
        Change(cut, "#hsMin", "100");
        Change(cut, "#hsMax", "2000");
        Click(cut, ".start button.btn-primary");

        cut.WaitForAssertion(() => Assert.NotNull(fake.Hosted));
        var (game, reserve, marker, minutes) = fake.Hosted!.Value;
        Assert.Equal(new NewGame("Test hunt", "Quiet morning", true, "letmein", 8, 100, 2000, "fr"), game);  // the launcher's language, set for this test, is the game's
        Assert.Equal((2, 101, 540), (reserve, marker, minutes));
    }

    [Fact]
    public void TheHostFormWithoutLimitOrPasswordSendsNone()
    {
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 2));

        cut.WaitForAssertion(() => Assert.Null(cut.Find(".start button.btn-primary").GetAttribute("disabled")));
        Click(cut, ".start button.btn-primary");

        cut.WaitForAssertion(() => Assert.NotNull(fake.Hosted));
        var game = fake.Hosted!.Value.Game;
        Assert.Equal((false, null, null, null), (game.FriendsOnly, game.Password, game.MinScore, game.MaxScore));
    }

    string? AlertText
    {
        get
        {
            var modal = Services.GetRequiredService<ModalService>();
            if (modal.Type == typeof(StartFailedDialog)) return Services.GetRequiredService<IStringLocalizer<Strings>>()[(string)modal.Parameters!["Error"]!].Value;
            return modal.Type == typeof(AlertDialog) ? (string?)modal.Parameters!["Text"] : null;
        }
    }

    [Fact]
    public void AFullGamesRefusalIsShownAsAMessage()
    {
        var fake = new Fake { Join = _ => Result.Fail("Join.Full") };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Open));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.marker")));
        cut.Find("button.marker").Click();

        cut.WaitForAssertion(() => Assert.Equal("This game is full. Please try another game.", AlertText));
        Assert.Equal((4000000001L, 101, (string?)null), fake.Joined);
    }

    [Fact]
    public void AGameWithAPasswordShowsNoMapUntilItsPasswordIsEnteredAndThenTheStartJoinsWithIt()
    {
        var fake = new Fake { Answer = password => password == "letmein" ? new(Fake.Map) : new(null, "Join.WrongPassword") };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Locked with { Roster = [new("HostTwo", 900, 20, 30)] }));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("form#mp-password-dialog")));
        Assert.Empty(fake.Asked);  // the server is not asked for the map before the player has a password to give
        Assert.Empty(cut.FindAll("div.map"));
        Assert.Empty(cut.FindAll("button.marker"));
        Assert.Empty(cut.FindAll("span.hunter"));
        cut.Find("#join-password").Change("guess");
        cut.Find("form#mp-password-dialog").Submit();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("p.wrong")));
        Assert.Contains("Wrong password", cut.Find("p.wrong").TextContent);
        Assert.Empty(cut.FindAll("button.marker"));
        cut.Find("#join-password").Change("letmein");
        cut.Find("form#mp-password-dialog").Submit();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("form#mp-password-dialog")));
        Assert.Equal(["guess", "letmein"], fake.Asked);
        Assert.Equal(4, cut.FindAll("button.marker").Count);
        Assert.Single(cut.FindAll("span.hunter"));
        cut.Find("button.marker").Click();
        cut.WaitForAssertion(() => Assert.Equal((4000000002L, 101, "letmein"), fake.Joined));
    }

    // #1748: a wrong PC clock is told before a join; Start anyway joins with the password
    [Fact]
    public void AJoinWithAWrongClockAsksFirst()
    {
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        Services.AddSingleton<ILauncherBridge>(new ServicesTests.BareBridge { Clock = TimeSpan.FromHours(-1) });
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Locked with { Roster = [new("HostTwo", 900, 20, 30)] }));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("form#mp-password-dialog")), Slow);
        cut.Find("#join-password").Change("letmein");
        cut.Find("form#mp-password-dialog").Submit();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.marker")), Slow);

        cut.Find("button.marker").Click();
        Assert.True(SpinWait.SpinUntil(() => (modal.Parameters?["Text"] as string)?.Contains("1h behind") == true, Slow));
        Assert.Null(fake.Joined);
        ((TaskCompletionSource<bool>)modal.Parameters!["Answer"]!).SetResult(true);

        Assert.True(SpinWait.SpinUntil(() => fake.Joined == (4000000002L, 101, "letmein"), Slow));
    }

    [Fact]
    public void AMapRefusedForAnotherReasonThanThePasswordSaysThatReasonAndNoAnswerIsTheGenericMessage()
    {
        var fake = new Fake { Answer = password => password == "full" ? new(null, "Join.Full") : password == "net" ? new(null, "Join.HostNetwork") : new(null, "Launch.Failed") };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Locked with { Roster = [new("HostTwo", 900, 20, 30)] }));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("form#mp-password-dialog")));
        Assert.Empty(cut.FindAll("p.wrong"));  // nothing was asked: no message yet
        string Try(string password)
        {
            cut.Find("#join-password").Change(password);
            cut.Find("form#mp-password-dialog").Submit();
            cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("p.wrong")));
            return cut.Find("p.wrong").TextContent;
        }
        Assert.Contains("full", Try("full"));
        Assert.DoesNotContain("Wrong password", cut.Find("p.wrong").TextContent);
        Assert.Contains("IPv6", Try("net"));
        Assert.Contains("Something went wrong", Try("any"));
        Assert.Empty(cut.FindAll("button.marker"));
    }

    [Fact]
    public void AGameThePlayerMayNotJoinShowsNoMapNoSetupAndNoPlayersOnIt()
    {
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Open with { Why = "friends", Roster = [new("HostOne", 1500, 25.5, 75)] }));

        cut.WaitForAssertion(() => Assert.Contains("only shown to players who may join", cut.Find("div.nomap").TextContent));
        Assert.Empty(fake.Asked);
        Assert.Empty(cut.FindAll("button.marker"));
        Assert.Empty(cut.FindAll("span.hunter"));
        Assert.Empty(cut.FindAll("form#mp-password-dialog"));
    }

    [Fact]
    public void TheHostsTentIsAStartOnTheJoinMapAndItsStandIsOnlyShown()
    {
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Open));

        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll("button.marker").Count));
        Assert.Equal([null], fake.Asked);  // a game without a password: asked once, with none
        Assert.Equal(["Lodge 1:on", "Lodge 2:on", "Host tent:on", "Host stand:off"], cut.FindAll("button.marker").Select(m => $"{m.GetAttribute("aria-label")}:{(m.GetAttribute("disabled") is null ? "on" : "off")}"));
    }

    [Fact]
    public void OnlyAGameThatRunsTheSeasonalEventShowsItsBadgeInTheListAndItsDetails()
    {
        // the first game's server sent no event fields (an older server): it renders as before
        Services.AddSingleton<IServersService>(new Fake { Games = [Open, Locked with { Event = "halloween_2026", EventDiffers = true }] });
        var cut = Render<Servers>();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("table.tbl tbody tr").Count));
        var rows = cut.FindAll("table.tbl tbody tr");
        Assert.Empty(rows[0].QuerySelectorAll("small.event"));
        Assert.Equal("Test game", rows[0].QuerySelector("td.name")!.TextContent.Trim());
        Assert.Contains("Seasonal event", rows[1].QuerySelector("td.name small.event")!.TextContent);
        Assert.DoesNotContain("Seasonal event", cut.Find("aside.preview").TextContent);
        Click(cut, "table.tbl tbody tr:nth-child(2)");
        Assert.Contains("Seasonal event", cut.Find("aside.preview").TextContent);
    }

    [Fact]
    public void AGameWhoseHostsJoinsFailShowsTheNoteInTheListAndItsDetailsAndKeepsItsJoinButton()
    {
        var own = Open with { Id = 4000000003, Name = "My game", Why = "own", JoinsFail = true };
        Services.AddSingleton<IServersService>(new Fake { Games = [Open with { JoinsFail = true }, Locked, own, Open with { Id = 4000000004, Name = "Refused", Why = "friends", JoinsFail = true }, Locked with { Id = 4000000005, Name = "Protected", Why = "password", JoinsFail = true }] });
        var cut = Render<Servers>();
        ShowAll(cut);

        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll("table.tbl tbody tr").Count));
        var rows = cut.FindAll("table.tbl tbody tr");
        Assert.Contains("Joins often fail", rows[4].QuerySelector("td.name")!.TextContent);  // a game with a password too: its lock is no refusal
        Assert.Contains("Joins often fail", rows[0].QuerySelector("td.name")!.TextContent);
        Assert.DoesNotContain("Joins often fail", rows[1].QuerySelector("td.name")!.TextContent);  // no failed join: no note
        Assert.Contains("Joins often fail", rows[2].QuerySelector("td.name")!.TextContent);  // his own game too
        Assert.DoesNotContain("Joins often fail", rows[3].QuerySelector("td.name")!.TextContent);  // refused for another reason: that reason only
        var preview = cut.Find("aside.preview");
        Assert.Contains("may block incoming connections", preview.TextContent);
        Assert.DoesNotContain("more info about connections", preview.TextContent);  // the link is the host's
        Assert.False(preview.QuerySelector("button.btn-block")!.HasAttribute("disabled"));  // Join stays
        Click(cut, "table.tbl tbody tr:nth-child(3)");
        preview = cut.Find("aside.preview");
        Assert.Contains("may block incoming connections", preview.TextContent);
        Assert.Contains("more info about connections", preview.TextContent);  // the host's link to the connections help
    }

    [Theory]
    [InlineData("halloween_2026", true, "This game is played with the seasonal event.", true)]
    [InlineData("halloween_2026", false, "This game is played with the seasonal event.", false)]
    [InlineData(null, true, "This game is played without the seasonal event.", true)]
    [InlineData(null, false, null, false)]
    public void TheJoinDialogSaysWhetherTheGameRunsTheSeasonalEventAndThatTheHostsSettingAppliesOnlyWhenItDiffers(string? gameEvent, bool differs, string? sentence, bool hostNote)
    {
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Open with { Event = gameEvent, EventDiffers = differs }));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.marker")));
        if (sentence is null) Assert.Empty(cut.FindAll("p.event"));  // no event and no difference (an older server too): nothing is said
        else Assert.StartsWith(sentence, cut.Find("p.event").TextContent);
        string[] note = hostNote ? ["In multiplayer, the game follows its host's hunt, whatever your own setting or the event's dates."] : [];
        Assert.Equal(note, cut.FindAll("p.event small").Select(s => s.TextContent));
        // no refusal and no extra click: a start of the map still joins
        cut.Find("button.marker").Click();
        cut.WaitForAssertion(() => Assert.NotNull(fake.Joined));
    }

    [Fact]
    public void ThePreviewOfAGameThePlayerMayNotJoinDrawsNoPlayersOnAMap()
    {
        GamePlayer[] placed = [new("HostOne", 1500, 25.5, 75)];
        Services.AddSingleton<IServersService>(new Fake { Games = [Open with { Why = "hunterscore", Roster = placed }] });
        var cut = Render<Servers>();
        ShowAll(cut);

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("table.tbl tbody tr")));
        Assert.Empty(cut.FindAll("aside.preview .preview-map"));
        Assert.Single(cut.FindAll("aside.preview .player"));  // listed, not placed
    }

    [Fact]
    public void TwoQuickClicksOnStartSendOneLaunchAndAFailedStartEnablesTheButtonAgain()
    {
        var fake = new Fake { Pending = new() };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 2));

        cut.WaitForAssertion(() => Assert.Null(cut.Find(".start button.btn-primary").GetAttribute("disabled")));
        Click(cut, ".start button.btn-primary");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".start button.btn-primary").GetAttribute("disabled")));
        Click(cut, ".start button.btn-primary");  // with the launch in flight: bUnit's own Click could still wait in the renderer's queue when the launch fails below
        WaitForLaunches(fake, 1);

        fake.Pending.SetResult(Result.Fail("Launch.Failed"));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(".start button.btn-primary").GetAttribute("disabled")));
        Assert.Equal(1, fake.Launches);  // the second click did not launch
        fake.Pending = null;
        Click(cut, ".start button.btn-primary");
        WaitForLaunches(fake, 2);
    }

    /// <summary>The launch or join starts on another thread (the join map checks the mod files first, <c>ModsFirst</c>, in a <c>Task.Run</c>) and nothing re-renders when the count rises, so <c>WaitForAssertion</c> would never look again: spin on the count.</summary>
    static void WaitForLaunches(Fake fake, int count) =>
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref fake.Launches) == count, TimeSpan.FromSeconds(5)), $"expected {count} launch(es), got {fake.Launches}");

    [Fact]
    public void TwoQuickClicksOnAMapMarkerSendOneJoin()
    {
        var fake = new Fake { Pending = new() };
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<JoinMapModal>(p => p.Add(m => m.Server, Open));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.marker")));
        Click(cut, "button.marker");
        Click(cut, "button.marker");  // with the join in flight, as for the start above
        WaitForLaunches(fake, 1);

        fake.Pending.SetResult(Result.Fail("Join.Full"));
        cut.WaitForAssertion(() => Assert.Equal("This game is full. Please try another game.", AlertText));
        Assert.Equal(1, fake.Launches);  // the second click did not join
        fake.Pending = null;
        Click(cut, "button.marker");
        WaitForLaunches(fake, 2);
    }

    /// <summary>The launcher's current language for the length of a test: the pages read the thread's UI culture, so a test never depends on the PC's.</summary>
    sealed class Culture : IDisposable
    {
        readonly System.Globalization.CultureInfo old = System.Globalization.CultureInfo.CurrentUICulture;
        public Culture(string tag) => System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(tag);
        public void Dispose() => System.Globalization.CultureInfo.CurrentUICulture = old;
    }

    /// <summary>Opens the host form and hosts at once: the language the list shows, and the code the start sent.</summary>
    (string Shown, string Sent) HostWith(Fake fake)
    {
        fake.Hosted = null;
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 2));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(".start button.btn-primary").GetAttribute("disabled")));
        var shown = cut.Find("#game-language").TextContent.Trim();
        Click(cut, ".start button.btn-primary");
        cut.WaitForAssertion(() => Assert.NotNull(fake.Hosted));
        return (shown, fake.Hosted!.Value.Game.Language);
    }

    // #930: the first time the host form opens with the launcher's language selected (a region or a language the launcher lacks falls to its nearest or English)
    [Theory]
    [InlineData("fr", "Français", "fr")]
    [InlineData("pt-BR", "Português (Brasil)", "pt-BR")]
    [InlineData("de-AT", "Deutsch", "de")]
    [InlineData("ja", "English", "en")]
    public void TheHostFormOpensWithTheLaunchersLanguage(string culture, string shown, string code)
    {
        using var _ = new Culture(culture);
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        Assert.Equal((shown, code), HostWith(fake));
    }

    [Fact]
    public async Task TheHostFormTheNextTimeOpensWithTheLanguageChosenLastAndTheListOffersTheHostLanguages()
    {
        using var _ = new Culture("fr");
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        var cut = Render<LaunchMap>(p => p.Add(m => m.Kind, 2));
        cut.WaitForAssertion(() => Assert.Null(cut.Find(".start button.btn-primary").GetAttribute("disabled")));
        Assert.Equal(Languages.Host.Select(l => l.Name), cut.FindAll("#game-language + ul li button").Select(b => b.TextContent.Trim()));
        Assert.Equal(Languages.Host.Length, cut.FindAll("#game-language + ul li button img.flag").Count);
        Click(cut, $"#game-language + ul li:nth-child({Array.FindIndex(Languages.Host, l => l.Name == "Deutsch") + 1}) button");  // not the launcher's language
        Assert.Equal("Deutsch", cut.Find("#game-language").TextContent.Trim());
        Click(cut, ".start button.btn-primary");
        cut.WaitForAssertion(() => Assert.NotNull(fake.Hosted));
        Assert.Equal("de", fake.Hosted!.Value.Game.Language);
        Assert.Equal("de", await Services.GetRequiredService<IGameSettingsService>().HostLanguageAsync());  // saved with the start

        // the next form: the saved choice, whatever the launcher's language is
        Assert.Equal(("Deutsch", "de"), HostWith(fake));
    }

    [Fact]
    public async Task AHostFormOpensWithTheSavedChoiceOverTheLaunchersLanguageAndAnUnknownCodeIsNoChoice()
    {
        using var _ = new Culture("fr");
        var fake = new Fake();
        Services.AddSingleton<IServersService>(fake);
        var settings = Services.GetRequiredService<IGameSettingsService>();
        await settings.SetHostLanguageAsync("sv");
        Assert.Equal(("Svenska", "sv"), HostWith(fake));
        await settings.SetHostLanguageAsync("xx");  // not a host language: the launcher's language again
        Assert.Equal(("Français", "fr"), HostWith(fake));
        await settings.SetHostLanguageAsync("es-419");  // a spoken-only entry is remembered too
        Assert.Equal(("Español (Latinoamérica)", "es-419"), HostWith(fake));
    }

    // #1371: a game in a language the launcher has no interface for, or in a regional one, shows its flag and name
    [Fact]
    public void TheListShowsTheHostOnlyLanguagesWithTheirFlagsAndNames()
    {
        using var _ = new Culture("en");
        Services.AddSingleton<IServersService>(new Fake { Games = [Open with { Id = 21, Name = "Latam", Language = "es-419" }, Open with { Id = 22, Name = "Spain", Language = "es" }, Open with { Id = 23, Name = "Ukraine", Language = "uk" }] });
        var cut = Render<Servers>();
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("table.tbl tbody tr").Count));

        var imgs = cut.FindAll("table.tbl tbody tr td.lang img.flag");
        Assert.Equal(["latam", "es", "ua"], imgs.Select(i => i.GetAttribute("src")!.Split('/').Last().Replace(".svg", "")));
        Assert.Equal(["Español (Latinoamérica)", "Español (España)", "Українська"], imgs.Select(i => i.GetAttribute("data-tip")));
        Assert.Contains("Language: Español (Latinoamérica)", cut.Find("aside.preview").TextContent);
    }

    // #1371: the filter matches the primary language, so Spanish lists es and es-419, English lists en and en-GB
    [Theory]
    [InlineData("es", "Spain game,Latam game")]
    [InlineData("en", "English game,British game")]
    [InlineData("fr", "French game")]
    public void TheFilterAlsoKeepsTheRegionalGamesOfTheLaunchersLanguage(string culture, string expected)
    {
        using var _ = new Culture(culture);
        Services.AddSingleton<IServersService>(new Fake
        {
            Games = [Open with { Id = 31, Name = "Spain game", Language = "es" }, Open with { Id = 32, Name = "Latam game", Language = "es-419" }, Open with { Id = 33, Name = "English game", Language = "en" },
                Open with { Id = 34, Name = "British game", Language = "en-GB" }, Open with { Id = 35, Name = "French game", Language = "fr" }, Open with { Id = 36, Name = "Ukraine game", Language = "uk" }]
        });
        var cut = Render<Servers>();
        cut.WaitForAssertion(() => Assert.Equal(6, cut.FindAll("table.tbl tbody tr").Count));

        Change(cut, "#onlyMyLanguage", true);
        Assert.Equal(expected.Split(','), Names(cut));
    }

    static readonly GameServer[] InLanguages =
    [
        Open with { Id = 11, Name = "French game", Language = "fr" }, Open with { Id = 12, Name = "German game", Language = "de" }, Open with { Id = 13, Name = "Unknown game" },
        Open with { Id = 14, Name = "Brazil game", Language = "pt-BR" }, Open with { Id = 15, Name = "English game", Language = "en" },
    ];

    IRenderedComponent<Servers> ListInLanguages()
    {
        Services.AddSingleton<IServersService>(new Fake { Games = InLanguages });
        var cut = Render<Servers>();
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll("table.tbl tbody tr").Count));
        return cut;
    }

    static string[] Names(IRenderedComponent<Servers> cut) => [.. cut.FindAll("table.tbl tbody tr td.name").Select(td => td.TextContent.Trim())];

    // #930: a column with the host's flag and its name as the tip (none for a game without a language), and the details say "Language: <name>"
    [Fact]
    public void TheListShowsEachGamesLanguageAsAFlagWithItsNameAndTheDetailsNameIt()
    {
        using var _ = new Culture("en");
        var cut = ListInLanguages();

        Assert.Equal(["Language"], cut.FindAll("th.lang").Select(th => th.TextContent.Trim()));
        var cells = cut.FindAll("table.tbl tbody tr td.lang");
        Assert.Equal(["fr", "de", null, "br", "en"], cells.Select(td => td.QuerySelector("img.flag")?.GetAttribute("src")?.Split('/').Last().Replace(".svg", "")));
        Assert.Equal(["Français", "Deutsch", null, "Português (Brasil)", "English"], cells.Select(td => td.QuerySelector("img.flag")?.GetAttribute("data-tip")));
        Assert.Contains("Language: Français", cut.Find("aside.preview").TextContent);  // the first game is selected
        Click(cut, "table.tbl tbody tr:nth-child(3)");  // a game without one says nothing of it
        Assert.DoesNotContain("Language:", cut.Find("aside.preview").TextContent);
    }

    [Fact]
    public void TheListSortsByLanguageName()
    {
        using var _ = new Culture("en");
        var cut = ListInLanguages();

        Click(cut, "th.lang a");
        Assert.Equal(["German game", "English game", "French game", "Brazil game", "Unknown game"], Names(cut));  // Deutsch, English, Français, Português, none last
        Assert.Equal("ascending", cut.Find("th.lang").GetAttribute("aria-sort"));
        Click(cut, "th.lang a");
        Assert.Equal(["Brazil game", "French game", "English game", "German game", "Unknown game"], Names(cut));  // none last again
    }

    [Fact]
    public void TheSearchMatchesTheLanguageNameAndCode()
    {
        using var _ = new Culture("en");
        var cut = ListInLanguages();

        Input(cut, "input[type=search]", "deutsch");
        Assert.Equal(["German game"], Names(cut));
        Input(cut, "input[type=search]", "pt-br");  // the code, though the name is Português (Brasil)
        Assert.Equal(["Brazil game"], Names(cut));
        Input(cut, "input[type=search]", "french fr");  // every word: the name of the game and the code
        Assert.Equal(["French game"], Names(cut));
    }

    // #930: "only games in my language" keeps the games of the launcher's current language (a game without one is not known to be)
    [Theory]
    [InlineData("fr", "French game")]
    [InlineData("pt-BR", "Brazil game")]
    [InlineData("de-AT", "German game")]
    [InlineData("ja", "English game")]  // a language the launcher lacks reads as English
    public void TheFilterKeepsOnlyTheGamesInTheLaunchersLanguage(string culture, string expected)
    {
        using var _ = new Culture(culture);
        var cut = ListInLanguages();

        Change(cut, "#onlyMyLanguage", true);
        Assert.Equal([expected], Names(cut));
        Change(cut, "#onlyMyLanguage", false);
        Assert.Equal(5, Names(cut).Length);
    }
}
