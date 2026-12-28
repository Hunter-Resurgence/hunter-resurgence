using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Ui.Modals;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

public sealed class FriendsDropdownTests : UiPageContext
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    ServiceSpy<IFriendsService>? spy;

    void Friends(string? mock = null) => Services.AddSingleton(ServiceSpy<IFriendsService>.Wrap(new MockFriendsService(mock), out spy));

    static string[] Handles(IRenderedComponent<FriendsDropdown> cut, string list) => [.. cut.FindAll($"{list} > li .handle").Select(a => a.TextContent)];

    static string[] Groups(IRenderedComponent<FriendsDropdown> cut) => [.. cut.FindAll(".group").Select(g => g.TextContent.Trim())];

    void Answer(bool yes) => Modal.Parameters!.Values.OfType<TaskCompletionSource<bool>>().Single().SetResult(yes);

    /// <summary>The reference of the element the selector finds; only the first render writes it into the markup, so it is read right after that.</summary>
    static string Ref(IRenderedComponent<FriendsDropdown> cut, string selector) => cut.Find(selector).GetAttribute("blazor:elementReference")!;

    /// <summary>The focus was last sent to that element.</summary>
    void FocusIsOn(IRenderedComponent<FriendsDropdown> cut, string reference) =>
        cut.WaitForAssertion(() => Assert.Equal(reference, ((ElementReference)JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Last().Arguments[0]!).Id), Wait);

    static string More(string handle) => $"button.more[aria-label*='{handle}']";

    [Fact]
    public void FriendsAreGroupedByOnlineInWordsAndEveryRowNamesItsFriend()
    {
        Friends();
        var cut = Render<FriendsDropdown>();

        Assert.Equal(T("Friends.Title", 3), cut.Find(".top .title").TextContent);
        Assert.Equal([T("Friends.Online", 1), T("Friends.Offline", 2)], Groups(cut));
        Assert.Equal(["Ranger_Test", "Moss_Walker", "Hunter02"], Handles(cut, "ul.list"));
        var message = cut.Find("a.message");
        Assert.Equal("/new-message/Ranger_Test", message.GetAttribute("href"));
        Assert.Equal(T("Friends.SendMessageTo", "Ranger_Test"), message.GetAttribute("aria-label"));
        Assert.Equal(T("Friends.SendMessage"), message.GetAttribute("title"));
        Assert.Equal(T("Friends.More", "Ranger_Test"), cut.Find("button.more").GetAttribute("aria-label"));
        Assert.Equal("/profile/Ranger_Test", cut.Find(".menu a").GetAttribute("href"));
        Assert.Empty(cut.FindAll(".requests"));
    }

    // Tab follows the document: the requests, the field, then each friend's name, message and menu
    [Fact]
    public void TheKeyboardMeetsTheRequestsThenTheFieldThenTheFriends()
    {
        Friends("friends:requests");
        var cut = Render<FriendsDropdown>();

        var stops = cut.FindAll("a, button, input").Where(e => e.Closest("[popover]") is null)
            .Select(e => e.GetAttribute("aria-label") ?? e.TextContent).Take(13).ToArray();

        string[] Request(string handle) => [handle, T("Friends.Accept"), T("Friends.Decline")];
        Assert.Equal([.. Request("Quiet_Buck"), .. Request("Grey_Falcon"), .. Request("North_Oak"), T("Friends.Filter"),
            "Ranger_Test", T("Friends.SendMessageTo", "Ranger_Test"), T("Friends.More", "Ranger_Test")], stops);
    }

    [Fact]
    public void OnTheLiveSiteTheFriendsHaveTheirMessageLinkToo()
    {
        Friends();
        Services.GetRequiredService<HostMode>().Live = true;
        var cut = Render<FriendsDropdown>();
        Assert.Equal(["/new-message/Ranger_Test", "/new-message/Moss_Walker", "/new-message/Hunter02"], cut.FindAll("a[href^='/new-message']").Select(a => a.GetAttribute("href")!));
    }

    [Fact]
    public void ALongListShowsEveryFriendWithItsOwnMenu()
    {
        Friends("friends:many");
        var cut = Render<FriendsDropdown>();

        Assert.Equal(50, cut.FindAll("ul.list > li").Count);
        Assert.Equal(50, cut.FindAll("button.more").Select(b => b.GetAttribute("popovertarget")).Distinct().Count());
        Assert.All(cut.FindAll("ul.list > li"), row => Assert.Equal(row.QuerySelector("button.more")!.GetAttribute("popovertarget"), row.QuerySelector("[popover]")!.Id));
    }

    [Fact]
    public void ALongNameIsShownWholeAndNamesItsButtons()
    {
        var name = new string('W', 50);
        Friends();
        spy!.Replace[nameof(IFriendsService.FriendsAsync)] = _ => Task.FromResult<IReadOnlyList<Friend>>([new(name, false)]);
        var cut = Render<FriendsDropdown>();

        Assert.Equal([name], Handles(cut, "ul.list"));
        Assert.Equal(T("Friends.More", name), cut.Find("button.more").GetAttribute("aria-label"));
    }

    [Fact]
    public void RemovingEveryFriendMovesTheFocusOnAndLeavesTheEmptyNotice()
    {
        Friends();
        var cut = Render<FriendsDropdown>();
        var (ranger, hunter, field) = (Ref(cut, More("Ranger_Test")), Ref(cut, More("Hunter02")), Ref(cut, "input.field"));
        foreach (var (handle, next, left) in new[] { ("Moss_Walker", hunter, 2), ("Hunter02", ranger, 1), ("Ranger_Test", field, 0) })
        {
            cut.FindAll("ul.list > li").Single(r => r.QuerySelector(".handle")!.TextContent == handle).QuerySelector("button.remove")!.Click();
            Answer(true);
            cut.WaitForAssertion(() => Assert.Equal(T("Friends.Title", left), cut.Find(".top .title").TextContent), Wait);
            FocusIsOn(cut, next);
        }
        Assert.Equal(T("Friends.None"), cut.Find(".empty").TextContent);
    }

    [Fact]
    public void RemovingAsksWithNoAsTheSafeAnswerAndNoKeepsTheFriend()
    {
        Friends();
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.SetupVoid("showPopover", "friends").SetVoidResult();
        var cut = Render<FriendsDropdown>();
        var more = Ref(cut, More("Ranger_Test"));

        cut.Find("button.remove").Click();
        Assert.Equal(T("Friends.RemoveConfirm", "Ranger_Test"), AlertText);
        Assert.Equal(true, Modal.Parameters![nameof(AlertDialog.Safe)]);
        Answer(false);

        cut.WaitForAssertion(() => shell.VerifyInvoke("showPopover"), Wait);
        FocusIsOn(cut, more);
        Assert.DoesNotContain(spy!.Calls, c => c.StartsWith("RemoveAsync"));
        Assert.Equal(3, cut.FindAll("ul.list > li").Count);
    }

    [Fact]
    public void EscapeInARowsMenuPutsTheFocusBackOnItsButton()
    {
        Friends();
        var cut = Render<FriendsDropdown>();
        var more = Ref(cut, More("Moss_Walker"));

        cut.FindAll(".menu")[1].KeyDown("Escape");

        FocusIsOn(cut, more);
    }

    [Fact]
    public void ARemoveTheServerRefusesKeepsTheListAndSaysSo()
    {
        Friends();
        spy!.Replace[nameof(IFriendsService.RemoveAsync)] = _ => Task.FromResult(Result.Fail("Store.Oops"));
        var cut = Render<FriendsDropdown>();
        var more = Ref(cut, More("Ranger_Test"));

        cut.Find("button.remove").Click();
        Answer(true);

        cut.WaitForAssertion(() => Assert.Equal(T("Store.Oops"), cut.Find("[role=alert]").TextContent), Wait);
        Assert.Equal(["Ranger_Test", "Moss_Walker", "Hunter02"], Handles(cut, "ul.list"));
        FocusIsOn(cut, more);
        Assert.Single(spy.Calls, c => c.StartsWith("FriendsAsync"));  // a server that does not answer would give an empty list
    }

    // the server trims the text, so the own friend it finds must not drop out here
    [Theory]
    [InlineData("Moss_Walker ")]
    [InlineData(" Moss_Walker")]
    public void ASpaceAroundTheSearchTextStillShowsMyFriend(string typed)
    {
        Friends();
        var cut = Render<FriendsDropdown>();

        Input(cut, "input.field", typed);

        cut.WaitForAssertion(() => Assert.Contains("SearchAsync(Moss_Walker)", spy!.Calls), Wait);
        Assert.Equal(["Moss_Walker"], Handles(cut, "ul.list"));
        Assert.Empty(cut.FindAll(".notice"));
    }

    [Fact]
    public void ASecondClickOnRemoveNeitherAsksAgainNorOpensTheListOverTheQuestion()
    {
        Friends();
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.SetupVoid("showPopover", "friends").SetVoidResult();
        var cut = Render<FriendsDropdown>();

        cut.Find("button.remove").Click();
        var first = Modal.Parameters!.Values.OfType<TaskCompletionSource<bool>>().Single();
        cut.Find("button.remove").Click();

        Assert.False(first.Task.IsCompleted);
        Assert.Same(first, Modal.Parameters!.Values.OfType<TaskCompletionSource<bool>>().Single());
        shell.VerifyNotInvoke("showPopover");
        Assert.All(cut.FindAll("button.remove"), b => Assert.True(b.HasAttribute("disabled")));  // another friend's Remove would do nothing now

        // once answered, the next Remove asks again
        first.SetResult(false);
        cut.WaitForAssertion(() => shell.VerifyInvoke("showPopover"), Wait);
        cut.WaitForAssertion(() => Assert.All(cut.FindAll("button.remove"), b => Assert.False(b.HasAttribute("disabled"))), Wait);
        cut.Find("button.remove").Click();
        Assert.NotSame(first, Modal.Parameters!.Values.OfType<TaskCompletionSource<bool>>().Single());
    }

    [Theory]
    [InlineData(".answer .btn-primary", nameof(IFriendsService.AcceptAsync))]
    [InlineData(".answer .btn-inverse", nameof(IFriendsService.DeclineAsync))]
    public void ARefusedAnswerKeepsTheRequestAndSaysSo(string button, string call)
    {
        Friends("friends:requests");
        spy!.Replace[call] = _ => Task.FromResult(Result.Fail("Store.Oops"));
        var changed = 0;
        var cut = Render<FriendsDropdown>(p => p.Add(c => c.Changed, () => changed++));

        cut.Find(button).Click();

        cut.WaitForAssertion(() => Assert.Equal(T("Store.Oops"), cut.Find("[role=alert]").TextContent), Wait);
        Assert.Equal(["Quiet_Buck", "Grey_Falcon", "North_Oak"], Handles(cut, ".requests ul"));
        Assert.Equal(T("Friends.Title", 3), cut.Find(".top .title").TextContent);
        Assert.Equal(0, changed);
    }

    [Fact]
    public void EveryFriendListIsNamedByItsHeading()
    {
        Friends();
        var cut = Render<FriendsDropdown>();

        Assert.Equal([T("Friends.Online", 1), T("Friends.Offline", 2)],
            cut.FindAll("ul.list").Select(l => cut.Find($"#{l.GetAttribute("aria-labelledby")}").TextContent.Trim()));
    }

    [Fact]
    public void EveryRequestShowsAtOnceAndAnsweringMovesToTheNextThenTheField()
    {
        Friends("friends:requests");
        var changed = 0;
        var cut = Render<FriendsDropdown>(p => p.Add(c => c.Changed, () => changed++));
        Assert.Equal(T("Friends.Requests", 3), cut.Find(".requests .title").TextContent);
        Assert.Equal(["Quiet_Buck", "Grey_Falcon", "North_Oak"], Handles(cut, ".requests ul"));
        var (second, third, field) = (Ref(cut, ".requests li:nth-child(2) .btn-primary"), Ref(cut, ".requests li:nth-child(3) .btn-inverse"), Ref(cut, "input.field"));

        cut.Find(".answer .btn-primary").Click();
        cut.WaitForAssertion(() => Assert.Equal(1, changed), Wait);
        Assert.Contains("AcceptAsync(Quiet_Buck)", spy!.Calls);
        Assert.Equal(T("Friends.Title", 4), cut.Find(".top .title").TextContent);
        Assert.Contains("Quiet_Buck", Handles(cut, "ul.list"));
        FocusIsOn(cut, second);

        cut.Find(".answer .btn-inverse").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, changed), Wait);
        Assert.Contains("DeclineAsync(Grey_Falcon)", spy.Calls);
        Assert.DoesNotContain("Grey_Falcon", Handles(cut, "ul.list"));
        FocusIsOn(cut, third);  // the next Decline, never its Accept

        cut.Find(".answer .btn-inverse").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".requests")), Wait);
        FocusIsOn(cut, field);
    }

    [Fact]
    public void TypingFiltersMyFriendsAtOnceAndSearchesOthersFromThreeCharacters()
    {
        Friends();
        var cut = Render<FriendsDropdown>();

        Input(cut, "input.field", "an");
        Assert.Equal([T("Friends.Yours", 1)], Groups(cut));
        Assert.Equal(["Ranger_Test"], Handles(cut, "ul.list"));
        Assert.Equal(T("Prof.Online"), cut.Find("ul.list .online").GetAttribute("aria-label"));

        Input(cut, "input.field", "Hun");
        Input(cut, "input.field", "Hunt");
        cut.WaitForAssertion(() => Assert.Equal([T("Friends.Yours", 1), T("Friends.Others", 2)], Groups(cut)), Wait);
        Assert.Equal(["SearchAsync(Hunt)"], spy!.Calls.Where(c => c.StartsWith("SearchAsync")));
        Assert.Equal(["Hunter02"], Handles(cut, "ul.list"));
        Assert.Equal(["Hunter03", "Hunter04"], Handles(cut, "ul.others"));  // no friend and never oneself
        Assert.Equal(T("Friends.Results", 3), cut.Find("[role=status]").TextContent.Trim());

        Input(cut, "input.field", "");
        Assert.Equal([T("Friends.Online", 1), T("Friends.Offline", 2)], Groups(cut));
    }

    [Fact]
    public void SendingARequestMarksThatPlayerAsSent()
    {
        Friends();
        var cut = Render<FriendsDropdown>();
        Input(cut, "input.field", "Pine");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("ul.others > li")), Wait);

        Click(cut, "ul.others .btn-primary");

        Assert.Contains("SendRequestAsync(Pine_Walker)", spy!.Calls);
        var sent = cut.Find("ul.others button");
        Assert.True(sent.HasAttribute("disabled"));
        Assert.Equal(T("Friends.RequestSent"), sent.TextContent);
    }

    [Fact]
    public void ARefusedRequestStaysUnsentAndSaysSo()
    {
        Friends();
        spy!.Replace[nameof(IFriendsService.SendRequestAsync)] = _ => Task.FromResult(Result.Fail("Store.Oops"));
        var cut = Render<FriendsDropdown>();
        Input(cut, "input.field", "Pine");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("ul.others > li")), Wait);

        Click(cut, "ul.others .btn-primary");

        cut.WaitForAssertion(() => Assert.Equal(T("Store.Oops"), cut.Find("[role=alert]").TextContent), Wait);
        Assert.False(cut.Find("ul.others button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AnEarlierRequestReadsAsPendingInTheResults()
    {
        var old = new MockFriendsService();
        await old.SendRequestAsync("River_Test");
        Services.AddSingleton<IFriendsService>(old);
        var cut = Render<FriendsDropdown>();
        Input(cut, "input.field", "River");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("ul.others > li")), Wait);
        Assert.Equal(T("Prof.RequestPending"), cut.Find("ul.others button").TextContent);
    }

    [Fact]
    public void ASearchWithNoHunterAndOneTheServerRefusesEachSayWhy()
    {
        Friends();
        var cut = Render<FriendsDropdown>();
        Input(cut, "input.field", "zzzz");
        cut.WaitForAssertion(() => Assert.Equal(T("Friends.NoHunters"), cut.Find(".notice").TextContent), Wait);

        spy!.Replace[nameof(IFriendsService.SearchAsync)] = _ => Task.FromResult<IReadOnlyList<Friend>?>(null);
        Input(cut, "input.field", "abcd");
        cut.WaitForAssertion(() => Assert.Equal(T("Friends.SearchLimit"), cut.Find(".notice").TextContent), Wait);
        Assert.Empty(cut.FindAll("ul.others"));
    }

    [Fact]
    public void SendMessageClosesTheListThroughThePage()
    {
        Friends();
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.SetupVoid("hidePopover", "friends").SetVoidResult();
        var cut = Render<FriendsDropdown>();

        cut.Find("a.message").Click();

        cut.WaitForAssertion(() => shell.VerifyInvoke("hidePopover"));
    }
}
