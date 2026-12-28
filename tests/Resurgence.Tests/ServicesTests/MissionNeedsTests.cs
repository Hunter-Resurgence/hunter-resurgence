using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

/// <summary>What the items open (<see cref="MissionNeeds.Evaluate"/>) and the server's lists as they are read (<see cref="ServerMissionItemsService"/>).
/// Invented: a rifle in two finishes (1, 2), a bow (3), a round (4), a scope (5) and a pistol (6, only in an "either" need).
/// Pack One: 10 needs nothing (100 gm$), 11 the rifle (200), 12 the rifle and the round (300), 13 a rifle, a bow or a pistol (400). Pack Two: 20 a scope (50), 21 the bow (70).</summary>
public class MissionNeedsTests
{
    static NeedItem Item(int id, string name, string variant, string kind, long gms, bool buyable = true, bool unlimited = false) => new(id, name, variant, kind, gms / 17, gms, buyable, unlimited);

    static NeedMission Mission(int id, long gms, params (string Kind, int[] Ids)[] needs) =>
        new(id, $"Mission {id}", gms, 0, [], [new(0, $"Objective {id}", [.. needs.Select(n => new Need(n.Kind, n.Ids))])]);

    static MissionNeeds Make(bool unlimitedRound = false) => new(
        [new(1, "Pack One", [10, 11, 12, 13]), new(2, "Pack Two", [20, 21])],
        [
            Mission(10, 100), Mission(11, 200, ("weapon", [1, 2])), Mission(12, 300, ("weapon", [1, 2]), ("ammo", [4])), Mission(13, 400, ("weapon", [1, 2, 3, 6])),
            Mission(20, 50, ("sight", [5])), Mission(21, 70, ("weapon", [3])),
        ],
        [
            Item(1, "Test Rifle", "Wood", "weapon", 340), Item(2, "Test Rifle", "Camo", "weapon", 510), Item(3, "Test Bow", "", "weapon", 170), Item(4, "Test Round", "", "ammo", 17, unlimited: unlimitedRound),
            Item(5, "Test Scope", "", "sight", 85), Item(6, "Test Pistol", "Gold", "weapon", 0, buyable: false),
        ]);

    static HashSet<int> Set(params int[] ids) => [.. ids];

    static string States(Evaluation e) => string.Join(" ", e.States.OrderBy(s => s.Key).Select(s => $"{s.Key}:{s.Value}"));

    static ItemRow Row(Evaluation e, string name) => e.Rows.Single(r => r.Group.Name == name);

    [Fact]
    public void TheFinishesOfOneNameAreOneItemPricedAtTheLowestOfThoseSold()
    {
        var data = Make();
        Assert.Equal(["Test Bow", "Test Pistol", "Test Rifle", "Test Round", "Test Scope"], data.Groups.Select(g => g.Name));
        var rifle = data.Groups.Single(g => g.Name == "Test Rifle");
        Assert.Equal((340L, 20L), (rifle.Gms, rifle.Ems));
        Assert.False(data.Groups.Single(g => g.Name == "Test Pistol").Buyable);  // not sold: no price
    }

    [Fact]
    public void AMissionIsReadyWhenEveryNeedHasAnItemAndBlockedWhenAnEarlierOneOfItsPackIsNot()
    {
        var data = Make();
        Assert.Equal("10:Ready 11:Locked 12:Locked 13:Locked 20:Locked 21:Locked", States(data.Evaluate(Set(), Set(), Set())));
        // the camo rifle is every rifle: 12 has half of what it needs, 13 has all but waits for 12
        Assert.Equal("10:Ready 11:Ready 12:PartlyLocked 13:Blocked 20:Locked 21:Locked", States(data.Evaluate(Set(), Set(2), Set())));
        Assert.Equal("10:Ready 11:Ready 12:Ready 13:Ready 20:Locked 21:Locked", States(data.Evaluate(Set(), Set(2, 4), Set())));
        Assert.Equal("10:Ready 11:Done 12:Locked 13:Locked 20:Locked 21:Locked", States(data.Evaluate(Set(), Set(), Set(11))));  // a completed mission is done and blocks nothing
        Assert.Equal("10:Ready 11:Ready 12:Ready 13:Ready 20:Locked 21:Locked", States(Make(unlimitedRound: true).Evaluate(Set(), Set(1), Set())));  // an unlimited ammunition is everyone's
    }

