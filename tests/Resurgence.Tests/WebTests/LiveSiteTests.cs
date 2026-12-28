using System.Globalization;
using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Components;
using Resurgence.Ui.Pages;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

/// <summary>HostMode.Live (the website with a community server): what the signed-in player owns or has joined, and the account's own pages, are not shown.</summary>
public sealed class LiveSiteTests : UiContext
{
    sealed class Answer(HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
    }

    /// <summary>The player has 100 em$ (<c>/auth/me</c>); a purchase is answered with <paramref name="code"/>.</summary>
    sealed class Buying(HttpStatusCode code) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(code) { Content = new StringContent("""{"status": "bought", "ems": 70}""", System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"userId": 1, "handle": "Fox", "ems": 100, "gms": 0}""", System.Text.Encoding.UTF8, "application/json") });
    }

    void Live(bool live) => Services.GetRequiredService<HostMode>().Live = live;

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void TheBundlesOwnColumnIsNotShownLive(bool live, int columns)
    {
        Live(live);
        var cut = Render<BundleDetail>(p => p.Add(b => b.Id, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("article.item")));
        Assert.Equal(columns, cut.FindAll("th.own").Count);
        Assert.Equal(live ? 2 : 4, cut.FindAll("article.item thead th").Count);  // no own limit either: the server sends none
    }

    // the store buys from the server: the buy buttons of the list and the bundle page are there on the live site too
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheBuyButtonsShowLive(bool live)
    {
        Live(live);
        var buy = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Resurgence.Ui.Strings>>()["Store.Buy"].Value;
        var list = Render<Store>();
        list.WaitForAssertion(() => Assert.Contains(list.FindAll(".card button:not([disabled])"), b => b.TextContent.Trim() == buy));
        var bundle = Render<BundleDetail>(p => p.Add(b => b.Id, 1));
        bundle.WaitForAssertion(() => Assert.Single(bundle.FindAll("#buy-bundle")));
    }

    // the buy dialog on the server's services: the em$ button buys, and the thanks or the failure shows, as the server answered
    [Theory]
    [InlineData(HttpStatusCode.OK, "Store.Complete")]
    [InlineData(HttpStatusCode.Conflict, "Store.Oops")]
    public void TheLiveBuyDialogShowsWhatTheServerAnswered(HttpStatusCode code, string heading)
    {
        var http = new HttpClient(new Buying(code)) { BaseAddress = new Uri("http://server.test") };
        var cookie = new ServerCookie { Value = "secret" };
        Services.AddSingleton<IWalletService>(new ServerWalletService(http, cookie, new MockWalletService(new MockWalletState()), NullLogger<ServerWalletService>.Instance));
        Services.AddSingleton<IStoreService>(new ServerStoreService(http, cookie, new ServerCache<ServerStore>(), new NoItems(), NullLogger<ServerStoreService>.Instance));
        Live(true);
        var cut = Render<Resurgence.Ui.Modals.BuyModal>(p => p.Add(m => m.Id, 7).Add(m => m.Name, "Hat").Add(m => m.Ems, 30));

        cut.WaitForElement(".buttons button:not([disabled])").Click();

        var title = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Resurgence.Ui.Strings>>()[heading].Value;
        cut.WaitForAssertion(() => Assert.Equal(title, cut.Find("h2").TextContent));
    }

    [Fact]
    public void ARealCategoryNamesItsFirstSubCategoryNotItself()
    {
        const string reply = """{"categories": [{"key": "0", "name": "Weapons", "children": [{"key": "0", "name": "Rifles"}, {"key": "1", "name": "Handguns"}]}], "items": [], "bundles": []}""";
        Services.AddSingleton<IStoreService>(new ServerStoreService(new HttpClient(new Answer(HttpStatusCode.OK, reply)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, new ServerCache<ServerStore>(), new NoItems(), NullLogger<ServerStoreService>.Instance));  // the store is for signed-in players

        var cut = Render<Resurgence.Ui.Components.StoreFrame>(p => p.Add(f => f.Active, "0"));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("nav.menu a.sub")));
        Assert.Equal(["Rifles", "Handguns"], cut.FindAll("nav.menu a.sub").Select(a => a.TextContent.Trim()));
        Assert.Equal("Weapons", cut.Find("nav.menu a.top.open").TextContent.Trim());  // the top-level label is the translated one
    }

    /// <summary>The website's Settings menu has the four entries that work there (the launcher's folders, caches and dialogs are not on it); the settings page links the avatar only and shows six items disabled, none for Facebook.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheWebsiteSettingsMenuAndPageHaveOnlyWhatWorks(bool live)
    {
        Live(live);
        var cut = Render<SettingsMenu>();
        Assert.Equal(5, cut.FindAll("li").Count);
        Assert.Equal(["/settings", "/rewards", "/settings/game-management", "/restore"], cut.FindAll("a[href^='/']").Select(a => a.GetAttribute("href")));
        Assert.Empty(cut.FindAll("#seasonal-events"));  // the website cannot start a hunt: the setting is in the launcher
        Assert.Empty(cut.FindAll("li[aria-disabled=true]"));  // every entry works

        var page = Render<Settings>();
        Assert.Equal(["Avatar", "Name", "Multiplayer bans", "Profile settings", "Signed-in devices", "Add-ons"], page.FindAll("nav.menu li a").Select(a => a.TextContent.Trim()));  // the six that work (add-ons: while the server offers one)
        Assert.Equal(["/settings", "/settings/name", "/settings/bans", "/settings/profile", "/settings/devices", "/settings/addons"], page.FindAll("nav.menu li a").Select(a => a.GetAttribute("href")));
        Assert.Equal(["Account email", "Language & time zone", "Purchase History", "Steam settings"], page.FindAll("nav.menu li[aria-disabled=true] > span:not(.sr)").Select(s => s.TextContent.Trim()));
        Assert.DoesNotContain("Facebook", page.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMultiplayerBansTabListsTheBannedPlayersWithAnUnbanEach(bool live)
    {
        Live(live);
        var page = Render<Settings>(p => p.Add(s => s.Tab, "bans"));
        Assert.Equal(["Multiplayer bans"], page.FindAll("nav.menu li.on a").Select(a => a.TextContent.Trim()));
        Assert.Equal(["Hunter04", "Hunter02"], page.FindAll("ul.list li a.handle").Select(a => a.TextContent.Trim()));
        Assert.Equal(["2026-11-20", "2026-11-03"], page.FindAll("ul.list li .date").Select(d => d.TextContent.Trim()));
        Assert.Equal(["Unban", "Unban"], page.FindAll("ul.list li button").Select(b => b.TextContent.Trim()));
        Assert.Empty(page.FindAll("p.empty"));
        Assert.Empty(page.FindAll(".avatars"));  // not the avatar page
    }

    // a ban's day is the day in the viewer's zone: Hunter04 at 2026-11-20 09:30 UTC is still the 20th in New York, Hunter02 at 14:05 UTC on the 3rd is the 4th in Tokyo
    [Theory]
    [InlineData("America/New_York", "2026-11-20", "2026-11-03")]
    [InlineData("Pacific/Auckland", "2026-11-20", "2026-11-04")]
    public void ABansDayIsTheDayInTheViewersZone(string zone, string first, string second)
    {
        Live(false);
        var page = Render<Settings>(p => p.Add(s => s.Tab, "bans").AddCascadingValue("Zone", TimeZoneInfo.FindSystemTimeZoneById(zone)));
        Assert.Equal([first, second], page.FindAll("ul.list li .date").Select(d => d.TextContent.Trim()));
    }

    [Fact]
    public void UnbanningAsksFirstAndTheLastOneLeavesTheEmptyText()
    {
        var modal = Services.GetRequiredService<ModalService>();
        var page = Render<Settings>(p => p.Add(s => s.Tab, "bans"));
        void Answer(string handle, bool yes)
        {
            page.Find("ul.list li button").Click();
            // the click may wait behind the last answer's render: answer only the dialog it opens, never the last one again
            page.WaitForAssertion(() => Assert.True(modal.Parameters?["Answer"] is TaskCompletionSource<bool> { Task.IsCompleted: false }));
            Assert.Contains(handle, (string)modal.Parameters!["Text"]!);
            ((TaskCompletionSource<bool>)modal.Parameters["Answer"]!).SetResult(yes);
        }
        Answer("Hunter04", false);  // the player says no: nothing changes
        page.WaitForAssertion(() => Assert.Equal(["Hunter04", "Hunter02"], page.FindAll("ul.list li a.handle").Select(a => a.TextContent.Trim())));
        Answer("Hunter04", true);
        page.WaitForAssertion(() => Assert.Equal(["Hunter02"], page.FindAll("ul.list li a.handle").Select(a => a.TextContent.Trim())));
        Answer("Hunter02", true);
        page.WaitForAssertion(() => Assert.Equal("You have not banned any player.", page.Find("p.empty").TextContent.Trim()));
        Assert.Empty(page.FindAll("ul.list"));
    }

    [Theory]
    [InlineData(false, "/settings")]
    [InlineData(true, "/restore")]
    public void TheSettingsHeadingOpensRestoreLive(bool live, string href)
    {
        Live(live);
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Session("Fox", 5)));
        Assert.Equal(href, cut.Find("div.settings > a").GetAttribute("href"));
    }

    /// <summary>Answers the skills, statistics, dogs, ranks, achievements, trophies, hunts, score and best paths with theirs and every other with the profile header.</summary>
    sealed class Server(string header, string skills, string statistics = "{}", string dogs = "{}", string ranks = "{}", string achievements = "{}", string hunts = "{}", string hunt = "{}", string score = "{}", string best = "{}", string trophies = "{}", string challenges = "{}") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(request.RequestUri!.AbsolutePath switch { var p when p.EndsWith("/skills") => skills, var p when p.EndsWith("/statistics") => statistics, var p when p.EndsWith("/dogs") => dogs, var p when p.EndsWith("/ranks") => ranks, var p when p.EndsWith("/achievements") => achievements, var p when p.EndsWith("/trophies") => trophies, var p when p.EndsWith("/challenges") => challenges, var p when p.EndsWith("/best") => best, var p when p.EndsWith("/hunts") => hunts, var p when p.Contains("/hunts/") => hunt, var p when p.Contains("/score/") => score, _ => header }, System.Text.Encoding.UTF8, "application/json") });
    }

    [Fact]
    public void ARealPlayersProfileIsTheServersHeaderWithTheTabsOfAServerSource()
    {
        const string header = """{"handle":"Fox","hunterscore":5,"rank":3,"membership":"Hunter","avatar":"https://web.test/media/avatar/256/1000000.png","background":"exploration_3.png","ribbon":"elk.png"}""";
        const string skills = """{"species":[{"name":"Red Fox","spotting":2.5,"tracking":1.007}],"weapons":[]}""";
        var server = new HttpClient(new Server(header, skills)) { BaseAddress = new Uri("http://server.test") };
        var real = new ServerProfileService(server, server, new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance);
        Services.AddSingleton<IProfileService>(real);
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "skills"));
        cut.WaitForAssertion(() => Assert.Equal("Fox", cut.Find("h1").TextContent));
        Assert.Equal("Hunter", cut.Find("p.sub span").TextContent);
        Assert.Equal("avatar-1000000", cut.Find(".polaroid .avatar").GetAttribute("aria-label"));
        Assert.Equal(["polaroid-back", "avatar-1000000", "polaroid-front"], cut.FindAll(".polaroid .asset-slot").Select(s => s.GetAttribute("aria-label")));  // the avatar between the two pictures
        Assert.Equal("profile-bg-exploration_3", cut.Find(".head .banner").GetAttribute("aria-label"));  // the live site draws the header picture the player chose
        Assert.Equal("ribbon-elk", cut.Find(".head .ribbon").GetAttribute("aria-label"));  // the collector ribbon hangs under the avatar, on whatever tab
        Assert.Equal(["/profile/Fox/ranks", "/profile/Fox/achievements", "/profile/Fox/skills", "/profile/Fox/statistics", "/profile/Fox/gallery", "/profile/Fox/trophies", "/profile/Fox/dogs"], cut.FindAll("ul.tabs a").Select(a => a.GetAttribute("href")));  // ServerProfileService.Tabs: the tabs with a server source; Friends only on the own profile
        cut.WaitForAssertion(() => Assert.Equal("Red Fox", cut.Find("section.card h4").TextContent));
        Assert.Single(cut.FindAll("button.request"));  // the page's session is signed in: the friend request is the server's
    }

    [Fact]
    public void AProfileTheServerRefusedForTooManyReadsSaysToWaitInsteadOfNotFound()
    {
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Answer(HttpStatusCode.TooManyRequests, """{"status":"rate_limited"}""")) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "skills"));
        cut.WaitForAssertion(() => Assert.Equal("Too many pages were read in a short time. Wait a little, then reload the page.", cut.Find("#read-wait").TextContent.Trim()));
        Assert.Empty(cut.FindAll("h1"));
    }

    [Fact]
    public void TheFriendsTabIsOnlyOnTheOwnProfile()
    {
        Services.AddSingleton<IProfileService>(Real(new Server("""{"handle":"Hunter01","hunterscore":5,"rank":3}""", "{}")));  // the page's session is Hunter01
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Hunter01").Add(h => h.Tab, "skills"));
        cut.WaitForAssertion(() => Assert.Equal("/profile/Hunter01/friends", cut.FindAll("ul.tabs a").Last().GetAttribute("href")));
    }

    [Fact]
    public void ARealPlayerWithoutABackgroundHasNoBanner()
    {
        Services.AddSingleton<IProfileService>(Real(new Server("""{"handle":"Fox","hunterscore":5,"rank":3,"background":null}""", "{}")));
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "skills"));
        cut.WaitForAssertion(() => Assert.Equal("Fox", cut.Find("h1").TextContent));
        Assert.Empty(cut.FindAll(".banner"));  // not the mock's "profile-banner" box
        Assert.Empty(cut.FindAll(".ribbon"));  // no ribbon: nothing under the avatar
    }

    [Fact]
    public void TheStatisticsTabShowsTheServersLifetimeStatisticsOnly()
    {
        const string header = """{"handle":"Fox","hunterscore":5,"rank":3,"membership":"Hunter","avatar":null}""";
        const string statistics = """
            {"weapons":[{"weapon":"Fox Rifle","ammo":"Fox Bullet","shots":4,"accuracy":75.0,"kills":1,"killsPerHit":33.3,"longest":123.0}],
             "animals":[{"name":"Fox Deer","spotted":3,"tracked":2,"harvested":1}],"collectables":[],"distanceKm":5.0,"huntSeconds":7200}
            """;
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Server(header, "{}", statistics)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "statistics"));
        cut.WaitForAssertion(() => Assert.Contains("Fox Rifle", cut.Markup));
        Assert.Contains("Fox Deer", cut.Markup);
        Assert.Equal(["/profile/Fox/statistics/lifetime", "/profile/Fox/statistics/history", "/profile/Fox/statistics/best"], cut.FindAll("ul.pills a").Select(a => a.GetAttribute("href")));  // the mock's last hunt is hidden
    }

    [Fact]
    public void TheBestPillShowsTheServersPersonalBestsWithItsSeasonsAndWithoutSheetLinks()
    {
        const string header = """{"handle":"Fox","hunterscore":5,"rank":3,"membership":"Hunter","avatar":null}""";
        const string best = """{"rows":[{"species":"Fox Deer","score":50.5,"range":60.25,"weapon":"Fox Rifle","ts":1700000500,"kill":9}]}""";
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Server(header, "{}", best: best)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "statistics").Add(h => h.Sub, "best"));
        cut.WaitForAssertion(() => Assert.Contains("Fox Rifle", cut.Markup));
        Assert.Equal(["Fox Deer", "Fox Rifle", "2023-11-14 22:21"], cut.FindAll("table.hist tbody td").Take(3).Select(td => td.TextContent));
        Assert.NotEmpty(cut.FindAll("select#season"));
        Assert.Empty(cut.FindAll("table.hist a"));
    }

    const string Hunter = """{"handle":"Fox","hunterscore":5,"rank":3}""";

    ServerProfileService Real(Server server) => new(new HttpClient(server) { BaseAddress = new Uri("http://server.test") },
        new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance);

    [Fact]
    public void TheHistoryTabListsTheServersHuntsAndLinksEachToItsPage()
    {
        const string hunts = """{"page":1,"pages":1,"total":3,"rows":[{"id":12,"start":1700000100,"seconds":3600,"reserve":"Fox Reserve","lodge":"Border Lodge","collectables":0,"kills":2},{"id":11,"start":1699990000,"seconds":0,"reserve":"Fox Reserve","lodge":"","collectables":1,"kills":0},{"id":10,"start":1699980000,"seconds":0,"reserve":"Fox Reserve","lodge":"","lodgeUnknown":true,"collectables":0,"kills":0}]}""";
        Services.AddSingleton<IProfileService>(Real(new Server(Hunter, "{}", hunts: hunts)));
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "statistics").Add(h => h.Sub, "history"));
        cut.WaitForAssertion(() => Assert.Equal(["/profile/Fox/expedition/12", "/profile/Fox/expedition/11", "/profile/Fox/expedition/10"], cut.FindAll("table.hist a").Select(a => a.GetAttribute("href"))));
        Assert.Equal("2023-11-14 22:15", cut.Find("table.hist a").TextContent);
        Assert.Contains("Fox Reserve", cut.Markup);
        Assert.Equal(["Border Lodge", "Tent", "Unknown"], cut.FindAll("table.hist tbody tr").Select(r => r.Children[3].TextContent));  // a hunt with no start is "Tent", an unlisted place "Unknown"
    }

    [Fact]
    public void TheHuntPageShowsTheServersHuntAndLinksOnlyTheKillsWithASheet()
    {
        const string hunt = """
            {"id":12,"reserve":"Fox Reserve","lodge":"Border Lodge","start":1700000100,"end":1700003700,"weapons":[{"weapon":"Fox Rifle","ammo":"Fox Bullet","shots":1,"accuracy":100.0,"kills":1,"killsPerHit":100.0,"longest":82.0}],
             "animals":[{"name":"Fox Deer","spotted":0,"tracked":0,"harvested":2}],"collectables":[],"achievements":[],"distanceKm":4.0,"seconds":3600,"antlers":[],
             "kills":[{"id":5,"species":"Fox Deer","weapon":"Fox Rifle","ammo":"Fox Bullet","distanceM":82.0,"score":120.5,"weightKg":64.35,"when":1700000500,"sheet":true,"harvestValue":70.25,"shots":2,"weaponsUsed":["Fox Rifle","Fox Shotgun"]},
                      {"id":777,"species":"Restored Deer","weapon":"Fox Rifle","ammo":"Fox Bullet","distanceM":60.0,"score":99.0,"weightKg":50.0,"when":1700000600,"sheet":false}]}
            """;
        Services.AddSingleton<IProfileService>(Real(new Server(Hunter, "{}", hunt: hunt)));
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "expedition").Add(h => h.Sub, "12"));
        cut.WaitForAssertion(() => Assert.Contains("Fox Reserve", cut.Markup));
        Assert.Contains("Fox Rifle", cut.Markup);
        Assert.Equal("Fox Reserve - Border Lodge", cut.Find(".head .where").TextContent);
        Assert.Equal(["/profile/Fox/score/5"], cut.FindAll("section.kill a").Select(a => a.GetAttribute("href")));  // the restored kill has no sheet yet
        Assert.Contains("Restored Deer", cut.Markup);
        var kill = cut.Find("section.kill");  // the first kill, with the new fields of the server
        Assert.Contains("70.2500", kill.TextContent);
        Assert.Equal("Fox Rifle, Fox Shotgun", kill.QuerySelectorAll("dd").Last().TextContent);
    }

    [Fact]
    public void TheScoreSheetPageShowsTheServersSheet()
    {
        const string score = """
            {"kind":"antler","species":"Fox Deer","facts":[],"rows":[{"label":"1. Length of Main Beam","a":40.0,"b":40.0,"c":80.0},{"label":"5. Inside Span of Main Beams","a":null,"b":null,"c":45.0}],"abnormal":[],"sums":[],
             "weapon":"Fox Rifle","scope":true,"ammo":"Fox Bullet","distanceM":82.0,"state":"Idle","bodyPart":"Neck","stance":"Prone","platform":"None","weightKg":64.35,"type":"Common (M)","woundTime":4.5,"integrity":97,
             "shotLocation":"Fox Reserve (-9593, 8198)","shots":1,"when":1700000500,"expeditionId":12,"score":120.5,"harvestValue":70.25,
             "shotRows":[{"n":1,"weapon":"Fox Rifle","scope":"Fox Scope","ammo":"Fox Bullet","distanceM":82.0,"state":"Idle","bodyPart":"Neck","stance":"Prone","platform":"None"}],"sponsors":[],"ethical":true,"hasScore":true,"integrityExact":97.25}
            """;
        Services.AddSingleton<IProfileService>(Real(new Server(Hunter, "{}", score: score)));
        Live(true);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Fox").Add(h => h.Tab, "score").Add(h => h.Sub, "5"));
        cut.WaitForAssertion(() => Assert.Contains("1. Length of Main Beam", cut.Markup));
        Assert.Contains("Fox Reserve (-9593, 8198)", cut.Markup);
        Assert.Equal("/profile/Fox/expedition/12", cut.Find("div.info a").GetAttribute("href"));
        Assert.Contains("Fox Rifle", cut.Find("table.shot").TextContent);
        Assert.Contains("97.25%", cut.Find("div.info").TextContent);  // the integrity as the server stored it
    }

    [Fact]
    public void TheDogsTabShowsTheServersDogs()
    {
        const string header = """{"handle":"Fox","hunterscore":5,"rank":3}""";
        const string dogs = """{"dogs":[{"id":503,"name":"Rex","type":"Test Hound","variation":"Chocolate","level":2,"percent":25,"skills":[{"skill":"LOYALTY_STAMINA","title":"Loyalty Stamina","type":"loyalty","level":2},{"skill":"RETRIEVE_SOFT_MOUTH","title":"Retrieve Soft Mouth","type":"retrieving","level":1}],"ribbons":9}]}""";
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Server(header, "{}", dogs: dogs)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Live(true);
        var cut = Render<DogsTab>(p => p.Add(d => d.Handle, "Fox"));
        cut.WaitForAssertion(() => Assert.Equal("Rex", cut.Find("ul.dogs li h2").TextContent));
        Assert.Equal("Test Hound (Chocolate)", cut.Find("ul.dogs li .breed").TextContent);
        Assert.Equal(["store-item-503", "dog-skill-loyalty-stamina-2", "dog-skill-retrieve-soft-mouth-1", "dog-trophy-ribbon-9"], cut.FindAll(".asset-slot").Select(s => s.GetAttribute("aria-label")));
        Assert.Equal("Loyalty Stamina (Lvl: 2)", cut.Find("ul.dogs .skills span.loyalty").GetAttribute("data-tip"));
        Assert.Contains("border-bottom-color:#3f2f24", cut.Find("ul.dogs li").GetAttribute("style"));
    }

    const string Ranks = """
        {"cap":1000,"ranks":[{"id":2,"category":"animals","name":"Red Fox","value":4212},{"id":1,"category":"animals","name":"Alpine Ibex","value":7},
                             {"id":41,"category":"weapons","name":"Rifle","value":3},{"id":38,"category":"collectables","name":"Mushrooms","value":0}],
         "milestones":[]}
        """;

    ServerProfileService RealRanks() => new(new HttpClient(new Server("""{"handle":"Fox","hunterscore":5,"rank":3}""", "{}", ranks: Ranks)) { BaseAddress = new Uri("http://server.test") },
        new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance);

    /// <summary>Pinned (with the UI culture, which picks the labels) to en-US, so the English labels and plain integers do not depend on the machine's culture.</summary>
    static void InEnglish(Action check)
    {
        var before = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("en-US", useUserOverride: false);
        try { check(); }
        finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = before; }
    }

    [Fact]
    public void TheRanksTabShowsTheServersCountsByAnimalName() => InEnglish(() =>
    {
        Services.AddSingleton<IProfileService>(RealRanks());
        Live(true);
        var cut = Render<RanksTab>(p => p.Add(r => r.Handle, "Fox").Add(r => r.Sub, "animals"));
        cut.WaitForAssertion(() => Assert.Equal(["Alpine Ibex", "Red Fox"], cut.FindAll("div.what h4").Select(h => h.TextContent)));
        Assert.Equal(["7", "4212"], cut.FindAll("div.what .bar b").Select(b => b.TextContent));  // the number is the whole count, the bar stops at the cap
        Assert.Equal(["width:0%", "width:100%"], cut.FindAll("div.what .bar i").Select(i => i.GetAttribute("style")));
        Assert.Equal(["rank-1", "rank-2"], cut.FindAll("div.row .asset-slot").Select(s => s.GetAttribute("aria-label")));  // each rank's own picture, by its game id
    });

    [Fact]
    public void TheTrophiesTabDrawsTheCompetitionPictureByItsFileName()
    {
        const string trophies = """
            {"page":1,"pages":1,"total":2,"rows":[{"name":"Elk Gold","date":"2026-09-14","competitionId":12,"competition":"Test Cup","image":"elk_gold"},
                                                   {"name":"No Picture","date":"","competitionId":null,"competition":null,"image":null}]}
            """;
        Services.AddSingleton<IProfileService>(Real(new Server(Hunter, "{}", trophies: trophies)));
        Live(true);
        var cut = Render<TrophiesTab>(p => p.Add(t => t.Handle, "Fox"));
        cut.WaitForAssertion(() => Assert.Equal(["trophy-elk_gold", "trophy-No Picture"], cut.FindAll("ul.grid .asset-slot").Select(s => s.GetAttribute("aria-label"))));
        Assert.Equal(["Test Cup", ""], cut.FindAll("ul.grid h4").Select(h => h.TextContent));
        Assert.Empty(cut.FindAll("ul.grid a"));  // the live site has no competition pages
    }

    [Fact]
    public void TheRanksOverviewAddsTheRowsUpToTheCap() => InEnglish(() =>
    {
        Services.AddSingleton<IProfileService>(RealRanks());
        Live(true);
        var cut = Render<RanksTab>(p => p.Add(r => r.Handle, "Fox"));
        // hunterscore 1000 + 7 + 3 + 0 of 4 rows; animals 1007 of 2000 (a row counts 1000 at most), weapons 3 of 1000; collectables none
        cut.WaitForAssertion(() => Assert.Equal(["1010 / 4000 (25%)", "1007 / 2000 (50%)", "3 / 1000 (0%)", "0 / 1000 (0%)"], cut.FindAll("div.ov .bar .tip span:first-of-type").Select(b => b.TextContent.Split(": ")[1])));
    });

    [Fact]
    public void TheRanksOverviewHasBarsWithoutTextAndFocusableFigures() => InEnglish(() =>
    {
        Services.AddSingleton<IProfileService>(RealRanks());
        Live(true);
        var cut = Render<RanksTab>(p => p.Add(r => r.Handle, "Fox"));
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll("div.ov .bar").Count));
        Assert.DoesNotContain(cut.FindAll(".asset-slot"), s => s.GetAttribute("aria-label")!.StartsWith("ribbon-"));  // the ribbon is the header's, not the overview's
        foreach (var bar in cut.FindAll("div.ov .bar"))
        {
            Assert.Equal("", bar.QuerySelector(".track")!.TextContent);  // the bar itself holds no text
            Assert.Equal("0", bar.GetAttribute("tabindex"));
            Assert.NotNull(bar.QuerySelector("small.tip[role=tooltip]"));
            Assert.Equal(bar.QuerySelector("small.tip")!.Id, bar.GetAttribute("aria-describedby"));
        }
        // each tooltip names its bar and gives the figures, as the original's ranks summary does
        Assert.Equal(["Hunter Score", "Animals", "Weapons", "Collectables"], cut.FindAll("div.ov .bar .tip > b").Select(b => b.TextContent));
    });


    [Fact]
    public void TheAchievementsTabShowsTheServersOverviewMilestonePagesAndChallenges()
    {
        var (c, u) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (CultureInfo.GetCultureInfo("en"), CultureInfo.GetCultureInfo("en"));  // the texts' separators follow the culture
        try
        {
            const string header = """{"handle":"Fox","hunterscore":5,"rank":3}""";
            const string achievements = """{"categories":[{"name":"Animals","level":1,"done":4,"total":5}],"unlocked":4,"recent":[{"title":"25 Mule Deer","description":"25 Mule Deer harvested.","date":"2023-11-15"}]}""";
            const string ranks = """{"cap":1000,"ranks":[],"milestones":[{"category":"weapons","title":"Test Rifle","stepTitle":"%d Test Rifle","stepText":"%d Test Rifle harvests in the reserve.","icon":"1/82_90","steps":[1,25],"value":3}]}""";
            const string challenges = """{"rows":[{"id":15,"title":"Assassin","description":"Kill three animals within 5 minutes.","done":true,"date":"2024-05-16"},{"id":17,"title":"Truffle Pig","description":"Find five mushrooms in one hunt.","done":false,"date":null},{"id":25,"title":"Lucky Luke","description":"Kill an albino.","done":true,"date":null}]}""";
            Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Server(header, "{}", ranks: ranks, achievements: achievements, challenges: challenges)) { BaseAddress = new Uri("http://server.test") },
                new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
            Live(true);
            var cut = Render<AchievementsTab>(p => p.Add(a => a.Handle, "Fox").Add(a => a.Sub, "challenges"));  // the server's list: title and description, the day of a completed one that has it
            cut.WaitForAssertion(() => Assert.Equal(["Assassin", "Truffle Pig", "Lucky Luke"], cut.FindAll("div.item .text b").Select(b => b.TextContent)));
            Assert.Equal(["Kill three animals within 5 minutes.", "Find five mushrooms in one hunt.", "Kill an albino."], cut.FindAll("div.item .text span").Select(s => s.TextContent));
            Assert.Equal(["item", "item todo", "item"], cut.FindAll("div.item").Select(i => i.ClassName));  // the one not completed is greyed out
            Assert.Equal(["2024-05-16"], cut.FindAll("div.item time").Select(t => t.TextContent));  // and has no day, as the completed one without a day
            cut = Render<AchievementsTab>(p => p.Add(a => a.Handle, "Fox").Add(a => a.Sub, "challenges").AddCascadingValue("DateFormat", "dd/MM/yyyy"));  // #1497: the day follows the account's date format
            cut.WaitForAssertion(() => Assert.Equal(["16/05/2024"], cut.FindAll("div.item time").Select(t => t.TextContent)));
            Assert.Equal(["Completed", "", "Completed"], cut.FindAll("div.item").Select(i => i.QuerySelector(".sr")?.TextContent ?? ""));  // a screen reader hears which are completed
            Assert.Empty(cut.FindAll("p.empty"));
            cut = Render<AchievementsTab>(p => p.Add(a => a.Handle, "Fox"));
            cut.WaitForAssertion(() => Assert.Equal("25 Mule Deer", cut.Find("div.item .text b").TextContent));
            Assert.Contains("2023-11-15", cut.Find("div.item time").TextContent);
            Assert.Contains("4", cut.Find("p.line").TextContent);
            var bar = cut.Find("div.ov .bar");  // the category bar is focusable and names a tooltip at the end of its fill
            Assert.Equal("0", bar.GetAttribute("tabindex"));
            Assert.Equal("0.8", bar.GetAttribute("style")!.Split(':')[1]);
            Assert.Equal("Animals Unlocked: 4 / 5 (80.0%)", bar.QuerySelector(".tip")!.TextContent);
            Assert.Equal("img", bar.GetAttribute("role"));
            Assert.Equal("Animals", bar.GetAttribute("aria-label"));
            Assert.Equal("tip-ov-0", bar.GetAttribute("aria-describedby"));
            Assert.Equal(bar.GetAttribute("aria-describedby"), bar.QuerySelector(".tip")!.Id);
            Assert.Equal(6, cut.FindAll("ul.pills a").Count);
            cut = Render<AchievementsTab>(p => p.Add(a => a.Handle, "Fox").Add(a => a.Sub, "weapons"));
            cut.WaitForAssertion(() => Assert.Contains("Test Rifle", cut.Find("div.row h4").TextContent));
            Assert.Contains("ach-icon-1/82_90", cut.Find("div.row").TextContent);  // the labelled box names its slot
            var tips = cut.FindAll(".steps > span");  // a focusable step names its tooltip: the texts with the threshold, then Done or the progress within the step
            Assert.All(tips, s => Assert.Equal("0", s.GetAttribute("tabindex")));
            Assert.Equal(["1 Test Rifle", "25 Test Rifle"], tips.Select(s => s.QuerySelector("b")!.TextContent));
            Assert.Equal("25 Test Rifle harvests in the reserve.", tips[1].QuerySelectorAll("span")[0].TextContent);
            Assert.Equal("Progress: 2/24 (8%)", tips[1].QuerySelector(".tip .meter")!.TextContent);  // the text is written on the bar
            Assert.Equal(["got", "next"], tips.Select(s => s.ClassName!.Trim()));  // the step in progress is the first one not reached
            Assert.Equal(["--c:0.25", "--c:0.75;--p:8%"], tips.Select(s => s.GetAttribute("style")));  // each step's centre, for the tooltip and its pointer; the step in progress also its progress
            Assert.Equal(tips[1].GetAttribute("aria-describedby"), tips[1].QuerySelector(".tip")!.Id);
            Assert.Null(tips[0].QuerySelector(".meter"));
        }
        finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (c, u); }
    }

    // no challenges in the list, and an answer that fails, show the empty state: never the mock's eight challenges
    [Theory]
    [InlineData("""{"rows":[]}""")]
    [InlineData("<html>")]
    public void TheChallengesPageWithNoListOrAFailedAnswerIsTheEmptyStateNotTheMocks(string challenges)
    {
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Server("""{"handle":"Fox","hunterscore":5,"rank":3}""", "{}", challenges: challenges)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Live(true);
        var cut = Render<AchievementsTab>(p => p.Add(a => a.Handle, "Fox").Add(a => a.Sub, "challenges"));
        cut.WaitForAssertion(() => Assert.Equal("No challenges to display.", cut.Find("p.empty").TextContent));
        Assert.Empty(cut.FindAll("div.item"));
    }

    /// <summary>The profile of <see cref="Inner"/> with only <see cref="Tabs"/> shown.</summary>
    public class TabsOf : System.Reflection.DispatchProxy
    {
        public IProfileService Inner = new MockProfileService();
        public IReadOnlySet<string>? Tabs;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(Inner, args);
            return method.Name == nameof(IProfileService.ProfileAsync) ? Shown((Task<Profile?>)result!) : result;
        }

        // an await, not ContinueWith: a continuation on the thread pool needs a free thread, so the page waited for one and bUnit's one-second wait ran out when the pool was busy
        async Task<Profile?> Shown(Task<Profile?> profile) => (await profile)! with { Tabs = Tabs };
    }

    // each tab is hidden on its own until it has a server source; an address of a hidden tab opens the first shown one
    // (TabsOf awaits instead of hopping to the thread pool: 30 full-suite runs, 10 rounds of 3 at once, passed; before, the three cases failed under load)
    [Theory]
    [InlineData(null)]
    [InlineData("ranks")]
    [InlineData("expedition")]
    public void OnlyTheTabsWithASourceAreShown(string? asked)
    {
        var proxy = System.Reflection.DispatchProxy.Create<IProfileService, TabsOf>();
        ((TabsOf)(object)proxy).Tabs = new HashSet<string> { "statistics" };
        Services.AddSingleton(proxy);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Hunter05").Add(h => h.Tab, asked));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("ul.tabs")));
        Assert.Equal(["/profile/Hunter05/statistics"], cut.FindAll("ul.tabs a").Select(a => a.GetAttribute("href")));
        Assert.Single(cut.FindAll("ul.tabs li.on"));
    }

    [Fact]
    public void AFictionalHuntersProfileKeepsItsTabs()
    {
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Hunter05"));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("ul.tabs")));
    }

    // the community server has no antler boards: the live site offers the six it has, and the address of an antler board goes to the score board
    [Theory]
    [InlineData("score", "/")]
    [InlineData("halloffame", "/")]
    [InlineData("antlers/single", "/leaderboards/score")]
    [InlineData("bustthrough", "/")]
    public void TheLiveBoardsAreTheServersSixAndItsHuntingStatistics(string path, string landed)
    {
        Services.AddSingleton<ILeaderboardsService>(new ServerLeaderboardsService(
            new HttpClient(new Answer(HttpStatusCode.OK, """{"page": 1, "pages": 1, "total": 0, "rows": []}""")) { BaseAddress = new Uri("http://server.test") }, new ServerCookie(), NullLogger<ServerLeaderboardsService>.Instance));
        Live(true);
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        var cut = Render<Leaderboards>(p => p.Add(l => l.Path, path));

        Assert.Equal(landed, "/" + nav.ToBaseRelativePath(nav.Uri));
        Assert.Equal(["/leaderboards/score", "/leaderboards/range", "/leaderboards/hunterscore", "/leaderboards/halloffame", "/leaderboards/lanebandit", "/leaderboards/bustthrough", "/statistics"], cut.FindAll(".tabs a").Select(a => a.GetAttribute("href")));
    }

    // the live help keeps its support tab and the daily missions': the other tabs are the mock's, and their addresses go to /help
    [Theory]
    [InlineData("guides", null, "/help")]
    [InlineData("tutorials", null, "/help")]
    [InlineData(null, 2, "/help")]
    [InlineData("community", null, "/help")]
    [InlineData(null, null, "/")]
    public void TheLiveHelpIsItsSupportTab(string? tab, int? section, string landed)
    {
        Live(true);
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        var cut = Render<Help>(p => p.Add(h => h.Tab, tab).Add(h => h.Section, section));

        Assert.Equal(landed, "/" + nav.ToBaseRelativePath(nav.Uri));
        Assert.Equal(["/help", "/help/day-mission"], cut.FindAll(".tabs a").Select(a => a.GetAttribute("href")));
        Assert.Empty(cut.FindAll("a.banner"));
    }

    [Fact]
    public void TheLiveHelpKeepsTheDailyMissionTab()
    {
        Live(true);
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        var cut = Render<Help>(p => p.Add(h => h.Tab, "day-mission"));

        Assert.Equal("/", "/" + nav.ToBaseRelativePath(nav.Uri));  // not sent to /help
        Assert.NotEmpty(cut.FindAll(".dm"));
    }

    // signed out the help is its support tab: the strip, the panel and the banner; the other tabs' addresses go to it
    [Theory]
    [InlineData(true, null, null)]
    [InlineData(false, null, null)]
    [InlineData(false, "tutorials", null)]
    [InlineData(false, "guides", null)]
    [InlineData(false, "community", null)]
    [InlineData(false, "day-mission", null)]
    [InlineData(false, null, 2)]
    public async Task SignedOutTheHelpIsTheSupportTabOnly(bool live, string? tab, int? section)
    {
        Live(live);
        await Services.GetRequiredService<ISessionService>().SignOutAsync();
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        var cut = Render<Help>(p => p.Add(h => h.Tab, tab).Add(h => h.Section, section));

        Assert.Equal(["/help"], cut.FindAll(".tabs a").Select(a => a.GetAttribute("href")));
        Assert.Empty(cut.FindAll("a.banner, .videos, .where, .dm"));  // no tutorials banner, videos, community sites or daily missions
        Assert.NotEmpty(cut.FindAll("ul.links"));                        // the support panel
        if (tab is not null || section is not null) Assert.Equal("/help", "/" + nav.ToBaseRelativePath(nav.Uri));
    }

    [Fact]
    public void TheMockHelpKeepsItsTabsAndBanner()
    {
        Live(false);

        var cut = Render<Help>();

        Assert.Equal(5, cut.FindAll(".tabs a").Count);
        Assert.Single(cut.FindAll("a.banner"));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void ABoardWithoutARankSaysNothingAboutItLive(bool live, int blocks)
    {
        Services.AddSingleton<ILeaderboardsService>(new ServerLeaderboardsService(
            new HttpClient(new Answer(HttpStatusCode.OK, "{}")) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = "abc" }, NullLogger<ServerLeaderboardsService>.Instance));
        Live(live);
        var cut = Render<Leaderboards>(p => p.Add(l => l.Path, "lanebandit"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("table.board")));
        Assert.Equal(blocks + 1, cut.FindAll("div.mine").Count);  // and the "Top 100" label
        Assert.Equal(blocks, cut.FindAll("p.norank").Count);
        if (!live) Assert.Contains("appear! Get Lane Bandit", cut.Find("a[href='/store/item/66']").ParentElement!.TextContent);
    }

    // the friend requests are the server's: a signed-in player can ask any other hunter, the live site too
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHunterOffersAFriendRequestLiveToo(bool live)
    {
        Live(live);
        var cut = Render<HunterProfile>(p => p.Add(h => h.Handle, "Hunter05"));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("ul.tabs")));
        Assert.Single(cut.FindAll("button.request"));
    }

    /// <summary>Answers by path: the friends page of a hunter, the signed-in player's friends, and a change of them (kept in <see cref="Posts"/>).</summary>
    sealed class FriendsServer : HttpMessageHandler
    {
        public readonly List<string> Posts = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post) Posts.Add(path + "?" + await request.Content!.ReadAsStringAsync(ct));
            var body = path switch
            {
                "/hunters/Fox/friends" => """{"page":1,"pages":2,"total":21,"rows":[{"handle":"Birch","hunterscore":120},{"handle":"Elm","hunterscore":80}]}""",
                "/hunters/Fox" => """{"handle":"Fox","hunterscore":5,"rank":3}""",
                "/account/friends" => """{"friends":[{"handle":"Birch","online":true},{"handle":"Elm","online":false}],"requests":[{"handle":"Oak","online":false},{"handle":"Ash","online":false}],"pending":[{"handle":"Fox","online":false}]}""",
                _ => """{"status":"ok"}""",
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    ServerFriendsService FriendsOf(FriendsServer server) =>
        new(new HttpClient(server) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = "abc" }, NullLogger<ServerFriendsService>.Instance);

    [Fact]
    public void TheFriendsTabShowsTheServersFriendsWithTheirMessageButtons()
    {
        var server = new FriendsServer();
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(server) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Services.AddSingleton<IFriendsService>(FriendsOf(server));
        Live(true);
        var cut = Render<FriendsTab>(p => p.Add(t => t.Handle, "Fox").Add(t => t.Own, true));
        cut.WaitForAssertion(() => Assert.Equal(["Birch", "Elm"], cut.FindAll("ul.list a.handle").Select(a => a.TextContent)));
        Assert.Equal(["/messages/Birch", "/messages/Elm"], cut.FindAll("a[href^='/messages']").Select(a => a.GetAttribute("href")!));  // messages between friends
        Assert.Equal(2, cut.FindAll("button.btn-inverse").Count);  // the remove buttons of the own list
        Assert.Equal("/profile/Fox/friends/2", cut.Find("p.pager a").GetAttribute("href"));  // 21 friends: a second page
    }

    // the gallery is the server's pictures by their links; the owner can delete, share and download, a visitor only looks
    [Theory]
    [InlineData(true, 2, 1)]
    [InlineData(false, 0, 0)]
    public void TheGalleryTabShowsTheServersPicturesAndTheOwnerDeletesSharesAndDownloads(bool own, int deletes, int downloads)
    {
        const string page = """{"page":1,"pages":1,"total":2,"rows":[{"id":7,"animal":"Red Deer","label":"88.5","kill":1107254527,"url":"https://game.test/a.jpg","thumbnail":"https://game.test/a-thumb.jpg"},{"id":6,"animal":"","label":"","url":"https://game.test/b.jpg","thumbnail":"https://game.test/b.jpg"}]}""";
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Answer(HttpStatusCode.OK, page)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Live(true);
        var cut = Render<GalleryTab>(p => p.Add(t => t.Handle, "Fox").Add(t => t.Own, own));
        cut.WaitForAssertion(() => Assert.Equal(["https://game.test/a-thumb.jpg", "https://game.test/b.jpg"], cut.FindAll("ul.grid img").Select(i => i.GetAttribute("src"))));
        Assert.StartsWith("Red Deer", cut.FindAll("ul.grid li > span")[0].TextContent);
        Assert.Equal("", cut.FindAll("ul.grid li > span")[1].TextContent);  // no kill, no score
        Assert.Equal(["/profile/Fox/score/1107254527"], cut.FindAll("ul.grid li > span a").Select(x => x.GetAttribute("href")));  // the kill whose score sheet the server has is linked
        Assert.Equal((deletes, deletes, downloads), (cut.FindAll("button.del").Count, cut.FindAll("button.share").Count, cut.FindAll("p.dl a").Count));
    }

    // a trophy shot the player took of another member's kill (#1041) is his: the caption links his kill's sheet and names him, and it has no Share or delete button on the player's own gallery
    [Fact]
    public void TheGalleryTabLinksATrophyShotOfAnotherMembersKillToHisKill()
    {
        const string page = """{"page":1,"pages":1,"total":1,"rows":[{"id":7,"animal":"Red Deer","label":"88.5","kill":31,"hunter":"Birch","url":"https://game.test/a.jpg","thumbnail":"https://game.test/a.jpg"}]}""";
        Services.AddSingleton<IProfileService>(new ServerProfileService(new HttpClient(new Answer(HttpStatusCode.OK, page)) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie(), new MockSessionService(() => null), new MockProfileService(), NullLogger<ServerProfileService>.Instance));
        Live(true);
        var cut = Render<GalleryTab>(p => p.Add(t => t.Handle, "Fox").Add(t => t.Own, true));
        cut.WaitForAssertion(() => Assert.Equal(["/profile/Birch/score/31"], cut.FindAll("ul.grid li > span a").Select(x => x.GetAttribute("href"))));
        Assert.StartsWith("Red Deer", cut.Find("ul.grid li > span a").TextContent);
        Assert.Equal("Kill by Birch", cut.Find("ul.grid li > span small.by").TextContent);
        Assert.Equal((0, 0), (cut.FindAll("button.del").Count, cut.FindAll("button.share").Count));
    }

    // only your own gallery can be downloaded: another player's download page goes back to his gallery
    [Fact]
    public void AnotherPlayersGalleryDownloadPageGoesBackToTheGallery()
    {
        Services.AddSingleton<IProfileService>(new MockProfileService());
        var cut = Render<GalleryTab>(p => p.Add(t => t.Handle, "Fox").Add(t => t.Own, false).Add(t => t.Sub, "download"));
        Assert.EndsWith("/profile/Fox/gallery", Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri);
        Assert.Empty(cut.FindAll("button.btn-primary"));
    }

    [Fact]
    public void TheStatusBarListsTheServersFriendsAndCountsItsRequests()
    {
        var server = new FriendsServer();
        Services.AddSingleton<IFriendsService>(FriendsOf(server));
        Live(true);
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Session("Fox", 5)));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("button.friends .dot")));
        Assert.Contains("2", cut.Find("button.friends").GetAttribute("aria-label"));
        cut.Find("button.friends").Click();
        cut.WaitForAssertion(() => Assert.Equal(["Oak", "Ash", "Birch", "Elm"], cut.FindAll("#friends .handle").Select(e => e.TextContent)));
        Assert.Equal(["/new-message/Birch", "/new-message/Elm"], cut.FindAll("#friends a[href^='/new-message']").Select(a => a.GetAttribute("href")!));
        // accepting asks the server; declining removes
        cut.Find("#friends .answer .btn-primary").Click();
        cut.WaitForAssertion(() => Assert.Single(server.Posts));
        cut.Find("#friends .answer .btn-inverse").Click();
        cut.WaitForAssertion(() => Assert.Equal(["/account/friends/add?handle=Oak", "/account/friends/remove?handle=Oak"], server.Posts));
    }

    /// <summary>Answers the signed-in player's conversations and the thread of one; Fern's is unread until the page posts that it was opened, as the server does.</summary>
    sealed class MessagesServer : HttpMessageHandler
    {
        bool read;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/account/messages" => $$"""{"conversations":[{"handle":"Fern","preview":"see you","ts":1700000200,"unread":{{(read ? "false" : "true")}}},{"handle":"Moss","preview":"hello","ts":1700000100,"unread":false}]}""",
                "/account/messages/thread" when request.RequestUri.Query == "?handle=Fern" => """{"messages":[{"mine":false,"content":"see you","ts":1700000200},{"mine":true,"content":"where?","ts":1700000150}]}""",
                "/account/messages/read" when request.Method == HttpMethod.Post && request.Headers.Contains("X-Requested-With")
                    && request.Content!.ReadAsStringAsync(ct).Result == "handle=Fern" && (read = true) => """{"status":"ok"}""",
                _ => """{"messages":[]}""",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public void TheMessagesPageShowsTheConversationsAndTheComposer()
    {
        Services.AddSingleton<IMessagesService>(new ServerMessagesService(new HttpClient(new MessagesServer()) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMessagesService>.Instance));
        Live(true);
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Fern"));
        cut.WaitForAssertion(() => Assert.Equal(["Fern", "Moss"], cut.FindAll("aside .who").Select(e => e.TextContent)));
        Assert.Equal(["see you", "where?"], cut.FindAll("div.thread .msg p").Select(e => e.TextContent));
        Assert.Equal(1, cut.FindAll("div.thread div.me").Count);
        Assert.Equal(3, cut.FindAll("textarea, #sendMessage, a[href='/new-message']").Count);  // messages can be sent to friends
        Assert.Empty(cut.FindAll("#receive-private-messages"));
    }

    // opening a conversation in the launcher or on the website marks it read on the server: the status bar's dot goes at once, not at its next read
    [Fact]
    public void OpeningAnUnreadConversationClearsTheStatusBarsDot()
    {
        Services.AddSingleton<IMessagesService>(new ServerMessagesService(new HttpClient(new MessagesServer()) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc" }, NullLogger<ServerMessagesService>.Instance));
        Live(true);
        var bar = Render<StatusBar>(p => p.Add(b => b.Session, new Session("Fox", 5)));
        bar.WaitForAssertion(() => Assert.Single(bar.FindAll("a[href='/messages'] .dot")));

        var page = Render<Messages>(p => p.Add(m => m.Handle, "Fern"));

        page.WaitForAssertion(() => Assert.Empty(page.FindAll("aside .dot")));
        bar.WaitForAssertion(() => Assert.Empty(bar.FindAll("a[href='/messages'] .dot")));
    }
}
