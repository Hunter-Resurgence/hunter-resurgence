using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

/// <summary>What the interfaces of the launcher bridge and of the session answer by default (a bridge that gives only the required members), and what the website's mock bridge does and says.</summary>
public class LauncherBridgeContractTests
{
    sealed class Lines : ILogger<MockLauncherBridge>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public void ABridgeThatGivesOnlyTheRequiredMembersJoinsNoLodgesHasSteamAndMovesNoFiles()
    {
        ILauncherBridge bridge = new BareBridge();

        Assert.False(bridge.JoinsLodges);
        Assert.False(bridge.HasContentFolder);
        Assert.False(bridge.AcceptsPayload);
        Assert.True(bridge.SteamInstalled);
        Assert.Null(bridge.ClosingGame);
        Assert.Null(bridge.ContentDownload);
        Assert.Equal(new FileMove(false, "Mods.Failed"), bridge.MoveModFiles());
        Assert.Equal(new FileMove(false, "Mods.Failed"), bridge.RestoreModFiles());
        Assert.Null(bridge.MovedFiles);
        Assert.Null(bridge.ModsAtPlay());
        Assert.Null(bridge.IgnoredMods);
    }

    [Fact]
    public void ADefaultBridgeKeepsNoAnswersToTheExtraFilesDialog()
    {
        ILauncherBridge bridge = new BareBridge();

        bridge.ModsAnswered(moved: false, dontAsk: true);
        bridge.ModsClosed();
        bridge.AskModsAgain();
        bridge.DetectGame();

        Assert.Null(bridge.IgnoredMods);
        Assert.Null(bridge.ModsAtPlay());
    }

    [Fact]
    public async Task TheMockSessionOffersNoPageLoadAndSignsInAtOnce()
    {
        ISessionService session = new MockSessionService();

        Assert.Null(session.SignInUrl("/profile"));
        Assert.True((await session.SignInWithBrowserAsync()).Ok);
        session.CancelBrowserSignIn();
        Assert.NotNull(await session.CurrentAsync());
    }

    [Theory]
    [InlineData("check:newer", "warn", "Check.Version.Newer")]
    [InlineData("check:updating", "block", "Check.Version.Updating")]
    [InlineData("check:old", "block", "Check.Version.Old")]
    [InlineData(null, "ok", "Check.Ok")]
    public async Task TheVersionCheckOfTheWebsitesBridgeIsTheOneTheHookAsksFor(string? mock, string level, string text)
    {
        var checks = await new MockLauncherBridge(new Lines(), mock).CheckInstallAsync();

        var version = checks.Single(c => c.Id == "version");
        Assert.Equal((level, text), (version.Level, version.Text));
    }

    [Fact]
    public async Task TheDisplayFixClearsTheDisplayProblemAndSucceeds()
    {
        var bridge = new MockLauncherBridge(new Lines(), "check:display");
        Assert.Equal("warn", (await bridge.CheckInstallAsync()).Single(c => c.Id == "display").Level);

        Assert.True(bridge.FixDisplay().Ok);

        Assert.Equal("ok", (await bridge.CheckInstallAsync()).Single(c => c.Id == "display").Level);
    }

    [Fact]
    public async Task TheWebsitesBridgeOpensAndShowsWhatItIsAskedAndSaysSoInItsLog()
    {
        var log = new Lines();
        var bridge = new MockLauncherBridge(log);

        Assert.True(bridge.OpenFolder("screenshots").Ok);
        Assert.True(bridge.ShowFile("report.zip").Ok);
        Assert.True(bridge.ClearCache("game").Ok);
        bridge.ToggleDevTools();
        bridge.RestartLauncher();
        var report = await bridge.BuildReportAsync("manual");
        Assert.NotNull((await bridge.SendReportAsync(report)).Reference);

        Assert.Equal(["open folder screenshots", "show file report.zip", "clear game cache", "toggle dev tools", "restart launcher", "send report manual"], log.Messages);
        Assert.Equal("manual", report.Trigger);
        Assert.EndsWith("problem-report.zip", bridge.SaveReport(report));
    }
}
