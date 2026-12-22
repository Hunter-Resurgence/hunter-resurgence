using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

/// <summary>What the bridge hands to its host's functions and, without them, to the mock's; the extra files of the game folder through the bridge; the display mode of a start. Temporary folders and fakes only.</summary>
public sealed class LauncherBridgeWiringTests : IDisposable
{
    readonly TempDir tmp = new("bridgewire-");
    readonly MockLauncherBridge rest = new(NullLogger<MockLauncherBridge>.Instance);

    public void Dispose() => tmp.Dispose();

    string Game(uint stamp = CleanDlls.ExeStamp)
    {
        var folder = Path.Combine(tmp.Path, "game");
        Directory.CreateDirectory(folder);
        return InstallChecksTests.Exe(new(folder, Path.Combine(folder, "client.exe")), stamp).ClientExe;
    }

    LauncherBridge Bridge(string? exe, string? movedFiles = null, Prefs? prefs = null, Action? savePrefs = null, LogLines? log = null) =>
        new(() => exe is null ? null : new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null, movedFiles: movedFiles, prefs: prefs, savePrefs: savePrefs, log: log);

    [Fact]
    public async Task TheHostsFunctionsAnswerAndOnlyWithoutThemTheMockDoes()
    {
        var called = new List<string>();
        var info = new GameInstallInfo(tmp.Path, "manual", []);
        var host = new LauncherBridge(() => null, rest, _ => false, LauncherFakes.Up, new(() => true, () => false, () => true), null, restart: () => { called.Add("restart"); return true; },
            gameInstall: () => info, chooseFolder: () => { called.Add("choose"); return Result.Fail("Settings.FolderNoGame"); }, useAutomatic: () => called.Add("automatic"), detectGame: () => called.Add("detect"));

        Assert.Same(info, host.GameInstall);
        Assert.True(host.SteamInstalled);
        Assert.Equal("Settings.FolderNoGame", host.ChooseGameFolder().Error);
        host.UseAutomaticGameFolder();
        host.DetectGame();
        host.RestartLauncher();
        Assert.Equal(["choose", "automatic", "detect", "restart"], called);

        var bare = new LauncherBridge(() => null, rest, _ => false, LauncherFakes.Up, new(() => false, () => false, () => true), null, restart: () => false);
        Assert.Equal(rest.GameInstall, bare.GameInstall);
        Assert.False(bare.SteamInstalled);
        bare.UseAutomaticGameFolder(); // the mock's own: its install is the one it knows afterwards
        Assert.Equal(rest.GameInstall, bare.GameInstall);
        bare.ReportConsent = "auto";
        Assert.Equal("auto", rest.ReportConsent);
        Assert.Equal("auto", bare.ReportConsent);
        Assert.NotNull(await bare.BuildReportAsync("test"));
    }

    [Fact]
    public void AFileThatCannotBeShownIsAFailureAndAMissingOneToo()
    {
        var file = Path.Combine(tmp.Path, "report.txt");
        File.WriteAllText(file, "x");
        var shown = new List<string>();
        Result Show(string path, Action<string> show) => new LauncherBridge(() => null, rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null, showFile: show).ShowFile(path);

        Assert.True(Show(file, shown.Add).Ok);
        Assert.Equal([file], shown);
        Assert.Equal("Report.ErrShow", Show(file, _ => throw new Win32Exception()).Error);
        Assert.Equal("Report.ErrShow", Show(file, _ => throw new InvalidOperationException()).Error);
        Assert.Equal("Report.ErrShow", Show(Path.Combine(tmp.Path, "gone.txt"), shown.Add).Error);
        Assert.Single(shown);
    }

    [Fact]
    public void ExtraFilesAreMovedOutOfTheGameFolderAndPutBackThroughTheBridge()
    {
        var exe = Game();
        var folder = Path.GetDirectoryName(exe)!;
        var root = Path.Combine(tmp.Path, "moved-files");
        File.WriteAllText(Path.Combine(folder, "d3d9.dll"), "an extra");
        var b = Bridge(exe, root);

        var moved = b.MoveModFiles();
        Assert.True(moved.Ok);
        Assert.False(File.Exists(Path.Combine(folder, "d3d9.dll")));
        Assert.Equal(["d3d9.dll"], b.MovedFiles!.Names);

        var back = b.RestoreModFiles();
        Assert.True(back.Ok);
        Assert.Equal("an extra", File.ReadAllText(Path.Combine(folder, "d3d9.dll")));
        Assert.Null(b.MovedFiles); // everything is back: no backup to offer
    }

