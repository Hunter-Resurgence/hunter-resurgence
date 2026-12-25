using System.Net;
using System.Security.Cryptography;
using Resurgence.Launcher;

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

    ContentBackground Background(ContentPackages packages, Func<bool>? game = null) =>
        new(packages, game ?? (() => false), () => Stream.Null, () => null, () => { }, every: TimeSpan.FromHours(1), tick: TimeSpan.FromMilliseconds(20)) { AfterStart = TimeSpan.Zero };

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
        var background = Background(Packages(), () => Volatile.Read(ref game));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var loop = background.RunAsync(stop.Token);
        await Until(() => background.Shown is not null, "the popup");
        Volatile.Write(ref game, true);
        await Until(() => background.Shown is { Paused: true }, "paused");
        Assert.False(InFolder(archive));
        server.Drip.Clear();
        Volatile.Write(ref game, false);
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
}
