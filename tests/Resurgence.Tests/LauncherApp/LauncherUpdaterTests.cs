using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Resurgence.Launcher;
using Resurgence.Services;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

namespace Resurgence.Tests.LauncherApp;

/// <summary>What runs without installing: the update decision against a local feed (a folder with releases.win.json and the package), and the link scheme in a temporary registry key.</summary>
public class LauncherUpdaterTests
{
    const string Id = "test-app";

    // #1552: the patch screens ask every half second; the game probe (a WMI query while a game runs) is asked at most once per span
    [Fact]
    public void TheGameProbeIsAskedOncePerSpanAndItsLastAnswerHolds()
    {
        var asked = 0;
        var slow = LauncherUpdater.Every(TimeSpan.FromHours(1), () => ++asked == 1);
        Assert.True(slow() && slow() && slow());
        Assert.Equal(1, asked);
        asked = 0;
        var always = LauncherUpdater.Every(TimeSpan.Zero, () => ++asked == 1);
        Assert.True(always());
        Assert.False(always());
        Assert.Equal(2, asked);
    }

    // a feed folder with one full package of the given version; the package is a few bytes (the checksum is all that is verified)
    static string Feed(TempDir dir, string version, bool badChecksum = false)
    {
        var feed = Directory.CreateDirectory(Path.Combine(dir.Path, "feed")).FullName;
        var name = $"{Id}-{version}-full.nupkg";
        var bytes = "package"u8.ToArray();
        File.WriteAllBytes(Path.Combine(feed, name), bytes);
        var sha1 = Convert.ToHexString(SHA1.HashData(bytes)) + (badChecksum ? "0" : "");
        File.WriteAllText(Path.Combine(feed, "releases.win.json"),
            $$"""{"Assets":[{"PackageId":"{{Id}}","Version":"{{version}}","Type":"Full","FileName":"{{name}}","SHA1":"{{sha1}}","SHA256":"","Size":{{bytes.Length}}}]}""");
        return feed;
    }

    static (LauncherUpdater Updater, string Packages) Updater(TempDir dir, string installed, string feedVersion, Func<bool> running, bool badChecksum = false, Func<bool>? status = null)
    {
        var packages = Path.Combine(dir.Path, "packages");
        var manager = new UpdateManager(Feed(dir, feedVersion, badChecksum), null, new TestVelopackLocator(Id, installed, packages));
        return (new LauncherUpdater(manager, running, status), packages);
    }

    [Fact]
    public async Task ANewerReleaseIsDownloadedAndWaitsForTheRestart()
    {
        using var dir = new TempDir("updater-");
        var (u, packages) = Updater(dir, "1.0.0", "1.1.0", () => false);

        Assert.True(await u.CheckAsync());
        Assert.True(u.Pending);
        Assert.Equal(LauncherNotice.LauncherReady, (await u.StatusAsync()).Notice);
        Assert.True(File.Exists(Path.Combine(packages, $"{Id}-1.1.0-full.nupkg")));
    }

    [Fact]
    public async Task TheSameVersionIsNoUpdate()
    {
        using var dir = new TempDir("updater-");
        var (u, _) = Updater(dir, "1.1.0", "1.1.0", () => false);

        Assert.False(await u.CheckAsync());
        Assert.False(u.Pending);
        Assert.Equal(PatchStatus.Idle, await u.StatusAsync());
    }

    [Fact]
    public async Task NothingHappensWhileTheGameRuns()
    {
        using var dir = new TempDir("updater-");
        var running = true;
        var (u, packages) = Updater(dir, "1.0.0", "1.1.0", () => running);

        Assert.False(await u.CheckAsync());
        Assert.False(Directory.Exists(packages) && Directory.GetFiles(packages).Length > 0);

        // an update downloaded before the game started is neither offered nor applied until the game ends
        running = false;
        Assert.True(await u.CheckAsync());
        running = true;
        Assert.Equal(PatchStatus.Idle, await u.StatusAsync());
        Assert.False(u.ApplyAndRestart());
    }

    // #1552: only what the patch screens show may follow the cached answer; applying and checking ask the game fresh
    [Fact]
    public async Task OnlyTheStatusPollMayUseAStaleAnswerAndAnApplyNeverDoes()
    {
        using var dir = new TempDir("updater-");
        var running = false;
        var (u, _) = Updater(dir, "1.0.0", "1.1.0", () => running, status: () => false); // the cached answer says: no game
        Assert.True(await u.CheckAsync());
        running = true; // a game started from Steam's library since the cache was filled
        Assert.NotEqual(PatchStatus.Idle, await u.StatusAsync()); // the screen still shows the notice: that is all the cache decides
        Assert.False(u.ApplyAndRestart()); // pressing OK asks the game itself
        Assert.False(await u.CheckAsync());
    }

