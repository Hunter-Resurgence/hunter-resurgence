using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The clean-up of an older setup and the uninstall, on temporary folders, a temporary hosts file, a temporary certificate store, a temporary key and a temporary registry key.</summary>
public sealed class CleanupTests : IDisposable
{
    const string UserLines = "127.0.0.1 localhost\r\n# mine\r\n10.0.0.5 nas\r\n";

    readonly TempDir tmp = new("cleanup-");
    readonly string name = "hunter-resurgence-test-" + Guid.NewGuid().ToString("N");
    readonly LegacyCleanup.Place place;

    public CleanupTests()
    {
        place = new(Path.Combine(tmp.Path, "hosts"), Path.Combine(tmp.Path, "kit"), name, name);
        File.WriteAllText(place.HostsFile, UserLines);
    }

    public void Dispose()
    {
        if (CngKey.Exists(name)) using (var k = CngKey.Open(name)) k.Delete();
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\SystemCertificates\" + name, false);
        tmp.Dispose();
    }

    [Fact]
    public void OldProgramsAreAPlayExeBesideItsSettingsAndALauncherOutsideThisInstall()
    {
        var app = Path.Combine(tmp.Path, "installed", "resurgence-launcher.exe");
        Files.Touch(app);
        var play = Path.Combine(tmp.Path, "play", "play.exe").Also(Files.Touch);
        var otherPlay = Path.Combine(tmp.Path, "other", "play.exe").Also(Files.Touch);
        Files.Touch(Path.Combine(tmp.Path, "play", "settings.json"));
        var old = Path.Combine(tmp.Path, "unpacked", "resurgence-launcher.exe").Also(Files.Touch);

        Assert.True(Cleanup.IsOld(play, app));
        Assert.False(Cleanup.IsOld(otherPlay, app)); // some other program called play.exe
        Assert.True(Cleanup.IsOld(old, app));
        Assert.False(Cleanup.IsOld(app, app)); // this install
    }

    [Fact]
    public void OldFoldersAreFoundOnlyWithTheirExeInsideAndNeverThisInstall()
    {
        var downloads = Path.Combine(tmp.Path, "Downloads");
        var launcher = Path.Combine(downloads, "launcher-win-x64").Also(d => Files.Touch(Path.Combine(d, "resurgence-launcher.exe")));
        var play = Path.Combine(downloads, "play-win-x64").Also(d => Files.Touch(Path.Combine(d, "play.exe")));
        Path.Combine(downloads, "launcher-win-x64-notes").Also(d => Files.Touch(Path.Combine(d, "a.txt")));
        Files.Touch(Path.Combine(tmp.Path, "Desktop", "play-win-x64", "readme.txt")); // that name, but not the zip's content
        var self = Path.Combine(launcher, "resurgence-launcher.exe");

        Assert.Equal([play], Cleanup.Folders([downloads, Path.Combine(tmp.Path, "Desktop"), Path.Combine(tmp.Path, "missing")], self));
        Assert.Equal([launcher, play], Cleanup.Folders([downloads], Path.Combine(tmp.Path, "app", "resurgence-launcher.exe")).Order());
    }

