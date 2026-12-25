using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class HelpPageTests : UiPageContext
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    static Branding Links() => new(new()
    {
        ["link_discord"] = "https://discord.test/invite", ["link_source"] = "https://git.test/project",
        ["link_guide_1"] = "https://guides.test/1", ["link_community_2"] = "https://community.test/2", ["link_video_v2"] = "https://video.test/v2",
    });

    IReadOnlyList<string> Tabs(IRenderedComponent<Help> cut) => cut.FindAll("ul.tabs.strip li a").Select(a => a.GetAttribute("href")!).ToList();

    [Fact]
    public void TheSupportTabListsWhereToGetHelpAndTheShortAnswers()
    {
        Services.AddSingleton(Links());
        var cut = Render<Help>();

        Assert.Equal(["/help", "/help/day-mission", "/help/guides", "/help/tutorials", "/help/community"], Tabs(cut));
        var ways = cut.FindAll("ul.ways a").Select(a => a.GetAttribute("href")).ToList();
        Assert.Equal(["https://discord.test/invite", "https://git.test/project/issues"], ways);
        Assert.Contains(T("Help.Faq.Steam.Title"), cut.Find("#steam-licence").TextContent);
        Assert.Contains(T("Backup.SmartScreen"), cut.Markup);
        Assert.Equal("/restore", cut.Find("a[href='/restore']").GetAttribute("href"));
        Assert.Empty(cut.FindAll("#mod-files")); // the launcher's extra-files answer is for the launcher
        Assert.Equal("/help/tutorials", cut.Find("a.banner").GetAttribute("href"));
    }

    [Fact]
    public void TheLauncherAlsoAnswersAboutExtraFilesInTheGameFolder()
    {
        Services.GetRequiredService<HostMode>().Launcher = true;
        var cut = Render<Help>();
        Assert.Equal(T("Help.Faq.Mods.Title"), cut.Find("#mod-files").TextContent);
    }

    [Fact]
    public void TheGuidesTabLinksEachGuideThatHasAnAddress()
    {
        Services.AddSingleton(Links());
        var cut = Render<Help>(p => p.Add(h => h.Tab, "guides"));

        var items = cut.FindAll("ul.links li");
        Assert.Equal(11, items.Count);
        Assert.Equal("https://guides.test/1", items[0].QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(items[1].QuerySelectorAll("a")); // no address set: plain text
        Assert.Contains("Animal Location Maps", items[1].TextContent);
        Assert.Contains("active", cut.FindAll("ul.tabs.strip li")[2].ClassList);
    }

    [Fact]
    public void TheCommunityTabNamesTheCountryAndLinksTheSite()
    {
        Services.AddSingleton(Links());
        var cut = Render<Help>(p => p.Add(h => h.Tab, "community"));

        var items = cut.FindAll("ul.where li");
        Assert.Equal(4, items.Count);
        Assert.StartsWith("Germany:", items[0].TextContent);
        Assert.Empty(items[0].QuerySelectorAll("a"));
        Assert.Equal("https://community.test/2", items[1].QuerySelector("a")!.GetAttribute("href"));
    }

    [Fact]
    public void TheTutorialsTabHasAPillPerSectionAndTheFirstOneIsOpen()
    {
        var cut = Render<Help>(p => p.Add(h => h.Tab, "tutorials"));

        Assert.Equal(5, cut.FindAll("ul.tabs.pills li").Count);
        Assert.Equal("Basics", cut.Find(".hero h1").TextContent);
        Assert.Single(cut.FindAll("ul.videos li"));
        Assert.Contains("panel bare", cut.Find("div.panel").ClassName);
    }

    [Fact]
    public void ASectionShowsItsDescriptionAndAVideoOpensInTheDialogOnTheWebsite()
    {
        var cut = Render<Help>(p => p.Add(h => h.Section, 2));

        Assert.Equal("Mule Deer hunting", cut.Find(".hero h1").TextContent);
        Assert.Contains("Learn all there is to know", cut.Find(".hero p").TextContent);
        Assert.Equal(3, cut.FindAll("ul.videos li").Count);
        Assert.Contains("active", cut.FindAll("ul.tabs.pills li")[1].ClassList);

        cut.Find("ul.videos li a.vt").Click();

        Assert.Equal(typeof(VideoModal), Modal.Type);
        Assert.Equal("Mule Deer Basics", Modal.Parameters!["Title"]);
        Assert.Equal("video-v2", Modal.Parameters["Slot"]);
    }

    [Fact]
    public void InTheLauncherAVideoIsALinkToTheBrowserAndTheFirstSectionLinksTheTutorials()
    {
        Services.AddSingleton(Links());
        Services.GetRequiredService<HostMode>().Launcher = true;
        var cut = Render<Help>(p => p.Add(h => h.Section, 1));
        Assert.Equal("/tutorials", cut.Find(".hero p a").GetAttribute("href"));

        var two = Render<Help>(p => p.Add(h => h.Section, 2));
        Assert.Equal("https://video.test/v2", two.Find("ul.videos li a.vt").GetAttribute("href"));
        Assert.Empty(two.FindAll("ul.videos li a[href='#']"));
    }

    [Fact]
    public async Task ASignedOutVisitorHasTheSupportTabOnlyAndTheOtherAddressesGoThere()
    {
        await Services.GetRequiredService<ISessionService>().SignOutAsync();
        var cut = Render<Help>(p => p.Add(h => h.Tab, "guides"));

        Assert.Equal(["/help"], Tabs(cut));
        Assert.EndsWith("/help", Nav.Uri);
        Assert.Contains(T("Help.Tabs.Support"), cut.Find("div.panel h3").TextContent);
        Assert.Empty(cut.FindAll("a.banner"));
    }

    [Fact]
    public async Task SigningInOnThePageBringsTheOtherTabsBack()
    {
        var sessions = Services.GetRequiredService<ISessionService>();
        await sessions.SignOutAsync();
        var cut = Render<Help>();
        Assert.Single(Tabs(cut));

        await sessions.SignInWithBrowserAsync();

        cut.WaitForAssertion(() => Assert.Equal(5, Tabs(cut).Count), Wait);
    }

    [Fact]
    public void OnTheLiveSiteOnlyTheSupportAndDailyMissionTabsExist()
    {
        Services.GetRequiredService<HostMode>().Live = true;
        var cut = Render<Help>(p => p.Add(h => h.Tab, "community"));

        Assert.Equal(["/help", "/help/day-mission"], Tabs(cut));
        Assert.EndsWith("/help", Nav.Uri);
        Assert.Empty(cut.FindAll("a.banner")); // the video tutorials are the mock's

        var day = Render<Help>(p => p.Add(h => h.Tab, "day-mission"));
        Assert.Contains("active", day.FindAll("ul.tabs.strip li")[1].ClassList);
    }

    // #2367: the site's base address is "/", so a bare "#place" leads to the front page
    [Fact]
    public void JumpLinksNameTheDailyMissionPage()
    {
        var cut = Render<Help>(p => p.Add(h => h.Tab, "day-mission"));

        var jumps = cut.FindAll("a[href*='#']").Select(a => a.GetAttribute("href")!.Split('#')).ToList();
        Assert.NotEmpty(jumps);
        Assert.All(jumps, j => Assert.Equal("help/day-mission", j[0]));
        Assert.All(jumps, j => Assert.NotEmpty(cut.FindAll($"#{j[1]}")));
    }
}
