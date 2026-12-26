using Resurgence.Services;
using Resurgence.Launcher;
using static Resurgence.Tests.LauncherApp.Files;

namespace Resurgence.Tests.LauncherApp;

/// <summary>PL6: the dialog's save on temp files (root is its %APPDATA%).</summary>
public class GameSettingsServiceTests
{
    const string Gfx = "129\n0\n1920 1080 60\n2\n0\n0\n0\n0\n0\n";
    const string Opt = "<value name=\"fake_ContextualHelp\" type=\"int\">0</value>\n";

    static Settings Config(string? client = null) => new("1", client ?? "no-such-client.exe", "g.cfg", "o.bin");

    static (GameSettingsService Svc, Prefs Prefs, int[] Saves, GameOptions Options) Make(string root, Settings s, Func<string?, bool>? blocks = null)
    {
        var prefs = new Prefs();
        var saves = new int[1];
        var svc = new GameSettingsService(s, prefs, root, () => saves[0]++, clientBlocks: blocks);
        return (svc, prefs, saves, GameSettingsService.ToOptions(GameFiles.ReadGraphics(Path.Combine(root, "g.cfg")).Value!, DisplayMode.Windowed));
    }

    [Fact]
    public async Task NothingIsWrittenWhileTheClientRuns()
    {
        using var temp = new TempDir("resurgence-test-");
        Write(Path.Combine(temp.Path, "g.cfg"), Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        var (svc, prefs, saves, o) = Make(temp.Path, Config(Path.GetFileName(Environment.ProcessPath)));
        var r = await svc.SaveAsync(o with { Scene = 3 });
        Assert.Equal("GameSettings.ClientRunning", r.Error);
        Assert.Equal(Gfx, Bytes(Path.Combine(temp.Path, "g.cfg")));
        Assert.Equal((0, false), (saves[0], prefs.GameSettingsSaved));
    }

    // #1551: a game held by Windows' error-reporting window is a crashed game: it is ended and the save goes on
    [Fact]
    public async Task AGameHeldByAnErrorReportingWindowDoesNotBlockTheSave()
    {
        using var temp = new TempDir("resurgence-test-");
        Write(Path.Combine(temp.Path, "g.cfg"), Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        using var client = new ProbeProcess();
        using var reporter = new ProbeProcess("WerFault");
        using var held = client.Start();
        using var window = reporter.Start($"-p {held.Id}");
        var (svc, prefs, saves, o) = Make(temp.Path, Config(client.Exe), e => GameFiles.ClientBlocks(e, reporterAge: TimeSpan.Zero, own: [held.Id]));

        Assert.True((await svc.SaveAsync(o with { Scene = 3 })).Ok);

        Assert.Equal(3, GameFiles.ReadGraphics(Path.Combine(temp.Path, "g.cfg")).Value!.Scene);
        Assert.True(held.WaitForExit(5000) && window.WaitForExit(5000));
        Assert.Equal((1, true), (saves[0], prefs.GameSettingsSaved));
    }

    // #1552: a windowless browser helper of the game that Windows will not let the launcher end is no reason to refuse the save
    [Fact]
    public async Task AWindowlessHelperThatCannotBeEndedDoesNotBlockTheSaveButTheMainProcessDoes()
    {
        using var temp = new TempDir("resurgence-test-");
        Write(Path.Combine(temp.Path, "g.cfg"), Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        using var client = new ProbeProcess();
        using var helper = client.Start("--type=gpu-process");
        var (svc, _, saves, o) = Make(temp.Path, Config(client.Exe), e => GameFiles.ClientBlocks(e, endDenied: id => id == helper.Id)); // Windows' refusal fed in: it depends on the account's rights
        try
        {
            Assert.True((await svc.SaveAsync(o with { Scene = 3 })).Ok);
            Assert.Equal(1, saves[0]);

            using var main = client.Start();
            Assert.Equal("GameSettings.ClientRunning", (await svc.SaveAsync(o with { Scene = 2 })).Error);
            Assert.Equal(3, GameFiles.ReadGraphics(Path.Combine(temp.Path, "g.cfg")).Value!.Scene);
        }
        finally { helper.Kill(true); }
    }

    [Theory]
    [InlineData("nosteam", false, true)]
    [InlineData(null, true, true)]
    public async Task TheFileOfTheComingModeIsWrittenBothWhenItIsUnknown(string? mode, bool steamFile, bool noSteamFile)
    {
        using var temp = new TempDir("resurgence-test-");
        var s = new Settings("1", "no-such-client.exe", "gSettings_steam_live.cfg", "o.bin");
        Assert.Equal("gSettings_live.cfg", s.GraphicsFileNoSteam);
        Assert.Null(Config().GraphicsFileNoSteam); // a name without "_steam": one file for both modes
        var (steam, noSteam) = (Path.Combine(temp.Path, "gSettings_steam_live.cfg"), Path.Combine(temp.Path, "gSettings_live.cfg"));
        Write(steam, Gfx);
        Write(noSteam, Gfx.Replace("1920 1080 60", "1280 720 30"));
        var svc = new GameSettingsService(s, new Prefs(), temp.Path, () => { }, () => mode);
        var read = await svc.ReadAsync();
        Assert.Equal(mode == "nosteam" ? 1280 : 1920, read.Options.Resolution.Width); // the file of the mode; the steam file when unknown
        Assert.True((await svc.SaveAsync(read.Options with { Scene = 3 })).Ok);
        Assert.Equal(steamFile, GameFiles.ReadGraphics(steam).Value!.Scene == 3);
        Assert.Equal(noSteamFile, GameFiles.ReadGraphics(noSteam).Value!.Scene == 3);
        Assert.Equal(mode == "nosteam" ? 30 : 60, GameFiles.ReadGraphics(mode == "nosteam" ? noSteam : steam).Value!.Hz); // what the dialog does not show stays
    }

    [Fact]
    public async Task TheStartWithSteamBoxSurvivesAReloadAndUncheckedWritesOnlyTheNoSteamFile()
    {
        using var temp = new TempDir("resurgence-test-");
        var s = new Settings("1", "no-such-client.exe", "gSettings_steam_live.cfg", "o.bin");
        var (steam, noSteam, json) = (Path.Combine(temp.Path, "gSettings_steam_live.cfg"), Path.Combine(temp.Path, "gSettings_live.cfg"), Path.Combine(temp.Path, "launcher.json"));
        Write(steam, Gfx);
        Write(noSteam, Gfx);
        var prefs = new Prefs();
        Assert.True(prefs.StartWithSteam); // checked by default
        var svc = new GameSettingsService(s, prefs, temp.Path, () => prefs.Save(json));
        var read = await svc.ReadAsync();
        Assert.True(read.Options.StartWithSteam);
        Assert.True((await svc.SaveAsync(read.Options with { Scene = 3, StartWithSteam = false })).Ok);
        Assert.False(Prefs.Load(json).StartWithSteam);
        Assert.Equal((false, true), (GameFiles.ReadGraphics(steam).Value!.Scene == 3, GameFiles.ReadGraphics(noSteam).Value!.Scene == 3));
        Assert.False((await new GameSettingsService(s, Prefs.Load(json), temp.Path, () => { }).ReadAsync()).Options.StartWithSteam);
    }

    // #1271: the box is checked by default and survives a reload through launcher.json
    [Fact]
    public async Task TheMinimizeLauncherBoxIsOnByDefaultAndSurvivesAReload()
    {
        using var temp = new TempDir("resurgence-test-");
        Write(Path.Combine(temp.Path, "g.cfg"), Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        var json = Path.Combine(temp.Path, "launcher.json");
        var prefs = new Prefs();
        var svc = new GameSettingsService(Config(), prefs, temp.Path, () => prefs.Save(json));
        var read = await svc.ReadAsync();
        Assert.True(read.Options.MinimizeLauncher);
        Assert.True((await svc.SaveAsync(read.Options with { MinimizeLauncher = false })).Ok);
        Assert.Contains("\"minimize_while_running\": false", File.ReadAllText(json));
        Assert.False((await new GameSettingsService(Config(), Prefs.Load(json), temp.Path, () => { }).ReadAsync()).Options.MinimizeLauncher);
    }

    // #1663: the PC check says why the PC cannot run the Performance renderer (only when it says no); reading the settings never asks it
    [Fact]
    public async Task TheRendererCheckSaysWhyThePcCannotRunTheVulkanRenderer()
    {
        using var temp = new TempDir("resurgence-test-");
        Write(Path.Combine(temp.Path, "g.cfg"), Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        const uint V13 = (1u << 22) | (3u << 12) | 215, V14 = (1u << 22) | (4u << 12);
        Task<RendererProblem?> Ask(Func<VulkanCheck>? check) => new GameSettingsService(Config(), new Prefs(), temp.Path, () => { }, vulkan: check).RendererAsync();
        Assert.Equal(new RendererProblem("no Vulkan 1.4 GPU (found: Intel HD 1.3.215)", true), await Ask(() => Vulkan.Pick([("Intel HD", V13, 1)])));
        Assert.Equal(new RendererProblem("no vulkan-1.dll on this PC", false), await Ask(() => new(null, 0, "no vulkan-1.dll on this PC")));
        Assert.Null(await Ask(() => Vulkan.Pick([("Radeon", V14, 2)])));
        Assert.Null(await Ask(null));
        // reading the settings (the dialog, the first-start check, the tutorial) never runs the check: a child process the first time
        var asked = false;
        var read = await new GameSettingsService(Config(), new Prefs(), temp.Path, () => { }, vulkan: () => { asked = true; return new(null, 0, "no"); }).ReadAsync();
        Assert.Null(read.Error);
        Assert.False(asked);
    }

    // #1637: the Vulkan renderer's box is off by default and, once checked, survives a reload; checking it again after the launcher turned it off by itself clears the reason
    [Fact]
    public async Task TheVulkanRendererBoxIsOnByDefaultAndCheckingItAgainClearsTheFallbackReason()
    {
        using var temp = new TempDir("resurgence-test-");
        Write(Path.Combine(temp.Path, "g.cfg"), Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        var json = Path.Combine(temp.Path, "launcher.json");
        var prefs = new Prefs();
        var svc = new GameSettingsService(Config(), prefs, temp.Path, () => prefs.Save(json));
        var read = await svc.ReadAsync();
        Assert.False(read.Options.Dxvk);
        Assert.True((await svc.SaveAsync(read.Options with { Dxvk = true })).Ok);
        Assert.Contains("\"dxvk_opt_in\": true", File.ReadAllText(json));
        Assert.True((await new GameSettingsService(Config(), Prefs.Load(json), temp.Path, () => { }).ReadAsync()).Options.Dxvk);
        Assert.True((await svc.SaveAsync(read.Options with { Dxvk = false })).Ok);
        Assert.False((await new GameSettingsService(Config(), Prefs.Load(json), temp.Path, () => { }).ReadAsync()).Options.Dxvk);
        // the launcher turned it off by itself (a start that closed); saving the dialog with the box still unchecked keeps the reason, checking it clears it
        prefs.DxvkFallback = "the game closed 3 s after its start (exit code 3221225477, crash)";
        Assert.True((await svc.SaveAsync(read.Options with { Dxvk = false })).Ok);
        Assert.NotNull(prefs.DxvkFallback);
        Assert.True((await svc.SaveAsync(read.Options with { Dxvk = true })).Ok);
        Assert.Null(prefs.DxvkFallback);
        Assert.True(Prefs.Load(json).Dxvk);
    }

    [Fact]
    public async Task AMissingFileOfTheOtherModeIsCreatedWhenBothAreWritten()
    {
        using var temp = new TempDir("resurgence-test-");
        var s = new Settings("1", "no-such-client.exe", "gSettings_steam_live.cfg", "o.bin");
        Write(Path.Combine(temp.Path, "gSettings_steam_live.cfg"), Gfx);
        var svc = new GameSettingsService(s, new Prefs(), temp.Path, () => { });
        Assert.True((await svc.SaveAsync((await svc.ReadAsync()).Options with { Scene = 3 })).Ok);
        Assert.Equal(3, GameFiles.ReadGraphics(Path.Combine(temp.Path, "gSettings_live.cfg")).Value!.Scene);
        Write(Path.Combine(temp.Path, "gSettings_live.cfg"), "not a settings file");
        Assert.Equal("GameSettings.BadFormat", (await svc.SaveAsync((await svc.ReadAsync()).Options)).Error);
    }

    // #1648: the 10th line of the graphics file is the contextual help switch (the game applies it over the options file's key): 0 off, any other number on, no number or no line hides it
    [Theory]
    [InlineData("0\n", false)]
    [InlineData("1\n", true)]
    [InlineData("2\n", true)]
    [InlineData("x\n", null)]
    [InlineData("", null)]
    public void TheContextualHelpLineIsRead(string line, bool? expected)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx + line);
        Assert.Equal(expected, GameSettingsService.ToOptions(GameFiles.ReadGraphics(g).Value!, DisplayMode.Windowed).ContextualHelp);
    }

    [Theory]
    [InlineData("0", true, "1")]
    [InlineData("1", false, "0")]
    [InlineData("2", true, "2")]
    [InlineData("2", false, "0")]
    [InlineData("0", false, "0")]
    public async Task TheContextualHelpLineIsWrittenOnlyOnARealChangeAndReadBack(string before, bool on, string after)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx + before + "\n0\nrest\n");
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        var (svc, _, _, o) = Make(temp.Path, Config());
        Assert.True((await svc.SaveAsync(o with { ContextualHelp = on })).Ok);
        Assert.Equal(Gfx + after + "\n0\nrest\n", Bytes(g));
        Assert.Equal(Opt, Bytes(Path.Combine(temp.Path, "o.bin"))); // the options file's key is no longer the switch
        Assert.Equal(on, (await svc.ReadAsync()).Options.ContextualHelp);
    }

    [Fact]
    public async Task TheContextualHelpSwitchIsSavedInBothGraphicsFilesAndOfferedWithoutAnOptionsFile()
    {
        using var temp = new TempDir("resurgence-test-");
        var s = new Settings("1", "no-such-client.exe", "gSettings_steam_live.cfg");
        var (steam, noSteam) = (Path.Combine(temp.Path, "gSettings_steam_live.cfg"), Path.Combine(temp.Path, "gSettings_live.cfg"));
        Write(steam, Gfx + "0\n");
        Write(noSteam, Gfx + "0\n");
        var svc = new GameSettingsService(s, new Prefs(), temp.Path, () => { });
        var read = await svc.ReadAsync();
        Assert.False(read.Options.ContextualHelp);
        Assert.True((await svc.SaveAsync(read.Options with { ContextualHelp = true })).Ok);
        Assert.Equal((1, 1), (GameFiles.ReadGraphics(steam).Value!.ContextualHelp, GameFiles.ReadGraphics(noSteam).Value!.ContextualHelp));
    }

    // a graphics file that Save creates has the hints on unless the dialog says otherwise
    [Theory]
    [InlineData(null, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ACreatedGraphicsFileHasTheContextualHelpSwitchOn(bool? choice, int line)
    {
        using var temp = new TempDir("resurgence-test-");
        var s = new Settings("1", "no-such-client.exe", "g.cfg");
        var svc = new GameSettingsService(s, new Prefs(), temp.Path, () => { });
        var read = await svc.ReadAsync();
        Assert.True(read.Options.ContextualHelp);
        Assert.True((await svc.SaveAsync(read.Options with { ContextualHelp = choice ?? read.Options.ContextualHelp })).Ok);
        Assert.Equal(line, GameFiles.ReadGraphics(Path.Combine(temp.Path, "g.cfg")).Value!.ContextualHelp);
    }

    // the game's file of fewer than 10 lines gets no line
    [Fact]
    public async Task AFileWithoutTheContextualHelpLineIsLeftAlone()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx);
        var (svc, _, _, o) = Make(temp.Path, Config());
        Assert.Null(o.ContextualHelp);
        Assert.True((await svc.SaveAsync(o with { ContextualHelp = true })).Ok);
        Assert.Equal(Gfx, Bytes(g));
    }

    [Fact]
    public async Task AReadOnlyGraphicsFileIsSaveFailed()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        var (svc, prefs, saves, o) = Make(temp.Path, Config());
        File.SetAttributes(g, FileAttributes.ReadOnly);
        try
        {
            Assert.Equal("GameSettings.SaveFailed", (await svc.SaveAsync(o with { Scene = 3 })).Error);
            Assert.Equal(Gfx, Bytes(g));
            Assert.Equal((0, false), (saves[0], prefs.GameSettingsSaved));
        }
        finally
        {
            File.SetAttributes(g, FileAttributes.Normal);
            if (File.Exists(g + GameFiles.BackupSuffix)) File.SetAttributes(g + GameFiles.BackupSuffix, FileAttributes.Normal); // the copy inherits the attribute
        }
    }

    // fixed: this said "Missing" for a file that is there but not in the known format
    [Fact]
    public async Task AMalformedGraphicsFileIsBadFormatAndNotMissing()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx);
        Write(Path.Combine(temp.Path, "o.bin"), Opt);
        var (svc, _, _, o) = Make(temp.Path, Config());
        Write(g, Gfx.Replace("129", "130"));
        Assert.Equal("GameSettings.BadFormat", (await svc.SaveAsync(o)).Error);
    }

    // #652: the game never writes the graphics file, so a missing one opens on defaults and Save creates it
    [Fact]
    public async Task AMissingGraphicsFileOpensOnDefaultsAndSaveCreatesIt()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        var svc = new GameSettingsService(Config(), new Prefs(), temp.Path, () => { });
        var read = await svc.ReadAsync();
        Assert.Null(read.Error);
        Assert.False(File.Exists(g));
        Assert.True((await svc.SaveAsync(read.Options with { Display = DisplayMode.Fullscreen, Resolution = new(1600, 900, 144), Scene = 3 })).Ok);
        Assert.Equal("129\r\n1\r\n1600 900 144\r\n3\r\n1\r\n1\r\n0\r\n0\r\n1\r\n1\r\n0\r\n0\r\n", Bytes(g));
        Assert.True((await svc.ReadAsync()).Options is { Display: DisplayMode.Fullscreen, Scene: 3, Resolution: { Width: 1600, Height: 900, Hz: 144 } });
    }

    static readonly Func<(int W, int H, int Hz)?> Monitor = () => (2560, 1440, 144);

    // #810: Borderless runs windowed at the monitor's size, only Fullscreen writes the fullscreen flag; the mode is kept in launcher.json
    [Theory]
    [InlineData(DisplayMode.Borderless, "0\n2560 1440 144\n")]
    [InlineData(DisplayMode.Fullscreen, "1\n1600 900 60\n")]
    [InlineData(DisplayMode.Windowed, "0\n1600 900 60\n")]
    public async Task EachDisplayModeWritesItsFileAndIsKeptInThePrefs(DisplayMode mode, string lines)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx);
        var prefs = new Prefs();
        var svc = new GameSettingsService(Config(), prefs, temp.Path, () => { }, monitor: Monitor);
        Assert.True((await svc.SaveAsync((await svc.ReadAsync()).Options with { Display = mode, Resolution = new(1600, 900, 60) })).Ok);
        Assert.Equal("129\n" + lines + "2\n0\n0\n0\n0\n0\n", Bytes(g));
        var json = Path.Combine(temp.Path, "launcher.json");
        prefs.Save(json);
        Assert.Contains($"\"display_mode\": \"{mode.ToString().ToLowerInvariant()}\"", File.ReadAllText(json));
        Assert.Equal(mode, Prefs.Load(json).DisplayMode);
        Assert.Equal(mode, (await new GameSettingsService(Config(), Prefs.Load(json), temp.Path, () => { }, monitor: Monitor).ReadAsync()).Options.Display);
        // a value this launcher does not know is no choice, and the rest of the file stays
        File.WriteAllText(json, """{ "display_mode": "stretched", "steam_option_set": "x" }""");
        Assert.Equal(((DisplayMode?)null, (string?)"x"), (Prefs.Load(json).DisplayMode, Prefs.Load(json).SteamOptionSet));
    }

    // #810: before the player's choice a file that says fullscreen (or none) shows Borderless at the monitor's size, a windowed one Windowed
    [Theory]
    [InlineData("1", DisplayMode.Borderless)]
    [InlineData("0", DisplayMode.Windowed)]
    [InlineData(null, DisplayMode.Borderless)]
    public async Task BeforeAChoiceAFullscreenFileShowsBorderless(string? fullscreen, DisplayMode shown)
    {
        using var temp = new TempDir("resurgence-test-");
        if (fullscreen is not null) Write(Path.Combine(temp.Path, "g.cfg"), Gfx.Replace("129\n0\n", $"129\n{fullscreen}\n"));
        var read = await new GameSettingsService(Config(), new Prefs(), temp.Path, () => { }, monitor: Monitor).ReadAsync();
        Assert.Equal(shown, read.Options.Display);
        Assert.Equal(shown == DisplayMode.Borderless ? new Resolution(2560, 1440, 144) : new Resolution(1920, 1080, 60), read.Options.Resolution);
    }

    // #810: a Borderless start writes the start's file windowed at the monitor's size (creates a missing one); the mode before a choice becomes the choice; the other modes leave the file alone
    [Fact]
    public void ABorderlessStartWritesTheFileWindowedAtTheMonitorsSize()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        var exclusive = Gfx.Replace("129\n0\n", "129\n1\n");
        Write(g, exclusive);
        var prefs = new Prefs();
        var saves = 0;
        var svc = new GameSettingsService(Config(), prefs, temp.Path, () => saves++, monitor: Monitor);
        Assert.Equal((true, (string?)null), svc.PrepareStart(true));
        Assert.Equal("129\n0\n2560 1440 144\n2\n0\n0\n0\n0\n0\n", Bytes(g));
        Assert.Equal((DisplayMode.Borderless, 1), (prefs.DisplayMode, saves));
        Assert.Equal((true, (string?)null), svc.PrepareStart(false));
        Assert.Equal(1, saves); // the choice is saved once

        foreach (var other in new[] { DisplayMode.Fullscreen, DisplayMode.Windowed })
        {
            prefs.DisplayMode = other;
            Write(g, exclusive);
            Assert.Equal((false, (string?)null), svc.PrepareStart(true));
            Assert.Equal(exclusive, Bytes(g));
        }

        File.Delete(g);
        Assert.Equal((true, (string?)null), new GameSettingsService(Config(), new Prefs(), temp.Path, () => { }, monitor: Monitor).PrepareStart(true));
        Assert.Equal("129\r\n0\r\n2560 1440 144\r\n1\r\n1\r\n1\r\n0\r\n0\r\n1\r\n1\r\n0\r\n0\r\n", Bytes(g));

        // a file that cannot be written: its error, and the window is left as the game makes it
        Write(g, "not a settings file");
        var (borderless, error) = new GameSettingsService(Config(), new Prefs { DisplayMode = DisplayMode.Borderless }, temp.Path, () => { }, monitor: Monitor).PrepareStart(true);
        Assert.True(!borderless && error is not null);
    }

    // #1679: a start that runs on DXVK writes at most 4x MSAA into the file, in every display mode; a native start and a file at 4x or below are left alone
    [Theory]
    [InlineData(DisplayMode.Borderless, true, 3, 2)]
    [InlineData(DisplayMode.Windowed, true, 3, 2)]
    [InlineData(DisplayMode.Fullscreen, true, 3, 2)]
    [InlineData(DisplayMode.Windowed, true, 2, 2)]
    [InlineData(DisplayMode.Windowed, true, 1, 1)]
    [InlineData(DisplayMode.Borderless, false, 3, 3)]
    [InlineData(DisplayMode.Windowed, false, 3, 3)]
    public void ADxvkStartWritesAtMost4xMsaa(DisplayMode mode, bool dxvk, int stored, int written)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, $"129\n0\n1920 1080 60\n2\n0\n0\n{stored}\n0\n0\n");
        var svc = new GameSettingsService(Config(), new Prefs { DisplayMode = mode }, temp.Path, () => { }, monitor: Monitor, dxvkOn: () => dxvk);
        svc.PrepareStart(true);
        Assert.Equal(written, GameFiles.ReadGraphics(g).Value!.Msaa);
    }

    // #1679 end to end with the real decision: a PC that opted in but that the Vulkan check rejects starts native and keeps 8x on disk; one the check accepts is held to 4x
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    public void TheFileIsCappedOnlyWhenTheStartReallyRunsOnDxvk(bool pcCanRunIt, int written)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, "129\n0\n1920 1080 60\n2\n0\n0\n3\n0\n0\n");
        var prefs = new Prefs { Dxvk = true, DisplayMode = DisplayMode.Windowed };
        var dxvk = DxvkTests.Make(prefs, temp.Path, vulkan: () => pcCanRunIt ? DxvkTests.Gpu : new(null, 0, "no Vulkan 1.4 GPU (found: Old GPU 1.3.215)"));
        dxvk.Prepare(Path.Combine(temp.Path, "game"));
        new GameSettingsService(Config(), prefs, temp.Path, () => { }, monitor: Monitor, dxvkOn: () => dxvk.Last is { RunsOnDxvk: true }).PrepareStart(true);
        Assert.Equal(written, GameFiles.ReadGraphics(g).Value!.Msaa);
    }

    // #825: the game's language is the player's choice; before one, the launcher's language when the game has it, else English
    [Theory]
    [InlineData("fr", "fr_FR")]
    [InlineData("pt-BR", "pt_BR")]
    [InlineData("pt-PT", "pt_PT")]
    [InlineData("nb", "nb_NO")]
    public async Task TheGamesLanguageDefaultsToTheLaunchersAndTheChoiceIsSaved(string launcher, string expected)
    {
        var prefs = new Prefs { Language = launcher };
        var saves = 0;
        var svc = new GameSettingsService(Config(), prefs, Path.GetTempPath(), () => saves++);
        Assert.Equal(expected, await svc.LanguageAsync());
        await svc.SetLanguageAsync("ru_RU");
        Assert.Equal(("ru_RU", "ru_RU", 1), (await svc.LanguageAsync(), prefs.GameLanguage, saves));  // the choice wins over the launcher's language
        await svc.SetLanguageAsync("xx_XX");                                                            // not the game's: no choice again
        Assert.Null(prefs.GameLanguage);
        Assert.Equal(2, saves);
    }

    [Fact]
    public void TheGamesLanguageIsInLauncherJson()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        new Prefs { GameLanguage = "de_DE" }.Save(path);
        Assert.Contains("\"game_language\": \"de_DE\"", File.ReadAllText(path));
        Assert.Equal("de_DE", Prefs.Load(path).GameLanguage);
        Assert.Null(new Prefs().GameLanguage);
    }

    // #1972: the page size is the launcher's own setting; only 100, 125 and 150 are taken
    [Fact]
    public async Task ThePageSizeIsSavedInLauncherJsonAndOnlyTheOfferedSizesAreTaken()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        Write(Path.Combine(temp.Path, "g.cfg"), Gfx);
        var (svc, prefs, _, options) = Make(temp.Path, Config());
        Assert.Equal(100, (await svc.ReadAsync()).Options.PageSize);
        Assert.True((await svc.SaveAsync(options with { PageSize = 150 })).Ok);
        Assert.Equal(150, (await svc.ReadAsync()).Options.PageSize);
        prefs.Save(path);
        Assert.Equal(150, Prefs.Load(path).PageSize);
        File.WriteAllText(path, "{\"page_size\": 175}");
        Assert.Equal(100, Prefs.Load(path).PageSize);
    }

    // #930: the host's last choice of a game language (a launcher language code) is remembered; none before the first choice, and a code the launcher does not have is no choice
    [Fact]
    public async Task TheHostLanguageIsNoneUntilChosenThenSavedAndKeptInLauncherJson()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        var prefs = new Prefs { Language = "fr" };
        var saves = 0;
        var svc = new GameSettingsService(Config(), prefs, temp.Path, () => { saves++; prefs.Save(path); });
        Assert.Null(await svc.HostLanguageAsync());  // the form then opens with the launcher's language
        await svc.SetHostLanguageAsync("pt-br");  // stored as the launcher spells it
        Assert.Equal(("pt-BR", 1), (await svc.HostLanguageAsync(), saves));
        Assert.Contains("\"host_language\": \"pt-BR\"", File.ReadAllText(path));
        Assert.Equal("pt-BR", await new GameSettingsService(Config(), Prefs.Load(path), temp.Path, () => { }).HostLanguageAsync());  // read back at the next start
        await svc.SetHostLanguageAsync("xx");
        Assert.Null(await svc.HostLanguageAsync());
    }

    // #1658: the reserve, start and start time of the last hunt are none until one started, then saved in launcher.json and read back at the next start; a launcher.json written before has no last start
    [Fact]
    public async Task TheLastStartIsNoneUntilAHuntStartedThenSavedAndKeptInLauncherJson()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        File.WriteAllText(path, """{ "language": "fr", "host_language": "de" }""");  // an install of before
        var prefs = Prefs.Load(path);
        var saves = 0;
        var svc = new GameSettingsService(Config(), prefs, temp.Path, () => { saves++; prefs.Save(path); });
        Assert.Null(await svc.LastStartAsync());
        await svc.SetLastStartAsync(new(4, 102, 7));
        Assert.Equal((new LastStart(4, 102, 7), 1), (await svc.LastStartAsync(), saves));
        Assert.Contains("\"last_start\": {", File.ReadAllText(path));
        Assert.Equal(new LastStart(4, 102, 7), await new GameSettingsService(Config(), Prefs.Load(path), temp.Path, () => { }).LastStartAsync());  // read back at the next start
        Assert.Equal(("fr", "de"), (Prefs.Load(path).Language, Prefs.Load(path).HostLanguage));  // the rest of the file is kept
    }

    // #934: the 11th line of the graphics file is the extended audio memory switch: 0 off, any other number on, no number or no line hides it
    [Theory]
    [InlineData("0\n", false)]
    [InlineData("1\n", true)]
    [InlineData("2\n", true)]
    [InlineData("x\n", null)]
    [InlineData("", null)]
    public void TheExtendedAudioLineIsRead(string line, bool? expected)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx + "0\n" + line);
        Assert.Equal(expected, GameSettingsService.ToOptions(GameFiles.ReadGraphics(g).Value!, DisplayMode.Windowed).ExtendedAudio);
    }

    [Theory]
    [InlineData("0", true, "1")]
    [InlineData("1", false, "0")]
    [InlineData("2", true, "2")]
    [InlineData("2", false, "0")]
    [InlineData("0", false, "0")]
    public async Task TheExtendedAudioLineIsWrittenOnlyOnARealChange(string before, bool on, string after)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx + "0\n" + before + "\n0\n");
        var (svc, _, _, o) = Make(temp.Path, Config());
        Assert.True((await svc.SaveAsync(o with { ExtendedAudio = on })).Ok);
        Assert.Equal(Gfx + "0\n" + after + "\n0\n", Bytes(g));
    }

    // a graphics file that Save creates (mode unknown, one of the two missing) takes the player's choice, not 0
    [Fact]
    public async Task ACreatedGraphicsFileTakesTheExtendedAudioSwitch()
    {
        using var temp = new TempDir("resurgence-test-");
        var s = new Settings("1", "no-such-client.exe", "gSettings_steam_live.cfg", "o.bin");
        var (steam, noSteam) = (Path.Combine(temp.Path, "gSettings_steam_live.cfg"), Path.Combine(temp.Path, "gSettings_live.cfg"));
        Write(steam, Gfx + "0\n1\n0\n");
        var svc = new GameSettingsService(s, new Prefs(), temp.Path, () => { });
        var read = await svc.ReadAsync();
        Assert.True(read.Options.ExtendedAudio);
        Assert.True((await svc.SaveAsync(read.Options)).Ok);
        Assert.Equal((1, 1), (GameFiles.ReadGraphics(steam).Value!.ExtendedAudio, GameFiles.ReadGraphics(noSteam).Value!.ExtendedAudio));
    }

    [Fact]
    public async Task AFileWithoutTheExtendedAudioLineIsLeftAlone()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = Path.Combine(temp.Path, "g.cfg");
        Write(g, Gfx + "0\n");
        var (svc, _, _, o) = Make(temp.Path, Config());
        Assert.Null(o.ExtendedAudio);
        Assert.True((await svc.SaveAsync(o with { ExtendedAudio = true })).Ok);
        Assert.Equal(Gfx + "0\n", Bytes(g));
    }
}
