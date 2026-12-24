using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

/// <summary>The "Daily rewards" section of the Rewards page (#1563): a card per link, the claim made by the button that opens the link, and nothing when no link is set.</summary>
public sealed class DailyRewardsTests : UiContext
{
    /// <summary>What the launcher's bridge was asked to open.</summary>
    sealed class Opened : ILogger<MockLauncherBridge>
    {
        public List<string> Urls { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception) is var line && line.StartsWith("open https://")) Urls.Add(line[5..]);
        }
    }

    /// <summary>A claim the server does not answer: it is recorded and nothing changes.</summary>
    sealed class Silent(DailyLinks page) : IDailyLinksService
    {
        public List<string> Claims { get; } = [];

        public Task<DailyLinks?> GetAsync() => Task.FromResult<DailyLinks?>(page);

        public Task ClaimAsync(string key)
        {
            Claims.Add(key);
            return Task.CompletedTask;
        }
    }

    string T(string key, params object[] args) => Services.GetRequiredService<IStringLocalizer<Strings>>()[key, args].Value;

    void Use(string? mock = null) => Services.AddSingleton<IDailyLinksService>(new MockDailyLinksService(mock));

    [Fact]
    public void TheSectionHasOneCardPerLinkWithItsNameItsRewardAndOneButtonAndTheClaimedOneSaysWhenTheNextRewardIs()
    {
        Use();
        var cut = Render<DailyRewards>();

        Assert.Equal(T("DailyLinks.Title"), cut.Find("h4").TextContent);
        Assert.Equal(T("DailyLinks.Note"), cut.Find("p.note").TextContent);
        var cards = cut.FindAll("li.card");
        Assert.Equal(["Example profile", "Example code page", "Example website"], cards.Select(c => c.QuerySelector(".name")!.TextContent));
        Assert.Equal([" " + T("DailyLinks.ClaimedReward", "50 gm$"), "50 gm$", "50 gm$"], cards.Select(c => c.QuerySelector(".ok, .reward")!.TextContent));
        Assert.Contains("2× Rifle Ammo A", cards[1].TextContent);
        Assert.All(cards, c => Assert.Single(c.QuerySelectorAll("a.btn")));
        Assert.Equal(["https://example.com/profile", "https://example.com/code", "https://example.com/"], cards.Select(c => c.QuerySelector("a.btn")!.GetAttribute("href")));

        // one is claimed: a check mark and the reset, 00:00 UTC (the page is in UTC without a zone), its button still opens it
        Assert.Equal([true, false, false], cards.Select(c => c.ClassList.Contains("done")));
        Assert.StartsWith(T("DailyLinks.Next", ""), cards[0].QuerySelector(".back")!.TextContent);
        Assert.Contains(" 00:00 UTC", cards[0].QuerySelector(".back")!.TextContent);
        Assert.Empty(cards[1].QuerySelectorAll(".back"));
    }

    [Fact]
    public void EveryVisitLinkIsDescribedByItsCardsNameAndAClaimIsAnnouncedPolitely()
    {
        Use();
        var cut = Render<DailyRewards>();

        foreach (var card in cut.FindAll("li.card"))
        {
            var name = card.QuerySelector("p.name")!;
            Assert.Equal(name.Id, card.QuerySelector("a.btn")!.GetAttribute("aria-describedby"));
        }
        Assert.Equal(["daily-name-profile", "daily-name-code", "daily-name-site"], cut.FindAll("li.card p.name").Select(n => n.Id));
        var live = cut.Find("p[role=status]");
        Assert.Equal(("polite", ""), (live.GetAttribute("aria-live"), live.TextContent));

        cut.FindAll("li.card a.btn")[1].Click();

        Assert.Equal($"Example code page: {T("DailyLinks.Claimed")}", cut.Find("p[role=status]").TextContent);
    }

    [Fact]
    public void OnTheWebsiteTheButtonIsALinkToANewTabThatLeavesNothingBehind()
    {
        Use();
        var button = Render<DailyRewards>().Find("li.card a.btn");

        Assert.Equal(("_blank", "noopener noreferrer", T("DailyLinks.Visit")), (button.GetAttribute("target"), button.GetAttribute("rel"), button.TextContent));
    }

    [Fact]
    public void ClickingVisitClaimsTheLinkAndTheCardShowsItClaimed()
    {
        Use();
        var cut = Render<DailyRewards>();

        cut.FindAll("li.card a.btn")[1].Click();

        Assert.Equal([true, true, false], cut.FindAll("li.card").Select(c => c.ClassList.Contains("done")));
    }

    [Fact]
    public void AClaimThatPaidMakesTheStatusBarReadTheBalancesAndOneThatDidNotDoesNot()
    {
        Use();
        var modal = Services.GetRequiredService<ModalService>();
        var reads = 0;
        modal.Changed += () => reads++;
        var cut = Render<DailyRewards>();

        cut.FindAll("li.card a.btn")[0].Click();  // claimed already: nothing is paid
        Assert.Equal(0, reads);
        cut.FindAll("li.card a.btn")[1].Click();
        Assert.Equal(1, reads);
    }

    [Fact]
    public void ANewTabOrAClaimThatDoesNotWorkStillLeavesTheLinkOpenable()
    {
        var link = new DailyLink("a", "A", "https://example.com/a", new(50, 0, null), false);
        var service = new Silent(new([link], 1_800_000_000));
        Services.AddSingleton<IDailyLinksService>(service);
        var cut = Render<DailyRewards>();

        cut.Find("a.btn").Click();

        Assert.Equal(["a"], service.Claims);
        Assert.Equal("", cut.Find("p[role=status]").TextContent);  // nothing is announced for a claim the server did not confirm
        Assert.Equal("https://example.com/a", cut.Find("a.btn").GetAttribute("href"));  // the page did not take the link: the browser follows it
        Assert.False(cut.Find("li.card").ClassList.Contains("done"));  // and the card says what the server says
    }

    [Fact]
    public void InTheLauncherTheButtonOpensThePlayersBrowserAndClaims()
    {
        var log = new Opened();
        Services.AddSingleton<ILauncherBridge>(new MockLauncherBridge(log, null));
        Use();
        Services.GetRequiredService<HostMode>().Launcher = true;
        var cut = Render<DailyRewards>();

        cut.FindAll("li.card a.btn")[2].Click();

        Assert.Equal(["https://example.com/"], log.Urls);
        Assert.True(cut.FindAll("li.card")[2].ClassList.Contains("done"));
    }

    [Fact]
    public void WithNoLinkSetThereIsNoSection()
    {
        Use("dailylinks:none");

        Assert.Empty(Render<DailyRewards>().Markup.Trim());
    }

    [Fact]
    public void WhenEveryLinkIsClaimedEveryCardSaysSo()
    {
        Use("dailylinks:claimed");

        var cards = Render<DailyRewards>().FindAll("li.card");

        Assert.Equal(3, cards.Count);
        Assert.All(cards, c => Assert.True(c.ClassList.Contains("done")));
    }

    [Fact]
    public async Task AClaimInTheMockAddsTheGmToTheMockWalletOnceWithADailyRewardRow()
    {
        var wallet = new MockWalletState();
        var service = new MockDailyLinksService(null, wallet);

        await service.ClaimAsync("site");
        await service.ClaimAsync("site");     // claimed already
        await service.ClaimAsync("profile");  // claimed already

        Assert.Equal(1050, wallet.Gms);
        var row = Assert.Single(wallet.GmRows);
        Assert.Equal(("Daily reward", 50, 1000, 1050), (row.Summary, row.Amount, row.Before, row.After));
    }

    [Fact]
    public void TheRewardsPageHoldsTheSectionBeforeTheReferralOne()
    {
        Use();
        var markup = Render<Rewards>().Markup;

        Assert.True(markup.IndexOf("daily-title", StringComparison.Ordinal) is var daily and >= 0 && markup.IndexOf("referral-title", StringComparison.Ordinal) > daily);
    }
}
