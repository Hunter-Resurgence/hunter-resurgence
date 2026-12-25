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
        Assert.Empty(cut.FindAll("a.store, a[href='/store'], a[href^='/missions'], a[href^='/leaderboards'], a[href^='/competitions']"));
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

    /// <summary>A player below the threshold: Donate is greyed out.</summary>
    sealed class Short : IDonateService
    {
        public Task<Donation?> GetAsync() => Task.FromResult<Donation?>(new(12, 0, [new("btc", "address")]));
    }

    /// <summary>The narrow window's menu, its button pressed once.</summary>
    IRenderedComponent<MenuBar> Unfolded()
    {
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        Click(cut, "button.toggle");
        return cut;
    }

    static string? Expanded(IRenderedComponent<MenuBar> cut) => cut.Find("button.toggle").GetAttribute("aria-expanded");

    [Fact]
    public void TheMenuButtonNamesItsListAndSaysWhetherItIsOpen()
    {
        var cut = Render<MenuBar>(p => p.Add(m => m.SignedIn, true));
        var button = cut.Find("button.toggle");
        Assert.Equal(Services.GetRequiredService<IStringLocalizer<Strings>>()["Menu.Label"].Value, button.GetAttribute("aria-label"));
        Assert.Equal(cut.Find("ul.items").Id, button.GetAttribute("aria-controls"));
        Assert.Equal("false", Expanded(cut));
        Assert.DoesNotContain("open", cut.Find("nav").ClassList);

        Click(cut, "button.toggle");
        Assert.Equal("true", Expanded(cut));
        Assert.Contains("open", cut.Find("nav").ClassList);

        Click(cut, "button.toggle");
        Assert.Equal("false", Expanded(cut));
    }

    [Fact]
    public async Task EscapeClosesTheMenuAndPutsTheFocusOnItsButton()
    {
        var cut = Unfolded();

        await cut.InvokeAsync(() => cut.Find("ul.items a").KeyDown("Escape"));

        Assert.Equal("false", Expanded(cut));
        JSInterop.VerifyFocusAsyncInvoke();
    }

    [Fact]
    public void ChoosingAnEntryClosesTheMenu()
    {
        var cut = Unfolded();

        Click(cut, "ul.items a[href='/help']");

        Assert.Equal("false", Expanded(cut));
        JSInterop.VerifyFocusAsyncInvoke();
    }

    [Fact]
    public void GoingToAnotherPageClosesTheMenu()
    {
        var cut = Unfolded();

        Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/store");

        cut.WaitForAssertion(() => Assert.Equal("false", Expanded(cut)));
    }

    [Fact]
    public void ATapOnTheLockedDonateEntryLeavesTheMenuOpen()
    {
        Services.AddSingleton<IDonateService>(new Short());
        var cut = Unfolded();

        // the entry stops the click: bUnit then finds no handler on its way up, the list's included
        Assert.Throws<MissingEventHandlerException>(() => Click(cut, "ul.items .locked .item"));

        Assert.Equal("true", Expanded(cut));
    }

    [Fact]
    public void TheMenuInTheStatusBarHasNoButton()
    {
        Assert.Empty(Render<MenuBar>(p => p.Add(m => m.SignedIn, true).Add(m => m.InBar, true)).FindAll("button.toggle"));
    }
}
