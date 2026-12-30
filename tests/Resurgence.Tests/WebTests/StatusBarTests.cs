using System.Globalization;
using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

public sealed class StatusBarTests : UiContext
{
    [Fact]
    public void TheLauncherLabelIsNeverTranslated()
    {
        Services.GetRequiredService<HostMode>().Launcher = true;
        var ui = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new("fr");
            var cut = Render<StatusBar>(p => p.Add(b => b.Minimal, true));
            Assert.Equal("Launcher", cut.Find(".launcher-label").TextContent);
        }
        finally { CultureInfo.CurrentUICulture = ui; }
    }

    // the words are only clipped on narrow windows: a screen reader reads "ammo: 150d", with the language's own colon, and one tooltip shows
    [Theory]
    [InlineData("en", "ammo: 150d", "fuel: 0d")]
    [InlineData("fr", "munitions\u00a0: 150\u00a0j", "carburant\u00a0: 0\u00a0j")]
    public void AmmoAndFuelBadgesNameThemselvesInTheirLanguageWithOneTooltip(string lang, string ammo, string fuel)
    {
        var ui = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new(lang);
            var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 5)));
            var badges = cut.FindAll(".service");
            Assert.Equal(2, badges.Count);
            Assert.Equal(ammo, badges[0].GetAttribute("aria-label"));
            Assert.Equal(fuel, badges[1].GetAttribute("aria-label"));
            Assert.All(badges, b => Assert.Null(b.GetAttribute("title")));
            Assert.All(badges, b => Assert.False(string.IsNullOrEmpty(b.GetAttribute("data-tip"))));
        }
        finally { CultureInfo.CurrentUICulture = ui; }
    }

    [Theory]
    [InlineData(false, 1, 3)]
    [InlineData(true, 1, 3)]
    public void OnTheLiveSiteTheWalletAndMessagesLinksAndTheFriendsAndBalancesStay(bool live, int links, int walletLinks)
    {
        Services.GetRequiredService<HostMode>().Live = live;
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 5)));
        Assert.Equal(links, cut.FindAll("a[href='/messages']").Count);
        Assert.Single(cut.FindAll("button.friends"));
        Assert.Equal(walletLinks, cut.FindAll("a[href^='/wallet']").Count);
        Assert.Single(cut.FindAll(".pill.ems"));
    }

    // a signed-out visitor has no wallet: no em$ or gm$ balance, neither "?" nor 0
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASignedOutBarShowsNoBalance(bool live)
    {
        Services.GetRequiredService<HostMode>().Live = live;
        var cut = Render<StatusBar>();
        Assert.Empty(cut.FindAll("a[href='/wallet/ems'], a[href='/wallet/gms'], .pill.ems"));
    }

    // a purchase's dialog closes after it: the bar shows the new balance at once, not at the next poll
    [Fact]
    public void TheBalancesAreReadAgainWhenADialogCloses()
    {
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 5)));
        var state = Services.GetRequiredService<Resurgence.Services.Mocks.MockWalletState>();
        Assert.Equal($"{state.Ems}", cut.Find(".pill.ems").TextContent);

        state.Ems -= 30;
        Services.GetRequiredService<Resurgence.Ui.Modals.ModalService>().Close();

        cut.WaitForAssertion(() => Assert.Equal($"{state.Ems}", cut.Find(".pill.ems").TextContent));
    }

    // something waits: an orange dot on the icon, the number in the tooltip and the label; opening the conversation takes the dot at once, on the live site too
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadMessageShowsADotThatOpeningItsConversationClears(bool live)
    {
        var messages = new Resurgence.Services.Mocks.MockMessagesService("messages:unread");
        Services.AddSingleton<Resurgence.Services.IMessagesService>(messages);
        Services.GetRequiredService<HostMode>().Live = live;
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 5)));
        var link = cut.Find("a[href='/messages']");
        Assert.Single(link.QuerySelectorAll(".dot"));
        Assert.Contains("1", link.GetAttribute("aria-label"));
        Assert.Equal(link.GetAttribute("aria-label"), link.GetAttribute("data-tip"));

        await cut.InvokeAsync(() => messages.MarkReadAsync("Moss_Walker"));

        cut.WaitForAssertion(() => Assert.Empty(cut.Find("a[href='/messages']").QuerySelectorAll(".dot")));
    }

    // a received request shows the dot on the friends icon; answering the last one in the list takes it
    [Fact]
    public void AFriendRequestShowsADotThatAnsweringTheLastOneClears()
    {
        Services.AddSingleton<Resurgence.Services.IFriendsService>(new Resurgence.Services.Mocks.MockFriendsService("friends:requests"));
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 5)));
        Assert.Single(cut.FindAll("button.friends .dot"));
        Assert.Contains("3", cut.Find("button.friends").GetAttribute("aria-label"));

        cut.Find("button.friends").Click();
        cut.Find(".answer .btn-primary").Click();
        cut.Find(".answer .btn-inverse").Click();
        Assert.Single(cut.FindAll("button.friends .dot"));  // one still waits
        cut.Find(".answer .btn-primary").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("button.friends .dot")));
    }

    // the session's score is the sign-in's: the poll's one read of the account brings the current one (#2670)
    [Fact]
    public void TheScoreFollowsThePollAndIsNeverAnotherAccounts()
    {
        var server = new Server { Score = 100 };
        Services.AddSingleton<IWalletService>(new ServerWalletService(new HttpClient(server) { BaseAddress = new Uri("http://server.test") },
            new ServerCookie { Value = "abc", Host = "site.test" }, new MockWalletService(new MockWalletState()), NullLogger<ServerWalletService>.Instance));
        Services.GetRequiredService<HostMode>().Mock = "poll:fast";
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 5, UserId: 7)));
        string Shown() => cut.Find(".score").TextContent.Trim();
        cut.WaitForAssertion(() => Assert.Equal("100", Shown()));
        Assert.Equal(1, server.Reads);  // the balances' read, nothing beside it

        server.Score = 150;
        cut.WaitForAssertion(() => Assert.Equal("150", Shown()), TimeSpan.FromSeconds(10));

        server.Score = 0;  // 0: the server fails from here on
        var reads = server.Reads;
        cut.WaitForAssertion(() => Assert.True(server.Reads > reads), TimeSpan.FromSeconds(10));
        cut.Render();
        Assert.Equal("150", Shown());

        // renamed on the website: still the same account
        cut.Render(p => p.Add(b => b.Session, new Resurgence.Services.Session("Lynx", 5, UserId: 7)));
        Assert.Equal("150", Shown());

        cut.Render(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 9, UserId: 8)));
        Assert.Equal("9", Shown());
    }

    sealed class Server : HttpMessageHandler
    {
        public volatile int Score;
        public int Reads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            var score = Score;
            return Task.FromResult(score > 0
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"userId":7,"handle":"Fox","hunterscore":{{score}},"ems":1,"gms":2}""", System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }

    [Fact]
    public void NoDotWhenNothingWaits()
    {
        var cut = Render<StatusBar>(p => p.Add(b => b.Session, new Resurgence.Services.Session("Fox", 5)));
        Assert.Empty(cut.FindAll(".dot"));
    }
}