    [Fact]
    public void WithoutAGameFolderNothingCanBePutBackOrOffered()
    {
        var b = Bridge(null, Path.Combine(tmp.Path, "moved-files"), new Prefs());
        Assert.Equal("Settings.NoFolder", b.RestoreModFiles().Error);
        Assert.Null(b.MovedFiles);
        Assert.Equal("Mods.None", b.MoveModFiles().Error);
        Assert.Null(b.ModsAtPlay());
    }

    [Fact]
    public void AMovedFilesFolderThatCannotBeMadeIsAFailureAndLeavesTheFileInPlace()
    {
        var exe = Game();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(exe)!, "d3d9.dll"), "an extra");
        var root = Path.Combine(tmp.Path, "moved-files");
        File.WriteAllText(root, "a file where the backups' folder belongs"); // the backup folder cannot be made
        Assert.Equal("Mods.Failed", Bridge(exe, root).MoveModFiles().Error);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "d3d9.dll")));
    }

    [Fact]
    public void TheExtraFilesDialogIsOfferedOnceForTheSameFilesAndNotAgainAfterDontAsk()
    {
        var exe = Game();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(exe)!, "d3d9.dll"), "an extra");
        var saved = 0;
        var prefs = new Prefs();
        var log = new LogLines();
        var b = Bridge(exe, Path.Combine(tmp.Path, "moved-files"), prefs, () => saved++, log);

        Assert.Equal(["d3d9.dll"], b.ModsAtPlay()!.Extra);
        b.ModsAnswered(false, true);
        Assert.Equal("d3d9.dll:8", prefs.ModsIgnored);
        Assert.Equal(["d3d9.dll"], b.IgnoredMods);
        Assert.Equal(1, saved);
        Assert.Null(b.ModsAtPlay()); // the same files, the same sizes: not asked again
        Assert.Contains(log.Seen, l => l.Contains("not asked, the player chose not to be asked again"));

        b.AskModsAgain();
        Assert.Null(prefs.ModsIgnored);
        Assert.Equal(["d3d9.dll"], b.ModsAtPlay()!.Extra);
    }

    [Fact]
    public async Task ABorderlessStartKeepsTheWindowUntilTheGameEndsAndALogOfAFailedGraphicsFileIsKept()
    {
        var exe = Game();
        var log = new LogLines();
        var checks = 0;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, _ => new GameProcess(() => false, () => ++checks > 8 ? 0 : null), LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), log: log, display: _ => (true, "the disk is full"));

        Assert.True(b.StartGame("srv://x").Ok);
        Assert.NotNull(await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains("The graphics file could not be written for the borderless display mode: the disk is full", log.Seen);
        Assert.True(checks > 8); // the window was looked after for as long as the game ran
    }

    // #1710: a gamma run begins at every start, before the game is launched; it keeps the ramp only while the graphics file of the start says windowed, in the game's exclusive mode (a fullscreen file, a missing file,
    // a failed Borderless write) it only waits for the game's end. A start that fails still runs it (without a game) so that what the previous run left outstanding is put right.
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task AGammaRunBeginsBeforeTheLaunchAndKeepsTheRampOnlyWhenTheStartsGraphicsFileSaysWindowed(bool fullscreen, bool fileExists, bool windowed)
    {
        var exe = Game();
        var settings = new Settings("123", exe, "g.cfg", "o.bin");
        if (fileExists) GameFiles.CreateGraphics(Path.Combine(tmp.Path, "g.cfg"), GameFiles.DefaultGraphics() with { Fullscreen = fullscreen });
        var seen = new TaskCompletionSource<(int Run, int Pid, bool Windowed)>();
        var begun = 0;
        var beganBeforeLaunch = false;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, _ => { beganBeforeLaunch = begun == 1; return new GameProcess(() => true, () => null); }, LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), settings: settings, appData: tmp.Path, prefs: new() { DisplayMode = DisplayMode.Borderless }, display: _ => (false, "the disk is full"),
            gamma: (run, pid, _, _, w) => { seen.SetResult((run, pid, w)); return Task.CompletedTask; }, gammaRun: () => ++begun);

        Assert.True(b.StartGame("srv://x").Ok);
        Assert.True(beganBeforeLaunch);
        var (r, _, w) = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((1, windowed), (r, w));
    }

    [Fact]
    public async Task AStartThatFailsStillRunsTheGammaRunWithoutAGame()
    {
        var exe = Game();
        var seen = new TaskCompletionSource<(int Pid, bool Running, bool Windowed)>();
        var begun = 0;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, _ => null, LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20),
            gamma: (_, pid, running, _, w) => { seen.SetResult((pid, running(), w)); return Task.CompletedTask; }, gammaRun: () => ++begun);

        Assert.False(b.StartGame("srv://x").Ok);
        Assert.Equal((0, false, false), await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, begun);
    }

    // the exit watch disposes the process once it is done, and a closed handle answers null for the exit code: that must not read as running,
    // or the gamma run (and the Borderless loop, which asks the same) of a finished game goes on for ever and fights the next one
    [Fact]
    public async Task AGameWhoseProcessWasDisposedIsNotRunningForTheLoopsOfItsStart()
    {
        var exe = Game();
        var process = new GameProcess(() => true, () => null);
        var seen = new TaskCompletionSource<Func<bool>>();
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, _ => process, LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), gamma: (_, _, running, _, _) => { seen.SetResult(running); return Task.CompletedTask; });

        Assert.True(b.StartGame("srv://x").Ok);
        var running = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(running());
        process.Dispose(); // between two looks of a loop
        Assert.False(running());
    }

    // the start's patches see the display mode (the frameless start patch applies only in Borderless), and a later start on the same thread does not inherit it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheStartKnowsWhetherTheDisplayModeIsBorderlessOnlyWhileItRuns(bool borderless)
    {
        var exe = Game();
        bool? seen = null;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, _ => { seen = GameProcess.Frameless; return new GameProcess(() => true, () => null); }, LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), display: _ => (borderless, null));

        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(borderless, seen);
        Assert.False(GameProcess.Frameless);
    }

    // a game Windows does not treat as DPI-aware (the player's scaling choice on the exe, or the launcher's flag write failed) starts Borderless without the frameless start patch, and the log says why
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ABorderlessStartUsesTheFramelessPatchOnlyForADpiAwareGame(bool aware, bool patch)
    {
        var exe = Game();
        bool? seen = null;
        var log = new LogLines();
        string? asked = null;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, _ => { seen = GameProcess.Frameless; return new GameProcess(() => true, () => null); }, LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), log: log, display: _ => (true, null), dpiAware: e => { asked = e; return aware; });

        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(patch, seen);
        Assert.Equal(exe, asked);
        Assert.Equal(!aware, log.Seen.Any(l => l.Contains("The frameless start patch is not used")));
    }

    [Fact]
    public void ADpiAwareGameThatIsNotStartedBorderlessIsNotAskedAndNotLogged()
    {
        var exe = Game();
        var log = new LogLines();
        var asked = false;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(exe)!, exe), rest, _ => false, _ => new GameProcess(() => true, () => null), LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), log: log, display: _ => (false, null), dpiAware: _ => { asked = true; return false; });
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.False(asked);
        Assert.DoesNotContain(log.Seen, l => l.Contains("frameless start patch"));
    }

    [Fact]
    public void ACopyOfTheGraphicsFileThatFailsIsReportedAsItsMessageAndTheStartGoesOn()
    {
        var steam = "pSettings_steam_live.cfg";
        var settings = new Settings(null, null, steam);
        File.WriteAllText(Path.Combine(tmp.Path, "pSettings_live.cfg"), "N"); // the other mode's file is the newer one
        Directory.CreateDirectory(Path.Combine(tmp.Path, steam)); // a folder where the file belongs: the copy cannot land
        var error = GameFiles.CarryGraphics(settings, tmp.Path, true);
        Assert.False(string.IsNullOrEmpty(error));
        Assert.True(Directory.Exists(Path.Combine(tmp.Path, steam)));
    }
}
