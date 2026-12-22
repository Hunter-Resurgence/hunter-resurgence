using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

/// <summary>#2041: a start refused for an old launcher (<c>Launch.TooOld</c>) acts on the launcher's update: what the dialog shows and does for each state of the updater.</summary>
public sealed class LauncherUpdateNoticeTests : UiContext
{
    const string Link = "http://server.test/download";

    sealed class Updater(PatchStatus status, Task<UpdateCheck> check) : IPatchService
    {
        public volatile PatchStatus Status = status;
        public int Checks;
        public Task<PatchStatus> StatusAsync() => Task.FromResult(Status);
        public Task<UpdateCheck> CheckLauncherAsync() { Interlocked.Increment(ref Checks); return check; }
    }

    sealed class Restarts : ILogger<MockLauncherBridge>
    {
        public int Count;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception) == "restart launcher") Interlocked.Increment(ref Count);
        }
    }

    (Updater Updater, Restarts Restarts) Use(PatchStatus status, Task<UpdateCheck> check, string? mock = null)
    {
        var updater = new Updater(status, check);
        var restarts = new Restarts();
        Services.AddSingleton<IPatchService>(updater);
        Services.AddSingleton<ILauncherBridge>(new MockLauncherBridge(restarts, mock));
        return (updater, restarts);
    }

    IRenderedComponent<StartFailedDialog> Refused() => Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.TooOld").Add(a => a.Link, Link));

    static Task<UpdateCheck> Check(UpdateOutcome outcome, string? detail = null) => Task.FromResult(new UpdateCheck(outcome, detail));

    static readonly PatchStatus Downloading = new(PatchState.Downloading, DownloadKind.Launcher, .42, "0.76.0", 73_000_000);
    static readonly PatchStatus Downloaded = new(PatchState.Ready, Notice: LauncherNotice.LauncherReady);

    [Fact]
    public void WhileTheUpdateDownloadsTheDialogShowsItsPercentAndTurnsIntoRestartNowWhenItEnds()
    {
        var done = new TaskCompletionSource<UpdateCheck>();
        var (updater, restarts) = Use(Downloading, done.Task);
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal("Updating the launcher… 42%", cut.Find("#update-progress").TextContent));
        Assert.Empty(cut.FindAll("#update-restart"));
        Assert.Equal(Link, cut.Find("#failed-download").GetAttribute("href")); // the link stays
        Assert.Equal(1, updater.Checks);

        updater.Status = Downloaded;
        done.SetResult(new(UpdateOutcome.Ready));
        cut.WaitForAssertion(() => Assert.Equal("Restart now", cut.Find("#update-restart").TextContent));
        Assert.Empty(cut.FindAll("#update-progress"));
        cut.Find("#update-restart").Click();
        Assert.Equal(1, restarts.Count); // the bridge's RestartLauncher: the launcher applies the update there (ApplyAndRestart)
    }

    [Fact]
    public void AnUpdateThatIsDownloadedOffersRestartNowAtOnce()
    {
        var (_, restarts) = Use(Downloaded, Check(UpdateOutcome.Ready));
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal("Restart now", cut.Find("#update-restart").TextContent));
        Assert.Equal("The new launcher is downloaded.", cut.Find("#update-ready").TextContent);
        cut.Find("#update-restart").Click();
        Assert.Equal(1, restarts.Count);
    }

    [Fact]
    public void WithNothingPendingTheDialogChecksAtOnceAndSaysWhenNothingNewIsFound()
    {
        var (updater, _) = Use(PatchStatus.Idle, Check(UpdateOutcome.UpToDate));
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal("No newer launcher was found yet.", cut.Find("#update-none").TextContent));
        Assert.Equal(1, updater.Checks);
        Assert.Empty(cut.FindAll("#update-restart"));
        Assert.Equal(Link, cut.Find("#failed-download").GetAttribute("href"));
    }

    [Fact]
    public void AGameThatBlocksTheUpdateIsNamedAndCanBeClosed()
    {
        Use(PatchStatus.Idle, Check(UpdateOutcome.Blocked, "pid 14824 (main, parent 1204, running)"), mock: "check:running");
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal("A copy of the game is running (pid 14824 (main, parent 1204, running)), so the launcher cannot update. Close it, then press Start Game again.", cut.Find("#update-blocked").TextContent));
        Assert.Equal("Close the game", cut.Find("#update-close-game").TextContent);
        Assert.Equal(Link, cut.Find("#failed-download").GetAttribute("href"));
    }

    [Fact]
    public void AGameThatCouldNotBeNamedStillSaysThatAGameBlocks()
    {
        Use(PatchStatus.Idle, Check(UpdateOutcome.Blocked));
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal("A copy of the game is running, so the launcher cannot update. Close it, then press Start Game again.", cut.Find("#update-blocked").TextContent));
        Assert.Equal("Close the game", cut.Find("#update-close-game").TextContent);
    }

    [Fact]
    public void ADownloadThatFailedIsNotCalledACheckThatFailed()
    {
        Use(PatchStatus.Idle, Check(UpdateOutcome.DownloadFailed, "IOException: locked"));
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal("The launcher update could not be downloaded: IOException: locked", cut.Find("#update-failed").TextContent));
        Assert.Equal("Report a problem", cut.Find("#failed-report-link").TextContent);
    }

    [Fact]
    public void RestartNowWhenAGameStartedSinceSaysSoInsteadOfDoingNothing()
    {
        var (_, restarts) = Use(Downloaded, Check(UpdateOutcome.Ready), mock: "restart:held");
        var cut = Refused();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#update-restart")));
        Assert.Empty(cut.FindAll("#update-restart-held"));

        cut.Find("#update-restart").Click();

        Assert.Equal("A copy of the game is running, so the launcher cannot restart now. Close it, then press Restart now again.", cut.Find("#update-restart-held").TextContent);
        Assert.Equal(1, restarts.Count); // it asked; the launcher refused
        Assert.NotEmpty(cut.FindAll("#update-restart")); // and the button stays
    }

    [Fact]
    public void AFailedCheckShowsTheFailureInOneLineKeepsTheLinkAndOffersAProblemReport()
    {
        Use(PatchStatus.Idle, Check(UpdateOutcome.Failed, "HttpRequestException: 403 (rate limit exceeded)"));
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal("The launcher could not check for an update: HttpRequestException: 403 (rate limit exceeded)", cut.Find("#update-failed").TextContent));
        Assert.Equal(Link, cut.Find("#failed-download").GetAttribute("href"));
        Assert.Equal("Report a problem", cut.Find("#failed-report-link").TextContent);
        Assert.Empty(cut.FindAll("#update-restart"));
    }

    [Fact]
    public void ALauncherThatCannotUpdateItselfShowsOnlyTheLink()
    {
        Use(PatchStatus.Idle, Check(UpdateOutcome.NotInstalled));
        var cut = Refused();

        cut.WaitForAssertion(() => Assert.Equal(Link, cut.Find("#failed-download").GetAttribute("href")));
        Assert.Equal("", cut.Find("#update-notice").TextContent.Trim());
    }

    [Fact]
    public void OtherRefusalsDoNotCheckForAnUpdate()
    {
        var (updater, _) = Use(PatchStatus.Idle, Check(UpdateOutcome.Ready));
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.StartFailed"));

        Assert.Empty(cut.FindAll("#update-notice"));
        Assert.Equal(0, updater.Checks);
    }
}
