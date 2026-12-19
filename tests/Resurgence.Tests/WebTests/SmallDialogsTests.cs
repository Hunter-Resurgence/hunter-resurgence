using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Components;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

public sealed class SmallDialogsTests : UiPageContext
{
    sealed class Switcher : ILanguageSwitcher
    {
        public readonly List<string> Set_ = [];
        public void Set(string code) => Set_.Add(code);
    }

    [Fact]
    public void TheOfferwallShowsItsFrameWhenTheProviderIsThere()
    {
        var cut = Render<OfferwallModal>();
        Assert.Equal("about:blank", cut.Find("iframe.offerwall").GetAttribute("src"));
        Assert.Empty(cut.FindAll("p.error"));
    }

    [Fact]
    public void WithoutAProviderTheOfferwallSaysItIsUnavailableAndTheCrossClosesAndGoesHome()
    {
        Services.AddSingleton(ServiceSpy<IBankService>.Wrap(new MockBankService(new MockWalletState()), out var spy));
        spy.Replace[nameof(IBankService.OfferwallUrlAsync)] = _ => Task.FromResult<string?>(null);
        Modal.Show<OfferwallModal>();
        var cut = Render<OfferwallModal>();
        Assert.Equal(T("Bank.Unavailable"), cut.Find("p.error").TextContent);
        Assert.Empty(cut.FindAll("iframe"));

        cut.Find("button.close").Click();

        Assert.Null(Modal.Type);
        Assert.EndsWith("/", Nav.Uri);
    }

    [Fact]
    public void ThePurchaseDoneDialogThanksAndClosesGoingHome()
    {
        Modal.Show<PurchaseDoneModal>();
        var cut = Render<PurchaseDoneModal>();
        Assert.Equal(T("Store.Complete"), cut.Find("h2").TextContent);
        Assert.Equal(T("Bank.Thanks"), cut.FindAll("p")[0].TextContent);
        cut.Find("button.close").Click();
        Assert.Null(Modal.Type);
    }

    [Fact]
    public void ChoosingALanguageSwitchesToItAndTheCrossClosesTheList()
    {
        var switcher = new Switcher();
        Services.AddSingleton<ILanguageSwitcher>(switcher);
        Modal.Show<LanguageModal>();
        var cut = Render<LanguageModal>();
        Assert.Equal(Languages.All.Length, cut.FindAll("li a").Count);

        cut.FindAll("li a")[1].Click();

        Assert.Equal([Languages.All[1].Code], switcher.Set_);
        Assert.Contains($"{Languages.All[1].Flag}.svg", cut.FindAll("li a img")[1].GetAttribute("src"));
        cut.Find("button.close").Click();
        Assert.Null(Modal.Type);
    }

