using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The staging profile (#1806): every name the real launcher and a staging launcher could share differs, and the default profile's names are the ones the launcher always had.</summary>
public sealed class LauncherProfileTests : IDisposable
{
    readonly TempDir tmp = new("profile-");

    public void Dispose() => tmp.Dispose();

    static readonly LauncherProfile Real = new(false), Staging = new(true);

    [Fact]
    public void TheDefaultProfileKeepsTheNamesTheLauncherAlwaysHad()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Assert.Equal(Path.Combine(appData, "hunter-resurgence"), Real.DataDir);
        Assert.Equal(Path.Combine(appData, "hunter-resurgence", "launcher.json"), Real.PrefsPath);
        Assert.Equal("hunter-resurgence-launcher", Real.Instance);
        Assert.Equal("HunterResurgence.Device", Real.DeviceKeyName);
        Assert.Null(Real.WebViewFolder); // the browser's own default, as before
        Assert.Equal(Path.Combine(Path.GetTempPath(), "hunter-resurgence"), Real.ReportFolder);
    }

    // #1833: a test that resolved the Windows user's folders would write the player's launcher log and read the player's session
    [Fact]
    public void TheTestsRunOnTheSandboxProfileNeverOnTheWindowsUsersFolders()
    {
        Assert.Equal(Sandbox.Root, LauncherProfile.Current.Root);
        var inside = new[] { Prefs.DefaultPath, LauncherLog.Default.FilePath, LauncherProfile.Current.DataDir, LauncherProfile.Current.ReportFolder, LauncherProfile.Current.WebViewFolder, LauncherProfile.Current.ContentDir }
            .Where(p => p is not null && !Path.GetFullPath(p).StartsWith(Sandbox.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(inside);
    }

    [Fact]
    public void EveryNameOfTheStagingProfileDiffersFromTheDefaultOne()
    {
        Assert.NotEqual(Real.DataDir, Staging.DataDir);
        Assert.NotEqual(Real.PrefsPath, Staging.PrefsPath);
        Assert.NotEqual(Real.Instance, Staging.Instance); // the "show" event is built from it
        Assert.NotEqual(Real.DeviceKeyName, Staging.DeviceKeyName);
        Assert.NotNull(Staging.WebViewFolder);
        Assert.NotEqual(Real.ReportFolder, Staging.ReportFolder);
        Assert.NotEqual(Real.ContentDir, Staging.ContentDir);
    }

    [Fact]
    public void TheStagingFoldersAreSiblingsOfTheRealOnesSoDeletingOneNeverReachesTheOther()
    {
        static bool Inside(string folder, string parent) => folder.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        Assert.False(Inside(Staging.DataDir, Real.DataDir));
        Assert.False(Inside(Real.DataDir, Staging.DataDir));
        Assert.False(Inside(Staging.ReportFolder, Real.ReportFolder));
        Assert.False(Inside(Staging.WebViewFolder!, Real.DataDir));
        Assert.Equal(Path.Combine(Staging.DataDir, "launcher.json"), Staging.PrefsPath);
    }

    [Theory]
    [InlineData("""{ "profile": "staging" }""", true)]
    [InlineData("""{ "profile": "Staging" }""", false)]
    [InlineData("""{ "profile": "production" }""", false)]
    [InlineData("""{ "profile": "<profile>" }""", false)]
    [InlineData("""{ "profile": "" }""", false)]
    [InlineData("""{ "server_url": "https://example.test" }""", false)]
    public void OnlyTheValueStagingMakesTheStagingProfile(string json, bool staging)
    {
        var path = Path.Combine(tmp.Path, "settings.json");
        File.WriteAllText(path, json);
        Assert.Equal(staging, Settings.Load(path).Staging);
    }

    [Fact]
    public void AStagingBuildWithoutGraphicsFileNamesNoGraphicsFileForAnyMode()
    {
        var path = Path.Combine(tmp.Path, "settings.json");
        File.WriteAllText(path, """{ "steam_app_id": "4711", "client_exe": "game\\client.exe", "server_url": "https://staging.example.test", "profile": "staging" }""");
        var s = Settings.Load(path);
        Assert.True(s.Staging);
        Assert.Null(s.GraphicsFile);
        Assert.Empty(s.StartGraphicsFiles(null));
        Assert.Empty(s.StartGraphicsFiles("nosteam"));
        Assert.Null(GameFiles.CarryGraphics(s, tmp.Path, true));
        Assert.Equal((false, null), new GameSettingsService(s, new Prefs(), tmp.Path, () => { }).PrepareStart(true));
        Assert.Empty(Directory.EnumerateFileSystemEntries(tmp.Path).Where(f => !f.EndsWith("settings.json")));
    }

    [Fact]
    public void ALauncherOfTheOtherProfileIsNeitherAnOldProgramNorAnOldFolder()
    {
        var real = Path.Combine(tmp.Path, "installed", "resurgence-launcher.exe").Also(Files.Touch);
        var staging = Path.Combine(tmp.Path, "staging", "resurgence-launcher.exe").Also(Files.Touch);
        Files.Write(Path.Combine(tmp.Path, "staging", "settings.json"), """{ "profile": "staging" }""");
        var unpacked = Path.Combine(tmp.Path, "unpacked", "resurgence-launcher.exe").Also(Files.Touch);
        var otherStaging = Path.Combine(tmp.Path, "other-staging", "resurgence-launcher.exe").Also(Files.Touch);
        Files.Write(Path.Combine(tmp.Path, "other-staging", "settings.json"), """{ "profile": "staging" }""");

        Assert.False(Cleanup.IsOld(staging, real)); // the real launcher's first start leaves a running staging launcher alone
        Assert.True(Cleanup.IsOld(unpacked, real));
        Assert.False(Cleanup.IsOld(real, staging));
        Assert.True(Cleanup.IsOld(otherStaging, staging)); // an older copy of the same profile is still old

        var downloads = Path.Combine(tmp.Path, "Downloads");
        Files.Touch(Path.Combine(downloads, "launcher-win-x64", "resurgence-launcher.exe"));
        Assert.Equal([Path.Combine(downloads, "launcher-win-x64")], Cleanup.Folders([downloads], real));
        Files.Write(Path.Combine(downloads, "launcher-win-x64", "settings.json"), """{ "profile": "staging" }""");
        Assert.Empty(Cleanup.Folders([downloads], real));
    }

    [Fact]
    public void ANullOrNonStringValueReadsAsMissingInsteadOfThrowing()
    {
        var path = Path.Combine(tmp.Path, "settings.json");
        File.WriteAllText(path, """{ "steam_app_id": null, "client_exe": null, "server_url": null, "profile": null }""");
        Assert.Equal(new Settings(null, null), Settings.Load(path));
        File.WriteAllText(path, """{ "profile": "staging", "client_exe": 5 }"""); // not all strings: the whole file reads as damaged, as before
        Assert.Equal(new Settings(null, null), Settings.Load(path));
    }

    /// <summary>What publish.cmd runs to decide whether a settings.json may be packed (0 the real launcher, 1 staging, 2 unreadable).</summary>
    static int ProfileCheck(string file)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Repo.Path(".github", "scripts", "profile-check.ps1"), file },
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    [Theory]
    [InlineData("{ \"profile\":\t\"staging\" }", "utf8", 1)]
    [InlineData("{ \"profile\":\r\n  \"staging\" }", "utf8", 1)]
    [InlineData("{ \"\\u0070rofile\": \"staging\" }", "utf8", 1)]
    [InlineData("{ \"profile\": \"staging\" }", "utf8bom", 1)]
    [InlineData("{ \"profile\": \"staging\" }", "utf16", 1)]
    [InlineData("{ \"profile\": \"production\", \"link\": \"staging\" }", "utf8", 0)]
    [InlineData("{ \"profile\": \"production\" }", "utf16", 0)]
    [InlineData("{ \"server_url\": \"https://example.test\" }", "utf8", 0)]
    [InlineData("{ \"profile\": \"staging\"", "utf8", 2)]
    [InlineData("", "utf8", 2)]
    [InlineData("[ \"staging\" ]", "utf8", 2)]
    public void PublishDecidesTheProfileByParsingTheFileInAnyEncoding(string json, string encoding, int expected)
    {
        var path = Path.Combine(tmp.Path, "settings.json");
        File.WriteAllText(path, json, encoding switch
        {
            "utf16" => new System.Text.UnicodeEncoding(false, true),
            "utf8bom" => new System.Text.UTF8Encoding(true),
            _ => new System.Text.UTF8Encoding(false),
        });
        Assert.Equal(expected, ProfileCheck(path));
    }

    [Fact]
    public void PublishRefusesAFileThatIsNotThere()
        => Assert.Equal(2, ProfileCheck(Path.Combine(tmp.Path, "none.json")));
}
