using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

public sealed class AlertDialogTests : UiContext
{
    IRenderedComponent<AlertDialog> Dialog(TaskCompletionSource<bool> answer, int wait, TimeSpan? tick = null) =>
        Render<AlertDialog>(p => p.Add(d => d.Text, "sure?").Add(d => d.Answer, answer).Add(d => d.Wait, wait).Add(d => d.Tick, tick ?? TimeSpan.FromHours(1)));

    [Fact]
    public void YesStaysDisabledWithTheSecondsLeftAndAClickDoesNothingBeforeTheCountdownEnds()
    {
        var answer = new TaskCompletionSource<bool>();
        var cut = Dialog(answer, 15);

        var yes = cut.Find("button.btn-primary");
        Assert.True(yes.HasAttribute("disabled"));
        Assert.Contains("(15)", yes.TextContent);
        Assert.False(cut.Find("button.btn-inverse").HasAttribute("disabled"));
        yes.Click();
        Assert.False(answer.Task.IsCompleted);
    }

    [Fact]
    public void YesIsEnabledOnceTheCountdownHasEndedAndAnswersYes()
    {
        var answer = new TaskCompletionSource<bool>();
        var cut = Dialog(answer, 2, TimeSpan.FromMilliseconds(10));

        cut.WaitForAssertion(() => Assert.False(cut.Find("button.btn-primary").HasAttribute("disabled")));
        Assert.DoesNotContain("(", cut.Find("button.btn-primary").TextContent);
        cut.Find("button.btn-primary").Click();
        Assert.True(answer.Task.Result);
    }

    [Fact]
    public void NoAnswersNoWhileTheCountdownRuns()
    {
        var answer = new TaskCompletionSource<bool>();
        Dialog(answer, 15).Find("button.btn-inverse").Click();
        Assert.False(answer.Task.Result);
    }

    [Fact]
    public void WithoutAWaitYesIsEnabledAtOnce()
    {
        var cut = Dialog(new TaskCompletionSource<bool>(), 0);
        Assert.False(cut.Find("button.btn-primary").HasAttribute("disabled"));
    }

    // #2781: the first time the message and its two answers; with the clock off that comes first; from the second time what helps and the report
    [Theory]
    [InlineData(null, false)]
    [InlineData("clock:ahead", true)]
    public void TheStartAgainMessageSaysWhatItMust(string? mock, bool again)
    {
        Services.AddSingleton<Resurgence.Services.ILauncherBridge>(new Resurgence.Services.Mocks.MockLauncherBridge(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockLauncherBridge>.Instance, mock));
        var cut = Render<StartAgainDialog>(p => p.Add(d => d.Trouble, new Resurgence.Services.StartTrouble(again, () => Task.FromResult(Resurgence.Services.Result.Success))));

        var text = cut.Find("p").TextContent;
        Assert.Equal(mock is null, text.StartsWith("A part of the game's start did not run.", StringComparison.Ordinal));
        Assert.Contains("A part of the game's start did not run.", cut.Markup.Replace("&#39;", "'"));
        Assert.Equal(["Start again", "Play anyway"], cut.FindAll(".buttons button").Select(b => b.TextContent.Trim()));
        Assert.Equal(again, cut.FindAll("#start-part-report").Count == 1);
        Assert.Equal(again, cut.FindAll("#start-part-help").Count == 1);
    }

    // a question whose Yes takes something away (#2365): Enter must not remove, Escape must answer
    [Fact]
    public void ASafeQuestionStartsOnNoAndEscapeAnswersNo()
    {
        var answer = new TaskCompletionSource<bool>();
        var cut = Render<AlertDialog>(p => p.Add(d => d.Text, "sure?").Add(d => d.Answer, answer).Add(d => d.Safe, true));

        Assert.False(cut.Find("button.btn-primary").HasAttribute("autofocus"));
        Assert.True(cut.Find("button.btn-inverse").HasAttribute("autofocus"));
        Assert.True(cut.Find("button.btn-inverse").HasAttribute("data-ring"));  // keyboard users see where Enter goes
        cut.Find("[role=alertdialog]").KeyDown("Enter");  // Enter is the focused button's, not the dialog's
        Assert.False(answer.Task.IsCompleted);
        cut.Find("[role=alertdialog]").KeyDown("Escape");
        Assert.False(answer.Task.Result);
    }

    [Fact]
    public void EscapeLeavesAnOrdinaryQuestionOpen()
    {
        var answer = new TaskCompletionSource<bool>();
        Dialog(answer, 0).Find("[role=alertdialog]").KeyDown("Escape");
        Assert.False(answer.Task.IsCompleted);
    }

    // one slot: a dialog that replaces another is a new request with its own wait, not the old component with new parameters
    [Fact]
    public void AWarningThatReplacesAnOpenConfirmStartsDisabledWithItsOwnCountdown()
    {
        var modal = Services.GetRequiredService<ModalService>();
        var host = Render<ModalHost>();
        _ = modal.Confirm("plain");
        host.WaitForAssertion(() => Assert.False(host.Find("button.btn-primary").HasAttribute("disabled")));

        _ = modal.Confirm("warning", 15);

        host.WaitForAssertion(() => Assert.Contains("warning", host.Find(".alert-panel p").TextContent));
        Assert.True(host.Find("button.btn-primary").HasAttribute("disabled"));
        Assert.Contains("(15)", host.Find("button.btn-primary").TextContent);
    }

    [Fact]
    public void AnOrdinaryConfirmThatReplacesAWarningHasNoWait()
    {
        var modal = Services.GetRequiredService<ModalService>();
        var host = Render<ModalHost>();
        _ = modal.Confirm("warning", 15);
        host.WaitForAssertion(() => Assert.True(host.Find("button.btn-primary").HasAttribute("disabled")));

        _ = modal.Confirm("plain");

        host.WaitForAssertion(() => Assert.Contains("plain", host.Find(".alert-panel p").TextContent));
        Assert.False(host.Find("button.btn-primary").HasAttribute("disabled"));
        Assert.DoesNotContain("(", host.Find("button.btn-primary").TextContent);
    }
}
