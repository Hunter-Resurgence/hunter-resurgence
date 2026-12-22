using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

public sealed class BankModalFlowTests : UiPageContext
{
    ServiceSpy<IBankService>? spy;

    ServiceSpy<IWalletService>? wallet;

    void Bank(string? mock = null)
    {
        Services.AddSingleton(sp => ServiceSpy<IBankService>.Wrap(new MockBankService(sp.GetRequiredService<MockWalletState>(), mock), out spy));
        Services.AddSingleton(sp => ServiceSpy<IWalletService>.Wrap(new MockWalletService(sp.GetRequiredService<MockWalletState>()), out wallet));
    }

    /// <summary>After a payment the dialog reads the balances again: the second read of the membership.</summary>
    void WaitForRefresh(IRenderedComponent<BankModal> cut) =>
        cut.WaitForAssertion(() => Assert.Equal(2, wallet!.Calls.Count(c => c.StartsWith("MembershipAsync"))), Wait);

    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    int Ems() => Services.GetRequiredService<IWalletService>().BalancesAsync().Result!.Ems;

    [Fact]
    public void TheMembershipsTabListsTheThreeGroupsAndOpensTheContentsOfABundle()
    {
        var cut = Render<BankModal>();

        Assert.Equal(1 + 2 + 3, cut.FindAll(".card").Count);
        Assert.Equal(3, cut.FindAll("section.ms h2").Count);
        Assert.Equal(T("Bank.MonthsOnly", 3), cut.FindAll(".card")[3].QuerySelector(".what p")!.TextContent);
        var trigger = cut.Find(".card a.content-details-trigger");
        Assert.False(trigger.HasAttribute("aria-expanded"));

        trigger.Click();

        Assert.True(cut.Find(".card a.content-details-trigger").HasAttribute("aria-expanded"));
        var open = cut.Find(".content-details.open");
        Assert.Contains("Rifle A", open.TextContent);
        Assert.Contains("Heated Tent A", open.TextContent);
        cut.Find(".card a.content-details-trigger").Click();
        Assert.Empty(cut.FindAll(".content-details.open"));
    }

    [Fact]
    public void TheEmTabShowsThePacksWithTheirSavingsAndTheHelpTabAnswersSixQuestions()
    {
        var cut = Render<BankModal>();

        cut.FindAll("header a")[0].Click();
        var packs = cut.FindAll(".pack");
        Assert.Equal(5, packs.Count);
        Assert.Equal("500 Em$", packs[0].QuerySelector("h3")!.TextContent);
        Assert.Equal("", packs[0].QuerySelector(".save")!.TextContent);
        Assert.Equal(T("Bank.Save", 3), packs[1].QuerySelector(".save")!.TextContent);
        Assert.Contains("on", cut.FindAll("header a")[0].ClassList);

        cut.FindAll("header a")[1].Click();
        Assert.Equal(6, cut.FindAll("section.help h4").Count);
        Assert.Contains("href=\"/wallet\"", cut.Find("section.help").InnerHtml);
        Assert.Empty(cut.FindAll(".pack"));
    }

    [Fact]
    public void BuyingAPackReportsItAndTheBalanceGrows()
    {
        Bank();
        var cut = Render<BankModal>(p => p.Add(b => b.Tab, "ems"));
        var before = Ems();

        cut.Find(".pack .buy").Click();

        cut.WaitForAssertion(() => Assert.Equal(T("Store.Complete"), cut.Find("p.done").TextContent), Wait);
        Assert.Contains("BuyAsync(ems, 0, False, )", spy!.Calls);
        Assert.Equal(before + 500, Ems());
        Assert.Contains((before + 500).ToString(), cut.Find(".balance .info b").TextContent);
        Assert.False(cut.Find(".pack .buy").HasAttribute("disabled"));
    }

