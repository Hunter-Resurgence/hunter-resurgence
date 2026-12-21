using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

/// <summary>Settings: the folder buttons and the cache buttons (docs/launcher.md#settings-folders-and-caches), with temporary folders.</summary>
public class FolderActionTests : IDisposable
{
    readonly TempDir temp = new("resurgence-folders-");
    readonly string game, exe, appData, pictures;
    readonly List<string> opened = [];

    public FolderActionTests()
    {
        game = Path.Combine(temp.Path, "common", "Client");
        exe = Path.Combine(game, "bin", "client.exe");
        appData = Path.Combine(temp.Path, "appdata");
        pictures = Path.Combine(temp.Path, "pictures");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(pictures);
    }

    public void Dispose() => temp.Dispose();

    LauncherBridge Bridge(bool installed = true, bool running = false, Func<Task>? clearBrowser = null) =>
        new(() => installed ? new(game, exe) : null, new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), _ => running, LauncherFakes.Up, LauncherFakes.Signed, null,
            openFolder: opened.Add, appData: appData, pictures: pictures, clearBrowser: clearBrowser);

    [Fact]
    public void ShowFileSelectsAnExistingFileAndRefusesAMissingOne()
    {
        var shown = new List<string>();
        var b = new LauncherBridge(() => null, new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), _ => false, LauncherFakes.Up, LauncherFakes.Signed, null, showFile: shown.Add);
        var zip = Path.Combine(temp.Path, "report.zip");
        File.WriteAllText(zip, "x");
        Assert.True(b.ShowFile(zip).Ok);
        Assert.Equal([zip], shown);
        Assert.Equal("Report.ErrShow", b.ShowFile(Path.Combine(temp.Path, "gone.zip")).Error);
        Assert.Equal([zip], shown);
    }

    [Fact]
    public void GameAndLogsOpenTheInstallFolderAndTheExesFolder()
    {
        var b = Bridge();
        Assert.True(b.OpenFolder("game").Ok);
        Assert.True(b.OpenFolder("logs").Ok);
        Assert.Equal([game, Path.GetDirectoryName(exe)], opened);
    }

    [Fact]
    public void ScreenshotsOpenTheNearestFolderThatExists()
    {
        var b = Bridge();
        Assert.True(b.OpenFolder("screenshots").Ok);
        Directory.CreateDirectory(Path.Combine(pictures, "client"));
        Assert.True(b.OpenFolder("screenshots").Ok);
        Directory.CreateDirectory(Path.Combine(pictures, "client", "Screenshots"));
        Assert.True(b.OpenFolder("screenshots").Ok);
        Assert.Equal([pictures, Path.Combine(pictures, "client"), Path.Combine(pictures, "client", "Screenshots")], opened);
    }

    [Fact]
    public void AMissingFolderOrNoGameOpensNothingAndSaysSo()
    {
        Directory.Delete(game, true);
        Assert.Equal("Settings.NoFolder", Bridge().OpenFolder("game").Error);
        Assert.Equal("Settings.NoFolder", Bridge().OpenFolder("logs").Error);
        Assert.Equal("Settings.NoFolder", Bridge(installed: false).OpenFolder("screenshots").Error);
        Assert.Equal("Settings.NoFolder", Bridge().OpenFolder("elsewhere").Error);
        Assert.Empty(opened);
    }

    [Fact]
    public void ClearingTheGameCacheKeepsCookiesLocalStorageAndSettings()
    {
        var profile = Path.Combine(appData, "client", "cache", "Default");
        string[] gone = ["Cache", "Code Cache", "GPUCache"], kept = ["Local Storage", "Network"];
        foreach (var d in gone.Concat(kept)) File.WriteAllText(Directory.CreateDirectory(Path.Combine(profile, d)).FullName + "/f", "x");
        File.WriteAllText(Path.Combine(appData, "client", "cache", "Local State"), "x");
        var beta = Path.Combine(appData, "client", "cache_beta", "Cache");
        File.WriteAllText(Directory.CreateDirectory(beta).FullName + "/f", "x");
        var settings = Path.Combine(appData, "client", "settings.bin");
        File.WriteAllText(settings, "x");

        Assert.True(Bridge().ClearCache("game").Ok);

        Assert.All(gone, d => Assert.False(Directory.Exists(Path.Combine(profile, d))));
        Assert.All(kept, d => Assert.True(File.Exists(Path.Combine(profile, d, "f"))));
        Assert.False(Directory.Exists(beta));
        Assert.True(File.Exists(Path.Combine(appData, "client", "cache", "Local State")));
        Assert.True(File.Exists(settings));
        Assert.True(Bridge().ClearCache("game").Ok); // nothing left to clear is not a failure
    }

    // #1551: a game held by Windows' error-reporting window is a crashed game: it is ended and its cache is cleared
    [Fact]
    public void AGameHeldByAnErrorReportingWindowDoesNotBlockTheCacheClearing()
    {
        using var client = new ProbeProcess();
        var cache = Path.Combine(appData, client.Name, "cache", "Cache");
        Directory.CreateDirectory(cache);
        using var reporter = new ProbeProcess("WerFault");
        using var held = client.Start();
        using var window = reporter.Start($"-p {held.Id}");
        var b = new LauncherBridge(() => new(game, client.Exe), new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), _ => true, LauncherFakes.Up, LauncherFakes.Signed, null,
            appData: appData, blocks: e => GameFiles.ClientBlocks(e, reporterAge: TimeSpan.Zero, own: [held.Id]));

        Assert.True(b.ClearCache("game").Ok);

        Assert.False(Directory.Exists(cache));
        Assert.True(held.WaitForExit(5000) && window.WaitForExit(5000));
    }

    [Fact]
    public void TheGameCacheIsNotClearedWhileTheGameRunsOrWithoutAGame()
    {
        var cache = Path.Combine(appData, "client", "cache", "Cache");
        Directory.CreateDirectory(cache);
        Assert.Equal("Settings.CacheGameRunning", Bridge(running: true).ClearCache("game").Error);
        Assert.True(Directory.Exists(cache));
        Assert.Equal("Settings.NoFolder", Bridge(installed: false).ClearCache("game").Error);
        Assert.Equal("Settings.CacheFailed", Bridge().ClearCache("elsewhere").Error);
    }

    [Fact]
    public void ALockedGameCacheFolderIsReportedAndTheRestIsStillCleared()
    {
        var root = Path.Combine(appData, "client", "cache");
        Directory.CreateDirectory(Path.Combine(root, "Cache"));
        Directory.CreateDirectory(Path.Combine(root, "GPUCache"));
        // a file open without sharing keeps its folder from being deleted
        using var held = new FileStream(Path.Combine(root, "Cache", "f"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal("Settings.CacheFailed", Bridge().ClearCache("game").Error);
        Assert.False(Directory.Exists(Path.Combine(root, "GPUCache")));
    }

    [Fact]
    public async Task TheLauncherCacheIsTheBrowsersToClear()
    {
        var cleared = new TaskCompletionSource();
        Assert.True(Bridge(clearBrowser: () => { cleared.SetResult(); return Task.CompletedTask; }).ClearCache("launcher").Ok);
        await cleared.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Bridge(clearBrowser: () => throw new InvalidOperationException()).ClearCache("launcher").Ok); // a browser that is not up yet is not shown as a failure
        Assert.Equal("Settings.CacheFailed", Bridge().ClearCache("launcher").Error);
    }
}
