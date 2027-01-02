using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Components;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>The dashboard's game check line, its "See all" window and the start errors that carry a check's fix (docs/website.md#the-game-check).</summary>
public sealed class GameCheckTests : UiContext
{
    sealed class Opened : ILogger<MockLauncherBridge>
    {
        public List<string> Urls { get; } = [];
        public List<string> Folders { get; } = [];
        public int Fixes { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception) is not { } line) return;
            if (line.StartsWith("open steam://")) Urls.Add(line[5..]);
            else if (line.StartsWith("open folder ")) Folders.Add(line[12..]);
            else if (line == "fix display") Fixes++;
        }
    }

    Opened Use(string? state)
    {
        var log = new Opened();
        Services.AddSingleton<ILauncherBridge>(new MockLauncherBridge(log, state));
        return log;
    }

    IRenderedComponent<GameCheck> Line(string? state, out Opened log)
    {
        log = Use(state);
        Services.GetRequiredService<HostMode>().Launcher = true;
        var cut = Render<GameCheck>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#game-check")));
        return cut;
    }

    [Fact]
    public void WhenAllIsWellTheLineIsGreenAndHasNoFix()
    {
        var cut = Line(null, out _);
        Assert.Equal("Game check: OK", cut.Find("#game-check .text").TextContent);
        Assert.Contains("ok", cut.Find("#game-check").ClassList);
        Assert.Empty(cut.FindAll("#game-check-fix"));
        Assert.Equal("See all", cut.Find("#game-check-all").TextContent);
    }

    [Theory]
    [InlineData("check:old", "block", "The game is not up to date: update it in Steam.", "Open Steam")]
    [InlineData("check:updating", "block", "Steam is still updating the game.", "Open Steam")]
    [InlineData("check:files", "block", "Some game files are missing: in Steam, Properties, Installed files, Verify integrity.", "Open Steam")]
    [InlineData("check:steam", "warn", "Steam is not signed in: the game will start without Steam.", "Open Steam")]
    [InlineData("steam:none", "warn", "Steam is not installed: the game will start without Steam.", null)]
    [InlineData("check:running", "block", "The game is already running: close it, then start it from here.", null)]
    [InlineData("check:launcher", "warn", "A part of the launcher is missing or blocked (you can still play, but some fixes are missing): allow the launcher's folder in your antivirus, or install the launcher again.", null)]
    [InlineData("check:path", "warn", @"The game folder's path has special characters (C:\Users\Zoë\Games\Hunter); a plain folder like C:\Games works best.", "Choose folder…")]
    [InlineData("check:disk", "warn", "Low disk space on C: (600 MB left).", null)]
    [InlineData("check:display", "warn", "Full screen is set to 1366x768 60 Hz, which your screen does not offer: the game may close at start.", "Use my screen's mode")]
    [InlineData("check:virtual", "warn", "The game draws on Remote Display Adapter, which has no screen attached: make your real screen the main display, or disable that adapter in Device Manager.", null)]
    [InlineData("check:compat", "warn", "The game's program file has compatibility settings switched on, which can stop the game from starting. Open the game's folder, right-click TheGame.exe, choose Properties, then Compatibility. Untick \"Run this program as an administrator\" and \"Run this program in compatibility mode for\", also under \"Change settings for all users\", and click OK.", "Open folder")]
    [InlineData("check:dlls", "warn", "Files that are not part of the game are in its folder: d3d9.dll. Graphics tools and mods placed there can stop the game from starting. Move them out of the folder and start again.", "Open folder")]
    [InlineData("folder:none", "block", "The game was not found.", "Choose folder…")]
    public void AProblemShowsItsTextItsLevelAndItsFix(string state, string level, string text, string? button)
    {
        var cut = Line(state, out _);
        Assert.Equal(text, cut.Find("#game-check .text").TextContent);
        Assert.Contains(level, cut.Find("#game-check").ClassList);
        Assert.Equal(button, cut.FindAll("#game-check-fix").SingleOrDefault()?.TextContent);
    }

    [Fact]
    public void ABlockingProblemOutranksAnEarlierWarning()
    {
        var cut = Line("check:many", out _);
        Assert.Equal("The game is not up to date: update it in Steam.", cut.Find("#game-check .text").TextContent);
    }

    [Fact]
    public void TheFixOpensSteamAndTheChecksRunAgain()
    {
        var cut = Line("check:old", out var log);

        cut.Find("#game-check-fix").Click();

        Assert.Equal(["steam://open/main"], log.Urls);
        cut.WaitForAssertion(() => Assert.Equal("Game check: OK", cut.Find("#game-check .text").TextContent));
    }

    [Fact]
    public void ForeignDllsSendThePlayerToTheFolderOfTheExe()
    {
        var cut = Line("check:dlls", out var log);
        cut.Find("#game-check-fix").Click();
        Assert.Equal(["logs"], log.Folders); // the exe's folder, where the DLLs are
    }

    [Fact]
    public void TheDisplayFixWritesTheScreensModeAndTheChecksRunAgain()
    {
        var cut = Line("check:display", out var log);
        cut.Find("#game-check-fix").Click();
        Assert.Equal(1, log.Fixes);
        Assert.Null(Services.GetRequiredService<ModalService>().Type); // nothing opened: the checks run again at once
        cut.WaitForAssertion(() => Assert.Equal("Game check: OK", cut.Find("#game-check .text").TextContent));
    }

    [Fact]
    public void MissingFilesSendThePlayerToSteamsVerifyPage()
    {
        var cut = Line("check:files", out var log);
        cut.Find("#game-check-fix").Click();
        Assert.Equal(["steam://nav/games/details/{steam_app_id}"], log.Urls); // the launcher puts its own id in
    }

    [Fact]
    public void ARefusedStartWhoseProblemIsGoneDoesNotShowEmptyValues()
    {
        Use(null); // no check warns of the display any more
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Check.Display.Mode"));
        cut.WaitForAssertion(() => Assert.Equal("The game could not be started.", cut.Find("p").TextContent));
    }

    [Fact]
    public void ChoosingAFolderOpensTheGameFolderWindowAndTheChecksRunAgainWhenItCloses()
    {
        var cut = Line("folder:none", out _);
        var modal = Services.GetRequiredService<ModalService>();

        cut.Find("#game-check-fix").Click();
        Assert.Equal(typeof(GameFolderModal), modal.Type);

        var window = Render<GameFolderModal>();
        window.Find("#folder-choose").Click(); // the mock's picker chooses a folder with the game
        modal.Close();
        cut.WaitForAssertion(() => Assert.Equal("Game check: OK", cut.Find("#game-check .text").TextContent));
    }

    [Fact]
    public void SeeAllListsEveryCheckWithItsLevel()
    {
        var cut = Line("check:many", out _);
        var modal = Services.GetRequiredService<ModalService>();

        cut.Find("#game-check-all").Click();
        Assert.Equal(typeof(GameCheckModal), modal.Type);

        var all = Render<GameCheckModal>(p => p.Add(a => a.Results, (IReadOnlyList<InstallCheck>)modal.Parameters![nameof(GameCheckModal.Results)]!));
        Assert.Equal(["game", "version", "files", "exe", "compat", "path", "steam", "windows", "disk", "display", "running", "dlls", "runtime", "content", "launcher"], all.FindAll("li").Select(li => li.GetAttribute("data-check")));
        Assert.Equal(["OK", "Blocks the start", "OK", "OK", "OK", "Warning", "OK", "OK", "Warning", "OK", "OK", "OK", "OK", "OK", "OK"], all.FindAll("li .level").Select(l => l.TextContent));
        Assert.Contains("Low disk space on C:", all.Find("li[data-check=disk] .text").TextContent);
        Assert.Empty(all.FindAll("li.ok .text"));
        Assert.Equal(["Open Steam", "Choose folder…"], all.FindAll("li .fix").Select(b => b.TextContent)); // the old game and the odd path
    }

    [Theory]
    [InlineData("dashboard")]
    [InlineData("single")]
    [InlineData("multi")]
    [InlineData("find")]
    [InlineData("tutorials")]
    public void TheDashboardAndEveryHuntNowPageShowTheLineInTheLauncherOnly(string page)
    {
        Use("check:old");
        IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> Open() => page switch
        {
            "dashboard" => Render<Dashboard>(),
            "single" => Render<LaunchMap>(p => p.Add(m => m.Kind, 1)),
            "multi" => Render<LaunchMap>(p => p.Add(m => m.Kind, 0)),
            "find" => Render<Servers>(),
            _ => Render<Tutorials>(),
        };

        Services.GetRequiredService<HostMode>().Launcher = true;
        var launcher = Open();
        launcher.WaitForAssertion(() => Assert.Equal("The game is not up to date: update it in Steam.", launcher.Find("#game-check .text").TextContent));

        Services.GetRequiredService<HostMode>().Launcher = false;
        var web = Open();
        web.WaitForAssertion(() => Assert.NotEmpty(web.FindAll(".page-title, .tutorials")));
        Assert.Empty(web.FindAll("#game-check"));
    }

    [Theory]
    [InlineData("check:old", "Check.Version.Old", "The game is not up to date: update it in Steam.", "Open Steam")]
    [InlineData("check:files", "Check.Files.Missing", "Some game files are missing: in Steam, Properties, Installed files, Verify integrity.", "Open Steam")]
    [InlineData("check:exe", "Check.Exe.Other", "The game's program file is not the original one: in Steam, Properties, Installed files, Verify integrity of game files.", "Open Steam")]
    [InlineData(null, "Launch.UnknownGame", "This copy of the game is not supported: its program file is not the one the launcher knows. Verify the game's files in Steam, then start again.", "Open Steam")]
    [InlineData(null, "Launch.NoDirect", "The community server is not ready for this launcher yet, so the game cannot start. Try again later.", null)]
    [InlineData(null, "Launch.Unsupported", "The launcher could not connect this copy of the game to the community server, so it did not start. Try again; if it keeps failing, a security program may be blocking the launcher.", null)]
    [InlineData("check:running", "Launch.AlreadyRunning", "The game is already running.", "Close the game")]
    [InlineData("check:running", "Launch.LeftOver", "A copy of the game is still running in the background without a window, probably after a crash. Close it and start again.", "Close the game")]
    [InlineData(null, "Launch.LowMemory", "Not enough free memory to start the game. Close other programs and try again.", null)]
    [InlineData("folder:none", "Launch.NoGame", "The game was not found. Check its folder in the settings.", "Choose folder…")]
    [InlineData(null, "Launch.StartFailed", "The game could not be started.", null)]
    public void ARefusedStartSaysWhyAndOffersTheFixOfItsCheck(string? state, string error, string text, string? button)
    {
        Use(state);
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, error));
        cut.WaitForAssertion(() => Assert.Equal(text, cut.Find("p").TextContent));
        Assert.Equal(button, cut.FindAll("#alert-fix").SingleOrDefault()?.TextContent);
    }

    [Fact]
    public void ARefusedStartForAMissingGameOffersTheGameFolderWindow()
    {
        Use(null);
        var modal = Services.GetRequiredService<ModalService>();
        modal.StartFailed(Result.Fail("Launch.NoGame"));
        Assert.Equal(typeof(StartFailedDialog), modal.Type);
        Assert.Equal("Launch.NoGame", modal.Parameters![nameof(StartFailedDialog.Error)]);

        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.NoGame"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#alert-fix")));
        cut.Find("#alert-fix").Click();
        Assert.Equal(typeof(GameFolderModal), modal.Type);
    }

    [Fact]
    public void TheCloseGameButtonOfARefusedStartClosesTheGameAndSaysSo()
    {
        Use("check:running");
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.AlreadyRunning"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#alert-fix")));
        cut.Find("#alert-fix").Click();
        cut.WaitForAssertion(() => Assert.Equal(typeof(AlertDialog), modal.Type));
        Assert.Equal("The game is closed. Start it again from here.", modal.Parameters!["Text"]);
    }

    [Theory]
    [InlineData("close:denied", "The game runs with administrator rights; close it from Task Manager or start the launcher as administrator.")]
    [InlineData("close:stuck", "Windows could not end the game; restart the PC.")]
    public void TheCloseGameButtonSaysWhyTheGameCouldNotBeClosed(string state, string text)
    {
        Use(state);
        ((MockLauncherBridge)Services.GetRequiredService<ILauncherBridge>()).Pause = TimeSpan.FromMilliseconds(100);
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.LeftOver"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#alert-fix")));
        cut.Find("#alert-fix").Click();
        cut.WaitForAssertion(() => Assert.Equal(typeof(StartFailedDialog), modal.Type), TimeSpan.FromSeconds(5));
        var reason = Render<StartFailedDialog>(p => p.Add(a => a.Error, (string)modal.Parameters![nameof(StartFailedDialog.Error)]!));
        cut.WaitForAssertion(() => Assert.Equal(text, reason.Find("p").TextContent));
        Assert.Empty(reason.FindAll("#alert-fix")); // no button: the way out is Task Manager or a restart
    }

    [Fact]
    public async Task TheRefusedStartsDialogGivesWayToTheClosingPanelWhileTheGameCloses()
    {
        Use("close:slow");
        var bridge = (MockLauncherBridge)Services.GetRequiredService<ILauncherBridge>();
        bridge.Pause = TimeSpan.FromMilliseconds(300);
        var modal = Services.GetRequiredService<ModalService>();
        modal.StartFailed(Result.Fail("Launch.AlreadyRunning"));
        Assert.Equal(typeof(StartFailedDialog), modal.Type);

        var closed = false;
        var fix = modal.FixAsync("close-game", bridge, () => closed = true);
        Assert.Null(modal.Type); // the panel has the room; the dialog comes back only with an outcome
        await fix;
        Assert.True(closed);
    }

    [Fact]
    public void TheExitOfTheGameThePlayerClosedDoesNotReplaceTheClosedText()
    {
        Use("check:running");
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Launch.AlreadyRunning"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#alert-fix")));
        cut.Find("#alert-fix").Click();
        cut.WaitForAssertion(() => Assert.Equal(typeof(AlertDialog), modal.Type));

        modal.GameEnded(new(0, 5, "steam", false, null)); // the first hunt's watcher finishes after the close
        Assert.Equal(typeof(AlertDialog), modal.Type);

        modal.GameStarted(Services.GetRequiredService<ILauncherBridge>()); // the next start is watched again
        modal.GameEnded(new(0, 5, "steam", false, null));
        Assert.Equal(typeof(GameStartedModal), modal.Type);
    }

    [Fact]
    public async Task AnOlderStartsExitSaysNothingOnceANewStartIsWatched()
    {
        var modal = Services.GetRequiredService<ModalService>();
        var (first, second) = (new TaskCompletionSource<GameExit?>(), new TaskCompletionSource<GameExit?>());
        modal.GameStarted(first.Task);
        modal.GameStarted(second.Task);

        first.SetResult(new(0, 5, "steam", false, null)); // the first game's exit comes late: a hunt, which would be "Done hunting"
        await Task.Delay(200, Xunit.TestContext.Current.CancellationToken);
        Assert.Null(modal.Type);

        second.SetResult(new(3, 2, "nosteam", true, "crash"));
        for (var i = 0; i < 50 && modal.Type is null; i++) await Task.Delay(20, Xunit.TestContext.Current.CancellationToken);
        Assert.Equal(typeof(GameExitDialog), modal.Type);
    }

    [Fact]
    public void TheFixOfARefusedStartRunsAsFromTheLine()
    {
        var log = Use("check:old");
        var cut = Render<StartFailedDialog>(p => p.Add(a => a.Error, "Check.Version.Old"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#alert-fix")));
        cut.Find("#alert-fix").Click();
        Assert.Equal(["steam://open/main"], log.Urls);
    }

    [Fact]
    public async Task ClosingTheGameFromARefusedStartStartsNothing()
    {
        var b = new MockLauncherBridge(NullLogger(), "check:running");
        Assert.Equal("Launch.AlreadyRunning", b.StartGame("x").Error);
        Assert.True((await b.CloseGameAsync()).Ok);
        Assert.Null(b.LastStartMode); // no start was repeated
    }

    [Fact]
    public void AMockStartIsRefusedWithTheTextOfTheFirstBlock()
    {
        Assert.Equal("Check.Version.Old", new MockLauncherBridge(NullLogger(), "check:old").StartGame("x").Error);
        Assert.Equal("Launch.NoGame", new MockLauncherBridge(NullLogger(), "folder:none").StartGame("x").Error);
        Assert.True(new MockLauncherBridge(NullLogger(), "check:path").StartGame("x").Ok); // a warning does not stop it
        Assert.True(new MockLauncherBridge(NullLogger(), "check:steam").StartGame("x").Ok); // nor does a Steam that is not signed in: the game starts without it
    }

    static ILogger<MockLauncherBridge> NullLogger() => Microsoft.Extensions.Logging.Abstractions.NullLogger<MockLauncherBridge>.Instance;

    // #2092: the line turns ok once the game's components are installed, without the page being opened again
    [Fact]
    public void TheRuntimeWarningGoesAfterTheInstall()
    {
        var cut = Line("check:runtime", out _);
        cut.Find("#game-check-fix").Click();
        cut.WaitForAssertion(() => Assert.Contains("ok", cut.Find("#game-check").ClassList));
    }
}