    [Fact]
    public void AnItemEarnsTheGmOfTheMissionsItMakesReadyByItselfAndNothingWhenOwned()
    {
        var data = Make();
        var none = data.Evaluate(Set(), Set(), Set());
        Assert.Equal([("Test Bow", 0L), ("Test Pistol", 0L), ("Test Rifle", 200L), ("Test Round", 0L), ("Test Scope", 50L)], none.Rows.Select(r => (r.Group.Name, r.Earns)));  // 13 and 12 still wait for 11 and the round
        var some = data.Evaluate(Set(), Set(2, 4), Set());
        Assert.Equal(0, Row(some, "Test Rifle").Earns);  // owned
        Assert.Equal(50, Row(some, "Test Scope").Earns);
        Assert.Equal(0, Row(some, "Test Bow").Earns);  // 21 waits for the scope's 20
        Assert.Equal(700, Row(data.Evaluate(Set(), Set(1), Set()), "Test Round").Earns);  // the round opens 12 (300) and so 13 (400), which it was blocking
    }

    [Fact]
    public void AnItemIsEssentialUnlessItIsOnlyInAnEitherNeedAndAPackNamesWhatItSurelyNeeds()
    {
        var data = Make();
        var rows = data.Evaluate(Set(), Set(), Set()).Rows;
        Assert.Equal([("Test Bow", true), ("Test Pistol", false), ("Test Rifle", true), ("Test Round", true), ("Test Scope", true)], rows.Select(r => (r.Group.Name, r.Essential)));
        Assert.Equal(["Test Rifle", "Test Round"], data.MustHaves(data.Packs[0]).Select(g => g.Name));
        Assert.Equal([3, 5], MissionNeeds.Ids(data.MustHaves(data.Packs[1])).Order());  // ids of the bow and of the scope: the second pack's
    }

    [Fact]
    public void ACompletedMissionNeedsNothingMoreSoItsItemsAreNoLongerEssential()
    {
        var data = Make();
        Assert.False(Row(data.Evaluate(Set(), Set(), Set(12)), "Test Round").Essential);  // only mission 12 needs the round
        Assert.True(Row(data.Evaluate(Set(), Set(), Set(12)), "Test Rifle").Essential);  // 11 still does
        Assert.Equal(["Test Rifle"], data.MustHaves(data.Packs[0], Set(12)).Select(g => g.Name));
        Assert.Equal([], data.MustHaves(data.Packs[0], Set(11, 12)));  // 13 is "either": nothing surely
    }

    [Fact]
    public void ACompletedMissionIsNotAUseOfAnItemThePlayerLacksAndItsEarningsStay()
    {
        var data = Make();
        var done = data.Evaluate(Set(), Set(), Set(11, 12));
        Assert.Equal([13], Row(done, "Test Rifle").Missions.Order());
        Assert.Equal(400, Row(done, "Test Rifle").Earns);
        Assert.Equal([11, 12, 13], Row(data.Evaluate(Set(), Set(1), Set(11)), "Test Rifle").Missions.Order());  // an owned item lists all it serves
    }

