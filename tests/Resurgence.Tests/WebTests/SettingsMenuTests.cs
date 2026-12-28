using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Shell;

namespace Resurgence.Tests.WebTests;

/// <summary>The Settings menu's folder entry and the tools of Game settings: a refusal shows its translated text; the entries that cannot be used yet say so to a screen reader too.</summary>
public sealed class SettingsMenuTests : UiContext
{
    sealed class Refusing(string error) : ILauncherBridge
    {
        public List<string> Asked { get; } = [];
        public bool WaitingForSteam => false;
        public void StartWithoutSteam() { }
        public event Action? StartStateChanged { add { } remove { } }
        public string? LastStartMode => null;
        public Result OpenFolder(string kind) { Asked.Add("open " + kind); return Result.Fail(error); }
        public Result ShowFile(string path) => Result.Success;
        public GameInstallInfo GameInstall => new(null, null, []);
        public Result ChooseGameFolder() => Result.Success;
        public void UseAutomaticGameFolder() { }
        public Task<Result> CloseGameAsync() => Task.FromResult(Result.Success);
        public Task<IReadOnlyList<InstallCheck>> CheckInstallAsync() => Task.FromResult<IReadOnlyList<InstallCheck>>([]);
        public Result FixDisplay() => Result.Success;
        public Result ClearCache(string kind) { Asked.Add("clear " + kind); return Result.Fail(error); }
        public void OpenExternal(string url) { }
        public Result StartGame(GameLaunch launch) => Result.Success;
        public Task<GameExit?> WhenGameExitsAsync() => Task.FromResult<GameExit?>(new(0, 1800, "steam", false, null));
        public Result RunGameRuntimes() => Result.Success;
        public void ToggleDevTools() { }
        public void RestartLauncher() { }
        public GameRun? LastRun => null;
        public Task<ProblemReport> BuildReportAsync(string trigger) => throw new NotSupportedException();
        public Task<ReportSent> SendReportAsync(ProblemReport report) => throw new NotSupportedException();
        public string SaveReport(ProblemReport report) => throw new NotSupportedException();
        public string ReportConsent { get; set; } = "auto";
        public bool ReportNoticeDue => false;
        public void AnswerReportNotice(string consent, bool withDump) { }
    }

    [Theory]
    [InlineData("Screenshots", "open screenshots", "Settings.NoFolder", "The folder was not found. The game may not be installed yet.")]
    public void ARefusedFolderActionOpensADialogWithItsReason(string entry, string asked, string key, string text)
    {
        var bridge = new Refusing(key);
        Services.AddSingleton<ILauncherBridge>(bridge);
        Services.GetRequiredService<HostMode>().Launcher = true;
        var cut = Render<SettingsMenu>();

        cut.FindAll("li a").Single(a => a.TextContent.Trim() == entry).Click();

        Assert.Equal([asked], bridge.Asked);
        var modal = Services.GetRequiredService<ModalService>();
        Assert.Equal(typeof(AlertDialog), modal.Type);
        Assert.Equal(text, modal.Parameters!["Text"]);
    }

    // #2222: these live in Game settings, Advanced; a refusal shows there, in the dialog, which keeps the choices not saved yet
    [Theory]
    [InlineData("#logfiles", "open logs", "Settings.NoFolder", "The folder was not found. The game may not be installed yet.")]
    [InlineData("#clear-game-cache", "clear game", "Settings.CacheGameRunning", "Close the game first, then clear its cache.")]
    [InlineData("#clear-launcher-cache", "clear launcher", "Settings.CacheFailed", "Some files could not be deleted. Try again later.")]
    public void ARefusedToolOfTheGameSettingsSaysWhyInTheDialog(string button, string asked, string key, string text)
    {
        var bridge = new Refusing(key);
        Services.AddSingleton<ILauncherBridge>(bridge);
        Services.GetRequiredService<HostMode>().Launcher = true;
        Assert.Empty(Render<SettingsMenu>().FindAll(button));
        var cut = Render<GameSettingsModal>();
        cut.Find("#vsync").Change(false);

        cut.Find(button).Click();

        Assert.Equal([asked], bridge.Asked);
        Assert.Equal(text, cut.Find("#tool-result").TextContent);
        Assert.False(cut.Find("#vsync").HasAttribute("checked"));
        Assert.Null(Services.GetRequiredService<ModalService>().Type);
    }

    [Fact]
    public void TheMenuHasNoGameFolderEntry()
    {
        Services.GetRequiredService<HostMode>().Launcher = true;
        Assert.Empty(Render<SettingsMenu>().FindAll("#game-folder"));
    }

    // #1253: "Files moved out of the game folder" only while a backup is there; it asks, then puts the files back
    [Fact]
    public void MovedFilesAreOfferedBackOnlyWhileTheyAreOut()
    {
        var bridge = new Resurgence.Services.Mocks.MockLauncherBridge(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockLauncherBridge>.Instance, "mods:moved");
        Services.AddSingleton<ILauncherBridge>(bridge);
        Services.GetRequiredService<HostMode>().Launcher = true;
        var modal = Services.GetRequiredService<ModalService>();

        var cut = Render<SettingsMenu>();
        cut.Find("#moved-files").Click();
        Assert.Equal("Put back d3d9.dll, winmm.dll, thlocal.asi, thnetlog.asi, thpatch.asi?", modal.Parameters!["Text"]);
        cut.InvokeAsync(() => { ((TaskCompletionSource<bool>)modal.Parameters["Answer"]!).SetResult(true); modal.Close(); }); // as the Yes button does

        cut.WaitForAssertion(() => Assert.Equal("The files are back.", modal.Parameters!["Text"]));
        Assert.Null(bridge.MovedFiles);
        Assert.Empty(Render<SettingsMenu>().FindAll("#moved-files"));
    }
}
