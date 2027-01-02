using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Tests.ServicesTests;
using Resurgence.Ui;
using Resurgence.Ui.Components;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

/// <summary>"Install with Steam" where the game is not found, and the server's licence result next to it (docs/launcher.md#install-with-steam).</summary>
public sealed class SteamInstallTests : UiContext
{
    sealed class Opened : ILogger<MockLauncherBridge>
    {
        public List<string> Urls { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception) is { } line && line.StartsWith("open ")) Urls.Add(line[5..]);
        }
    }

    Opened Use(string state)
    {
        var log = new Opened();
        Services.AddSingleton<ILauncherBridge>(new MockLauncherBridge(log, state));
        Services.AddSingleton<ISessionService>(new MockSessionService(() => state));
        return log;
    }

    [Fact]
    public void TheButtonOpensSteamsInstallDialogForTheGamesAppId()
    {
        var log = Use("licence:unknown");
        var cut = Render<GameFolderModal>();

        Assert.Equal("Install with Steam", cut.Find("#steam-install").TextContent);
        cut.Find("#steam-install").Click();

        Assert.Equal(["steam://install/{steam_app_id}"], log.Urls);  // the launcher puts its steam_app_id in place of the placeholder
    }

    [Fact]
    public void WithoutSteamTheButtonSaysSoAndOpensSteamsDownloadPage()
    {
        var log = Use("licence:nosteam");
        var cut = Render<GameFolderModal>();

        Assert.Equal("Steam is not installed: get Steam", cut.Find("#steam-install").TextContent);
        cut.Find("#steam-install").Click();

        Assert.Equal(["https://store.steampowered.com/about/"], log.Urls);
    }

    [Theory]
    [InlineData("licence:owned", "Your Steam account has the game: install it with Steam.", false)]
    [InlineData("licence:not_owned", "You need the game in your Steam account. If you don't have it there yet, Steam can no longer give it to you. What can I do?", true)]
    [InlineData("licence:unknown", "The launcher can't tell whether your Steam account has the game. If it does, install it with Steam.", false)]
    public void EachCaseIsSaidNextToTheButton(string state, string text, bool faq)
    {
        Use(state);
        var cut = Render<GameFolderModal>();

        cut.WaitForAssertion(() => Assert.Equal(text, cut.Find("#steam-licence").TextContent));
        Assert.Equal(faq ? "/help#steam-licence" : null, cut.FindAll("#steam-faq").SingleOrDefault()?.GetAttribute("href"));
        Assert.Equal(!faq, cut.FindAll("#steam-install").Count == 1);  // an account without the game gets no button that contradicts the sentence
    }

    [Theory]
    [InlineData("licence:owned", "The game was not found.")]
    [InlineData("licence:not_owned", "The game was not found.")]
    [InlineData("licence:downloading", "The game was not found.")]
    [InlineData("licence:unknown", "The game was not found. Check its folder in the settings.")]
    public void TheFailedStartPointsToTheFolderOnlyWhenTheCaseIsNotKnown(string state, string heading)
    {
        Use(state);
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.NoGame"));

        cut.WaitForAssertion(() => Assert.Equal(heading, cut.Find(".alert-panel > p").TextContent));
    }

    [Fact]
    public void ADownloadOffersSteamsDownloadsInsteadOfInstalling()
    {
        var log = Use("licence:downloading");
        var cut = Render<GameFolderModal>();

        Assert.Equal("Steam is still downloading the game.", cut.Find("#steam-licence").TextContent);
        Assert.Empty(cut.FindAll("#steam-install"));
        cut.Find("#steam-downloads").Click();
        Assert.Equal(["steam://open/downloads"], log.Urls);
    }

    // "doesn't have it" needs the PC's files and the server to agree; the files' "has it" wins, the server's only where the files cannot tell
    [Theory]
    [InlineData(SteamGameState.NotOwned, "not_owned", "NotOwned")]
    [InlineData(SteamGameState.NotOwned, "unknown", "Unknown")]
    [InlineData(SteamGameState.NotOwned, null, "Unknown")]
    [InlineData(SteamGameState.NotOwned, "owned", "Unknown")]
    [InlineData(SteamGameState.Owned, "not_owned", "Owned")]
    [InlineData(SteamGameState.Unknown, "not_owned", "Unknown")]
    [InlineData(SteamGameState.Unknown, "owned", "Owned")]
    [InlineData(SteamGameState.Downloading, "not_owned", "Downloading")]
    public void ThePcsFilesAndTheServerTogetherDecide(SteamGameState files, string? server, string text)
    {
        Services.AddSingleton<ILauncherBridge>(new BareBridge { Steam = files });
        Services.AddSingleton<ISessionService>(new MockSessionService(() => server is null ? null : "licence:" + server));
        var cut = Render<SteamInstall>();

        var expected = Services.GetRequiredService<IStringLocalizer<Strings>>()["SteamInstall." + text].Value;
        cut.WaitForAssertion(() => Assert.StartsWith(expected, cut.Find("#steam-licence").TextContent));
        Assert.Equal(text == "NotOwned", cut.FindAll("#steam-faq").Count == 1);
    }

    [Fact]
    public async Task ItChangesByItselfWhenTheDownloadEnds()
    {
        var bridge = new BareBridge { Steam = SteamGameState.Downloading };
        Services.AddSingleton<ILauncherBridge>(bridge);
        Services.AddSingleton<ISessionService>(new MockSessionService(() => null));
        var found = new TaskCompletionSource();
        var cut = Render<SteamInstall>(p => p.AddCascadingValue("SteamLookEvery", Soon).Add(x => x.OnCheckAgain, found.SetResult));
        cut.Find("#steam-downloads");

        // the program is there, Steam still busy: not yet
        bridge.GameInstall = new(@"C:\Steam\game", "steam-library", []);
        await Task.Delay(100, Xunit.TestContext.Current.CancellationToken);
        Assert.False(found.Task.IsCompleted);

        bridge.Steam = SteamGameState.Unknown;
        await found.Task.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
    }

    [Fact]
    public void CheckAgainFindsTheGameInstalledMeanwhile()
    {
        Use("licence:owned");
        var cut = Render<GameFolderModal>();
        Assert.Equal("The game was not found", cut.Find("#folder-none").TextContent);

        cut.Find("#steam-install").Click();
        cut.Find("#steam-again").Click();

        Assert.Contains("steamapps", cut.Find("#folder-path").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#steam-install"));
    }

    [Fact]
    public void ARefusedStartForAMissingGameOffersTheButtonToo()
    {
        Use("licence:owned");
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.NoGame"));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#steam-install")));
        Assert.Empty(cut.FindAll("#steam-again"));  // the player starts again from the page once the game is there
    }

    BareBridge Waiting()
    {
        var bridge = new BareBridge { Steam = SteamGameState.Downloading };
        Services.AddSingleton<ILauncherBridge>(bridge);
        Services.AddSingleton<ISessionService>(new MockSessionService(() => null));
        return bridge;
    }

    static readonly TimeSpan? Soon = TimeSpan.FromMilliseconds(10);

    static void Arrive(BareBridge bridge)
    {
        bridge.GameInstall = new(@"C:\Steam\game", "steam-library", []);
        bridge.Steam = SteamGameState.Unknown;
    }

    [Fact]
    public void AFailedLookSkipsItsTurnOnly()
    {
        var bridge = Waiting();
        var looks = 0;
        bridge.Detecting = () => { if (++looks < 3) throw new IOException("in use"); else Arrive(bridge); };
        var found = new TaskCompletionSource();
        Render<SteamInstall>(p => p.AddCascadingValue("SteamLookEvery", Soon).Add(x => x.OnFound, found.SetResult));

        Assert.True(found.Task.Wait(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheFailedStartsWindowClosesItselfOnceTheGameIsThere()
    {
        var bridge = Waiting();
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<StartFailedDialog>();
        var closed = new TaskCompletionSource();
        modal.Changed += () => { if (modal.Type is null) closed.TrySetResult(); };
        Render<StartFailedDialog>(p => p.AddCascadingValue("SteamLookEvery", Soon).Add(a => a.Error, "Launch.NoGame"));

        Arrive(bridge);

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ItNeverClosesAMessageThatCameMeanwhile()
    {
        var bridge = Waiting();
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<StartFailedDialog>();
        Render<StartFailedDialog>(p => p.AddCascadingValue("SteamLookEvery", Soon).Add(a => a.Error, "Launch.NoGame"));

        modal.Alert("something else");
        Arrive(bridge);
        await Task.Delay(200, Xunit.TestContext.Current.CancellationToken);

        Assert.Equal(typeof(AlertDialog), modal.Type);
    }

    [Fact]
    public void TheListOfAllChecksStaysOpenAndIsCheckedAgain()
    {
        var bridge = Waiting();
        var modal = Services.GetRequiredService<ModalService>();
        modal.Show<GameCheckModal>();
        var cut = Render<GameCheckModal>(p => p.AddCascadingValue("SteamLookEvery", Soon).Add(a => a.Results, [new InstallCheck("game", "block", "Check.Game.NotFound", null, "choose-folder")]));
        bridge.Checks = [new InstallCheck("game", "ok", "Check.Ok", null, null)];

        Arrive(bridge);

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".steam-install")));
        Assert.Equal("ok", cut.Find("[data-check=game]").ClassName);
        Assert.Equal(typeof(GameCheckModal), modal.Type);
    }

}
