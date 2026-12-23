using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Components;
using Resurgence.Ui.Pages;
using Resurgence.Ui.Pages.SignIn;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

/// <summary>The referral block of the news page, the form that enters a code, the referral section of the Rewards page and the invitation link /join/&lt;code&gt; (#929, #1562).</summary>
public sealed class ReferralTests : UiContext
{
    /// <summary>The mock's page, with <paramref name="enter"/> as the answer to every code.</summary>
    sealed class Fixed(Referral? page, Result<ReferralEntered>? enter = null) : IReferralService
    {
        public List<string> Entered { get; } = [];

        public Task<Referral?> GetAsync() => Task.FromResult(page);

        public Task<Result<ReferralEntered>> EnterAsync(string code)
        {
            Entered.Add(code);
            return Task.FromResult(enter ?? Result<ReferralEntered>.Fail("Referral.Error.failed"));
        }
    }

    string Time(int seconds) => Services.GetRequiredService<IStringLocalizer<Strings>>().Playtime(seconds);

    string T(string key, params object[] args) => Services.GetRequiredService<IStringLocalizer<Strings>>()[key, args].Value;

    void Use(string? mock = null) => Services.AddSingleton<IReferralService>(new MockReferralService(mock));

    BunitJSModuleInterop Shell()
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.Mode = JSRuntimeMode.Loose;
        shell.SetupVoid("copy", _ => true).SetVoidResult();
        return shell;
    }

    // ---- the block of the news page

    [Fact]
    public void TheBlockShowsTheCodeInAChipAndOneButtonThatCopiesTheInvitationLink()
    {
        Use();
        var shell = Shell();
        var cut = Render<ReferralBlock>();

        Assert.Equal("K7M2QX9P", cut.Find("#referral-code").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#referral-link")); // the link is not shown, one button copies it
        var buttons = cut.FindAll(".copy button");
        Assert.Equal([T("Referral.Copy"), T("Referral.CopyLink")], [buttons[0].GetAttribute("aria-label"), buttons[1].TextContent]);
        buttons[1].Click();
        Assert.Equal("https://example.com/join/K7M2QX9P", Assert.Single(shell.Invocations["copy"]).Arguments.Single());
        Assert.Equal(T("Referral.Copied"), cut.FindAll(".copy button")[1].TextContent);
        cut.FindAll(".copy button")[0].Click();
        Assert.Equal(["https://example.com/join/K7M2QX9P", "K7M2QX9P"], shell.Invocations["copy"].Select(i => (string?)i.Arguments.Single()));
        Assert.Equal(T("Referral.Copied"), cut.FindAll(".copy button")[0].GetAttribute("aria-label"));
        Assert.Equal("/rewards", cut.Find("section a").GetAttribute("href"));
        Assert.Contains(T("Referral.FriendsOnly"), cut.FindAll("p.note").Select(p => p.TextContent));
    }

    [Fact]
    public void TheBlockSaysHowManyRecruitsQualifiedAndWhereTheNextRewardLevelIs()
    {
        Use();
        var cut = Render<ReferralBlock>();

        Assert.Equal(T("Referral.Summary", 2, 3), cut.Find(".summary").TextContent);
        // 2 of the 3 recruits the next level asks for
        Assert.Equal("67", cut.Find("section [role=progressbar]").GetAttribute("aria-valuenow"));
    }

    [Fact]
    public void TheBlockBarFollowsTheRecruitsCountedForTheLevelsNotTheQualifiedOnes()
    {
        // 3 qualified, but the weekly cap counts 1: the next level (3 recruits) is a third of the way
        var page = new MockReferralService().GetAsync().Result! with { QualifiedCount = 3, CountedCount = 1 };
        Services.AddSingleton<IReferralService>(new Fixed(page));
        Shell();
        var cut = Render<ReferralBlock>();

        Assert.Equal(T("Referral.Summary", 3, 3), cut.Find(".summary").TextContent);
        Assert.Equal("33", cut.Find("section [role=progressbar]").GetAttribute("aria-valuenow"));
    }

    [Fact]
    public async Task SignedOutThereIsNoBlock()
    {
        Use();
        await Services.GetRequiredService<ISessionService>().SignOutAsync();
        Assert.Empty(Render<ReferralBlock>().FindAll("section"));
    }

    [Fact]
    public void TheNewsPageHasTheBlockInItsRightColumnForASignedInPlayerOnly()
    {
        Use();
        Shell();
        Assert.Equal(["referral-code"], Render<Feed>().FindAll(".side #referral-code").Select(i => i.Id));
    }

    [Fact]
    public async Task TheNewsPageHasNoBlockSignedOut()
    {
        Use();
        await Services.GetRequiredService<ISessionService>().SignOutAsync();
        Assert.Empty(Render<Feed>().FindAll("#referral-code"));
    }

    // ---- entering a code

    [Fact]
    public void TheFormSaysUntilWhenACodeCanBeEnteredInTheViewersTimeZone()
    {
        Use();
        Shell();
        var until = new MockReferralService().GetAsync().Result!.EnterUntil!.Value;
        var utc = DateTimeOffset.FromUnixTimeSeconds(until).UtcDateTime;
        var paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
        var cut = Render<ReferralBlock>(p => p.AddCascadingValue("Zone", paris));

        Assert.Equal(T("Referral.EnterUntil", Fmt.Clock(utc, paris, null, null)), cut.Find("form .note").TextContent);
        Assert.EndsWith("UTC+1", Fmt.Clock(new DateTime(2026, 12, 1, 9, 0, 0), paris, null, null));
    }

    [Fact]
    public void TheFormIsFoldedAwayInTheBlockAndOpenOnThePageAndForAnInvitationLink()
    {
        Use();
        Shell();

        Assert.False(Render<ReferralBlock>().Find("details.enter").HasAttribute("open"));
        Assert.Equal(T("Referral.EnterTitle"), Render<ReferralBlock>().Find("details.enter summary").TextContent);
        Assert.True(Render<ReferralProgress>().Find("details.enter").HasAttribute("open"));
        Assert.True(Render<ReferralProgress>(p => p.Add(x => x.Code, "ABCD2345")).Find("details.enter").HasAttribute("open"));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("own")]
    [InlineData("already")]
    [InlineData("expired")]
    [InlineData("banned")]
    [InlineData("failed")]
    public void EachRefusalHasItsOwnText(string reason)
    {
        var page = new MockReferralService().GetAsync().Result!;
        var service = new Fixed(page, Result<ReferralEntered>.Fail("Referral.Error." + reason));
        Services.AddSingleton<IReferralService>(service);
        Shell();
        var cut = Render<ReferralBlock>();

        cut.Find("#referral-enter").Input(" abcd 2345 ");
        cut.Find("form").Submit();

        Assert.Equal(["abcd 2345"], service.Entered);
        Assert.Equal(T("Referral.Error." + reason), cut.Find("form .error").TextContent);
        Assert.NotEmpty(cut.FindAll("form"));
    }

    [Fact]
    public void AnAcceptedCodeNamesTheRecruiterAndSaysTheRewardIsToBeAnnounced()
    {
        Use();
        Shell();
        var cut = Render<ReferralBlock>();

        cut.Find("#referral-enter").Input("ABCD2345");
        cut.Find("form").Submit();

        Assert.Equal(T("Referral.Accepted", "Moss_Walker"), cut.Find(".ok p").TextContent);
        Assert.Equal("(" + T("Referral.Tba") + ")", cut.FindAll(".ok p")[1].TextContent);
        Assert.Empty(cut.FindAll(".ok ul"));
        Assert.Empty(cut.FindAll("form"));
    }

    [Fact]
    public void AnAcceptedCodeListsOneThingReceivedPerLineAndTheItemPaidInGmWithItsOwnAmountAndTheReason()
    {
        Use("referral:rewards");
        Shell();
        var cut = Render<ReferralBlock>();

        cut.Find("#referral-enter").Input("ABCD2345");
        cut.Find("form").Submit();

        Assert.Equal([T("Referral.Accepted", "Moss_Walker"), T("Referral.Received")], cut.FindAll(".ok p").Select(p => p.TextContent));
        // the reward's own em$ and the items given, then the rifle scope the recruit already owns: its 340 gm$ on a line of their own, never added to the reward's gm$; the block has no pictures
        Assert.Equal(["250 em$", "1× Heated Tent A", "1× Rifle A", "2× Rifle Ammo A", "1× Handgun Scope A", "1× Dog A", "1× Lure A", "1× Jacket A", "1× Upgrade A", T("Referral.ReceivedInstead", "340", "Rifle Scope A")], cut.FindAll(".ok ul.received li").Select(li => li.TextContent));
        Assert.Empty(cut.FindAll(".ok .pic"));
    }

    [Fact]
    public void AnAcceptedCodeOfAPlayerWhoOwnsNoneOfTheItemsHasTheSameListWithoutAPaidInGmLine()
    {
        Use("referral:rewards");
        Shell();
        var cut = Render<ReferralBlock>();

        cut.Find("#referral-enter").Input("FRESH222");
        cut.Find("form").Submit();

        Assert.Equal(["250 em$", "1× Heated Tent A", "1× Rifle A", "2× Rifle Ammo A", "1× Rifle Scope A", "1× Handgun Scope A", "1× Dog A", "1× Lure A", "1× Jacket A", "1× Upgrade A"], cut.FindAll(".ok ul.received li").Select(li => li.TextContent));
    }

    [Fact]
    public void TheRewardsOwnGmAndSeveralCopiesPaidInGmAreEachOnALineOfTheirOwn()
    {
        var page = new MockReferralService().GetAsync().Result!;
        var paid = new ReferralReward(670, 0, [new(2, "Loose", 1)], [new(4, "Limited", 2, 170)]);  // 500 gm$ of the reward and 2 copies at 85
        Services.AddSingleton<IReferralService>(new Fixed(page, Result<ReferralEntered>.Success(new("Moss_Walker", paid))));
        Shell();
        var cut = Render<ReferralBlock>();

        cut.Find("#referral-enter").Input("ABCD2345");
        cut.Find("form").Submit();

        Assert.Equal(["500 gm$", "1× Loose", T("Referral.ReceivedInstead", "170", "2× Limited")], cut.FindAll(".ok ul.received li").Select(li => li.TextContent));
    }

    [Fact]
    public void TheMocksOwnCodeIsRefusedAndTheFormStaysOpen()
    {
        Use();
        Shell();
        var cut = Render<ReferralBlock>();

        cut.Find("#referral-enter").Input("k7m2-qx9p");
        cut.Find("form").Submit();

        Assert.Equal(T("Referral.Error.own"), cut.Find("form .error").TextContent);
    }

    [Fact]
    public void NoFormOnceACodeWasEnteredAndTheBlockKeepsToItsCode()
    {
        Use("referral:entered");
        var cut = Render<ReferralBlock>();

        Assert.Empty(cut.FindAll("form"));
        Assert.NotNull(cut.Find("#referral-code"));
    }

    // ---- the progress page

    [Fact]
    public void TheRecruitsAreInTheServersOrderEachWithOneBarAndTheTwoNumbers()
    {
        Use();
        Shell();
        var cut = Render<ReferralProgress>();

        Assert.Contains(T("Referral.FriendsOnly"), cut.FindAll(".share p.note").Select(p => p.TextContent));
        Assert.Equal(["Ranger_Test", "Elk_Hunter", "Duck_Caller", "Fresh_Boots", "Moss_Walker", "Old_Bear"], cut.FindAll(".recruits li .who a").Select(a => a.TextContent));
        Assert.Equal([false, false, false, false, true, true], cut.FindAll(".recruits li").Select(li => li.ClassList.Contains("qualified")));
        var first = cut.Find(".recruits li");
        // one bar for both goals: the mean of 88 % of the hours and 80 % of the score
        Assert.Equal(["width:84%"], first.QuerySelectorAll(".bar i").Select(i => i.GetAttribute("style")));
        Assert.Equal([T("Referral.OfHours", Time(6300), Time(7200)), T("Referral.OfScore", 8, 10)], first.QuerySelectorAll(".nums b").Select(b => b.TextContent));
        // more than asked for fills the bar and no more
        Assert.Equal(["width:100%"], cut.FindAll(".recruits li").Last().QuerySelectorAll(".bar i").Select(i => i.GetAttribute("style")));
        // the qualified are marked, the others are not
        Assert.Equal([T("Referral.Qualified"), T("Referral.Qualified")], cut.FindAll(".recruits .tag.done").Select(t => t.TextContent));
        Assert.Equal(T("Referral.Qualification", Time(7200), 10), cut.Find("h4 + p.note").TextContent);
    }

    [Theory]
    [InlineData(0.0, "0m of 3h")]
    [InlineData(0.004, "0m of 3h")]
    [InlineData(0.5, "30m of 3h")]
    [InlineData(0.51, "31m of 3h")]
    [InlineData(24.75, "24h 45m of 3h")]
    [InlineData(2.75, "2h 45m of 3h")]
    [InlineData(3.0, "3h of 3h")]
    public void ARecruitsPlayTimeIsInHoursAndMinutesNotDecimalHours(double hours, string expected)
    {
        var old = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en");
        try
        {
            var page = new MockReferralService().GetAsync().Result!;
            Services.AddSingleton<IReferralService>(new Fixed(page with { Qualification = new(3, 10), Recruits = [page.Recruits[0] with { Hours = hours }] }));
            Shell();
            var cut = Render<ReferralProgress>();

            Assert.Equal(expected, cut.Find(".recruits li .nums b").TextContent.Replace("\u00A0", " "));
            Assert.Contains("after 3h played", cut.Find("h4 + p.note").TextContent);
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = old; }
    }

    [Fact]
    public void TheQualifiedRecruitsAreGroupedUnderTheirOwnHeading()
    {
        Use();
        Shell();
        var cut = Render<ReferralProgress>();

        var lists = cut.FindAll("ol.recruits");
        Assert.Equal(2, lists.Count);
        Assert.All(lists[0].QuerySelectorAll("li"), li => Assert.DoesNotContain("qualified", li.ClassList));
        Assert.All(lists[1].QuerySelectorAll("li"), li => Assert.Contains("qualified", li.ClassList));
        Assert.Equal(T("Referral.Qualified") + " 2", cut.Find("h5").TextContent.Trim());
    }

    [Fact]
    public void WithoutRecruitsThePageSaysSo()
    {
        Use("referral:none");
        Shell();
        var cut = Render<ReferralProgress>();

        Assert.Empty(cut.FindAll(".recruits"));
        Assert.Contains(T("Referral.NoRecruits"), cut.Markup);
    }

    [Fact]
    public void ThePageHasThreeSummaryCardsWithABarToTheNextLevelAndTheNextMilestone()
    {
        Use();
        Shell();
        var cut = Render<ReferralProgress>();

        var stats = cut.FindAll(".stat");
        Assert.Equal([T("Referral.TierHead"), T("Referral.DiscordHead")], stats.Select(s => s.QuerySelector(".label")!.TextContent));
        Assert.Equal(["2", "2"], stats.Select(s => s.QuerySelector(".big")!.TextContent));
        // 2 of the 3 recruits (or Discord links) the next level or milestone asks for
        Assert.Equal(["67", "67"], stats.Select(s => s.QuerySelector("[role=progressbar]")!.GetAttribute("aria-valuenow")));
        Assert.Equal([T("Referral.NextAt", 3), T("Referral.NextAt", 3)], stats.Select(s => s.QuerySelector(".note")!.TextContent));
    }

    [Fact]
    public void TheQualifiedCardBarFollowsTheRecruitsCountedForTheLevels()
    {
        var page = new MockReferralService().GetAsync().Result! with { QualifiedCount = 3, CountedCount = 1 };
        Services.AddSingleton<IReferralService>(new Fixed(page));
        Shell();
        var stat = Render<ReferralProgress>().FindAll(".stat")[0];

        Assert.Equal("3", stat.QuerySelector(".big")!.TextContent);
        Assert.Equal("33", stat.QuerySelector("[role=progressbar]")!.GetAttribute("aria-valuenow"));
    }

    [Fact]
    public void WithoutRewardsSetEveryStepSaysTheRewardIsToBeAnnouncedInBrackets()
    {
        Use();
        Shell();
        var cut = Render<ReferralProgress>();

        var ladder = cut.Find(".ladder");
        Assert.Equal(["1", "3", "5", "10", "20"], ladder.QuerySelectorAll(".step b").Select(b => b.TextContent));
        Assert.Equal(Enumerable.Repeat("(" + T("Referral.Tba") + ")", 5), ladder.QuerySelectorAll(".reward").Select(r => r.TextContent.Trim()));
        // the levels reached are ticked, the next one is marked
        Assert.Equal(["reached", "next", "", "", ""], ladder.QuerySelectorAll("li").Select(li => li.ClassName));
        Assert.Equal(T("Referral.Reached"), Assert.Single(ladder.QuerySelectorAll("[role=img]")).GetAttribute("aria-label"));
        Assert.Equal(T("Referral.Next"), Assert.Single(ladder.QuerySelectorAll(".tag")).TextContent);
    }

    [Fact]
    public void WithRewardsSetEveryStepSaysWhatItGivesAndShowsEachItemWithItsPicture()
    {
        Use("referral:rewards");
        Shell();
        var cut = Render<ReferralProgress>();

        var steps = cut.Find(".ladder").Children;
        // the gm$ and em$ as text, then the items: one, six, three, two and two
        Assert.Equal(["2,500 gm$", "100 em$", "", "10,000 gm$, 250 em$", "25,000 gm$, 500 em$"], steps.Select(li => li.QuerySelector(".reward")?.TextContent.Trim() ?? ""));
        Assert.Equal([1, 6, 3, 2, 2], steps.Select(li => li.QuerySelectorAll("ul.items li").Length));
        Assert.Empty(cut.Find(".ladder").QuerySelectorAll(".tba"));
        Assert.Equal("1× Lure A", steps[0].QuerySelector("ul.items a .name")!.TextContent);
        // on the page the sentence has the amounts only: the nine items are the pictures under it
        Assert.Equal(T("Referral.EnterReward", "250 em$"), cut.Find("form p.note:last-of-type").TextContent);
    }

    [Fact]
    public void EachItemOfARewardIsLinkedToItsStorePageAndItsNameIsTheTextBesideTheDecorativePicture()
    {
        // the name is the visible text of the link, so the picture has an empty alternative (it would be read twice); without a picture the box is hidden from screen readers, never a broken image
        Services.AddSingleton(new AssetImages(new Dictionary<string, string> { ["item-1226.png"] = "1" }));
        Use("referral:rewards");
        Shell();
        var next = Render<ReferralProgress>().Find(".ladder li.next");

        var rifle = next.QuerySelector("a[href='/store/item/1226']")!;
        Assert.Equal("", rifle.QuerySelector("img")!.GetAttribute("alt"));
        Assert.Equal("1× Rifle A", rifle.QuerySelector(".name")!.TextContent);
        var ammo = next.QuerySelector("a[href='/store/item/1225']")!;
        Assert.Empty(ammo.QuerySelectorAll("img"));
        Assert.Empty(ammo.QuerySelectorAll("[role=img]"));
        Assert.Equal("true", ammo.QuerySelector(".pic")!.GetAttribute("aria-hidden"));
        Assert.Equal("4× Rifle Ammo A", ammo.QuerySelector(".name")!.TextContent);
    }

    [Fact]
    public void OnlyTheNextLevelHasLargePicturesAndAReachedOneKeepsItsPictures()
    {
        Use("referral:rewards");
        Shell();
        var ladder = Render<ReferralProgress>().Find(".ladder");

        Assert.Equal([false, true, false, false, false], ladder.Children.Select(li => li.QuerySelector("ul.items")!.ClassList.Contains("large")));
        Assert.Contains("width:112px", ladder.QuerySelector("li.next .pic")!.GetAttribute("style"));
        Assert.Contains("width:56px", ladder.QuerySelector("li:not(.next) .pic")!.GetAttribute("style"));
        var reached = ladder.QuerySelector("li.reached")!;
        Assert.Single(reached.QuerySelectorAll("ul.items li"));
        Assert.NotNull(reached.QuerySelector(".step [role=img][aria-label]"));
    }

    [Fact]
    public void TheNineItemsOfTheWelcomeRewardAreAllShownOnThePageButNotInTheBlock()
    {
        Use("referral:rewards");
        Shell();

        var page = Render<ReferralProgress>();
        Assert.Equal(9, page.FindAll("form ul.items li").Count);
        Assert.Empty(Render<ReferralBlock>().FindAll("form ul.items"));
    }

    [Fact]
    public void TheLaddersComeBeforeTheFormAndTheRecruits()
    {
        Use("referral:rewards");
        Shell();
        var markup = Render<ReferralProgress>().Markup;

        var order = new[] { "class=\"cards\"", "class=\"ladder\"", "class=\"join\"", "class=\"recruits\"" }.Select(m => markup.IndexOf(m, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.True(markup.LastIndexOf("class=\"ladder\"", StringComparison.Ordinal) < markup.IndexOf("class=\"join\"", StringComparison.Ordinal));
    }

    [Fact]
    public void ForAnInvitationLinkOrTheEnterLinkTheFormComesBeforeTheLadders()
    {
        Use("referral:rewards");
        Shell();
        static bool FormFirst(string markup) => markup.IndexOf("class=\"join\"", StringComparison.Ordinal) < markup.IndexOf("class=\"ladder\"", StringComparison.Ordinal);

        Assert.True(FormFirst(Render<Rewards>(p => p.Add(x => x.Code, "ABCD2345")).Markup));
        Assert.False(FormFirst(Render<Rewards>().Markup));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/rewards?enter");
        Assert.True(FormFirst(Render<Rewards>().Markup));
    }

    [Fact]
    public void AnAcceptedCodeOnThePageShowsTheRewardsPictures()
    {
        Use("referral:rewards");
        Shell();
        var cut = Render<ReferralProgress>();

        cut.Find("#referral-enter").Input("ABCD2345");
        cut.Find("form").Submit();

        // each item given keeps its picture on its line, and so does the scope paid in gm$ instead
        var lines = cut.FindAll(".ok ul.received li");
        Assert.Equal(10, lines.Count);
        Assert.Equal(9, cut.FindAll(".ok ul.received li a[href^='/store/item/'] .pic").Count);
        Assert.Equal("/store/item/1224", lines[^1].QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal(T("Referral.ReceivedInstead", "340", "Rifle Scope A"), lines[^1].TextContent);
        Assert.Null(lines[0].QuerySelector(".pic"));  // the em$ has no picture
    }

    [Fact]
    public void EveryItemOfTheMocksRewardsIsAnItemOfTheMockStore()
    {
        var store = Services.GetRequiredService<IStoreService>();
        var page = new MockReferralService("referral:rewards").GetAsync().Result!;
        var rewards = page.Tiers.Concat(page.Discord.Milestones).Select(t => t.Reward).Append(page.RecruitReward);
        var items = rewards.SelectMany(r => r!.Items ?? []).DistinctBy(i => i.Id).ToList();

        Assert.NotEmpty(items);
        Assert.All(items, i => Assert.Equal(i.Name, store.ItemAsync(i.Id).Result!.Name));
    }

    [Fact]
    public void TheExtraRewardIsOneLineUnderTheLastTierAndOneUnderTheLastDiscordMilestoneOnlyWhenSet()
    {
        Use("referral:rewards");
        Shell();
        var cut = Render<ReferralProgress>();

        Assert.Equal([T("Referral.ExtraTier", "1,500 gm$"), T("Referral.ExtraDiscord", "150 em$")], cut.FindAll(".ladder-box .note.extra").Select(p => p.TextContent));
        Assert.All(cut.FindAll(".ladder-box"), box => Assert.Equal("OL", box.QuerySelector(".note.extra")!.PreviousElementSibling!.TagName));  // under the ladder
    }

    [Fact]
    public void WithoutAnExtraRewardSetThereIsNoLineUnderTheLadders()
    {
        Use();
        Shell();
        Assert.Empty(Render<ReferralProgress>().FindAll(".note.extra"));
    }

    [Fact]
    public void TheDiscordMilestonesAreALadderOfTheirOwn()
    {
        Use();
        Shell();
        var cut = Render<ReferralProgress>();

        var milestones = cut.FindAll(".ladder")[1];
        Assert.Equal(["1", "3"], milestones.QuerySelectorAll(".step b").Select(b => b.TextContent));
        Assert.Equal(["reached", "next"], milestones.QuerySelectorAll("li").Select(li => li.ClassName));
        Assert.Equal(T("Referral.DiscordHead"), cut.FindAll(".ladder-box .note")[1].TextContent);
    }

    [Fact]
    public void ThePageHasTheCodeChipAndTheButtonThatCopiesTheLink()
    {
        Use();
        var shell = Shell();
        var cut = Render<ReferralProgress>();

        Assert.Equal(["K7M2QX9P"], cut.FindAll(".share input").Select(i => i.GetAttribute("value")));
        var buttons = cut.FindAll(".share button");
        Assert.Equal(2, buttons.Count);
        Assert.Equal(T("Referral.CopyLink"), buttons[1].TextContent);
        buttons[1].Click();
        Assert.Equal("https://example.com/join/K7M2QX9P", Assert.Single(shell.Invocations["copy"]).Arguments.Single());
    }

    [Fact]
    public void AnEnteredCodeIsShownInPlaceOfTheForm()
    {
        Use("referral:entered");
        Shell();
        var cut = Render<ReferralProgress>();

        Assert.Empty(cut.FindAll("form"));
        Assert.Contains(T("Referral.EnteredBy", "BEAR4TWC", "Moss_Walker"), cut.Markup);
    }

    [Fact]
    public void TheSettingsMenuLeadsToThePage()
    {
        Assert.Contains(Render<SettingsMenu>().FindAll("a"), a => a.GetAttribute("href") == "/rewards");
        Assert.DoesNotContain(Render<SettingsMenu>().FindAll("a"), a => a.GetAttribute("href") == "/referral");
    }

    // ---- the Rewards page

    [Fact]
    public void TheRewardsPageIsTheOldReferralPageAndTheInvitationLinkToo()
    {
        Assert.Equal(["/rewards", "/referral", "/join/{Code}"], typeof(Rewards).GetCustomAttributes(typeof(RouteAttribute), false).Cast<RouteAttribute>().Select(r => r.Template));
        Assert.Empty(typeof(ReferralProgress).GetCustomAttributes(typeof(RouteAttribute), false));
    }

    [Fact]
    public void TheRewardsPageHasItsTitleAndTheReferralSectionUnderIt()
    {
        Use();
        Shell();
        var cut = Render<Rewards>();

        Assert.Equal(T("Rewards.Title"), cut.Find("h2.page-title").TextContent);
        Assert.Equal(T("Referral.Title"), cut.Find("section[aria-labelledby=referral-title] > h3").TextContent);
        Assert.Equal(["K7M2QX9P"], cut.FindAll(".share input").Select(i => i.GetAttribute("value")));
    }

    [Fact]
    public void TheInvitationLinkFillsTheCodeInOnTheRewardsPage()
    {
        Use();
        Shell();

        Assert.Equal("ABCD2345", Render<Rewards>(p => p.Add(x => x.Code, "ABCD2345")).Find("#referral-enter").GetAttribute("value"));
    }

    [Fact]
    public async Task SignedOutTheRewardsPageAsksToSignIn()
    {
        Use();
        await Services.GetRequiredService<ISessionService>().SignOutAsync();
        var cut = Render<Rewards>();

        Assert.NotNull(cut.Find("a.btn-primary"));
        Assert.Empty(cut.FindAll("#referral-code"));
    }

    // ---- the next reward in the news block

    [Fact]
    public void TheBlockShowsWhatTheNextLevelGivesAsALinkToTheRewardsPage()
    {
        Use("referral:rewards:first");
        Shell();
        var next = Render<ReferralBlock>().Find("a.next");

        Assert.Equal("/rewards", next.GetAttribute("href"));
        Assert.Equal([T("Referral.NextReward"), "2,500 gm$"], next.QuerySelectorAll(".head > span").Select(x => x.TextContent));
        var pic = Assert.Single(next.QuerySelectorAll(".pic"));
        Assert.Equal("Lure A", pic.GetAttribute("aria-label"));
        Assert.Equal("Lure A", pic.ParentElement!.GetAttribute("title"));
        Assert.Empty(next.QuerySelectorAll(".more"));
    }

    [Fact]
    public void AtMostFourPicturesShowAndTheRestIsAPlusN()
    {
        Use("referral:rewards");
        Shell();
        var next = Render<ReferralBlock>().Find("a.next");

        // the level of 3 recruits: 100 em$ and six items
        Assert.Equal("100 em$", next.QuerySelector(".cash")!.TextContent);
        Assert.Equal(["Rifle A", "4× Rifle Ammo A", "Rifle Scope A", "Jacket A"], next.QuerySelectorAll(".pic").Select(p => p.GetAttribute("aria-label")));
        var more = Assert.Single(next.QuerySelectorAll(".more"));
        Assert.Equal(("+2", "Binoculars A, Blind A", "Binoculars A, Blind A"), (more.TextContent, more.GetAttribute("title"), more.GetAttribute("aria-label")));
    }

    [Fact]
    public void WithAPictureTheStripShowsAnImageWhoseAlternativeIsTheItemsName()
    {
        Services.AddSingleton(new AssetImages(new Dictionary<string, string> { ["item-1221.png"] = "1" }));
        Use("referral:rewards:first");
        Shell();

        Assert.Equal("Lure A", Render<ReferralBlock>().Find("a.next img").GetAttribute("alt"));
    }

    [Fact]
    public void NoStripWithoutARewardSet()
    {
        Use("referral:none");
        Shell();
        Assert.Empty(Render<ReferralBlock>().FindAll("a.next"));
    }

    [Fact]
    public void NoStripWhenEveryLevelIsReached()
    {
        var done = new MockReferralService("referral:rewards").GetAsync().Result!;
        done = done with { Tiers = [.. done.Tiers.Select(t => t with { Reached = true })] };
        Services.AddSingleton<IReferralService>(new Fixed(done));
        Shell();
        Assert.Empty(Render<ReferralBlock>().FindAll("a.next"));
    }

    // ---- the page after linking Discord (#1559)

    IRenderedComponent<DiscordLink> LinkPage(string result = "linked")
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/signin/discord?result=" + result);
        return Render<DiscordLink>();
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("rewarded")]
    public void AfterLinkingAPlayerWhoCanStillEnterACodeGetsOneLinkToTheRewardsPage(string result)
    {
        Use();
        var cut = LinkPage(result);

        var link = cut.Find("p.code a");
        Assert.Equal(("/rewards?enter", T("Referral.EnterTitle")), (link.GetAttribute("href"), link.TextContent));
        Assert.Empty(cut.FindAll("form"));
    }

    [Theory]
    [InlineData("referral:entered")]  // a code was entered before
    [InlineData("referral:closed")]   // the window is over
    public void WhenNoCodeCanBeEnteredThePageIsAsBefore(string mock)
    {
        Use(mock);

        Assert.Empty(LinkPage().FindAll(".code"));
    }

    [Fact]
    public void WhenTheReferralPageCannotBeReadThePageIsAsBefore()
    {
        Services.AddSingleton<IReferralService>(new Fixed(null));
        var cut = LinkPage();

        Assert.Empty(cut.FindAll(".code"));
        Assert.Equal(T("DiscordLink.Linked"), cut.Find("h1").TextContent);
    }

    [Fact]
    public void OnlyALinkedResultOffersTheLink()
    {
        Use();

        Assert.Empty(LinkPage("taken").FindAll(".code"));
    }

    [Fact]
    public async Task SignedOutTheLinkPageIsAsBefore()
    {
        Use();
        await Services.GetRequiredService<ISessionService>().SignOutAsync();
        var cut = LinkPage();

        Assert.Empty(cut.FindAll(".code"));
        Assert.Equal(T("DiscordLink.Linked"), cut.Find("h1").TextContent);
    }

    // ---- the invitation link

    [Fact]
    public void AnInvitationLinkFillsTheCodeInForASignedInPlayerWhoCanStillEnterOne()
    {
        Use();
        Shell();
        var cut = Render<ReferralProgress>(p => p.Add(x => x.Code, "ABCD2345"));

        Assert.Equal("ABCD2345", cut.Find("#referral-enter").GetAttribute("value"));
    }

    [Fact]
    public void TheCodeOfAnInvitationLinkIsOnlyANoteWhenACodeCannotBeEnteredAnyMore()
    {
        Use("referral:entered");
        Shell();
        var cut = Render<ReferralProgress>(p => p.Add(x => x.Code, "ABCD2345"));

        Assert.Empty(cut.FindAll("form"));
        Assert.Equal(T("Referral.JoinClosed", "ABCD2345"), cut.Find("[role=status]").TextContent);
    }

    [Fact]
    public void SignedOutTheInvitationLinkGoesToTheSignInAndComesBackToItself()
    {
        Use();
        Services.AddSingleton<ISessionService>(new ServerSessionService(new HttpClient { BaseAddress = new Uri("http://server.test") }, new ServerCookie(), NullLogger<ServerSessionService>.Instance));
        var nav = Services.GetRequiredService<NavigationManager>();

        Render<ReferralProgress>(p => p.Add(x => x.Code, "ABCD2345"));

        Assert.EndsWith("/auth/steam/login?next=%2Fjoin%2FABCD2345", nav.Uri);
        Assert.True(Assert.Single(((Bunit.TestDoubles.BunitNavigationManager)nav).History).Options.ForceLoad);  // in a circuit: a full page load, to a page the server serves
    }

    [Fact]
    public async Task SignedOutWithoutAServerSignInThePageNamesTheCodeAndOffersTheSignIn()
    {
        Use();
        await Services.GetRequiredService<ISessionService>().SignOutAsync();
        var cut = Render<ReferralProgress>(p => p.Add(x => x.Code, "ABCD2345"));

        Assert.Contains(T("Referral.JoinSignIn", "ABCD2345"), cut.Markup);
        Assert.NotNull(cut.Find("a.btn-primary"));
        Assert.Empty(cut.FindAll("#referral-code"));
    }
}