    [Fact]
    public void TheFinishesOfAnItemAreOneWhateverTheirNamesAreInTheLanguage()
    {
        // the server names the finishes in the language, each on its own, and says which English name they share
        var data = new MissionNeeds([new(1, "Pack", [1])], [Mission(1, 100, ("weapon", [1, 2]))],
            [new(2, "Testbüchse II", "Camo", "weapon", 30, 510, true, false, "Test Rifle"), new(1, "Testbüchse", "Wood", "weapon", 20, 340, true, false, "Test Rifle")]);

        var rifle = Assert.Single(data.Groups);
        Assert.Equal("Testbüchse", rifle.Name);  // the name of its first item (the lowest id)
        Assert.Equal("weapon:Test Rifle", rifle.Key);  // what the page keys a tried item by: the same in every language
        Assert.Equal([1, 2], rifle.Items.Select(i => i.Id).Order());
        Assert.Equal(340, rifle.Gms);
        Assert.Equal([rifle], data.GroupsOf(new Need("weapon", [1, 2])));
    }

    [Fact]
    public void AHiddenPackCountsForNothingAndTheTotalsCountCompletedMissionsAsOpen()
    {
        var data = Make();
        var all = data.Evaluate(Set(), Set(), Set(11));
        Assert.Equal(new Unlocks(300, 1120, 2, 6, 0, 2), all.Unlocks);  // 10 is ready and 11 done
        var one = data.Evaluate(Set(2), Set(), Set());
        Assert.Equal(new Unlocks(100, 1000, 1, 4, 0, 1), one.Unlocks);
        Assert.DoesNotContain(one.Rows, r => r.Group.Name == "Test Scope");  // no shown mission uses it
        Assert.Equal(1, Row(one, "Test Bow").Uses);
    }

