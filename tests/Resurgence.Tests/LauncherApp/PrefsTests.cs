using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

public class PrefsTests
{
    [Fact]
    public void PrefsRoundTripAndLanguagePick()
    {
        using var temp = new TempDir("resurgence-test-");
        var root = temp.Path;
        var path = Path.Combine(root, "prefs", "launcher.json");
        Assert.True(Prefs.Load(path).Language == "", "no launcher.json: defaults");
        Assert.False(Prefs.Load(path).DisableGpu, "hardware acceleration stays on until the player accepts the restart without it");
        new Prefs { Language = "fr", GameFolder = @"C:\x y", DisableGpu = true, Window = new(-1900, 20, 1296, 799, true) }.Save(path);
        var p = Prefs.Load(path);
        Assert.True(p is { Language: "fr", GameFolder: @"C:\x y", DisableGpu: true, Window: (-1900, 20, 1296, 799, true) }, "launcher.json round trip");
        File.WriteAllText(path, "{ not json");
        Assert.True(Prefs.Load(path).Language == "", "damaged launcher.json: defaults");
        Assert.True(App.Pick("fr", "en") == "fr" && App.Pick("", "fr") == "fr" && App.Pick("xx", "fr") == "fr" && App.Pick("pt-BR", "en") == "pt-BR" && App.Pick("", "de-AT") == "de" && App.Pick("", "pt-PT") == "pt-PT" && App.Pick("", "pt") == "pt-BR" && App.Pick("", "nb-NO") == "nb" && App.Pick("", "no") == "nb" && App.Pick("", "ru") == "ru" && App.Pick("", "ja") == "en" && App.Pick(null, "es-MX") == "es", "language: saved choice, else Windows language (any region), else English");
    }

    // PL7: a renamed key silently resets every player's choices
    [Fact]
    public void TheFileHoldsTheDocumentedKeysAndNoHalfFile()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        new Prefs { Language = "fr", GameFolder = "x", GameSettingsSaved = true }.Save(path);
        var keys = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.EnumerateObject().Select(p => p.Name);
        Assert.Equal(["language", "game_folder", "start_with_steam", "minimize_while_running", "dxvk_opt_in", "dxvk_fallback", "card_lost", "dxvk_written", "mods_ignored", "mods_answer", "direct_host", "compression", "game_settings_saved", "game_language", "host_language", "page_size", "last_start", "display_mode", "steam_option_set", "steam_option_before", "steam_option_file", "steam_option_asked", "steam_option_never", "report_consent", "report_text", "report_without_dump", "window", "disable_gpu", "gamma_originals", "old_setup_cleanup", "closed_failed", "closed_fetched", "closed_reported", "skip_patches"], keys);
        Assert.False(File.Exists(path + ".part"));
        File.WriteAllText(path, "null");
        Assert.Equal("", Prefs.Load(path).Language);
    }

    // DXVK went back to opt-in: the "dxvk": true every 0.62.0 launcher.json holds must not turn it on
    [Fact]
    public void TheOldDxvkKeyDoesNotTurnTheRendererOn()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        File.WriteAllText(path, """{"language":"fr","dxvk":true}""");
        Assert.False(Prefs.Load(path).Dxvk);
        File.WriteAllText(path, """{"dxvk_opt_in":true}""");
        Assert.True(Prefs.Load(path).Dxvk);
    }

    // #1143, #1534, #1724: the Game settings' remote kill box, the never-wired close-on-start preference and the closed event banner (`dismissed_event`) are gone: a launcher.json that still has their keys loads, the other choices kept, and the next save drops the keys
    [Fact]
    public void ALauncherJsonWithTheRemovedKeysStillLoads()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        File.WriteAllText(path, "{ \"language\": \"fr\", \"remote_kill\": true, \"close_on_game_start\": true, \"dismissed_event\": \"halloween_2026\", \"game_settings_saved\": true }");
        var p = Prefs.Load(path);
        Assert.True(p is { Language: "fr", GameSettingsSaved: true });
        p.Save(path);
        Assert.DoesNotContain("remote_kill", File.ReadAllText(path));
        Assert.DoesNotContain("close_on_game_start", File.ReadAllText(path));
        Assert.DoesNotContain("dismissed_event", File.ReadAllText(path));
    }

    // #1683: the problem report tells "no launcher.json" from "unreadable"; Load still falls back to the defaults
    [Fact]
    public void ReadTellsAMissingFileFromAnUnreadableOne()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        Assert.Null(Prefs.Read(path));
        Assert.Null(Prefs.Read(Path.Combine(temp.Path, "no-folder", "launcher.json")));
        File.WriteAllText(path, "{ \"language\": \"fr\" }");
        Assert.Equal("fr", Prefs.Read(path)!.Language);
        foreach (var damaged in new[] { "{ not json", "null", "[]" })
        {
            File.WriteAllText(path, damaged);
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => Prefs.Read(path));
            Assert.Equal("", Prefs.Load(path).Language);
        }
    }

    // #1149: a second launcher reading launcher.json at its start, an antivirus scan, the search indexer: readers share write and delete
    [Fact]
    public void ASaveIsKeptWhileAReaderHoldsTheFileOpen()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        new Prefs { Language = "fr" }.Save(path);
        using (FileSwap.OpenRead(path)) new Prefs { Language = "de" }.Save(path);
        Assert.Equal("de", Prefs.Load(path).Language);
    }

    [Fact]
    public void AFailedSaveIsLoggedOnceAndTheEnvNeverThrows()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "launcher.json");
        new Prefs { Language = "fr" }.Save(path);
        var log = new LauncherLog(Path.Combine(temp.Path, "launcher.log"));
        var env = new LauncherEnv(path, log);
        env.Prefs.Language = "de";
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            env.Save();
            env.Save();
            Assert.True(env.SaveFailed);
        }
        Assert.Single(File.ReadAllLines(log.FilePath), l => l.Contains("launcher.json was not saved"));
        env.Save();
        Assert.False(env.SaveFailed);
        Assert.Equal("de", Prefs.Load(path).Language);
    }

    // a window saved on a second monitor that is gone, or dragged almost off screen, must not open where nobody can reach it
    [Fact]
    public void ASavedPlaceCountsOnlyWhenItsTitleBarIsOnScreen()
    {
        var screen = new System.Windows.Rect(0, 0, 1920, 1080);
        Assert.True(new WindowPlace(100, 100, 1296, 799, false).OnScreen(screen), "on the screen");
        Assert.True(new WindowPlace(-1150, 0, 1296, 799, false).OnScreen(screen), "146 units of the title bar still on the screen");
        Assert.False(new WindowPlace(-1220, 0, 1296, 799, false).OnScreen(screen), "76 units left: too little to grab");
        Assert.False(new WindowPlace(2000, 100, 1296, 799, false).OnScreen(screen), "on a second monitor that is gone");
        Assert.False(new WindowPlace(100, 1050, 1296, 799, false).OnScreen(screen), "title bar below the screen's bottom");
        Assert.False(new WindowPlace(100, 100, 1296, -1, false).OnScreen(screen), "a damaged height: the default, never a window that cannot open");
        Assert.False(new WindowPlace(double.NaN, 100, 1296, 799, false).OnScreen(screen), "a damaged position: the default");
    }
}
