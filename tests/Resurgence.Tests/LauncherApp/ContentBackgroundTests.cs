using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The download while the launcher is open (<see cref="ContentBackground"/>), over the content packages' fake server.</summary>
public sealed partial class ContentPackagesTests
{
    static async Task Until(Func<bool> done, string what)
    {
        for (var clock = Environment.TickCount64; !done(); await Task.Delay(10, TestContext.Current.CancellationToken))
            Assert.True(Environment.TickCount64 - clock < 20_000, "not in time: " + what);
    }

    /// <summary>A published 64 KiB archive that arrives in pieces, slowly enough to be caught on the way.</summary>
    byte[] PublishSlow()
    {
        var archive = RandomNumberGenerator.GetBytes(64 * 1024);
        Publish(new() { ["pack_v1.arc"] = archive });
        server.Drip["/content/files/pack_v1.arc"] = (1024, TimeSpan.FromMilliseconds(40));
        return archive;
    }

    ContentBackground Background(ContentPackages packages, Func<bool>? game = null, Func<string?>? session = null, Func<bool>? holdBack = null, Func<bool>? metered = null, TimeSpan spread = default, Func<IDisposable?>? startLock = null, TimeSpan? every = null) =>
        new(packages, game ?? (() => false), startLock ?? (() => Stream.Null), session ?? (() => null), () => { }, holdBack, log, every ?? TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(20), metered) { AfterStart = TimeSpan.Zero, Spread = spread };

