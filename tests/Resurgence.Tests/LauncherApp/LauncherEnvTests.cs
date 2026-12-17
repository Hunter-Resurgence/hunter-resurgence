using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's environment on a temporary prefs file and a temporary launcher log: its one kit and one install check, and the bridge built from it.</summary>
public sealed class LauncherEnvTests : IDisposable
{
    readonly TempDir tmp = new("launcherenv-");

    public void Dispose() => tmp.Dispose();

    LauncherEnv Env(out string exe)
    {
        var game = Path.Combine(tmp.Path, "game");
        Directory.CreateDirectory(game);
        exe = Path.Combine(game, "client.exe");
        File.WriteAllText(exe, "not the known exe");
        var env = new LauncherEnv(Path.Combine(tmp.Path, "launcher.json"), new LauncherLog(Path.Combine(tmp.Path, "launcher.log")))
        {
            Settings = new Settings("4711", "client.exe", ServerUrl: new Uri("http://127.0.0.1:1"), GameWebHost: "game.example.test"),
        };
        Assert.True(env.ChooseGameFolder(() => game).Ok);
        return env;
    }

    [Fact]
    public void AContentKeyThatDoesNotParseIsLoggedOnceAndNoContentIsDownloaded()
    {
        var env = new LauncherEnv(Path.Combine(tmp.Path, "launcher.json"), new LauncherLog(Path.Combine(tmp.Path, "env.log")))
        {
            Settings = new Settings("4711", "client.exe", ServerUrl: new Uri("http://127.0.0.1:1"), ContentKey: "not a key"),
        };

        Assert.Null(env.Content);
        Assert.Null(env.Content);

        Assert.Single(File.ReadAllLines(Path.Combine(tmp.Path, "env.log")), l => l.Contains("content_key in settings.json is not a base64 public key"));
    }

    // the profile and the server come from two reads of settings.json: when they disagree, nothing is downloaded and the folder is left alone
    [Fact]
    public void SettingsThatDisagreeWithTheProfileDownloadNothing()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var env = new LauncherEnv(Path.Combine(tmp.Path, "launcher.json"), new LauncherLog(Path.Combine(tmp.Path, "env.log")))
        {
            Settings = new Settings("4711", "client.exe", ServerUrl: new Uri("http://127.0.0.1:1"), Staging: !LauncherProfile.Current.Staging, ContentKey: Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())),
        };

        Assert.Null(env.Content);
        Assert.Contains(File.ReadAllLines(Path.Combine(tmp.Path, "env.log")), l => l.Contains("no content packages are downloaded"));
    }

    [Fact]
    public void AValidContentKeyGivesOneContentFolderUnderTheProfilesRoot()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var env = new LauncherEnv(Path.Combine(tmp.Path, "launcher.json"), new LauncherLog(Path.Combine(tmp.Path, "env.log")))
        {
            Settings = new Settings("4711", "client.exe", ServerUrl: new Uri("http://127.0.0.1:1"), ContentKey: Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())),
        };

        Assert.NotNull(env.Content);
        Assert.Same(env.Content, env.Content);
        Assert.StartsWith(LauncherProfile.Current.Root + Path.DirectorySeparatorChar, ContentPackages.DefaultFolder, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(LauncherProfile.Current.Root!, "hunter-resurgence", "content"), ContentPackages.DefaultFolder);
    }

    [Fact]
    public void TheEnvironmentHasOneInstallCheckAndOneDirectMode()
    {
        var env = Env(out _);
        Assert.Same(env.Checks, env.Checks);
        Assert.Same(env.Direct, env.Direct);
    }

    [Fact]
    public void TheBridgeOfTheEnvironmentTellsItsGameFolderAndKeepsTheReportConsentInTheLaunchersChoices()
    {
        var env = Env(out var exe);
        var bridge = new LauncherBridge(env, NullLogger<MockLauncherBridge>.Instance, NullLogger<LauncherBridge>.Instance);

        Assert.Equal(Path.GetDirectoryName(exe), bridge.GameInstall.Folder);
        Assert.Equal("unset", bridge.ReportConsent);
        bridge.ReportConsent = "auto";
        Assert.Equal("auto", bridge.ReportConsent);
        Assert.Equal("auto", Prefs.Load(env.PrefsPath).ReportConsent);

        bridge.UseAutomaticGameFolder();
        Assert.Null(Prefs.Load(env.PrefsPath).GameFolder);
        Assert.Null(bridge.GameInstall.Folder);
    }
}
