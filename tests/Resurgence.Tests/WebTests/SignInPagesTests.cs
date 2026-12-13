using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Pages.SignIn;

namespace Resurgence.Tests.WebTests;

/// <summary>The browser pages of the sign-in (docs/website.md#sign-in): they draw what the server's step says and post back to it with the step's token.</summary>
public sealed class SignInPagesTests : UiContext
{
    const string Invite = "https://discord.test/invite";

    sealed class Step(SignInStep? step, ArchiveFind? find) : ISignInService
    {
        public readonly List<string> Searched = [];

        public Task<SignInStep?> PendingAsync() => Task.FromResult(step);

        public Task<ArchiveFind> FindAsync(string csrf, string old)
        {
            Searched.Add(csrf + ":" + old);
            return Task.FromResult(find ?? new ArchiveFind("notfound"));
        }
    }

    static ArchiveFind Found(bool nameFree = true) => new("found", new("OldHunter", 1234, 40, 12, 3, true, true, false, nameFree));

    Step used = null!;

    internal void Use(SignInStep? step, bool discord = false, ArchiveFind? find = null)
    {
        Services.AddSingleton<ISignInService>(used = new Step(step, find));
        if (discord) Services.AddSingleton(new Branding(new() { ["link_discord"] = Invite }));
    }

    [Fact]
    public void TheNameFormIsOneNameFieldAndOneContinueThatPostsTheStepsTokenAndOffersOldProfilesOnlyWithAnArchive()
    {
        Use(new("handle", "tok-1", Offer: false, Handle: "Big_Hunter"));
        var plain = Render<Handle>();
        var form = plain.Find("form");
        Assert.Equal(("post", "/auth/handle"), (form.GetAttribute("method"), form.GetAttribute("action")));
        Assert.Equal("tok-1", plain.Find("input[name=csrf]").GetAttribute("value"));
        Assert.Equal("Big_Hunter", plain.Find("input[name=handle]").GetAttribute("value"));  // the server's suggestion
        Assert.Empty(plain.FindAll("input[name=old]"));
        Assert.Empty(plain.FindAll("input[type=radio]"));
        Assert.Single(plain.FindAll("button"));
        Assert.Equal(T("Signup.Continue"), plain.Find("button[type=submit]").TextContent);
        Assert.Contains(T("SignInPage.Handle.Rule"), plain.Markup);
    }

    [Fact]
    public void ANewPlayerWithAnArchiveSeesTheOptionalOldNameWithFindAndNoSecondNameField()
    {
        Use(new("handle", "tok-2", Offer: true, Handle: "Big_Hunter"));
        var cut = Render<Handle>();
        Assert.Equal(T("SignInPage.Handle.Old"), cut.Find("h2").TextContent);
        Assert.Equal(["handle", "old"], cut.FindAll("input[type=text], input:not([type])").Select(i => i.GetAttribute("name")!));
        Assert.True(cut.Find("button[type=button]").HasAttribute("disabled"));  // nothing typed: nothing to find
        Assert.Single(cut.FindAll("button[type=submit]"));
        Assert.Empty(used.Searched);
    }

    [Fact]
    public void FindingTheOldProfileShowsItsCardAndUseMyOldNameTakesItsNameInPlaceOfTheTypedOne()
    {
        Use(new("handle", "tok-3", Offer: true, Handle: "Big_Hunter"), find: Found());
        var cut = Render<Handle>();
        cut.Find("input[name=old]").Input("oldhunter");
        cut.Find("button[type=button]").Click();

        Assert.Equal(["tok-3:oldhunter"], used.Searched);
        Assert.Contains("OldHunter", cut.Find(".prof").TextContent);
        Assert.Contains(T("Claim.Score", 1234L), cut.Find(".prof").TextContent);
        Assert.Contains(T("Claim.UseName"), cut.Find("label.use").TextContent);
        // the old name is taken at once: the name field shows it, disabled, so the form posts no name and the server takes the old one
        Assert.True(cut.Find("label.use input").HasAttribute("checked"));
        Assert.True(cut.Find("input[name=handle]").HasAttribute("disabled"));
        Assert.Equal("OldHunter", cut.Find("input[name=handle]").GetAttribute("value"));

        cut.Find("label.use input").Change(false);
        Assert.False(cut.Find("input[name=handle]").HasAttribute("disabled"));
        Assert.Equal("Big_Hunter", cut.Find("input[name=handle]").GetAttribute("value"));

        cut.Find("input[name=old]").Input("other");  // a changed old name is no longer the profile that was found
        Assert.Empty(cut.FindAll(".prof"));
    }

