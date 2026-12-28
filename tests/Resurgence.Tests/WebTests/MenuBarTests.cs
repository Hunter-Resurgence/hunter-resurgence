using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

public sealed class MenuBarTests : UiContext
{
    /// <summary>The server's threshold 0: the Donate entry is not offered.</summary>
    sealed class Hidden : IDonateService
    {
        public Task<Donation?> GetAsync() => Task.FromResult<Donation?>(new(0, 0, []));
    }

    IReadOnlyList<string> ActiveItems(string path, bool launcher)
    {
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        Services.GetRequiredService<BunitNavigationManager>().NavigateTo(path);
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        return [.. cut.FindAll("ul.items a.active").Select(a => a.TextContent)];
    }

    [Fact]
    public void TheMissionsItemIsMarkedOnAPathThatContainsItsRoute()
    {
        var missions = ActiveItems("/missions/daily", false);
        Assert.Equal([Services.GetRequiredService<IStringLocalizer<Strings>>()["Menu.Missions"].Value], missions);
    }

    [Fact]
    public void AnItemIsMarkedWhenItsRouteIsAnywhereInThePath()
    {
        var items = ActiveItems("/help/missions", false);
        var l = Services.GetRequiredService<IStringLocalizer<Strings>>();
        Assert.Equal([l["Menu.Missions"].Value, l["Menu.Help"].Value], items);
    }

    [Theory]
    [InlineData("/competitions/170039", "Menu.Competitions")]
    [InlineData("/leaderboards/score", "Menu.Leaderboards")]
    public void TheRankingsListIsMarkedWithTheItemOfItsPage(string path, string item)
    {
        var l = Services.GetRequiredService<IStringLocalizer<Strings>>();
        Assert.Equal([l[item].Value], ActiveItems(path, false));
        var list = Render<MenuBar>(p => p.Add(m => m.SignedIn, true)).Find("ul.items .sub");
        Assert.StartsWith(l["Menu.Rankings"].Value, list.QuerySelector("button.active")!.TextContent);
        Assert.Equal(["/competitions", "/leaderboards"], list.QuerySelectorAll("a").Select(a => a.GetAttribute("href")));
    }

    [Theory]
    [InlineData("/statistics?r=3", 1)]
    [InlineData("/profile/Hunter01/statistics", 0)]  // a profile's tab, not the page
    public void TheStatisticsItemIsMarkedOnItsOwnPageOnly(string path, int marked)
    {
        Assert.Equal(marked, ActiveItems(path, false).Count);
        Assert.Empty(Render<MenuBar>(p => p.Add(m => m.SignedIn, true)).FindAll("ul.items .sub button.active"));
    }

    [Fact]
    public void InTheLauncherTheRootMarksTheNewsItem()
    {
        var items = ActiveItems("/", true);
        Assert.Equal([Services.GetRequiredService<IStringLocalizer<Strings>>()["Menu.News"].Value], items);
    }

