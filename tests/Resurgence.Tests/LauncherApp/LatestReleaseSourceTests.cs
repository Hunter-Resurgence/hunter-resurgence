using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Resurgence.Launcher;
using Resurgence.Services;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's update feed, the latest release's own files (#2598), from a local server that answers like releases/latest/download/: a name the release lacks is a 404.</summary>
public class LatestReleaseSourceTests
{
    const string Id = "test-app";

    static string Name(string version, string type) => $"{Id}-{version}-{type.ToLowerInvariant()}.nupkg";

    static byte[] Package(string version, string type) => Encoding.UTF8.GetBytes($"{type} {version}"); // the hashes and the size are all that is checked

    // releases.win.json as a release of ours has it: its full package and, when a release came before it, the delta from that one and that one's full package (which is not among this release's files)
    static void Publish(ConcurrentDictionary<string, byte[]> files, string version, string? before = null, bool badChecksum = false, bool withPackages = true)
    {
        static string Asset(string version, string type, bool bad = false)
        {
            var bytes = Package(version, type);
            var hashed = bad ? Package(version, "other") : bytes;
            return $$"""{"PackageId":"{{Id}}","Version":"{{version}}","Type":"{{type}}","FileName":"{{Name(version, type)}}","SHA1":"{{Convert.ToHexString(SHA1.HashData(hashed))}}","SHA256":"{{Convert.ToHexString(SHA256.HashData(hashed))}}","Size":{{bytes.Length}}}""";
        }

        List<string> assets = [Asset(version, "Full", badChecksum)];
        if (before is not null) assets.AddRange([Asset(version, "Delta"), Asset(before, "Full")]);
        if (withPackages)
            foreach (var type in new[] { "Full", "Delta" }) files[Name(version, type)] = Package(version, type);
        files["releases.win.json"] = Encoding.UTF8.GetBytes($$"""{"Assets":[{{string.Join(",", assets)}}]}""");
    }

    sealed class Server : IAsyncDisposable
    {
        public ConcurrentDictionary<string, byte[]> Files { get; } = new();
        public ConcurrentQueue<string> Asked { get; } = new();
        public int Refuses; // every request gets this status; 0: the files
        public bool Silent; // takes the request and never answers
        public TimeSpan Pause; // a package arrives byte by byte, with this between them
        public bool Stalls; // and stops coming half way
        WebApplication app = null!;

        public LatestReleaseSource Source(TimeSpan? quiet = null) => new(app.Urls.Single() + "/releases/latest/download/", quiet: quiet);

        public static async Task<Server> Start()
        {
            var s = new Server();
            var b = WebApplication.CreateSlimBuilder();
            b.Logging.ClearProviders();
            b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            s.app = b.Build();
            s.app.Run(async ctx =>
            {
                var name = ctx.Request.Path.Value!.Split('/')[^1];
                s.Asked.Enqueue(name);
                if (s.Silent) await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                else if (s.Refuses != 0) ctx.Response.StatusCode = s.Refuses;
                else if (!s.Files.TryGetValue(name, out var bytes)) ctx.Response.StatusCode = 404;
                else
                {
                    ctx.Response.ContentLength = bytes.Length;
                    if (name.EndsWith(".nupkg") && (s.Stalls || s.Pause > TimeSpan.Zero))
                        for (var i = 0; i < bytes.Length; i++)
                        {
                            await ctx.Response.Body.WriteAsync(bytes.AsMemory(i, 1), ctx.RequestAborted);
                            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                            await Task.Delay(s.Stalls && i == bytes.Length / 2 ? Timeout.InfiniteTimeSpan : s.Pause, ctx.RequestAborted);
                        }
                    else await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
                }
            });
            await s.app.StartAsync(TestContext.Current.CancellationToken);
            return s;
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    /// <param name="package">The full package the installation kept, which a delta would be laid over; null: none.</param>
    static (LauncherUpdater Updater, UpdateManager Manager, string Packages, LogLines Log) Installed(TempDir dir, IUpdateSource source, string version, string? package = null)
    {
        var packages = Path.Combine(dir.Path, "packages");
        var kept = package is null ? null : new VelopackAsset { PackageId = Id, Version = SemanticVersion.Parse(package), Type = VelopackAssetType.Full, FileName = Name(package, "Full") };
        var manager = new UpdateManager(source, null, new TestVelopackLocator(Id, version, packages, null, null, null, localPackage: kept));
        var log = new LogLines();
        return (new LauncherUpdater(manager, () => false, null, log), manager, packages, log);
    }

    // the launcher's real address, without the network
    sealed class Recorder(ConcurrentDictionary<string, byte[]> files) : IFileDownloader
    {
        public List<string> Asked { get; } = [];

        byte[] Get(string url)
        {
            var path = new Uri(url).GetLeftPart(UriPartial.Path);
            Asked.Add(path);
            return files[path.Split('/')[^1]];
        }

        public Task DownloadFile(string url, string targetFile, Action<int> progress, IDictionary<string, string>? headers = null, double timeout = 30, CancellationToken cancelToken = default) =>
            File.WriteAllBytesAsync(targetFile, Get(url), cancelToken);

        public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30) => Task.FromResult(Get(url));

        public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30) => Task.FromResult(Encoding.UTF8.GetString(Get(url)));
    }

    // never api.github.com, and never a release by its tag: releases/latest is never a draft or a pre-release
    [Fact]
    public async Task ACheckAndItsDownloadAskOnlyForTheFilesOfTheLatestRelease()
    {
        using var dir = new TempDir("updater-");
        ConcurrentDictionary<string, byte[]> files = new();
        Publish(files, "1.1.0", before: "1.0.0");
        var recorder = new Recorder(files);
        var (u, _, _, _) = Installed(dir, new LatestReleaseSource(downloader: recorder), "1.0.0");

        Assert.True(await u.CheckAsync());

        const string latest = "https://github.com/hunter-resurgence/hunter-resurgence/releases/latest/download/";
        Assert.Equal([latest + "releases.win.json", latest + Name("1.1.0", "Full")], recorder.Asked);
    }

    // the release's one delta was made from the version before; over an older package Velopack would keep files that changed in between
    [Theory]
    [InlineData("1.1.0", true)]
    [InlineData("1.0.0", false)]
    [InlineData(null, false)]
    public async Task TheDeltaIsOfferedOnlyOverTheVersionItWasMadeFrom(string? package, bool delta)
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        Publish(server.Files, "1.2.0", before: "1.1.0");
        var (_, manager, _, _) = Installed(dir, server.Source(), package ?? "1.1.0", package);

        var update = await manager.CheckForUpdatesAsync();

        Assert.Equal("1.2.0", update!.TargetFullRelease.Version.ToString());
        Assert.Equal(delta ? ["1.2.0"] : [], update.DeltasToTarget.Select(d => d.Version.ToString()));
    }

    [Fact]
    public async Task FromFurtherBehindTheFullPackageIsDownloaded()
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        Publish(server.Files, "1.2.0", before: "1.1.0");
        var (u, _, packages, _) = Installed(dir, server.Source(), "1.0.0", "1.0.0");

        Assert.True(await u.CheckAsync());

        Assert.Equal(["releases.win.json", Name("1.2.0", "Full")], server.Asked);
        Assert.Equal(Package("1.2.0", "Full"), File.ReadAllBytes(Path.Combine(packages, Name("1.2.0", "Full"))));
    }

    [Fact]
    public async Task APackageWithAWrongHashIsRefused()
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        Publish(server.Files, "1.1.0", badChecksum: true);
        var (u, _, packages, _) = Installed(dir, server.Source(), "1.0.0");

        var check = await u.CheckLauncherAsync();

        Assert.Equal(UpdateOutcome.DownloadFailed, check.Outcome);
        Assert.StartsWith("ChecksumFailedException", check.Detail);
        Assert.False(u.ApplyAndRestart());
        Assert.False(File.Exists(Path.Combine(packages, Name("1.1.0", "Full"))));
    }

    // a release without its feed, then one whose package is gone because a newer release took the address between the two requests
    [Fact]
    public async Task AReleaseThatIsNotCompleteYetIsFetchedByALaterCheck()
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        var (u, _, packages, log) = Installed(dir, server.Source(), "1.0.0");

        var check = await u.CheckLauncherAsync();
        Assert.Equal(UpdateOutcome.Failed, check.Outcome);
        Assert.Contains("404", check.Detail);

        Publish(server.Files, "1.1.0", withPackages: false);
        await u.RetryOnceAsync();
        Assert.False(u.Pending);
        Assert.Contains("404", log.Seen[^1]);

        Publish(server.Files, "1.2.0", before: "1.1.0");
        await u.RetryOnceAsync();
        Assert.True(u.Pending);
        Assert.True(File.Exists(Path.Combine(packages, Name("1.2.0", "Full"))));
    }

    [Theory]
    [InlineData("refused", "HttpRequestException")]
    [InlineData("403", "403")]
    [InlineData("silent", "TaskCanceledException")]
    public async Task ACheckThatGetsNoAnswerFailsAndWaitsForTheNextOne(string fault, string why)
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        // bound and never listening: the port stays ours (a parallel test cannot bind it) and a connect is refused
        using var dead = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        dead.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var source = fault == "refused" ? new LatestReleaseSource($"http://{dead.LocalEndPoint}/releases/latest/download/") : server.Source();
        server.Refuses = fault == "403" ? 403 : 0;
        server.Silent = fault == "silent";
        if (server.Silent) source.Timeout = 0.01; // minutes
        var (u, _, _, _) = Installed(dir, source, "1.0.0");

        var check = await u.CheckLauncherAsync();

        Assert.Equal(UpdateOutcome.Failed, check.Outcome);
        Assert.Contains(why, check.Detail);
        Assert.InRange(server.Asked.Count, 0, 2); // Velopack asks a second time, with the address in lower case; nothing more until the next tick
    }

    // Velopack's own limit ends a package request only until the server answers; a body that stopped half way was waited for without end
    [Fact]
    public async Task ADownloadThatStopsArrivingIsGivenUpAndALaterCheckGetsIt()
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        Publish(server.Files, "1.1.0");
        server.Stalls = true;
        var (u, _, packages, _) = Installed(dir, server.Source(TimeSpan.FromSeconds(2)), "1.0.0");

        var check = await u.CheckLauncherAsync();

        Assert.Equal(UpdateOutcome.DownloadFailed, check.Outcome);
        Assert.StartsWith("TimeoutException", check.Detail);
        Assert.False(File.Exists(Path.Combine(packages, Name("1.1.0", "Full"))));
        server.Stalls = false;
        await u.RetryOnceAsync();
        Assert.True(u.Pending);
    }

    [Fact]
    public async Task ASlowDownloadThatKeepsArrivingIsNotCutOff()
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        Publish(server.Files, "1.1.0");
        server.Pause = TimeSpan.FromMilliseconds(400); // ten bytes: longer in all than the 3 seconds of silence allowed
        var (u, _, packages, _) = Installed(dir, server.Source(TimeSpan.FromSeconds(3)), "1.0.0");
        var clock = Stopwatch.StartNew();

        Assert.True(await u.CheckAsync());

        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(3));
        Assert.Equal(Package("1.1.0", "Full"), File.ReadAllBytes(Path.Combine(packages, Name("1.1.0", "Full"))));
    }

    // a release taken back: the one marked latest is then older than the installed launcher
    [Fact]
    public async Task AnOlderLatestReleaseIsNotInstalled()
    {
        using var dir = new TempDir("updater-");
        await using var server = await Server.Start();
        Publish(server.Files, "1.0.0", before: "0.9.0");
        var (u, _, _, _) = Installed(dir, server.Source(), "1.1.0", "1.1.0");

        var check = await u.CheckLauncherAsync();

        Assert.Equal(UpdateOutcome.UpToDate, check.Outcome);
        Assert.Equal(["releases.win.json"], server.Asked);
    }
}