    [Fact]
    public void AnOldNameThatIsNotFoundSaysSoAndTheFormStaysUsable()
    {
        Use(new("handle", "tok-4", Offer: true), find: new("notfound"));
        var cut = Render<Handle>();
        cut.Find("input[name=old]").Input("nobody");
        cut.Find("button[type=button]").Click();
        Assert.Equal(T("Claim.Find.notfound"), cut.Find("p.error").TextContent);
        Assert.Empty(cut.FindAll(".prof, label.use"));
        Assert.False(cut.Find("input[name=handle]").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData("unknown", "Claim.Find.notfound")]
    [InlineData("limit", "Claim.Find.limit")]
    public void AnOldNameTheServerRefusedIsShownAsTheFindResultWithoutAskingAgain(string error, string text)
    {
        Use(new("handle", "tok-7", Offer: true, Handle: "Fresh", Old: "nobody", Error: error));
        var cut = Render<Handle>();
        Assert.Equal(T(text), cut.Find("#old-result").TextContent);
        Assert.Equal("old-result", cut.Find("input[name=old]").GetAttribute("aria-describedby"));
        Assert.Empty(used.Searched);
    }

    [Fact]
    public void AFoundProfileWhoseNameIsTakenCannotBeUsedForItsName()
    {
        Use(new("handle", "tok-5", Offer: true, Handle: "Fresh"), find: Found(nameFree: false));
        var cut = Render<Handle>();
        cut.Find("input[name=old]").Input("oldhunter");
        cut.Find("button[type=button]").Click();
        Assert.True(cut.Find("label.use input").HasAttribute("disabled"));
        Assert.False(cut.Find("label.use input").HasAttribute("checked"));
        Assert.Equal("Fresh", cut.Find("input[name=handle]").GetAttribute("value"));
        Assert.Contains(T("SignInPage.Handle.OldTaken"), cut.Find("p.error").TextContent);
    }

    [Fact]
    public void ARefusedFormComesBackWithWhatWasTypedTheReasonAndTheOldProfileTheServerFoundWithoutANewLookup()
    {
        Use(new("handle", "tok-6", Offer: true, Handle: "Taken_One", Old: "oldhunter", Error: "taken", Find: new(true, "OldHunter", 1234, 40, 12, 3, true, true, false, true)));
        var cut = Render<Handle>();
        Assert.Equal("Taken_One", cut.Find("input[name=handle]").GetAttribute("value"));
        Assert.Equal("oldhunter", cut.Find("input[name=old]").GetAttribute("value"));
        Assert.Equal(T("SignInPage.Handle.Taken"), cut.Find("#handle-note").TextContent);
        Assert.Contains("OldHunter", cut.Find(".prof").TextContent);
        Assert.False(cut.Find("label.use input").HasAttribute("checked"));  // the typed name stays
        Assert.Empty(used.Searched);  // a new Find would cost another lookup of the day
    }

    [Fact]
    public void ATypedNameIsDataNotMarkup()
    {
        Use(new("handle", "t", Handle: "\"><script>alert(1)</script>"));
        var cut = Render<Handle>();
        Assert.Empty(cut.FindAll("script"));
        Assert.Equal("\"><script>alert(1)</script>", cut.Find("input[name=handle]").GetAttribute("value"));
    }

    [Theory]
    [InlineData("confirm", "AB12-CD34")]
    [InlineData("app", null)]
    public void TheConfirmationNamesTheAccountAndPostsTheToken(string step, string? code)
    {
        Use(new(step, "tok-3", Handle: "Looper", Code: code), discord: true);
        var cut = Render<Confirm>();
        Assert.Equal(("post", "/auth/confirm"), (cut.Find("form").GetAttribute("method"), cut.Find("form").GetAttribute("action")));
        Assert.Equal("tok-3", cut.Find("input[name=csrf]").GetAttribute("value"));
        Assert.Equal("Looper", cut.Find("p b").TextContent);
        Assert.Equal(code is not null, cut.Markup.Contains("AB12-CD34"));
        Assert.Equal(Invite, cut.Find("a.btn").GetAttribute("href"));  // the invite line of #425
    }

    static SignInPagesTests With(SignInStep? step, bool discord = false)
    {
        var t = new SignInPagesTests();
        t.Use(step, discord);
        return t;
    }

    string Text(string key) => Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Strings>>()[key].Value;

    string T(string key, params object[] args) => Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Strings>>()[key, args].Value;

    [Fact]
    public void WithoutAStepEveryStepPageSaysTheSignInRanOut()
    {
        using var none = With(null);
        var expired = none.Text("SignInPage.Problem.Expired");
        Assert.Contains(expired, none.Render<Handle>().Markup);
        Assert.Contains(expired, none.Render<Confirm>().Markup);
        using var other = With(new("handle", "t"));  // a step of another page is not this page's
        Assert.Contains(expired, other.Render<Confirm>().Markup);
    }

    [Fact]
    public void TheDiscordInviteShowsOnlyWhenSetAndAnUnknownProblemIsTheExpiredOne()
    {
        using var plain = With(null);
        Assert.Empty(plain.Render<Done>().FindAll("a"));
        using var invited = With(null, discord: true);
        Assert.Equal(Invite, invited.Render<Done>().Find("a").GetAttribute("href"));
        Assert.Contains(plain.Text("SignInPage.Problem.Banned"), plain.Render<Resurgence.Ui.Components.SignInProblem>(p => p.Add(x => x.Reason, "banned")).Markup);
        Assert.Contains(plain.Text("SignInPage.Problem.Expired"), plain.Render<Resurgence.Ui.Components.SignInProblem>(p => p.Add(x => x.Reason, "<x>")).Markup);
        // a banned player gets the invite to come and talk; the other problems send him back to sign in
        Assert.Equal(Invite, invited.Render<Resurgence.Ui.Components.SignInProblem>(p => p.Add(x => x.Reason, "banned")).Find("a").GetAttribute("href"));
        Assert.Empty(invited.Render<Resurgence.Ui.Components.SignInProblem>(p => p.Add(x => x.Reason, "expired")).FindAll("a"));
        // the operator's reason is shown as text (a link is no link) and only on the banned page
        var why = invited.Render<Resurgence.Ui.Components.SignInProblem>(p => p.Add(x => x.Reason, "banned").Add(x => x.Why, "<a href=x>Claimed</a> someone's profile"));
        Assert.Equal(plain.Text("SignInPage.Problem.BanReason") + " <a href=x>Claimed</a> someone's profile", why.Find(".ban-reason").TextContent);
        Assert.Single(why.FindAll("a"));  // the invite only
        Assert.Empty(invited.Render<Resurgence.Ui.Components.SignInProblem>(p => p.Add(x => x.Reason, "expired").Add(x => x.Why, "x")).FindAll(".ban-reason"));
    }

    [Fact]
    public void TheLockedPageSaysTheAccountIsLockedWithTheDiscordInviteAndNoReason()
    {
        using var plain = With(null);
        Assert.Contains(plain.Text("Account.Locked"), plain.Render<Resurgence.Ui.Components.SignInProblem>(p => p.Add(x => x.Reason, "locked")).Markup);
        using var invited = With(new("banned", "", Reason: "a ban's reason"), discord: true);
        invited.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/signin/problem?reason=locked");
        var page = invited.Render<Problem>();
        Assert.Contains(plain.Text("Account.Locked"), page.Markup);
        Assert.DoesNotContain(plain.Text("SignInPage.Problem.Banned"), page.Markup);
        Assert.Equal(Invite, page.Find("a").GetAttribute("href"));
        Assert.Empty(page.FindAll(".ban-reason"));  // a lock has no reason for the player, not even one this browser's sign-in holds
    }

    [Fact]
    public void TheBannedPageShowsTheReasonOfThisBrowsersSignInOnly()
    {
        using var banned = With(new("banned", "", Reason: "You claimed a profile."));
        banned.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/signin/problem?reason=banned");
        Assert.EndsWith("You claimed a profile.", banned.Render<Problem>().Find(".ban-reason").TextContent);
        using var other = With(null);  // the same link in another browser: no sign-in, no reason
        other.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/signin/problem?reason=banned");
        Assert.Empty(other.Render<Problem>().FindAll(".ban-reason"));
        using var expired = With(new("banned", "", Reason: "x"));  // only the banned page asks for it
        expired.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/signin/problem?reason=expired");
        Assert.Empty(expired.Render<Problem>().FindAll(".ban-reason"));
    }

    [Theory]
    [InlineData("linked", "DiscordLink.Reward", true)]
    [InlineData("rewarded", "DiscordLink.Rewarded", true)]
    [InlineData("taken", "DiscordLink.Taken", false)]
    [InlineData("other", "DiscordLink.Other", false)]
    [InlineData("error", "DiscordLink.Error", false)]
    [InlineData("<x>", "DiscordLink.Error", false)]  // any other key reads as an error
    public void TheDiscordLinkPageTellsTheResultTheServerRedirectedWith(string result, string key, bool linked)
    {
        Use(null);
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/signin/discord?result=" + Uri.EscapeDataString(result));
        var cut = Render<DiscordLink>();
        Assert.Equal(Text(linked ? "DiscordLink.Linked" : "SignInPage.Problem.Title"), cut.Find("h1").TextContent);
        Assert.Equal(Text(key), cut.Find("p").TextContent);
        var old = Thread.CurrentThread.CurrentUICulture;
        try
        {
            foreach (var lang in Languages.All)  // a linked result tells how to show the HunterScore on Discord: Discord's menu item in its own words for the language with the English in brackets, the role "Linked" in English
            {
                Thread.CurrentThread.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(lang.Code);
                var claim = Render<DiscordLink>().FindAll(".claim");
                if (!linked) { Assert.Empty(claim); continue; }
                var menu = Text("DiscordLink.LinkedRoles");
                Assert.True(menu == "Linked Roles" || menu.EndsWith(" (Linked Roles)"), $"{lang.Code}: {menu}");
                Assert.Equal(Text("DiscordLink.Claim").Replace("{0}", menu).Replace("{1}", "Linked"), Assert.Single(claim).TextContent);
                Assert.Equal(new[] { menu, "Linked" }, claim[0].QuerySelectorAll("b").Select(b => b.TextContent));
                Assert.Contains("HunterScore", claim[0].TextContent);
                if (lang.Code == "fr") Assert.Equal("Rôles liés (Linked Roles)", menu);  // the Discord client's French menu item
            }
        }
        finally { Thread.CurrentThread.CurrentUICulture = old; }
    }
}