    [Fact]
    public async Task AFailedDownloadLeavesTheInstalledVersion()
    {
        using var dir = new TempDir("updater-");
        var (u, packages) = Updater(dir, "1.0.0", "1.1.0", () => false, badChecksum: true);

        Assert.False(await u.CheckAsync());
        Assert.False(u.Pending);
        Assert.Equal(PatchStatus.Idle, await u.StatusAsync());
        Assert.False(File.Exists(Path.Combine(packages, $"{Id}-1.1.0-full.nupkg")));
        Assert.False(u.ApplyAndRestart());
    }

    // #2041: a feed that can be made to fail, and that counts its questions
    sealed class FakeSource(IUpdateSource inner) : IUpdateSource
    {
        public Exception? FeedFails { get; set; }
        public Exception? DownloadFails { get; set; }
        public int Asked;
        public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string? channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
        {
            Interlocked.Increment(ref Asked);
            return FeedFails is { } e ? Task.FromException<VelopackAssetFeed>(e) : inner.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);
        }
        public Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile, Action<int> progress, CancellationToken cancelToken = default) =>
            DownloadFails is { } e ? Task.FromException(e) : inner.DownloadReleaseEntry(logger, releaseEntry, localFile, progress, cancelToken);
    }

    static (LauncherUpdater Updater, FakeSource Source, LogLines Log) Fake(TempDir dir, string installed, string feedVersion, Func<bool> running, Func<string>? blockers = null)
    {
        var source = new FakeSource(new SimpleFileSource(new DirectoryInfo(Feed(dir, feedVersion))));
        var manager = new UpdateManager(source, null, new TestVelopackLocator(Id, installed, Path.Combine(dir.Path, "packages")));
        var log = new LogLines();
        return (new LauncherUpdater(manager, running, null, log, blockers), source, log);
    }

    // a dev run or a portable copy: Velopack knows no installed version
    sealed class NotInstalled(string id, string packages) : TestVelopackLocator(id, "1.0.0", packages)
    {
        public override SemanticVersion? CurrentlyInstalledVersion => null;
    }

    static HttpRequestException RateLimited() => new("Response status code does not indicate success: 403 (rate limit exceeded).", null, HttpStatusCode.Forbidden);

    // one launcher.log line per outcome of a check
    [Fact]
    public async Task ALauncherThatIsNotInstalledSaysSoAndAsksNothing()
    {
        using var dir = new TempDir("updater-");
        var source = new FakeSource(new SimpleFileSource(new DirectoryInfo(Feed(dir, "1.1.0"))));
        var log = new LogLines();
        var u = new LauncherUpdater(new UpdateManager(source, null, new NotInstalled(Id, Path.Combine(dir.Path, "packages"))), () => false, null, log);

        Assert.False(await u.CheckAsync());

        Assert.Equal(["Launcher update: not checked, this launcher was not installed by Velopack"], log.Seen);
        Assert.Equal(0, source.Asked);
    }

    [Fact]
    public async Task ACheckThatFindsNothingNewSaysSo()
    {
        using var dir = new TempDir("updater-");
        var (u, _, log) = Fake(dir, "1.1.0", "1.1.0", () => false);

        Assert.False(await u.CheckAsync());

        Assert.Equal(["Launcher update: up to date at 1.1.0"], log.Seen);
        Assert.Equal(new UpdateCheck(UpdateOutcome.UpToDate), await u.CheckLauncherAsync());
    }

    [Fact]
    public async Task AGameThatBlocksIsNamedInTheLogAndTheAnswer()
    {
        using var dir = new TempDir("updater-");
        var (u, source, log) = Fake(dir, "1.0.0", "1.1.0", () => true, () => "pid 41 (main, parent 7, running)");

        Assert.False(await u.CheckAsync());

        Assert.Equal(["Launcher update: not checked, a game client blocks it: pid 41 (main, parent 7, running)"], log.Seen);
        Assert.Equal(new UpdateCheck(UpdateOutcome.Blocked, "pid 41 (main, parent 7, running)"), await u.CheckLauncherAsync());
        Assert.Equal(0, source.Asked); // nothing was asked of the feed during a hunt
    }

    [Fact]
    public async Task AFoundUpdateLogsThatItDownloadsAndThatItIsDownloaded()
    {
        using var dir = new TempDir("updater-");
        var (u, _, log) = Fake(dir, "1.0.0", "1.1.0", () => false);

        Assert.True(await u.CheckAsync());

        Assert.Collection(log.Seen,
            l => Assert.StartsWith("Launcher update: found 1.1.0 (this is 1.0.0), downloading", l),
            l => Assert.Equal("Launcher update: downloaded 1.1.0, waiting for the restart", l));
        Assert.Equal(new UpdateCheck(UpdateOutcome.Ready), await u.CheckLauncherAsync());
        Assert.Contains("Launcher update: 1.1.0 is downloaded, waiting for the restart", log.Seen); // asked again: nothing is downloaded twice
    }

    [Fact]
    public async Task AFeedThatRefusesTheRateLimitIsLoggedWithItsStatusAndShownInOneLine()
    {
        using var dir = new TempDir("updater-");
        var (u, source, log) = Fake(dir, "1.0.0", "1.1.0", () => false);
        source.FeedFails = RateLimited();

        Assert.False(await u.CheckAsync());

        var line = Assert.Single(log.Seen);
        Assert.StartsWith("Launcher update: failed at 1.0.0: HttpRequestException: ", line);
        Assert.Contains("403", line);
        Assert.Equal(LogLevel.Warning, log.Levels[0]);
        var shown = await u.CheckLauncherAsync();
        Assert.Equal(UpdateOutcome.Failed, shown.Outcome);
        Assert.DoesNotContain('\n', shown.Detail!);
        Assert.Equal(PatchStatus.Idle, await u.StatusAsync());
    }

    [Fact]
    public async Task AStatusThatTheMessageLacksIsAddedToTheLine()
    {
        using var dir = new TempDir("updater-");
        var (u, source, log) = Fake(dir, "1.0.0", "1.1.0", () => false);
        source.FeedFails = new HttpRequestException("The feed could not be read.", null, HttpStatusCode.BadGateway);

        await u.CheckAsync();

        Assert.EndsWith("HttpRequestException: The feed could not be read. (HTTP 502)", Assert.Single(log.Seen));
    }

    [Fact]
    public async Task ADownloadThatFailsIsLoggedAndLeavesNothingPending()
    {
        using var dir = new TempDir("updater-");
        var (u, source, log) = Fake(dir, "1.0.0", "1.1.0", () => false);
        source.DownloadFails = new IOException("The process cannot access the file because it is being used by another process.");

        Assert.False(await u.CheckAsync());

        Assert.StartsWith("Launcher update: found 1.1.0", log.Seen[0]);
        Assert.StartsWith("Launcher update: failed at 1.0.0: IOException: The process cannot access the file", log.Seen[1]);
        Assert.False(u.Pending);
        Assert.Equal(PatchStatus.Idle, await u.StatusAsync());
        Assert.Equal(UpdateOutcome.DownloadFailed, (await u.CheckLauncherAsync()).Outcome); // a failed download is not "could not check": the dialog says which
    }

    // the game check just asked the same WMI service; if it hangs, naming the blocker must not hold the shared check forever
    [Fact]
    public async Task ABlockerThatCannotBeNamedInTimeLeavesTheGameUnnamedAndTheCheckGoesOn()
    {
        using var dir = new TempDir("updater-");
        var hang = new ManualResetEventSlim();
        var source = new FakeSource(new SimpleFileSource(new DirectoryInfo(Feed(dir, "1.1.0"))));
        var log = new LogLines();
        var u = new LauncherUpdater(new UpdateManager(source, null, new TestVelopackLocator(Id, "1.0.0", Path.Combine(dir.Path, "packages"))), () => true, null, log,
            () => { hang.Wait(); return "never"; }, TimeSpan.FromMilliseconds(50));
        try
        {
            var shown = await u.CheckLauncherAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(new UpdateCheck(UpdateOutcome.Blocked), shown); // no detail: the dialog has a text of its own
            Assert.Equal(["Launcher update: not checked, a game client blocks it (it could not be named)"], log.Seen);
        }
        finally { hang.Set(); }
    }

    [Fact]
    public async Task ACheckThatIsRunningIsTheOneAFurtherAskWaitsFor()
    {
        using var dir = new TempDir("updater-");
        var (u, source, _) = Fake(dir, "1.0.0", "1.1.0", () => false);

        var both = await Task.WhenAll(u.CheckLauncherAsync(), u.CheckLauncherAsync(), u.CheckLauncherAsync());

        Assert.All(both, c => Assert.Equal(UpdateOutcome.Ready, c.Outcome));
        Assert.Equal(1, source.Asked);
    }

    // a failed or held-back check is made again at each tick of the retry timer, never when the launcher is up to date or has its update (a tick is driven by hand: no timer, no waiting)
    [Fact]
    public async Task AFailedCheckIsRetriedAtEachTickUntilItWorks()
    {
        using var dir = new TempDir("updater-");
        var (u, source, log) = Fake(dir, "1.0.0", "1.1.0", () => false);
        source.FeedFails = RateLimited();
        Assert.False(await u.CheckAsync());

        await u.RetryOnceAsync();
        await u.RetryOnceAsync();
        Assert.Equal(3, source.Asked);
        Assert.Equal(2, log.Seen.Count(l => l == "Launcher update: the last check failed, checking again"));

        source.FeedFails = null;
        await u.RetryOnceAsync();
        Assert.True(u.Pending);
        var asked = source.Asked;
        await u.RetryOnceAsync();
        Assert.Equal(asked, source.Asked); // downloaded: nothing more to ask
    }

    [Fact]
    public async Task AFailedDownloadIsRetriedToo()
    {
        using var dir = new TempDir("updater-");
        var (u, source, _) = Fake(dir, "1.0.0", "1.1.0", () => false);
        source.DownloadFails = new IOException("locked");
        await u.CheckAsync();
        source.DownloadFails = null;

        await u.RetryOnceAsync();

        Assert.True(u.Pending);
    }

    [Fact]
    public async Task ACheckHeldBackByAGameAsksNothingUntilTheGameIsGone()
    {
        using var dir = new TempDir("updater-");
        var hunting = true;
        var (u, source, log) = Fake(dir, "1.0.0", "1.1.0", () => hunting, () => "pid 9");
        Assert.False(await u.CheckAsync());

        await u.RetryOnceAsync();
        await u.RetryOnceAsync();
        Assert.Equal(0, source.Asked); // retried (the log says so), but a game runs: no feed, no download
        Assert.Equal(3, log.Seen.Count(l => l.StartsWith("Launcher update: not checked, a game client blocks it")));

        hunting = false; // the hunt is over
        await u.RetryOnceAsync();
        Assert.True(u.Pending);
    }

    [Fact]
    public async Task AnUpToDateLauncherIsNotAskedAgain()
    {
        using var dir = new TempDir("updater-");
        var (u, source, _) = Fake(dir, "1.1.0", "1.1.0", () => false);
        await u.CheckAsync();

        await u.RetryOnceAsync();
        await u.RetryOnceAsync();

        Assert.Equal(1, source.Asked);
    }

    [Fact]
    public async Task ARestartThatAGameHoldsBackIsLogged()
    {
        using var dir = new TempDir("updater-");
        var running = false;
        var (u, _, log) = Fake(dir, "1.0.0", "1.1.0", () => running);
        await u.CheckAsync();
        running = true;

        Assert.False(u.ApplyAndRestart());

        Assert.Equal("Launcher update: the restart waits, a game client runs", log.Seen[^1]);
    }

    [Fact]
    public void TheLinkSchemeIsRegisteredAndRemovedPerUser()
    {
        var name = @"Software\resurgence-test-" + Guid.NewGuid().ToString("N");
        using var root = Registry.CurrentUser.CreateSubKey(name);
        try
        {
            LinkScheme.Register(root, @"C:\app\launcher.exe");
            using (var k = root.OpenSubKey(@"Software\Classes\hunter-resurgence"))
            {
                Assert.NotNull(k!.GetValue("URL Protocol"));
                using var cmd = k.OpenSubKey(@"shell\open\command");
                Assert.Equal("\"C:\\app\\launcher.exe\" \"%1\"", cmd!.GetValue(""));
            }

            LinkScheme.Remove(root);
            Assert.Null(root.OpenSubKey(@"Software\Classes\hunter-resurgence"));
            LinkScheme.Remove(root); // already gone: no error
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(name, false); }
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void The_window_comes_forward_only_after_an_update_restart_and_not_over_the_game(bool restarted, bool game, bool expected) =>
        Assert.Equal(expected, LauncherUpdater.ShouldActivate(restarted, game));
}
