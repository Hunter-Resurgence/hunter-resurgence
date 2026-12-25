using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class MessagesPageTests : UiPageContext
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    ServiceSpy<IMessagesService>? spy;

    void Messages(string? mock = null) => Services.AddSingleton(ServiceSpy<IMessagesService>.Wrap(new MockMessagesService(mock), out spy));

    [Fact]
    public void ThePageListsTheConversationsAndOpensTheNewestThread()
    {
        Messages();
        var cut = Render<Messages>();

        Assert.Equal(T("Msg.Title").ToUpperInvariant(), cut.Find("h2.page-title").TextContent);
        var items = cut.FindAll("aside li");
        Assert.Equal(["Moss_Walker", "Ranger_Test"], items.Select(i => i.QuerySelector(".who")!.TextContent));
        Assert.Contains("on", items[0].ClassList);
        Assert.Equal("/messages/Ranger_Test", items[1].QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal("Moss_Walker", cut.Find("section h4").TextContent);
        var thread = cut.FindAll(".thread > div");
        Assert.Equal(["you", "me", "you"], thread.Select(m => m.ClassList.Single()));
        Assert.Equal("Most recent message.", thread[0].QuerySelector(".msg p")!.TextContent);
        Assert.Equal("/profile/Hunter01", thread[1].QuerySelector("a.h")!.GetAttribute("href"));
        Assert.Equal("/profile/Moss_Walker", thread[0].QuerySelector("a.h")!.GetAttribute("href"));
        Assert.Empty(cut.FindAll("p.empty"));
        Assert.Empty(cut.FindAll(".dot"));
    }

    [Fact]
    public void AHandleInTheAddressPicksItsConversation()
    {
        Messages();
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "ranger_test"));
        Assert.Equal("Ranger_Test", cut.Find("section h4").TextContent);
        Assert.Contains("on", cut.FindAll("aside li")[1].ClassList);
    }

    [Fact]
    public void OpeningAnUnreadConversationReadsItAndTakesAwayItsDot()
    {
        Messages("messages:unread");
        var cut = Render<Messages>();

        Assert.Contains("MarkReadAsync(Moss_Walker)", spy!.Calls);
        Assert.Empty(cut.FindAll(".dot"));
    }

    [Fact]
    public void AnUnreadConversationThatIsNotOpenKeepsItsDot()
    {
        Messages("messages:unread");
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Ranger_Test"));
        Assert.Single(cut.FindAll("aside li .dot"));
        Assert.DoesNotContain(spy!.Calls, c => c.StartsWith("MarkReadAsync"));
    }

    [Fact]
    public void AMessageIsSentToTheOpenConversationAndShowsAtTheTopOfTheThread()
    {
        Messages();
        var cut = Render<Messages>();
        Assert.True(cut.Find("#sendMessage").HasAttribute("disabled"));

        cut.Find("#message").Input("  See you at dawn  ");
        Assert.False(cut.Find("#sendMessage").HasAttribute("disabled"));
        Assert.Equal("19 / 1024", cut.Find(".count").TextContent);
        cut.Find("#sendMessage").Click();

        Assert.Contains("SendAsync(Moss_Walker, See you at dawn)", spy!.Calls);
        var first = cut.FindAll(".thread > div")[0];
        Assert.Contains("me", first.ClassList);
        Assert.Equal("See you at dawn", first.QuerySelector(".msg p")!.TextContent);
        Assert.Equal("0 / 1024", cut.Find(".count").TextContent);
        Assert.True(cut.Find("#sendMessage").HasAttribute("disabled")); // empty again, and a second send waits a second
        Assert.Contains("See you at dawn", cut.Find("aside li .last").TextContent);
    }

    [Fact]
    public void ATextOfMoreThan1024CharactersCannotBeSent()
    {
        Messages();
        var cut = Render<Messages>();
        cut.Find("#message").Input(new string('x', 1025));
        Assert.True(cut.Find("#sendMessage").HasAttribute("disabled"));
        cut.Find("#message").Input(new string('x', 1024));
        Assert.False(cut.Find("#sendMessage").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData("nobody_here", "Msg.NoUser")]
    [InlineData("Hunter01", "Msg.Self")]
    [InlineData("error_case", "Msg.Failed")]
    [InlineData("stranger_case", "Msg.NotFriend")]
    [InlineData("slow_case", "Msg.Rate")]
    public void ARefusedMessageOpensAnAlertAndKeepsTheText(string to, string key)
    {
        Messages();
        Nav.NavigateTo("/new-message");
        var cut = Render<Messages>();
        Assert.Equal(T("Msg.New"), cut.Find("section h3").TextContent);
        Assert.Empty(cut.FindAll(".thread"));

        cut.Find("#message-recipient").Input(to);
        cut.Find("#message").Input("Hello");
        cut.Find("#sendMessage").Click();

        Assert.Equal(T(key), AlertText);
        Assert.Equal("Hello", cut.Find("#message").GetAttribute("value") ?? cut.Find("#message").TextContent);
    }

    [Fact]
    public void AMessageToANewHunterMakesAConversationAndTheNewMessagePageStays()
    {
        Messages();
        Nav.NavigateTo("/new-message");
        var cut = Render<Messages>();
        Assert.Equal(["Ranger_Test", "Moss_Walker", "Hunter02"], cut.FindAll("#friends option").Select(o => o.GetAttribute("value")!));
        Assert.True(cut.Find("#sendMessage").HasAttribute("disabled")); // no recipient yet

        cut.Find("#message-recipient").Input("Hunter02");
        cut.Find("#message").Input("Hello");
        cut.Find("#sendMessage").Click();

        Assert.Contains("SendAsync(Hunter02, Hello)", spy!.Calls);
        Assert.Contains("Hunter02", cut.Find("aside").TextContent);
        Assert.EndsWith("/new-message", Nav.Uri); // new conversation: the page stays
    }

    [Fact]
    public void AMessageToAKnownHunterFromTheNewMessagePageOpensTheConversation()
    {
        Messages();
        Nav.NavigateTo("/new-message/Ranger_Test");
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Ranger_Test"));
        Assert.Equal("Ranger_Test", cut.Find("#message-recipient").GetAttribute("value"));
        cut.Find("#message").Input("Hi again");
        cut.Find("#sendMessage").Click();
        Assert.EndsWith("/messages/Ranger_Test", Nav.Uri);
    }

    [Fact]
    public void OnTheLiveSiteTheComposerAndTheNewMessageButtonAreThere()
    {
        Messages();
        Services.GetRequiredService<HostMode>().Live = true;
        var cut = Render<Messages>();
        Assert.NotEmpty(cut.FindAll("#message, #sendMessage, a.new"));
        Assert.Empty(cut.FindAll("#receive-private-messages"));  // friends only is the rule, not a setting
        Assert.NotEmpty(cut.FindAll(".thread > div"));
    }

    [Fact]
    public void TheNoticeConversationCannotBeAnsweredAndDrawsTheNoticeSenderAsNoPlayer()
    {
        Messages("messages:notice");
        var cut = Render<Messages>();

        Assert.Equal(["Doc", "Moss_Walker", "Ranger_Test"], cut.FindAll("aside .who").Select(e => e.TextContent));
        Assert.Equal(T("Msg.NoReply"), cut.Find("section .note").TextContent.Trim());
        Assert.Empty(cut.FindAll("#message, #sendMessage, #block"));  // no composer, nothing to block: the sender is no player
        Assert.NotEmpty(cut.FindAll("a.new"));
        // the notices come from the server: its picture is the website's stock copy, its name is no profile link, in the header or above a message
        Assert.EndsWith("/images/avatars/256/10000000.png", cut.Find("aside li img").GetAttribute("src"));
        Assert.Equal("Doc", cut.Find("section h4").TextContent);
        Assert.Empty(cut.FindAll("section h4 a, .thread a.h"));
        Assert.Equal(["Doc", "Doc", "Doc"], cut.FindAll(".thread .h").Select(e => e.TextContent));
    }

    [Fact]
    public void APlayerNamedLikeTheNoticeSenderIsAnotherConversationThanTheNotices()
    {
        Messages();
        spy!.Replace[nameof(IMessagesService.ConversationsAsync)] = _ => Task.FromResult<IReadOnlyList<Conversation>>(
            [new("Doc", "A notice", new DateTime(2026, 1, 4), false, Avatars.Default, Profile: false, Key: "@notice"), new("Doc", "A player", new DateTime(2026, 1, 3), false)]);
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Doc"));

        Assert.Equal(["/messages/@notice", "/messages/Doc"], cut.FindAll("aside li a").Select(a => a.GetAttribute("href")!));
        Assert.Contains("ThreadAsync(Doc)", spy.Calls);  // the player's, not the notices'
        Assert.DoesNotContain("ThreadAsync(@notice)", spy.Calls);
        Assert.Equal("/profile/Doc", cut.Find("section h4 a").GetAttribute("href"));
        Assert.Single(cut.FindAll("aside li.on"));
        Assert.NotEmpty(cut.FindAll("#sendMessage"));
    }

    [Fact]
    public void APartnerWithoutAProfileIsNoLinkInTheHeaderOrAboveAMessage()
    {
        Messages();
        spy!.Replace[nameof(IMessagesService.ConversationsAsync)] = _ => Task.FromResult<IReadOnlyList<Conversation>>([new("Gone_Hunter", "Hello", new DateTime(2026, 1, 3), false, Avatars.Default, Profile: false)]);
        var cut = Render<Messages>();
        Assert.Equal("Gone_Hunter", cut.Find("section h4").TextContent);
        Assert.Empty(cut.FindAll("section h4 a"));
        Assert.Equal(["Gone_Hunter", "Hunter01", "Gone_Hunter"], cut.FindAll(".thread .h").Select(e => e.TextContent));
        Assert.Equal(["SPAN", "A", "SPAN"], cut.FindAll(".thread .h").Select(e => e.TagName));  // the player's own name stays a link
    }

    [Fact]
    public void AnUnreadRowSaysSoToAScreenReader()
    {
        Messages("messages:unread");
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Ranger_Test"));
        Assert.Equal(T("Msg.Unread"), cut.Find("aside li .vh").TextContent);
    }

    [Fact]
    public void WithNoMessageTheInboxSaysSo()
    {
        Messages("messages:notice-empty");
        var cut = Render<Messages>();
        Assert.Equal(T("Msg.Empty"), cut.Find("section p.empty").TextContent);
        Assert.Empty(cut.FindAll("aside li"));
    }

    [Fact]
    public void APlayersNameIsAProfileLinkInTheHeader()
    {
        Messages();
        var cut = Render<Messages>();
        Assert.Equal("/profile/Moss_Walker", cut.Find("section h4 a").GetAttribute("href"));
    }

    [Fact]
    public void ARowSaysHowLongAgoAndTheExactTimeOnHover()
    {
        Messages("messages:notice");
        var when = Render<Messages>().Find("aside li time");
        Assert.Equal(T("Fmt.AgoHours", 5), when.TextContent);
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d UTC", when.GetAttribute("title"));
    }

    [Fact]
    public void ABlockIsMadeAndLiftedFromTheHeaderAndTheNoteSaysSo()
    {
        Messages();
        var cut = Render<Messages>();
        Assert.Equal(T("Msg.Block"), cut.Find("#block").TextContent);
        Assert.Empty(cut.FindAll("section .note"));

        cut.Find("#block").Click();

        Assert.Contains("BlockAsync(Moss_Walker, True)", spy!.Calls);
        Assert.Equal(T("Msg.Unblock"), cut.Find("#block").TextContent);
        Assert.Equal(T("Msg.Blocked"), cut.Find("section .note").TextContent.Trim());
        Assert.NotEmpty(cut.FindAll("#message, #sendMessage"));  // a block refuses what the partner sends, not what the player does

        cut.Find("#block").Click();

        Assert.Contains("BlockAsync(Moss_Walker, False)", spy.Calls);
        Assert.Equal(T("Msg.Block"), cut.Find("#block").TextContent);
        Assert.Empty(cut.FindAll("section .note"));
    }

    [Fact]
    public void AConversationBlockedBeforeShowsItsNoteAndAnUnblockButton()
    {
        Messages("messages:blocked");
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Ranger_Test"));
        Assert.Equal(T("Msg.Unblock"), cut.Find("#block").TextContent);
        Assert.Equal(T("Msg.Blocked"), cut.Find("section .note").TextContent.Trim());
    }

    [Theory]
    [InlineData(null, "ReportAsync(1, )")]
    [InlineData("abuse", "ReportAsync(1, abuse)")]
    public void OnlyAMessageTheOtherPlayerSentCanBeReportedOnceConfirmedAndTheAnswerIsAnAlert(string? reason, string call)
    {
        Messages();
        var host = Render<ModalHost>();
        var cut = Render<Messages>();
        Assert.Equal(2, cut.FindAll(".thread button.report").Count);  // the partner's two messages, not the player's own
        Assert.All(cut.FindAll(".thread .me"), m => Assert.Empty(m.QuerySelectorAll("button.report")));

        cut.FindAll(".thread button.report")[0].Click();

        host.WaitForAssertion(() => Assert.Equal(cut.FindAll(".thread .you p")[0].TextContent, host.Find("blockquote").TextContent));
        Assert.DoesNotContain(spy!.Calls, c => c.StartsWith("ReportAsync", StringComparison.Ordinal));
        if (reason is not null) host.Find("#report-reason").Change(reason);
        host.Find("#report-confirm").Click();

        Assert.Equal(call, Assert.Single(spy.Calls, c => c.StartsWith("ReportAsync", StringComparison.Ordinal)));
        Assert.Equal(T("Msg.Reported"), AlertText);
    }

    [Fact]
    public void ASecondQuickConfirmSendsNothingMore()
    {
        var sent = 0;
        var dialog = Render<ReportMessageDialog>(p => p.Add(d => d.Text, "rude words").Add(d => d.Send, (string? _) => sent++));

        dialog.Find("#report-confirm").Click();
        dialog.Find("#report-confirm").Click();  // the second click of a double click, before the closed dialog is gone

        Assert.Equal(1, sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelOrEscapeClosesTheReportDialogAndSendsNothing(bool escape)
    {
        Messages();
        var host = Render<ModalHost>();
        var cut = Render<Messages>();
        cut.FindAll(".thread button.report")[0].Click();
        host.WaitForAssertion(() => Assert.NotEmpty(host.FindAll("#report-cancel")));

        if (escape) host.Find("#report-reason").KeyDown("Escape");
        else host.Find("#report-cancel").Click();

        Assert.Null(Modal.Type);
        Assert.DoesNotContain(spy!.Calls, c => c.StartsWith("ReportAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void TheOldThreadIsNotShownUnderTheNewNameWhileTheNewOneLoads()
    {
        Messages();
        var gate = new TaskCompletionSource();
        var cut = Render<Messages>();
        spy!.Replace[nameof(IMessagesService.ThreadAsync)] = _ => Task.Run<IReadOnlyList<Message>>(async () => { await gate.Task; return []; });

        cut.Render(p => p.Add(m => m.Handle, "Ranger_Test"));

        cut.WaitForAssertion(() => Assert.Equal("Ranger_Test", cut.Find("section h4").TextContent), Wait);
        Assert.Empty(cut.FindAll(".thread > div"));
        gate.SetResult();
    }

    /// <summary>Each thread read waits for its own gate and answers one message naming the conversation it was asked for.</summary>
    Dictionary<string, TaskCompletionSource> SlowThreads()
    {
        Dictionary<string, TaskCompletionSource> gates = [];
        spy!.Replace[nameof(IMessagesService.ThreadAsync)] = a =>
        {
            var handle = (string)a[0]!;
            var gate = gates[handle] = new TaskCompletionSource();
            return Task.Run<IReadOnlyList<Message>>(async () => { await gate.Task; return [new(false, "thread of " + handle, TimeSpan.Zero)]; });
        };
        return gates;
    }

    /// <summary>Lets a read answer and waits until the page has drawn what it did with it.</summary>
    static void Answer(IRenderedComponent<Messages> cut, TaskCompletionSource gate)
    {
        var renders = cut.RenderCount;
        gate.SetResult();
        cut.WaitForState(() => cut.RenderCount > renders, Wait);
    }

    // #1602: the parameters set again for the open conversation (a parent's render; the shell's zone cascade did it at every render, during a switch first) read nothing: one read per switch
    [Fact]
    public void ASwitchReadsOnlyTheNewThreadWhenTheOpenConversationIsSetAgain()
    {
        Messages();
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Moss_Walker"));
        var gates = SlowThreads();
        var reads = spy!.Calls.Count(c => c.StartsWith("ThreadAsync(", StringComparison.Ordinal));

        cut.Render(p => p.Add(m => m.Handle, "Moss_Walker"));
        cut.Render(p => p.Add(m => m.Handle, "Ranger_Test"));
        Answer(cut, gates["Ranger_Test"]);

        Assert.Equal(["ThreadAsync(Ranger_Test)"], spy.Calls.Where(c => c.StartsWith("ThreadAsync(", StringComparison.Ordinal)).Skip(reads));
        Assert.Equal(["thread of Ranger_Test"], cut.FindAll(".thread .msg p").Select(p => p.TextContent));
        Assert.Equal("Ranger_Test", cut.Find("section h4").TextContent);
    }

    [Fact]
    public void AnAnswerForAConversationNoLongerOpenIsNotShown()
    {
        Messages();
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Moss_Walker"));
        var gates = SlowThreads();

        cut.Render(p => p.Add(m => m.Handle, "Ranger_Test"));
        var ranger = gates["Ranger_Test"];
        cut.Render(p => p.Add(m => m.Handle, "Moss_Walker"));
        Answer(cut, gates["Moss_Walker"]);
        Assert.Equal("thread of Moss_Walker", cut.Find(".thread .msg p").TextContent);
        Answer(cut, ranger);

        Assert.Equal(["thread of Moss_Walker"], cut.FindAll(".thread .msg p").Select(p => p.TextContent));
    }

    [Fact]
    public void ARefreshAnswerForThePreviousConversationThatComesLateIsDropped()
    {
        Messages();
        Services.GetRequiredService<HostMode>().Mock = "poll:fast";
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Moss_Walker"));
        var gates = SlowThreads();
        Assert.True(SpinWait.SpinUntil(() => gates.ContainsKey("Moss_Walker"), Wait));  // the refresh asks for the open thread (no render to wait for)
        var refresh = gates["Moss_Walker"];

        cut.Render(p => p.Add(m => m.Handle, "Ranger_Test"));
        Answer(cut, gates["Ranger_Test"]);
        Answer(cut, refresh);

        Assert.Equal(["thread of Ranger_Test"], cut.FindAll(".thread .msg p").Select(p => p.TextContent));
    }

    [Fact]
    public void TheCounterWarnsAbove1024()
    {
        Messages();
        var cut = Render<Messages>();
        cut.Find("#message").Input(new string('x', 1024));
        Assert.Empty(cut.FindAll(".count.over"));
        cut.Find("#message").Input(new string('x', 1025));
        Assert.Single(cut.FindAll(".count.over"));
    }

    [Fact]
    public void ALongTextAndALongWordStayInTheirBoxAndAreAllThere()
    {
        Messages("messages:many");
        Nav.NavigateTo("/messages/Moss_Walker");
        var cut = Render<Messages>(p => p.Add(m => m.Handle, "Moss_Walker"));
        var texts = cut.FindAll(".thread .msg p").Select(p => p.TextContent).ToList();
        Assert.Equal(1024, texts[0].Length);
        Assert.StartsWith("WWWW", texts[2]);
        Assert.Equal(31, cut.FindAll("aside li").Count);
    }

    [Fact]
    public void WithNoConversationThePageSaysSo()
    {
        Messages();
        spy!.Replace[nameof(IMessagesService.ConversationsAsync)] = _ => Task.FromResult<IReadOnlyList<Conversation>>([]);
        var cut = Render<Messages>();
        Assert.Equal(T("Msg.Empty"), cut.Find("p.empty").TextContent);
        Assert.Empty(cut.FindAll(".thread > div"));
    }

    [Fact]
    public void ThePageReadsTheConversationsAgainEveryPollInterval()
    {
        Messages();
        Services.GetRequiredService<HostMode>().Mock = "poll:fast";
        var cut = Render<Messages>();
        Assert.Equal(2, cut.FindAll("aside li").Count);
        spy!.Replace[nameof(IMessagesService.ConversationsAsync)] = _ => Task.FromResult<IReadOnlyList<Conversation>>(
            [new("Late_Sender", "Just arrived", DateTime.Now, true), new("Moss_Walker", "Hey", new DateTime(2026, 1, 3), false)]);

        cut.WaitForAssertion(() => Assert.Equal("Late_Sender", cut.Find("aside li .who").TextContent), Wait);

        Assert.Single(cut.FindAll("aside li .dot"));
        Assert.Equal("Moss_Walker", cut.Find("section h4").TextContent); // the open thread stays
    }
}