    [Fact]
    public void StrayLogsInTheInstallRootAreDeletedAndTheGameFolderIsNotTouched()
    {
        var root = Path.Combine(tmp.Path, "install");
        var exe = Path.Combine(root, "game", "client.exe").Also(Files.Touch);
        Files.Touch(Path.Combine(root, "run.netlog"));
        Files.Touch(Path.Combine(root, "cef.log"));
        Files.Touch(Path.Combine(root, "keep.txt"));
        Files.Touch(Path.Combine(root, "game", "own.netlog"));
        Files.Touch(Path.Combine(root, "game", "cef.log"));
        Directory.CreateDirectory(Path.Combine(root, "icons"));

        var logs = Cleanup.Logs(new GameInstall(root, exe));
        Assert.Equal(3, logs.Length);
        Assert.Empty(Cleanup.Delete(logs, false));

        Assert.Equal(["game", "keep.txt"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(Path.Combine(root, "game", "own.netlog")));
        Assert.True(File.Exists(Path.Combine(root, "game", "cef.log")));
    }

    // a refusal (access denied; here a read-only file) is tried again until one deadline for all the paths, then fails; a sharing violation fails at once
    [Fact]
    public void ARefusedDeleteIsTriedAgainUntilOneDeadlineForAllPathsAndASharingViolationFailsAtOnce()
    {
        var held = Path.Combine(tmp.Path, "held.netlog").Also(Files.Touch);
        string[] refused = [.. new[] { "a.netlog", "b.netlog" }.Select(n => Path.Combine(tmp.Path, n).Also(Files.Touch))];
        foreach (var f in refused) File.SetAttributes(f, FileAttributes.ReadOnly);
        try
        {
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var fast = Stopwatch.StartNew();
                Assert.Single(Cleanup.Delete([held], false, TimeSpan.FromSeconds(2)));
                Assert.True(fast.Elapsed < TimeSpan.FromSeconds(1), $"a sharing violation is not tried again ({fast.Elapsed})");
            }
            var waited = Stopwatch.StartNew();
            Assert.Equal(2, Cleanup.Delete(refused, false, TimeSpan.FromSeconds(1)).Length);
            Assert.InRange(waited.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.9)); // one deadline: 2 s or more if each path had its own
        }
        finally { foreach (var f in refused) File.SetAttributes(f, FileAttributes.Normal); }
    }

    [Fact]
    public void IconsWithFilesAreNotAStrayLogAndNoSubfolderMeansNoLogs()
    {
        var root = Path.Combine(tmp.Path, "install");
        var exe = Path.Combine(root, "game", "client.exe").Also(Files.Touch);
        Files.Touch(Path.Combine(root, "icons", "a.png"));
        Assert.Empty(Cleanup.Logs(new GameInstall(root, exe)));

        var flat = Path.Combine(tmp.Path, "flat");
        Files.Touch(Path.Combine(flat, "x.netlog"));
        Assert.Empty(Cleanup.Logs(new GameInstall(flat, Path.Combine(flat, "client.exe")))); // the exe's folder is the root: the game's own
        Assert.Empty(Cleanup.Logs(null));
    }

    [Fact]
    public void UninstallRestoresTheHostsFileByteForByteAndRemovesAuthorityLeafAndLink()
    {
        var before = File.ReadAllBytes(place.HostsFile);
        var key = @"Software\resurgence-test-" + Guid.NewGuid().ToString("N");
        using var root = Registry.CurrentUser.CreateSubKey(key);
        try
        {
            LegacyCleanupTests.Plant(place);
            LinkScheme.Register(root, @"C:\app\launcher.exe");
            Assert.NotEqual(before, File.ReadAllBytes(place.HostsFile));

            var data = Path.Combine(tmp.Path, "data").Also(d => Files.Touch(Path.Combine(d, "launcher.json")));
            Cleanup.Uninstall(place, root, data, () => true, TestKey);
            Assert.False(Directory.Exists(data));

            Assert.Equal(before, File.ReadAllBytes(place.HostsFile));
            Assert.Empty(LegacyCleanup.Find(place));
            Assert.False(Directory.Exists(place.Dir));
            Assert.Null(root.OpenSubKey(@"Software\Classes\hunter-resurgence"));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(key, false); }
    }

    [Fact]
    public void UninstallWithNothingInstalledChangesNothing()
    {
        var before = File.ReadAllBytes(place.HostsFile);
        var key = @"Software\resurgence-test-" + Guid.NewGuid().ToString("N");
        using var root = Registry.CurrentUser.CreateSubKey(key);
        try { Cleanup.Uninstall(place, root, Path.Combine(tmp.Path, "nodata"), () => throw new InvalidOperationException("no data, no question"), TestKey); }
        finally { Registry.CurrentUser.DeleteSubKeyTree(key, false); }
        Assert.Equal(before, File.ReadAllBytes(place.HostsFile));
    }

    /// <summary>A device key name of the tests' own, never the player's.</summary>
    static readonly string TestKey = "HunterResurgence.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void TheDataFolderAndTheDeviceKeyStayWhenThePlayerSaysNoAndAreDeletedWhenYes()
    {
        var data = Path.Combine(tmp.Path, "data").Also(d => Files.Touch(Path.Combine(d, "launcher.json")));
        var key = @"Software\resurgence-test-" + Guid.NewGuid().ToString("N");
        var soft = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        using var root = Registry.CurrentUser.CreateSubKey(key);
        using var device = DeviceKey.Open(NullLogger.Instance, TestKey, [soft]);
        try
        {
            Assert.NotNull(device);
            var gone = place with { HostsFile = Path.Combine(tmp.Path, "not-a-hosts-file") }; // no hosts file at all: the other steps still run
            Cleanup.Uninstall(gone, root, data, () => false, TestKey);
            Assert.True(File.Exists(Path.Combine(data, "launcher.json")));
            Assert.True(CngKey.Exists(TestKey, soft));
            Cleanup.Uninstall(gone, root, data, () => true, TestKey);
            Assert.False(Directory.Exists(data));
            Assert.False(CngKey.Exists(TestKey, soft));  // the next install makes a new key
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, false);
            DeviceKey.Forget(TestKey, [soft]);
        }
    }
}