    /// <summary>The loop of <paramref name="background"/> until the returned value is disposed.</summary>
    static IAsyncDisposable Run(ContentBackground background)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        return new Running(stop, background.RunAsync(stop.Token));
    }

    sealed class Running(CancellationTokenSource stop, Task loop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await loop;
            stop.Dispose();
        }
    }

    static Task Ticks() => Task.Delay(300, TestContext.Current.CancellationToken);
    int Files() => server.Asked.Count(p => p.StartsWith("/content/files/", StringComparison.Ordinal));

    bool InFolder(byte[] archive) => File.Exists(Path.Combine(Folder, "pack_v1.arc")) && File.ReadAllBytes(Path.Combine(Folder, "pack_v1.arc")).AsSpan().SequenceEqual(archive);

    [Fact]
    public async Task NewContentIsDownloadedInTheBackgroundAndTheClosedPopupStaysAway()
    {
        var archive = PublishSlow();
        var background = Background(Packages());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var loop = background.RunAsync(stop.Token);
        await Until(() => background.Shown is { Paused: false }, "the popup");
        background.Close();
        Assert.Null(background.Shown);
        await Until(() => InFolder(archive), "the content in the folder");
        Assert.Null(background.Shown);
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task AStartTakesOverTheDownloadAndGoesOnWhereItWas()
    {
        var archive = PublishSlow();
        var packages = Packages();
        var background = Background(packages);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var loop = background.RunAsync(stop.Token);
        await Until(() => background.Shown is not null, "the popup");
        await Task.Delay(600, TestContext.Current.CancellationToken);  // some of it has arrived

        using (var turn = await background.YieldAsync(TestContext.Current.CancellationToken))
        {
            Assert.Null(background.Shown);
            server.Drip.Clear();
            server.Ranges.Clear();
            Assert.Null(await packages.SyncAsync(() => false, cancel: TestContext.Current.CancellationToken));
            turn.Done = true;
        }
        Assert.True(InFolder(archive));
        Assert.StartsWith("bytes=", Assert.Single(server.Ranges, r => r is not null));
        Assert.Null(background.Shown);
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task TheDownloadWaitsWhileTheGameRuns()
    {
        var archive = PublishSlow();
        var game = false;
        var held = false;
        var background = Background(Packages(), () => Volatile.Read(ref game), holdBack: () => Volatile.Read(ref held));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var loop = background.RunAsync(stop.Token);
        await Until(() => background.Shown is not null, "the popup");
        Volatile.Write(ref game, true);
        await Until(() => background.Shown is { Paused: true }, "paused");
        Assert.False(InFolder(archive));
        server.Drip.Clear();
        Volatile.Write(ref held, true);  // something else keeps it waiting: the popup does not blame a game
        Volatile.Write(ref game, false);
        await Until(() => background.Shown is null, "no popup without a game");
        Assert.False(InFolder(archive));
        Volatile.Write(ref held, false);
        await Until(() => InFolder(archive) && background.Shown is null, "the content after the game");
        await stop.CancelAsync();
        await loop;
    }

    [Fact]
    public async Task WithNothingNewOnlyTheListIsAskedForAndAFailureShowsNothing()
    {
        Publish(new() { ["pack_v1.arc"] = [1] });
        Assert.Null(await Packages().SyncAsync(() => false, cancel: TestContext.Current.CancellationToken));
        server.Asked.Clear();
        Assert.Null(await Packages().PublishedIsNewAsync(null, TestContext.Current.CancellationToken));
        Assert.Equal(["/content/list"], server.Asked);

        server.Status["/content/list"] = HttpStatusCode.InternalServerError;
        server.Asked.Clear();
        var background = Background(Packages());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var loop = background.RunAsync(stop.Token);
        await Until(() => server.Asked.Count > 0, "the look");
        await Task.Delay(300, TestContext.Current.CancellationToken);  // many ticks: the next look waits for its time
        Assert.Single(server.Asked);
        Assert.Null(background.Shown);
        await stop.CancelAsync();
        await loop;
    }

    [Theory]
    [InlineData(false)]  // a launcher update goes first
    [InlineData(true)]   // a metered line waits for a start
    public async Task NothingIsDownloadedWhileSomethingHoldsItBack(bool metered)
    {
        var archive = PublishSlow();
        var hold = true;
        Func<bool> held = () => Volatile.Read(ref hold);
        var background = Background(Packages(), holdBack: metered ? null : held, metered: metered ? held : null);
        await using var loop = Run(background);
        await Ticks();
        Assert.Empty(server.Asked);
        Volatile.Write(ref hold, false);
        await Until(() => background.Shown is not null, "the popup");
        Volatile.Write(ref hold, true);  // it came while the download ran
        await Until(() => background.Shown is null, "stopped");
        Assert.False(InFolder(archive));
    }

    [Fact]
    public async Task TheFolderIsSwappedOnlyUnderTheStartLock()
    {
        var archive = PublishSlow();
        server.Drip.Clear();
        var taken = false;
        var packages = Packages();
        var swapped = false;
        packages.Reached = (at, _) => { if (at == "swap") swapped = Volatile.Read(ref taken); };
        var background = Background(packages, startLock: () => { Volatile.Write(ref taken, true); return new Taken(() => Volatile.Write(ref taken, false)); });
        await using var loop = Run(background);
        await Until(() => InFolder(archive), "the content in the folder");
        Assert.True(swapped);
        Assert.False(Volatile.Read(ref taken));
    }

    sealed class Taken(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [Fact]
    public async Task AnotherWindowsDownloadIsLeftToIt()
    {
        var archive = PublishSlow();
        var packages = Packages();
        var background = Background(packages);
        using (new FileStream(packages.LockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            await using var loop = Run(background);
            await Ticks();
            Assert.Empty(server.Asked);
            server.Drip.Clear();
        }
        await using var after = Run(background);
        await Until(() => InFolder(archive), "the content after the other window");
    }

    [Fact]
    public async Task ALockFileThatCannotBeMadeHoldsNoStart()
    {
        PublishSlow();
        var packages = Packages();
        Directory.CreateDirectory(packages.LockPath);
        var background = Background(packages);
        await using var loop = Run(background);
        await Ticks();
        Assert.Empty(server.Asked);
        using var turn = await background.YieldAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AFileThatIsLeftFromAPowerCutStopsNothing()
    {
        var archive = PublishSlow();
        var packages = Packages();
        File.WriteAllText(packages.LockPath + ".wanted", "");
        await using var loop = Run(Background(packages));
        await Until(() => InFolder(archive), "the content in the folder");
    }

    [Fact]
    public async Task ARefusedSignInWaitsForTheNextOneAndThenAsksAtOnce()
    {
        var archive = PublishSlow();
        server.Status["/content/list"] = HttpStatusCode.Unauthorized;
        string? session = null;
        await using var loop = Run(Background(Packages(), session: () => Volatile.Read(ref session), every: TimeSpan.FromMilliseconds(50)));  // without the wait for a sign-in it would ask again and again
        await Until(() => server.Asked.Count > 0, "the look");
        await Ticks();
        Assert.Single(server.Asked);
        server.Status.Clear();
        Volatile.Write(ref session, "one");
        await Until(() => InFolder(archive), "the content after the sign-in");
    }

    [Fact]
    public async Task AFileThatNeverMatchesIsNotLoadedAgainAlsoAfterARestart()
    {
        Publish(new() { ["pack_v1.arc"] = [1, 2] }, served: new() { ["pack_v1.arc"] = [2, 1] });
        var session = "one";
        await using (Run(Background(Packages(), session: () => Volatile.Read(ref session))))
        {
            await Until(() => Files() > 0, "the download");
            await Ticks();
            var asked = Files();
            Volatile.Write(ref session, "two");  // a look at once, the same list
            await Ticks();
            Assert.Equal(asked, Files());
        }
        var before = Files();
        await using (Run(Background(Packages()))) await Ticks();
        Assert.Equal(before, Files());
        Publish(new() { ["pack_v2.arc"] = [3] });
        await using var loop = Run(Background(Packages()));
        await Until(() => File.Exists(Path.Combine(Folder, "pack_v2.arc")), "the next content");
    }

    [Fact]
    public async Task NewContentWaitsItsTurnButAStartDoesNot()
    {
        var archive = PublishSlow();
        server.Drip.Clear();
        var packages = Packages();
        var background = Background(packages, spread: TimeSpan.FromDays(1000));
        await using var loop = Run(background);
        await Until(() => server.Asked.Contains("/content/list.sig"), "the look");
        await Ticks();
        Assert.Equal(0, Files());
        Assert.Null(background.Shown);
        using var turn = await background.YieldAsync(TestContext.Current.CancellationToken);
        Assert.Null(await packages.SyncAsync(() => false, cancel: TestContext.Current.CancellationToken));
        Assert.True(InFolder(archive));
    }

    [Fact]
    public async Task TheBackgroundDownloadKeepsToItsSpeed()
    {
        var archive = RandomNumberGenerator.GetBytes(512 * 1024);
        Publish(new() { ["pack_v1.arc"] = archive });
        var packages = Packages();
        packages.BackgroundRate = 512 * 1024;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using var loop = Run(Background(packages));
        await Until(() => InFolder(archive), "the content in the folder");
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(700), TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task AClosedPopupStaysClosedAfterARestartUntilOtherContent()
    {
        PublishSlow();
        var background = Background(Packages());
        await using (Run(background))
        {
            await Until(() => background.Shown is not null, "the popup");
            await Task.Delay(600, TestContext.Current.CancellationToken);  // some of it has arrived
            background.Close();
        }
        var again = Background(Packages());
        server.Ranges.Clear();
        await using var loop = Run(again);
        await Until(() => server.Ranges.Any(r => r is not null), "the download goes on");
        Assert.Null(again.Shown);
        server.Drip["/content/files/pack_v2.arc"] = (1024, TimeSpan.FromMilliseconds(40));
        using (await again.YieldAsync(TestContext.Current.CancellationToken)) Publish(new() { ["pack_v2.arc"] = RandomNumberGenerator.GetBytes(64 * 1024) });
        await Until(() => again.Shown is not null, "the popup for other content");
    }

    [Fact]
    public async Task AFinishedListIsNotSyncedAgainWhenItCannotBeRecorded()
    {
        var archive = PublishSlow();
        server.Drip.Clear();
        Directory.CreateDirectory(Path.Combine(dir, "content.list"));  // the record cannot be written
        await using var loop = Run(Background(Packages(), every: TimeSpan.FromMilliseconds(50)));
        await Until(() => InFolder(archive), "the content in the folder");
        await Ticks();
        var synced = log.Seen.Count(l => l.Contains("are up to date", StringComparison.Ordinal));
        server.Asked.Clear();
        await Ticks();  // several more looks
        Assert.NotEmpty(server.Asked);
        Assert.All(server.Asked, p => Assert.StartsWith("/content/list", p));
        Assert.Equal(synced, log.Seen.Count(l => l.Contains("are up to date", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnEarlierListPublishedAgainAfterABackgroundDownloadIsNew()
    {
        var packages = Packages();
        Publish(new() { ["pack_v1.arc"] = [1] });
        Assert.Null(await packages.SyncAsync(() => false, cancel: TestContext.Current.CancellationToken));
        Publish(new() { ["pack_v1.arc"] = [2] });
        Assert.Null(await packages.SyncAsync(() => false, cancel: TestContext.Current.CancellationToken, background: () => Stream.Null));
        Publish(new() { ["pack_v1.arc"] = [1] });
        Assert.NotNull(await packages.PublishedIsNewAsync(null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnAddOnsPackageThatWasCutShortIsStillNew()
    {
        PublishAddOn(15);
        server.Status["/content/files/flocks.arc"] = HttpStatusCode.NotFound;
        var packages = Packages();
        Assert.NotNull(await packages.SyncAsync(() => false, cancel: TestContext.Current.CancellationToken));
        Assert.NotNull(await packages.PublishedIsNewAsync(null, TestContext.Current.CancellationToken));
        server.Status.Clear();
        Assert.Null(await packages.SyncAsync(() => false, cancel: TestContext.Current.CancellationToken));
        Assert.Null(await Packages().PublishedIsNewAsync(null, TestContext.Current.CancellationToken));
    }

    LauncherBridge Bridge(ContentPackages packages, Func<IDisposable?> startLock)
    {
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        return new(() => new(dir, exe), new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), _ => false, _ => LauncherFakes.Alive(), LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), content: packages, startLock: startLock);
    }

    /// <summary>A start lock as the launcher's: one holder at a time.</summary>
    static Func<IDisposable?> OneLock()
    {
        var one = new SemaphoreSlim(1);
        return () => one.Wait(0) ? new Taken(() => one.Release()) : null;
    }

    [Fact]
    public async Task AStartTakesTheDownloadOverThroughTheBridge()
    {
        var archive = PublishSlow();
        var bridge = Bridge(Packages(), OneLock());
        bridge.StartBackgroundContent(every: TimeSpan.FromHours(1), tick: TimeSpan.FromMilliseconds(20), spread: TimeSpan.Zero);
        await Until(() => bridge.BackgroundContent is not null, "the popup");
        await Task.Delay(600, TestContext.Current.CancellationToken);  // some of it has arrived
        server.Ranges.Clear();
        server.Drip.Clear();
        await Task.Run(() => bridge.PrepareStart([]), TestContext.Current.CancellationToken);
        Assert.True(InFolder(archive));
        Assert.StartsWith("bytes=", Assert.Single(server.Ranges, r => r is not null));
        Assert.Null(bridge.BackgroundContent);
    }

    [Fact]
    public async Task APlayDuringTheSwapWaitsForItInsteadOfSayingThatAGameRuns()
    {
        var archive = PublishSlow();
        server.Drip.Clear();
        var packages = Packages();
        using var at = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        packages.Reached = (where, _) => { if (where == "swap" && !at.IsSet) { at.Set(); go.Wait(TimeSpan.FromSeconds(20)); } };
        var bridge = Bridge(packages, OneLock());
        bridge.StartBackgroundContent(every: TimeSpan.FromHours(1), tick: TimeSpan.FromMilliseconds(20), spread: TimeSpan.Zero);
        Assert.True(at.Wait(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        Assert.Null(bridge.RefuseStart());
        var start = Task.Run(() => bridge.PrepareStart([]), TestContext.Current.CancellationToken);
        await Ticks();
        Assert.False(start.IsCompleted);
        go.Set();
        await start.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.True(InFolder(archive));
        Assert.Equal(3, server.Asked.Count(p => p == "/content/list"));  // the look, the download, and the start checked the content itself
    }
}