    /// <summary>The same reply for every path but the session's, which answers `me`.</summary>
    sealed class Routed(string body, HttpStatusCode me) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(request.RequestUri.AbsolutePath == "/auth/me" ? me : HttpStatusCode.OK) { Content = new StringContent(request.RequestUri.AbsolutePath == "/auth/me" ? "{}" : body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    sealed class Answer(string body, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    static ServerMissionItemsService Service(Answer answer, string? cookie = "abc", ServerCache<ServerMissionItems>? items = null, ServerCache<ServerPermittedAmmo>? ammo = null) =>
        new(new HttpClient(answer) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = cookie }, items ?? new(), ammo ?? new(), NullLogger<ServerMissionItemsService>.Instance);

    [Fact]
    public async Task TheMissionsAndItemsAreTheServersInThePlayersLanguage()
    {
        var answer = new Answer("""
            {"packs": [{"id": 7, "title": "Test Pack", "missions": [3]}],
             "missions": [{"id": 3, "title": "Test", "gms": 100, "ems": 2, "reserves": ["Test Reserve"], "objectives": [{"id": 0, "title": "Harvest", "needs": [{"kind": "weapon", "ids": [1, 2]}]}], "solo": true}],
             "items": [{"id": 1, "name": "Test Rifle", "variant": "Wood", "kind": "weapon", "ems": 20, "gms": 340, "buyable": true, "unlimited": false}]}
            """);
        using var culture = new CultureScope("de");
        var data = await Service(answer).ItemsAsync();
        Assert.Equal(["/catalog/mission-items?lang=de"], answer.Paths);
        var mission = Assert.Single(data!.Missions);
        Assert.Equal((3, "Test", 100L, 2L), (mission.Id, mission.Title, mission.Gms, mission.Ems));
        Assert.Equal(["Test Reserve"], mission.Reserves);
        Assert.True(mission.Solo);
        Assert.Equal("Test Pack", data.Packs.Single().Title);
        Assert.Equal([3], data.Packs.Single().Missions);
        Assert.Equal([1, 2], mission.Objectives.Single().Needs.Single().Ids);
        Assert.Equal("Test Rifle", Assert.Single(data.Groups).Name);
    }

    [Fact]
    public async Task ThePermittedAmmunitionHasTheEventsListsOnlyWhileTheServerSendsThem()
    {
        var running = new Answer("""
            {"ammo": [{"id": 4, "name": "Test Round", "variant": "", "category": "10", "categoryName": "Rifle Ammo"}], "species": [{"id": 1, "name": "Test Deer", "ammo": [4]}],
             "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}], "event": {"name": "season", "title": "Season", "species": [{"id": 1, "name": "Test Deer", "ammo": []}]}}
            """);
        using var culture = new CultureScope("de");
        var data = await Service(running).AmmoAsync();
        Assert.Equal(["/catalog/permitted-ammo?lang=de"], running.Paths);  // the ammunition's names are in the language
        Assert.Equal([4], data!.Species.Single().Ammo);
        Assert.Equal("Season", data.EventTitle);
        Assert.Equal(("10", "Rifle Ammo"), (data.Ammo.Single().Category, data.Ammo.Single().CategoryName));
        Assert.Equal("Test Reserve", data.Reserves!.Single().Name);
        Assert.Equal([1], data.Reserves.Single().Species);
        Assert.Empty(data.Event!.Single().Ammo);
        Assert.Null((await Service(new Answer("""{"ammo": [], "species": [], "event": null}""")).AmmoAsync())!.Event);
    }

    [Fact]
    public async Task NothingIsShownWithoutASessionOrAnAnswer()
    {
        var none = new Answer("{}");
        Assert.Null(await Service(none, cookie: null).ItemsAsync());
        Assert.Empty(none.Paths);  // signed out: nothing asked
        Assert.Null(await Service(new Answer("{}", HttpStatusCode.Unauthorized)).AmmoAsync());
        Assert.Null(await Service(new Answer("not json")).ItemsAsync());
    }

    sealed class CultureScope : IDisposable
    {
        readonly System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentUICulture;
        public CultureScope(string name) => System.Globalization.CultureInfo.CurrentUICulture = new(name);
        public void Dispose() => System.Globalization.CultureInfo.CurrentUICulture = before;
    }

    [Fact]
    public async Task TheRepliesAreKeptPerLanguageForEveryPlayerAndAskedAgainOnlyInAnotherLanguage()
    {
        var answer = new Answer("""{"packs": [], "missions": [], "items": []}""");
        ServerCache<ServerMissionItems> cache = new();
        using (new CultureScope("de"))
        {
            await Service(answer, items: cache).ItemsAsync();
            await Service(answer, "another player", cache).ItemsAsync();  // another circuit and player: the reply does not depend on him
        }
        Assert.Equal(["/catalog/mission-items?lang=de", "/auth/me"], answer.Paths);  // one download; the second player's session was asked, not the reply

        using (new CultureScope("fr")) await Service(answer, items: cache).ItemsAsync();

        Assert.Equal(["/catalog/mission-items?lang=de", "/auth/me", "/catalog/mission-items?lang=fr"], answer.Paths);
    }

    [Fact]
    public async Task AHeldReplyIsNotServedOnceTheServerRefusesTheSession()
    {
        const string Body = """{"packs": [], "missions": [], "items": []}""";
        ServerCache<ServerMissionItems> cache = new();
        using var culture = new CultureScope("de");
        var first = new Answer(Body);
        Assert.NotNull(await Service(first, items: cache).ItemsAsync());  // filled by a player whose session is good

        var expired = new Routed(Body, HttpStatusCode.Unauthorized);
        var cookie = new ServerCookie { Value = "gone" };
        var service = new ServerMissionItemsService(new HttpClient(expired) { BaseAddress = new Uri("http://server.test") }, cookie, cache, new(), NullLogger<ServerMissionItemsService>.Instance);

        Assert.Null(await service.ItemsAsync());  // not from the cache
        Assert.Equal(["/auth/me"], expired.Paths);  // the session was asked, the reply was not
        Assert.Null(cookie.Value);  // and the session is dropped, as any refusal does

        var good = new Routed(Body, HttpStatusCode.OK);
        Assert.NotNull(await new ServerMissionItemsService(new HttpClient(good) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = "fine" }, cache, new(), NullLogger<ServerMissionItemsService>.Instance).ItemsAsync());
        Assert.Equal(["/auth/me"], good.Paths);  // a good session gets the held reply: one small question, no second download
    }
}