    [Fact]
    public async Task TheLaunchersScrolledPageMenuKeepsItsPlaceButTakesNoFocus()
    {
        Services.GetRequiredService<HostMode>().Launcher = true;
        var quick = new QuickNav();
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true).Add(m => m.Quick, quick));
        Assert.False(cut.Find("nav").HasAttribute("inert"));

        await cut.InvokeAsync(() => quick.Set(true));

        cut.WaitForAssertion(() => Assert.True(cut.Find("nav").HasAttribute("inert")));
        Assert.NotEmpty(cut.FindAll("ul.items a"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMenuHasNoBankLinkInAnyMode(bool live)
    {
        Services.GetRequiredService<HostMode>().Live = live;
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        Assert.Empty(cut.FindAll("a[href='/bank/ems']"));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]  // the live site has the server's
    public void TheCompetitionsItemShowsOnTheLiveSiteToo(bool live, int items)
    {
        Services.GetRequiredService<HostMode>().Live = live;
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        Assert.Equal(items, cut.FindAll("a[href='/competitions']").Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMissionsItemOpensTheDailyPage(bool live)
    {
        Services.GetRequiredService<HostMode>().Live = live;
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        Assert.Equal("/missions/daily", cut.Find("ul.items a.active, ul.items a[href^='/missions']").GetAttribute("href"));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]  // the launcher's menu keeps its dashboard drop-down
    public void OnTheWebsiteHuntNowOpensTheLauncherAndFallsBackToTheDownloadPage(bool launcher, int links)
    {
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        var hunt = cut.FindAll("a.hunt");
        Assert.Equal(links, hunt.Count);
        Assert.All(hunt, a => { Assert.Equal("/download", a.GetAttribute("href")); Assert.Equal("hunter-resurgence://open", a.GetAttribute("data-launch")); });
    }

    // signed out (website and launcher): the news, the downloads and the help; HUNT NOW is the link that opens the launcher, with no drop-down
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SignedOutTheMenuHasNoStoreMissionsOrLeaderboardsAndHuntNowIsOnlyALink(bool launcher)
    {
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        var cut = Render<MenuBar>();
        Assert.Empty(cut.FindAll("a.store, a[href='/store'], a[href^='/missions'], a[href^='/leaderboards'], a[href^='/competitions'], a[href='/statistics'], .sub"));
        Assert.Empty(cut.FindAll(".hunt-now"));
        var hunt = Assert.Single(cut.FindAll("a.hunt"));
        Assert.Equal(("/download", "hunter-resurgence://open"), (hunt.GetAttribute("href"), hunt.GetAttribute("data-launch")));
        Assert.NotEmpty(cut.FindAll("a[href='/help']"));
    }

    [Fact]
    public void SignedInTheLauncherKeepsItsHuntNowDropDownAndTheStoreMissionsAndLeaderboards()
    {
        Services.GetRequiredService<HostMode>().Launcher = true;
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        Assert.Equal(5, cut.FindAll(".hunt-now li a").Count);
        Assert.Empty(cut.FindAll("a.hunt"));
        Assert.Equal(["/store", "/leaderboards", "/missions/daily"], cut.FindAll("a.store, a[href='/leaderboards'], a[href^='/missions']").Select(a => a.GetAttribute("href")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SignedInRewardsIsDirectlyLeftOfDonateAndRightOfHelp(bool launcher)
    {
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        var items = Render<MenuBar>(p => p.Add(m => m.SignedIn, true)).FindAll("ul.items a, ul.items .locked .item").Select(a => a.GetAttribute("href") ?? "locked").ToList();

        Assert.Equal(["/help", "/rewards", "/donate"], items.Skip(items.IndexOf("/help")));
    }

    [Fact]
    public void RewardsTakesDonatesPlaceWhenDonateIsHidden()
    {
        Services.AddSingleton<IDonateService>(new Hidden());
        var items = Render<MenuBar>(p => p.Add(m => m.SignedIn, true)).FindAll("ul.items a").Select(a => a.GetAttribute("href")).ToList();

        Assert.Equal(["/help", "/rewards"], items.Skip(items.IndexOf("/help")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SignedOutThereIsNoRewardsEntry(bool launcher)
    {
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        Assert.Empty(Render<MenuBar>().FindAll("a[href='/rewards']"));
    }

    [Theory]
    [InlineData("/referral")]
    [InlineData("/join/ABCD2345")]
    public void TheRewardsItemIsMarkedOnTheOtherAddressesOfItsPage(string path)
    {
        Assert.Equal([Services.GetRequiredService<IStringLocalizer<Strings>>()["Menu.Rewards"].Value], ActiveItems(path, false));
    }

    [Fact]
    public void TheRewardsItemIsMarkedOnItsPage()
    {
        Assert.Equal([Services.GetRequiredService<IStringLocalizer<Strings>>()["Menu.Rewards"].Value], ActiveItems("/rewards", false));
    }

    [Fact]
    public void TheNarrowWindowsMenuButtonIsANativeDisclosureThatNamesItsList()
    {
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        // a details element opens by itself and says whether it is open, without the circuit
        var button = cut.Find("details.fold > summary");
        Assert.Equal(Services.GetRequiredService<IStringLocalizer<Strings>>()["Menu.Label"].Value, button.GetAttribute("aria-label"));
        Assert.Equal(cut.Find("ul.items").Id, button.GetAttribute("aria-controls"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TheLauncherAndTheStatusBarsMenuHaveNoButton(bool launcher, bool inBar)
    {
        Services.GetRequiredService<HostMode>().Launcher = launcher;
        Assert.Empty(Render<MenuBar>(p => p.Add(m => m.SignedIn, true).Add(m => m.InBar, inBar)).FindAll(".fold"));
    }
}