    [Fact]
    public void TheBackupDialogIsOfferedOnlyUntilTheServersCloseAndWithALink()
    {
        var withLink = new Branding(new() { ["link_backup"] = "https://backup.test/tool.zip" });
        Assert.True(BackupDialog.Offered(withLink, new DateTime(2026, 11, 11, 23, 59, 59, DateTimeKind.Utc)));
        Assert.False(BackupDialog.Offered(withLink, new DateTime(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc)));
        Assert.False(BackupDialog.Offered(new Branding(), new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void TheBackupDialogListsTheStepsAndLinksTheDownload()
    {
        Services.AddSingleton(new Branding(new() { ["link_backup"] = "https://backup.test/tool.zip" }));
        Modal.Show<BackupDialog>();
        var cut = Render<BackupDialog>();

        Assert.Equal(3, cut.FindAll("ol li").Count);
        Assert.Equal("https://backup.test/tool.zip", cut.Find("a.btn").GetAttribute("href"));
        cut.Find("button.close").Click();
        Assert.Null(Modal.Type);
    }

    [Fact]
    public void ShareShowsTheLinkAndItsBbcodeAndCloses()
    {
        Modal.Show<ShareImageModal>();
        var cut = Render<ShareImageModal>(p => p.Add(d => d.Url, "https://example.test/pic.jpg"));
        Assert.Equal(["https://example.test/pic.jpg", "[bigimg]https://example.test/pic.jpg[/bigimg]"], cut.FindAll("input").Select(i => i.GetAttribute("value")!));
        cut.Find("div.buttons button").Click();
        Assert.Null(Modal.Type);
    }

    [Fact]
    public void ShareGivesTheCardLinkUntilTheBoxIsClearedAndNoBoxWithoutACard()
    {
        Modal.Show<ShareImageModal>();
        var cut = Render<ShareImageModal>(p => p.Add(d => d.Url, "https://example.test/pic.jpg").Add(d => d.CardUrl, "https://example.test/card.jpg"));
        Assert.True(cut.Find("label.card input").HasAttribute("checked"));  // on by default
        Assert.Equal(["https://example.test/card.jpg", "[bigimg]https://example.test/card.jpg[/bigimg]"], cut.FindAll("input[readonly]").Select(i => i.GetAttribute("value")!));
        cut.Find("label.card input").Change(false);
        Assert.Equal(["https://example.test/pic.jpg", "[bigimg]https://example.test/pic.jpg[/bigimg]"], cut.FindAll("input[readonly]").Select(i => i.GetAttribute("value")!));
        Assert.Empty(Render<ShareImageModal>(p => p.Add(d => d.Url, "https://example.test/pic.jpg")).FindAll("label.card"));  // a picture with no kill has the plain link only
    }

    [Fact]
    public void TheSentDialogClosesOnOk()
    {
        Modal.Show<MessageDialog>();
        var cut = Render<MessageDialog>();
        Assert.Equal(T("Dialog.Sent.Title"), cut.Find("h2").TextContent);
        cut.Find("button").Click();
        Assert.Null(Modal.Type);
    }

    static readonly ResumeItem Item = new(1051, "Resume Streak", 2);

    [Fact]
    public void ConfirmingTheResumeItemUsesItThenThanksAndClosesAndTheListIsReadAgain()
    {
        var used = 0;
        var done = 0;
        Modal.Show<ConfirmActivateModal>();
        var cut = Render<ConfirmActivateModal>(p => p.Add(d => d.Item, Item).Add(d => d.Activate, () => { used++; return Task.FromResult(Result.Success); }).Add(d => d.Done, () => { done++; return Task.CompletedTask; }));
        Assert.Equal("Resume Streak", cut.Find("p.line").TextContent);
        Assert.Contains("2", cut.FindAll("p.line")[1].TextContent);

        cut.Find("#activate-item").Click();

        Assert.Equal(1, used);
        Assert.Equal(T("Mis.ActivationDone"), cut.Find("h2").TextContent);
        cut.WaitForAssertion(() => Assert.Equal(1, done), TimeSpan.FromSeconds(5));
        Assert.Null(Modal.Type);
    }

    [Fact]
    public void AFailedActivationSaysOopsWithAnOkThatCloses()
    {
        Modal.Show<ConfirmActivateModal>();
        var cut = Render<ConfirmActivateModal>(p => p.Add(d => d.Item, Item).Add(d => d.Activate, () => Task.FromResult(Result.Fail("x"))).Add(d => d.Done, () => Task.CompletedTask));

        cut.Find("#activate-item").Click();

        Assert.Equal(T("Store.Oops"), cut.Find("h2").TextContent);
        Assert.Equal(T("Mis.Failed"), cut.Find("p.line").TextContent);
        cut.Find("div.buttons button").Click();
        Assert.Null(Modal.Type);
    }

    [Fact]
    public void TheMultiSelectSummarisesTheChoiceSearchesFromTenOptionsAndSelectsAll()
    {
        var changed = 0;
        var options = Enumerable.Range(1, 12).Select(n => $"Option {n:00}").ToList();
        var selected = new HashSet<string>();
        var cut = Render<MultiSelect>(p => p.Add(m => m.Options, options).Add(m => m.Selected, selected).Add(m => m.Changed, () => changed++));
        Assert.Equal(T("Mis.AllSelected"), cut.Find("button span").TextContent);

        cut.FindAll("li input[type=checkbox]")[1].Change(true);
        cut.FindAll("li input[type=checkbox]")[2].Change(true);
        Assert.Equal("Option 01, Option 02", cut.Find("button span").TextContent);
        Assert.Equal(2, changed);

        cut.FindAll("li input[type=checkbox]")[1].Change(false);
        Assert.Equal("Option 02", cut.Find("button span").TextContent);

        cut.Find("li.find input").Input("11");
        Assert.Equal(2, cut.FindAll("li input[type=checkbox]").Count); // select-all and the one match
        cut.FindAll("li input[type=checkbox]")[0].Change(true);
        Assert.Contains("Option 11", selected);
        cut.Find("li.find input").Input("");

        cut.FindAll("li input[type=checkbox]")[0].Change(true); // all
        Assert.Equal(12, selected.Count);
        Assert.Equal(T("Mis.NSelected", 12), cut.Find("button span").TextContent);
        cut.FindAll("li input[type=checkbox]")[0].Change(false);
        Assert.Empty(selected);
    }

    [Theory]
    [InlineData("link", "SignInPage.Problem.Link")]
    [InlineData("app", "SignInPage.Problem.App")]
    [InlineData("steam", "SignInPage.Problem.Steam")]
    [InlineData("form", "SignInPage.Problem.Form")]
    [InlineData("confirmed", "SignInPage.Problem.Confirmed")]
    [InlineData("anything else", "SignInPage.Problem.Expired")]
    [InlineData(null, "SignInPage.Problem.Expired")]
    public void TheSignInProblemNamesItsReason(string? reason, string key)
    {
        var cut = Render<SignInProblem>(p => p.Add(c => c.Reason, reason));
        Assert.Equal(T(key), cut.Find("p").TextContent);
    }
}