    [Fact]
    public void AGiftPurchaseAndAnActiveDiscountCodeAreSentToThePayment()
    {
        Bank();
        var cut = Render<BankModal>(p => p.Add(b => b.Tab, "ems"));
        var before = Ems();
        cut.Find("#is_gift_steam").Change(true);
        cut.Find(".pack .buy").Click();
        WaitForRefresh(cut);
        Assert.Contains("BuyAsync(ems, 0, True, )", spy!.Calls);
        Assert.Equal(before, Ems()); // a gift does not credit the buyer

        Click(cut, "#redeem-code");
        cut.Find("#code").Input(" save20 ");
        cut.Find("form.code").Submit();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("#remove-code")), Wait);
        Change(cut, "#is_gift_steam", false);
        Click(cut, ".pack .buy");

        cut.WaitForAssertion(() => Assert.Contains("BuyAsync(ems, 0, False, SAVE20)", spy.Calls), Wait);
    }

    [Theory]
    [InlineData("bank:steam206", "Bank.SteamInternal")]
    [InlineData("bank:steamerror", "Bank.SteamError")]
    public void ARefusedPaymentShowsThePlatformsMessage(string mock, string key)
    {
        Bank(mock);
        var cut = Render<BankModal>(p => p.Add(b => b.Tab, "ems"));
        var before = Ems();

        cut.Find(".pack .buy").Click();

        cut.WaitForAssertion(() => Assert.Equal(T(key), cut.Find("p.failed").TextContent), Wait);
        Assert.Empty(cut.FindAll("p.done"));
        Assert.Equal(before, Ems());
    }

    [Fact]
    public void ADiscountCodeStrikesTheOldPricesAndCanBeDeactivated()
    {
        var cut = Render<BankModal>(p => p.Add(b => b.Tab, "ems"));
        Assert.Empty(cut.FindAll(".pack .price s"));
        Assert.Empty(cut.FindAll("form.code"));

        cut.Find("#redeem-code").Click();
        cut.Find("#code").Input("save20");
        cut.Find("form.code").Submit();

        cut.WaitForAssertion(() => Assert.Equal(T("Bank.Active") + " SAVE20 " + T("Bank.Deactivate"), cut.Find("span.active").TextContent.Trim()), Wait);
        var price = cut.Find(".pack .price");
        Assert.Matches(@"\d [A-Z]{3}\s*$", price.TextContent);  // a space before the currency
        Assert.Equal(4.99m.ToString("0.00"), price.QuerySelector("s")!.TextContent);
        Assert.Equal(3.99m.ToString("0.00"), price.QuerySelector("b")!.TextContent);
        Assert.Empty(cut.FindAll("form.code"));

        Click(cut, "#remove-code");
        Assert.Empty(cut.FindAll(".pack .price s"));
        Assert.Matches(@"\d [A-Z]{3}\s*$", cut.Find(".pack .price").TextContent);
        Assert.Single(cut.FindAll("#redeem-code"));
    }

    [Fact]
    public void AnUnknownCodeSaysInvalidAndAnEmptyOneAsksNothing()
    {
        Bank();
        var cut = Render<BankModal>();
        cut.Find("#redeem-code").Click();

        cut.Find("form.code").Submit(); // nothing typed
        Assert.Empty(cut.FindAll("span.invalid"));
        Assert.DoesNotContain(spy!.Calls, c => c.StartsWith("CheckCodeAsync"));

        cut.Find("#code").Input("nope");
        cut.Find("form.code").Submit();
        cut.WaitForAssertion(() => Assert.Equal(T("Bank.Invalid"), cut.Find("span.invalid").TextContent), Wait);
        Assert.Equal("", cut.Find("#code").GetAttribute("value") ?? "");

        cut.Find("#cancel-code").Click();
        Assert.Empty(cut.FindAll("form.code"));
    }

    [Fact]
    public void AGiftCodeOpensTheRedeemPageAndRedeemingAddsTheEmsOnce()
    {
        Bank();
        Modal.Show<BankModal>();
        var cut = Render<BankModal>();
        var before = Ems();
        cut.Find("#redeem-code").Click();
        cut.Find("#code").Input("gift");
        cut.Find("form.code").Submit();

        cut.WaitForAssertion(() => Assert.Equal(T("Bank.RedeemTitle"), cut.Find("section.redeem h2").TextContent), Wait);
        Assert.Equal("500 em$", cut.FindAll("section.redeem h2")[1].TextContent);
        Assert.Empty(cut.FindAll(".pack, .card"));

        Click(cut, "button.redeem-code");

        cut.WaitForAssertion(() => Assert.Equal(T("Bank.Redeemed"), cut.Find("section.redeem h2").TextContent), Wait);
        Assert.Equal(before + 500, Ems());
        Assert.Contains("RedeemAsync(GIFT)", spy!.Calls);
        Click(cut, "button.redeem-reset"); // OK closes the dialog and goes home
        Assert.Null(Modal.Type);
        Assert.EndsWith("/", Nav.Uri);

        // the code is used up
        var again = Render<BankModal>();
        again.Find("#redeem-code").Click();
        again.Find("#code").Input("GIFT");
        again.Find("form.code").Submit();
        again.WaitForAssertion(() => Assert.Single(again.FindAll("span.invalid")), Wait);
    }

    [Fact]
    public void BackLeavesTheRedeemPageForTheTabItCameFrom()
    {
        var cut = Render<BankModal>(p => p.Add(b => b.Tab, "ems"));
        cut.Find("#redeem-code").Click();
        cut.Find("#code").Input("GIFT");
        cut.Find("form.code").Submit();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("section.redeem")), Wait);

        Click(cut, "button.back");

        Assert.Empty(cut.FindAll("section.redeem"));
        Assert.Equal(5, cut.FindAll(".pack").Count);
    }

    [Fact]
    public void TheCloseButtonAndTheHistoryLinkCloseTheDialog()
    {
        Modal.Show<BankModal>();
        var cut = Render<BankModal>();
        cut.Find("a[href='/wallet']").Click();
        Assert.Null(Modal.Type);

        Modal.Show<BankModal>();
        cut.Find("button.close").Click();
        Assert.Null(Modal.Type);
        Assert.EndsWith("/", Nav.Uri);
    }

    [Fact]
    public void AMembershipShowsItsTypeAndExpiryInTheBalanceLine()
    {
        var cut = Render<BankModal>();
        cut.WaitForAssertion(() => Assert.Contains(T("Bank.Expires"), cut.Find(".balance .info").TextContent));
    }
}
