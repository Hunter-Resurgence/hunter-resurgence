using System.Diagnostics;
using Resurgence.Launcher;
using Resurgence.Services.Mocks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Resurgence.Tests.LauncherApp;

public class LauncherBridgeTests
{
    static readonly MockLauncherBridge Rest = new(NullLogger<MockLauncherBridge>.Instance);

    [Fact]
    public void TheCommandLineHasTheCrashReporterOffTheBrowserSwitchesTheServerARandomNumberWithBit128ClearAndTheSteamFlagOnlyWithSteam()
    {
        Assert.Equal("-nosentry --disable-background-networking --disable-component-update --disable-sync --disable-client-side-phishing-detection --no-pings --disable-quic /connect:srv://x /param:0 /steam", LauncherBridge.Arguments("srv://x", 128, true));
        Assert.Equal("-nosentry --disable-background-networking --disable-component-update --disable-sync --disable-client-side-phishing-detection --no-pings --disable-quic /connect:srv://x /param:1 /steam", LauncherBridge.Arguments("srv://x", 129, true));
        Assert.Equal($"-nosentry --disable-background-networking --disable-component-update --disable-sync --disable-client-side-phishing-detection --no-pings --disable-quic /connect:u /param:{int.MaxValue - 128} /steam", LauncherBridge.Arguments("u", -1, true));
        Assert.Equal("-nosentry --disable-background-networking --disable-component-update --disable-sync --disable-client-side-phishing-detection --no-pings --disable-quic /connect:srv://x /param:1", LauncherBridge.Arguments("srv://x", 129, false));
    }

    // #1972: the browser switches of a bigger page come only with a size the dialog offers; at 100 % the command line is the one above
    [Theory]
    [InlineData(100, "")]
    [InlineData(125, " --blink-settings=viewportEnabled=true,viewportMetaEnabled=true,defaultFixedFontSize=14")]
    [InlineData(150, " --blink-settings=viewportEnabled=true,viewportMetaEnabled=true,defaultFixedFontSize=15")]
    [InlineData(175, "")]
    [InlineData(0, "")]
    public void ABiggerPageSizeAddsItsBrowserSwitches(int size, string switches)
    {
        Assert.Equal($"-nosentry {LauncherBridge.BrowserSwitches}{switches} /connect:u /param:1", LauncherBridge.Arguments("u", 1, false, size));
    }

    [Fact]
    public void TheGameStartsWithTheSavedPageSize()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var started = new List<ProcessStartInfo>();
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, "123", prefs: new Prefs { PageSize = 150 });
            Assert.True(b.StartGame("srv://x").Ok);
            Assert.Contains("defaultFixedFontSize=15 /connect:srv://x ", Assert.Single(started).Arguments);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1812: only the game this launcher started is watched; one that runs under the exe's name (another launcher's, Steam's) is never looked up
    [Fact]
    public async Task AGameThatThisLauncherDidNotStartIsNeverWatched()
    {
        var checks = new Queue<bool>([true, true, true]);
        var b = new LauncherBridge(() => LauncherFakes.Install, Rest, _ => checks.Count > 0 && checks.Dequeue(), LauncherFakes.Up, LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1));
        Assert.Null(await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(b.LastRun);
        Assert.Equal(3, checks.Count); // not even asked whether it runs
        Assert.Null(await new LauncherBridge(() => null, Rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null).WhenGameExitsAsync());
    }

    sealed class Throwing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new InvalidOperationException("a failure nobody planned for");
    }

    // the content step never fails a start, whatever it throws (docs/launcher.md#content-packages)
    [Fact]
    public void AContentStepThatFailsInAnyWayStillStartsTheGame()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var started = new List<ProcessStartInfo>();
            var lines = new LogLines();
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var content = new ContentPackages(Path.Combine(dir, "content"), key, new HttpClient(new Throwing()) { BaseAddress = new Uri("https://server.test") });
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), log: lines, content: content);

            Assert.Null(b.PrepareStart([]));  // before the server's launch endpoint, as the start flow does
            Assert.True(b.StartGame("srv://x").Ok);

            Assert.Single(started);
            Assert.Null(b.ContentDownload);
            Assert.Contains(lines.Seen, l => l.StartsWith("The content packages were not updated, the game starts anyway"));
        }
        finally { Directory.Delete(dir, true); }
    }

    sealed class Served(Dictionary<string, byte[]> bodies) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(
            bodies.TryGetValue(request.RequestUri!.AbsolutePath, out var body) ? new HttpResponseMessage { Content = new ByteArrayContent(body) } : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    // the content step sends the launcher's own sign-in as it is at each request, and a refusal (401) leaves the start going on
    [Fact]
    public void TheContentStepSendsTheCurrentSignIn()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var server = new SignInOnly();
            var content = new ContentPackages(Path.Combine(dir, "content"), key, new HttpClient(server) { BaseAddress = new Uri("https://server.test") });
            var session = "one";
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => LauncherFakes.Alive(), LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), content: content, session: () => session);

            Assert.Null(b.PrepareStart([]));
            session = "two";  // signed in again
            Assert.Null(b.PrepareStart([]));
            Assert.Equal(["hr_session=one", "hr_session=two"], server.Cookies);
            Assert.True(b.StartGame("srv://x").Ok);
        }
        finally { Directory.Delete(dir, true); }
    }

    sealed class SignInOnly : HttpMessageHandler
    {
        public List<string?> Cookies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Cookies.Add(request.Headers.TryGetValues("Cookie", out var cookie) ? string.Join("; ", cookie) : null);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
        }
    }

    // an add-on is said to be on only when the folder the game mounts has everything it needs
    [Fact]
    public void TheContentStepSaysTheMountedVersionAndTheAddOnsWhoseContentIsMounted()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var bodies = new Dictionary<string, byte[]>();
            void Publish(params (string Name, int Version)[] packages)
            {
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([1]));
                var list = System.Text.Encoding.UTF8.GetBytes("{\"packages\":[" + string.Join(",", packages.Select(p =>
                    $$"""{"name":"{{p.Name}}","version":{{p.Version}},"files":[{"name":"{{p.Name}}.arc","size":1,"sha256":"{{hash}}"}]}""")) + "]}");
                bodies["/content/list"] = list;
                bodies["/content/list.sig"] = key.SignData(list, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
                foreach (var p in packages) bodies[$"/content/files/{p.Name}.arc"] = [1];
            }
            var content = new ContentPackages(Path.Combine(dir, "content"), key, new HttpClient(new Served(bodies)) { BaseAddress = new Uri("https://server.test") });
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => LauncherFakes.Alive(), LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), content: content);
            void Says(int version, string[] on, string[] addons)
            {
                var mounted = b.PrepareStart(on);
                Assert.Equal(version, mounted?.Version);
                Assert.Equal(addons, mounted?.Addons);
            }

            Publish(("community", 16), ("mandarin_flocks", 1));
            Says(16, ["wolverine", "mandarin_duck"], ["wolverine", "mandarin_duck"]);
            Says(16, ["wolverine"], ["wolverine"]);
            Says(16, [], []);
            Publish(("community", 15));  // a list without the ducks' package
            Says(15, ["wolverine", "mandarin_duck"], ["wolverine"]);
            Publish(("other", 3));  // no permanent package: its version is not known
            Assert.Null(b.PrepareStart(["wolverine"]));
        }
        finally { Directory.Delete(dir, true); }
    }

    sealed class Waiting(TaskCompletionSource gate) : HttpMessageHandler
    {
        public TaskCompletionSource Asked { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    // a second Play while the content step downloads is told the game is already starting, before the server is asked anything
    [Fact]
    public async Task ASecondPlayDuringTheContentStepIsToldTheGameIsAlreadyStarting()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var gate = new TaskCompletionSource();
            var handler = new Waiting(gate);
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var content = new ContentPackages(Path.Combine(dir, "content"), key, new HttpClient(handler) { BaseAddress = new Uri("https://server.test") });
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => LauncherFakes.Alive(), LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), content: content);

            var prepare = Task.Run(() => b.PrepareStart([]));
            await handler.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("Launch.AlreadyStarting", b.RefuseStart()?.Error);
            Assert.Equal("Launch.AlreadyStarting", b.StartGame("srv://x").Error);

            gate.SetResult();
            await prepare.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(b.RefuseStart());
            Assert.True(b.StartGame("srv://x").Ok);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task SkippingTheContentDownloadLetsTheStartGoOnWithWhatIsThere()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var handler = new Waiting(new TaskCompletionSource());  // the server never answers
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var content = new ContentPackages(Path.Combine(dir, "content"), key, new HttpClient(handler) { BaseAddress = new Uri("https://server.test") });
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => LauncherFakes.Alive(), LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), content: content, contentNoticeAfter: TimeSpan.FromMilliseconds(100));
            var shown = new TaskCompletionSource<Resurgence.Services.ContentDownload>();
            b.StartStateChanged += () => { if (b.ContentDownload is { } d) shown.TrySetResult(d); };
            b.SkipContentDownload();  // nothing runs: nothing happens

            var prepare = Task.Run(() => b.PrepareStart([]));
            // the list is still awaited: the line is there, with nothing to count yet, and its button ends the step
            Assert.Equal(new Resurgence.Services.ContentDownload(0, 0), await shown.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            b.SkipContentDownload();

            Assert.Null(await prepare.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Null(b.RefuseStart());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void StartsTheExeInItsFolderUnlessItAlreadyRuns()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        // the exe sits in a subfolder of the game folder, as `client_exe` allows: it must start in its own folder
        var exe = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "bin")).FullName, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var started = new List<ProcessStartInfo>();
            var running = false;
            var b = new LauncherBridge(() => new(dir, exe), Rest, e => running && e == exe, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), leftOverWithin: TimeSpan.FromMilliseconds(30));

            Assert.True(b.StartGame("srv://x").Ok);
            var i = Assert.Single(started);
            Assert.Equal(exe, i.FileName);
            Assert.Equal(Path.GetDirectoryName(exe), i.WorkingDirectory);
            Assert.StartsWith("-nosentry " + LauncherBridge.BrowserSwitches + " /connect:srv://x /param:", i.Arguments);
            Assert.EndsWith(" /steam", i.Arguments);
            Assert.Equal("123", i.Environment["SteamAppId"]);
            Assert.Equal("123", i.Environment["SteamGameId"]);

            running = true;
            Assert.Equal("Launch.LeftOver", b.StartGame("srv://x").Error); // no process is known to have a window
            Assert.Single(started);

            running = false;
            Assert.Equal("Launch.Failed", b.StartGame("srv://x /y").Error);
            Assert.Single(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1247: the game's own start code quits with exit code 0 when Windows has under 512 MB available; the start says so instead of starting it
    [Theory]
    [InlineData(100L << 20, false)]
    [InlineData((512L << 20) - 1, false)]
    [InlineData(512L << 20, true)]
    [InlineData(4L << 30, true)]
    [InlineData(null, true)]
    public void AStartWithUnder512MbOfPhysicalMemoryAvailableIsRefusedAndStartsNothing(long? available, bool starts)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var started = new List<ProcessStartInfo>();
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), availableMemory: () => available);
            var result = b.StartGame("srv://x");
            Assert.Equal(starts, result.Ok);
            Assert.Equal(starts ? 1 : 0, started.Count);
            if (!starts) Assert.Equal("Launch.LowMemory", result.Error);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A bridge for a game that runs under the exe's name. <paramref name="own"/>: this launcher started it (process 41); false: another launcher's or the player's, which the launcher must never touch. Stopped: the ids of the games it was asked to end.</summary>
    static (LauncherBridge Bridge, List<ProcessStartInfo> Started, List<nint> Shown, List<int> Stopped, Action<bool> Running, Action<IReadOnlyList<ClientProcess>> Processes, string Dir) Running(bool stopWorks = true, bool denied = false, LogLines? log = null, TimeSpan? leftOver = null, bool held = false, List<string>? asked = null, bool own = true, Func<IReadOnlyList<ClientCopy>>? copies = null, Func<IReadOnlyList<ClientCopy>, Task<bool>>? stopCopies = null, bool exitUnknown = false, Action<GameProcess>? ownGame = null, RunHistory? history = null)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        var started = new List<ProcessStartInfo>();
        var shown = new List<nint>();
        var stopped = new List<int>();
        var (running, exited) = (true, false);
        void End() { running = false; exited = true; }
        var owner = new GameOwner();
        // the own game lived from an hour ago and, once it has exited, ended ten minutes ago: its children started in between
        var now = DateTime.UtcNow;
        if (own)
        {
            var ownProcess = new GameProcess(() => false, () => exited ? 0 : null) { Id = 41, Times = () => (now.AddMinutes(-60), exited && !exitUnknown ? now.AddMinutes(-10) : null) };
            owner.Set(ownProcess);
            ownGame?.Invoke(ownProcess);
        }
        IReadOnlyList<ClientProcess> processes = [];
        Func<string, bool>? heldGame = held ? e => { asked?.Add(e); if (stopWorks) End(); return running; } : null; // GameFiles.ClientBlocks: ends a held client, then says whether one still runs
        var b = new LauncherBridge(() => new(dir, exe), Rest, e => running && e == exe, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, null,
            processes: _ => processes, bringToFront: shown.Add, stopClient: (g, _) => { stopped.Add(g.Id); if (stopWorks) End(); return Task.FromResult(denied); },
            log: log, poll: TimeSpan.FromMilliseconds(1), leftOverWithin: leftOver ?? TimeSpan.FromMilliseconds(100), blocks: heldGame, owner: owner,
            copies: copies is null ? null : _ => copies(), stopCopies: stopCopies is null ? null : (c, _) => stopCopies(c), history: history);
        return (b, started, shown, stopped, r => { running = r; exited |= !r; }, p => processes = p, dir);
    }

    // #1325: a crashed game stays alive behind Windows' error-reporting window; nobody sees it after a hunt, and the next start was refused for ever.
    // #1551: GameFiles.ClientBlocks (the helper every refusing caller shares) decides at once, not after the 20 s a game that is only closing is given
    [Fact]
    public async Task ACrashedGameHeldByErrorReportingIsEndedAndTheStartGoesOn()
    {
        var asked = new List<string>();
        var (b, started, _, stopped, _, processes, dir) = Running(held: true, asked: asked);
        try
        {
            processes([new(41, 0), new(42, 0)]);
            Assert.True(b.StartGame("srv://x").Ok);
            Assert.Equal([Path.Combine(dir, "client.exe")], asked); // asked once, before the wait
            Assert.Empty(stopped); // the client-named processes are never all stopped: the helper ends only the held ones
            Assert.Single(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1552: stuck helpers keep the exe "running" for good: a main process that was still closing at the first look ends the wait when it is gone, not after the 20 s
    [Fact]
    public void AMainProcessThatClosesWhileStuckCopiesStayEndsTheWaitAtOnce()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            IReadOnlyList<ClientProcess> processes = [new(41, 0), new(99, 0)];
            var started = new List<ProcessStartInfo>();
            var owner = new GameOwner();
            owner.Set(new GameProcess(() => false, () => processes.Any(p => p.Id == 41) ? null : 0) { Id = 41 }); // this launcher's game: its main process
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => true, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, null,
                processes: _ => processes, blocks: _ => processes.Any(p => p.Id == 41), poll: TimeSpan.FromMilliseconds(5), leftOverWithin: TimeSpan.FromSeconds(30), owner: owner);
            _ = Task.Delay(100).ContinueWith(_ => processes = [new(99, 0)]); // the main process is gone, the helper stays

            var waited = Stopwatch.StartNew();
            Assert.True(b.StartGame("srv://x").Ok);

            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "the wait ended when the main process closed");
            Assert.Single(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AHeldGameThatCannotBeEndedIsStillALeftOver()
    {
        var (b, started, _, _, _, processes, dir) = Running(stopWorks: false, held: true);
        try
        {
            processes([new(41, 0)]);
            Assert.Equal("Launch.LeftOver", b.StartGame("srv://x").Error);
            Assert.Empty(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ClosingAWindowlessClientStartsNothing()
    {
        var (b, started, shown, stopped, _, processes, dir) = Running();
        try
        {
            processes([new(41, 0), new(42, 0)]);
            Assert.Equal("Launch.LeftOver", b.StartGame("srv://x").Error);
            Assert.Empty(started);
            Assert.Empty(shown);

            Assert.True((await b.CloseGameAsync()).Ok);
            Assert.Equal([41], stopped);
            Assert.Empty(started); // the player starts again from the page: the refused link is not repeated
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AClientWithAWindowIsShownAndClosingItStartsNothing()
    {
        var (b, started, shown, _, _, processes, dir) = Running();
        try
        {
            processes([new(41, 777), new(42, 0)]);
            Assert.Equal("Launch.AlreadyRunning", b.StartGame("srv://x").Error);
            Assert.Equal<nint>([777], shown);
            Assert.Empty(started);

            Assert.True((await b.CloseGameAsync()).Ok);
            Assert.Empty(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1812: with the real launcher's game running, the staging launcher neither shows it nor closes it nor starts a second one
    [Fact]
    public async Task AGameThatThisLauncherDidNotStartIsNeverShownOrClosedAndBlocksTheStart()
    {
        var log = new LogLines();
        var (b, started, shown, stopped, _, processes, dir) = Running(own: false, log: log, leftOver: TimeSpan.FromSeconds(30));
        try
        {
            processes([new(50, 777)]);
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.Empty(shown);
            Assert.Empty(started);
            Assert.Contains(log.Seen, l => l.Contains("this launcher did not start it"));

            var told = new List<string?>();
            b.StartStateChanged += () => told.Add(b.ClosingGame);
            Assert.Equal("Launch.OtherGame", (await b.CloseGameAsync()).Error);
            Assert.Empty(stopped);
            Assert.Empty(told); // nothing "closing" was shown: nothing was closed
            Assert.Empty(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A copy of the exe as the launcher reads it: a main-type process Windows lets it end, which therefore blocks a start.</summary>
    static ClientCopy Copy(int id, int parent, DateTime? started = null, bool stuck = false, bool window = false, bool helper = true) =>
        new(id, parent, helper ? "client.exe --type=gpu-process" : "client.exe", started ?? DateTime.UtcNow.AddMinutes(-30), 1, window, stuck ? null : ClientCopies.StillActive, false);

    // a game of this launcher's that has closed leaves windowless children winding down: they are waited for as before, not taken for another launcher's game
    [Fact]
    public void LeftOverChildrenOfAGameThisLauncherStartedAreWaitedForAndNotAnotherLaunchersGame()
    {
        var gone = false;
        var (b, started, _, _, running, processes, dir) = Running(leftOver: TimeSpan.FromSeconds(10), copies: () => gone ? [] : [Copy(77, 41)]);
        try
        {
            running(false); // the own game (41) has exited ...
            running(true); // ... while a child of it still runs, and is gone a moment later
            processes([new(77, 0)]);
            var told = new List<string?>();
            b.StartStateChanged += () => told.Add(b.ClosingGame);
            _ = Task.Delay(50).ContinueWith(_ => { gone = true; running(false); });

            Assert.True(b.StartGame("srv://x").Ok);

            Assert.Contains("Launch.ClosingPrevious", told);
            Assert.Single(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #2426: the own game has its exit code but Windows has not finished ending it: it is waited for, not taken for another's game. Another's exiting game still refuses Play
    [Theory]
    [InlineData(41, true)]
    [InlineData(77, false)]
    public void AnOwnGameStillExitingIsWaitedForAndAnothersRefusesPlay(int id, bool own)
    {
        var gone = false;
        var (b, started, _, _, running, processes, dir) = Running(leftOver: TimeSpan.FromSeconds(30),
            copies: () => gone ? [] : [Copy(id, 1, helper: false) with { ExitCode = 1 }]);
        try
        {
            running(false);
            running(true);
            processes([new(id, 0)]);
            if (own) _ = Task.Delay(50).ContinueWith(_ => { gone = true; running(false); });

            Assert.Equal(own ? null : "Launch.OtherGame", b.StartGame("srv://x").Error);

            Assert.Equal(own ? 1 : 0, started.Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    // a process that was given the game's id after the game had exited started its children after that exit: they are not the launcher's, never ended, and Play is refused
    [Fact]
    public async Task ACopyOfAReusedProcessIdThatStartedAfterTheGameEndedIsNotTheLaunchersAndNeverEnded()
    {
        var ended = new List<int>();
        var (b, started, _, _, running, processes, dir) = Running(leftOver: TimeSpan.FromSeconds(30),
            copies: () => [Copy(77, 41, DateTime.UtcNow.AddMinutes(-1))], // its parent id is the dead game's, but it started 9 minutes after that game ended
            stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); return Task.FromResult(false); });
        try
        {
            running(false);
            running(true);
            processes([new(77, 0)]);
            var waited = Stopwatch.StartNew();
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Equal("Launch.OtherGame", (await b.CloseGameAsync()).Error);
            Assert.Empty(ended);
            Assert.Empty(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    // only the browser helpers are the leftovers: a windowless main process or a copy with a window of that parent is never taken for one
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task OnlyAWindowlessBrowserHelperIsALeftOverOfTheGame(bool helper, bool window)
    {
        var ended = new List<int>();
        var (b, _, _, _, running, processes, dir) = Running(leftOver: TimeSpan.FromSeconds(30), copies: () => [Copy(77, 41, helper: helper, window: window)],
            stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); return Task.FromResult(false); });
        try
        {
            running(false);
            running(true);
            processes([new(77, window ? 5 : 0)]);
            Assert.Equal("Launch.OtherGame", (await b.CloseGameAsync()).Error);
            Assert.Empty(ended);
        }
        finally { Directory.Delete(dir, true); }
    }

    // a copy that is not a child of this launcher's game is another's, whatever else is left over
    [Fact]
    public void ABlockingCopyThatIsNoChildOfThisLaunchersGameRefusesTheStartAtOnceBesideItsOwnLeftovers()
    {
        var (b, started, _, stopped, running, processes, dir) = Running(leftOver: TimeSpan.FromSeconds(30), copies: () => [Copy(77, 41), Copy(88, 5)]);
        try
        {
            running(false);
            running(true);
            processes([new(77, 0), new(88, 0)]);
            var waited = Stopwatch.StartNew();
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Empty(started);
            Assert.Empty(stopped);
        }
        finally { Directory.Delete(dir, true); }
    }

    // the dead end of "Close the game" after the game quit or crashed: the leftover child is ended, an unrelated process of the same name is not
    [Fact]
    public async Task CloseTheGameEndsTheLeftOverChildrenOfTheGameThisLauncherStartedAndNothingElse()
    {
        var ended = new List<int>();
        var live = true;
        Action<bool> set = _ => { };
        var (b, started, _, stopped, running, processes, dir) = Running(leftOver: TimeSpan.FromMilliseconds(100), stopWorks: false,
            copies: () => [.. live ? new[] { Copy(77, 41) } : [], Copy(88, 5, stuck: true), Copy(89, 41, DateTime.UtcNow.AddHours(-2), stuck: true)], // 88 and 89: unreadable, so no block; 89 has the game's parent id but started long before it
            stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); live = false; set(false); return Task.FromResult(false); });
        set = running;
        try
        {
            running(false); // the own game (41) has gone ...
            running(true); // ... its children have not
            processes([new(77, 0)]);
            Assert.Equal("Launch.LeftOver", b.StartGame("srv://x").Error);
            Assert.Empty(started);

            Assert.True((await b.CloseGameAsync()).Ok);

            Assert.Equal([77], ended);
            Assert.Empty(stopped); // no game of its own was running: nothing was stopped by the own-game path
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task CloseTheGameSaysOtherGameWhenWhatRunsIsNoLeftOverOfThisLaunchersGame()
    {
        var ended = new List<int>();
        var (b, _, _, _, _, _, dir) = Running(own: false, copies: () => [Copy(88, 5)], stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); return Task.FromResult(false); });
        try
        {
            Assert.Equal("Launch.OtherGame", (await b.CloseGameAsync()).Error);
            Assert.Empty(ended);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1829: a launcher that was restarted knows no leftover of its earlier run: runs.json names a process id and wall times, which prove nothing about who holds that id now. Play refuses at once, Close ends nothing
    [Fact]
    public async Task AReopenedLauncherTakesNoCopyForTheLeftOverOfAnEarlierRun()
    {
        using var temp = new TempDir("resurgence-test-");
        var history = new RunHistory(Path.Combine(temp.Path, "runs.json"));
        history.Add(new(DateTimeOffset.UtcNow.AddMinutes(-20), TimeSpan.FromMinutes(10), 1, true, Pid: 41)); // what the launcher before this change wrote: the helper below fits it by parent and time
        var ended = new List<int>();
        var (b, started, _, _, _, processes, dir) = Running(own: false, leftOver: TimeSpan.FromSeconds(30), history: history, copies: () => [Copy(77, 41, DateTime.UtcNow.AddMinutes(-15))], stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); return Task.FromResult(false); });
        try
        {
            processes([new(77, 0)]);
            var waited = Stopwatch.StartNew();
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Equal("Launch.OtherGame", (await b.CloseGameAsync()).Error);
            Assert.Empty(started);
            Assert.Empty(ended);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1829: once the launcher has let go of the game's handle its id can go to another program, and a clock set back cannot be told from that: a helper that fits the old run by parent and time is another's unless it was verified while the handle was open
    [Fact]
    public async Task AfterTheHandleIsClosedAHelperThatOnlyFitsTheOldRunIsNeverEnded()
    {
        GameProcess? game = null;
        var ended = new List<int>();
        // 41: the game, long gone; its id went to another game that has since exited and left 77 behind, which started inside the old run by a clock that was set back
        var (b, started, _, _, running, processes, dir) = Running(leftOver: TimeSpan.FromMilliseconds(100), ownGame: g => game = g,
            copies: () => [Copy(77, 41, DateTime.UtcNow.AddMinutes(-30))], stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); return Task.FromResult(false); });
        try
        {
            running(false);
            game!.Dispose();
            running(true);
            processes([new(77, 0)]);
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.Equal("Launch.OtherGame", (await b.CloseGameAsync()).Error);
            Assert.Empty(started);
            Assert.Empty(ended);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1829: what the watch verified while the game's handle was open stays the launcher's own after the handle is closed: that helper (by id and exact creation time) is ended, and only it
    [Fact]
    public async Task AHelperVerifiedWhileTheGamesHandleWasOpenIsEndedAfterItIsClosed()
    {
        using var s = new Start();
        var created = DateTime.UtcNow.AddMinutes(-30);
        var (code, live) = ((int?)null, false);
        var copies = new List<ClientCopy>();
        var ended = new List<(int Id, DateTime? Started)>();
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => live, i => new GameProcess(() => true, () => code) { Id = 41, Times = () => (created, code is null ? null : created.AddMinutes(20)) }, LauncherFakes.Signed, "123",
            poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, leftOverWithin: TimeSpan.FromMilliseconds(100), copies: _ => [.. copies], stopCopies: (c, _) => { ended.AddRange(c.Select(x => (x.Id, x.Started))); live = false; return Task.FromResult(false); },
            processes: _ => live ? [new(77, 0)] : []);
        Assert.True(b.StartGame("srv://x").Ok);
        live = true;
        // the game quits and leaves two helpers: 77 started in its run, 88 is another's with the same parent id but a time before the game existed
        var helper = created.AddMinutes(5);
        // 78 has our helper's id as its parent (a stale parent id of a foreign helper that ours got later looks the same): a grandchild is never verified
        copies.AddRange([Copy(77, 41, helper), Copy(88, 41, created.AddMinutes(-5)), Copy(78, 77, helper.AddMinutes(1))]);
        code = 0;
        await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)); // the game's handle is closed after this

        Assert.True((await b.CloseGameAsync()).Ok);

        Assert.Equal([(77, (DateTime?)helper)], ended);
    }

    /// <summary>A bridge whose game (process 41, created half an hour ago) the test ends by setting Code, with a process list that is the test's.</summary>
    sealed class Watched : IDisposable
    {
        readonly Start start = new();
        public int? Code;
        public bool Live;
        public readonly List<int> Ended = [];
        public int Calls;
        public readonly LauncherBridge Bridge;

        public Watched(Func<int, IReadOnlyList<ClientCopy>> copies, TimeSpan? scanWithin = null, TimeSpan? earlyWithin = null)
        {
            var created = DateTime.UtcNow.AddMinutes(-30);
            Bridge = new(() => new(Path.GetDirectoryName(start.Exe)!, start.Exe), Rest, _ => Live, i => new GameProcess(() => true, () => Code) { Id = 41, Times = () => (created, Code is null ? null : created.AddMinutes(20)) }, LauncherFakes.Signed, "123",
                poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, leftOverWithin: TimeSpan.FromMilliseconds(100), copies: _ => copies(Interlocked.Increment(ref Calls)), stopCopies: (c, _) => { Ended.AddRange(c.Select(x => x.Id)); Live = false; return Task.FromResult(false); },
                processes: _ => Live ? [new(77, 0)] : [], scanWithin: scanWithin, earlyWithin: earlyWithin);
            Assert.True(Bridge.StartGame("srv://x").Ok);
            Live = true;
        }

        public void Dispose() => start.Dispose();
    }

    // #1829: the exit code and the run's time are taken before the process list is read: a game seen exiting inside the early limit is an early exit, whatever the list takes
    [Fact]
    public async Task ASlowProcessListAfterTheExitNeverMovesTheExitOutOfTheEarlyBranch()
    {
        using var w = new Watched(_ => { Thread.Sleep(700); return []; }, earlyWithin: TimeSpan.FromMilliseconds(400));
        w.Code = 0;
        var exit = await w.Bridge.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(exit!.Early);
        Assert.True(w.Calls >= 1);
    }

    // #1829: a process list that does not answer within its hard limit verifies nothing: the exit is reported, and Close the game ends none of the helpers
    [Fact]
    public async Task AProcessListThatDoesNotAnswerAfterTheExitVerifiesNothingAndCloseEndsNone()
    {
        var gate = new ManualResetEventSlim();
        try
        {
            using var w = new Watched(call => { if (call == 1) gate.Wait(TimeSpan.FromSeconds(20)); return [Copy(77, 41, DateTime.UtcNow.AddMinutes(-25))]; }, scanWithin: TimeSpan.FromMilliseconds(100));
            w.Code = 0;
            var waited = Stopwatch.StartNew();
            await w.Bridge.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5));

            Assert.Equal("Launch.OtherGame", (await w.Bridge.CloseGameAsync()).Error);
            Assert.Empty(w.Ended);
        }
        finally { gate.Set(); }
    }

    // #1829: only a direct child of the game is a leftover: a process whose parent id is a helper's, whatever its time, is another's (a foreign helper keeps a stale parent id that a helper of ours can get later, after a clock change)
    [Theory]
    [InlineData(-5)] // started before our helper: its parent id belonged to a process that came earlier
    [InlineData(5)] // inside the run, after our helper
    [InlineData(1500)] // after the run
    public async Task AChildOfAnOwnLeftOverIsNeverOwn(int secondsAfterLeftOver)
    {
        var leftOver = DateTime.UtcNow.AddMinutes(-30); // the helper started in a run that ended ten minutes later (the own game of Running, 60 to 10 minutes ago)
        var ended = new List<int>();
        var (b, started, _, _, running, processes, dir) = Running(leftOver: TimeSpan.FromMilliseconds(100),
            copies: () => [Copy(77, 41, leftOver), Copy(78, 77, leftOver.AddSeconds(secondsAfterLeftOver))], stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); return Task.FromResult(false); });
        try
        {
            running(false); // the own game has gone, its children have not
            running(true);
            processes([new(77, 0), new(78, 0)]);
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.Empty(started);
            Assert.Equal("Launch.CloseFailed", (await b.CloseGameAsync()).Error); // the direct child is ended, the stranger never
            Assert.Equal([77], ended);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1832: the refusals that need no server answer, decided on the first look (RefuseStart), never waiting
    [Fact]
    public void RefuseStartSaysWhatTheStartWouldRefuseAtOnceAndWaitsForNothing()
    {
        // another launcher's game with a window
        var (other, _, _, _, _, otherProcesses, otherDir) = Running(own: false, leftOver: TimeSpan.FromSeconds(30));
        // the own game closing: the start itself waits for it, so no refusal
        var (closing, _, _, _, running, closingProcesses, closingDir) = Running(leftOver: TimeSpan.FromSeconds(30), copies: () => [Copy(77, 41)]);
        // the own game with a window
        var (shown, _, _, _, _, shownProcesses, shownDir) = Running();
        try
        {
            otherProcesses([new(88, 999)]);
            var waited = Stopwatch.StartNew();
            Assert.Equal("Launch.OtherGame", other.RefuseStart()?.Error);

            running(false);
            running(true);
            closingProcesses([new(77, 0)]);
            Assert.Null(closing.RefuseStart());
            Assert.Null(closing.ClosingGame);

            shownProcesses([new(41, 555)]);
            Assert.Equal("Launch.AlreadyRunning", shown.RefuseStart()?.Error);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10));
        }
        finally { Directory.Delete(otherDir, true); Directory.Delete(closingDir, true); Directory.Delete(shownDir, true); }
    }

    [Fact]
    public void RefuseStartSaysOtherGameWhileAnotherStartHoldsTheLockAndAlreadyStartingWhileThisOneRuns()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        var name = "hunter-resurgence-test-" + Guid.NewGuid().ToString("N");
        var (inside, release, taken, free) = (new ManualResetEventSlim(), new ManualResetEventSlim(), new ManualResetEventSlim(), new ManualResetEventSlim());
        var wait = TimeSpan.FromSeconds(10);
        Thread? other = null;
        Task<Resurgence.Services.Result>? first = null;
        try
        {
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, _ => { inside.Set(); release.Wait(wait); return LauncherFakes.Alive(); }, LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, startLock: () => GameStartLock.TryTake(name));
            Assert.Null(b.RefuseStart());

            other = new Thread(() => { using var _ = GameStartLock.TryTake(name); taken.Set(); free.Wait(wait); });
            other.Start();
            Assert.True(taken.Wait(wait));
            Assert.Equal("Launch.OtherGame", b.RefuseStart()?.Error);
            free.Set();
            Assert.True(other.Join(wait));
            Assert.Null(b.RefuseStart()); // the probe let the lock go again

            first = Task.Run(() => b.StartGame("srv://x"));
            Assert.True(inside.Wait(wait));
            Assert.Equal("Launch.AlreadyStarting", b.RefuseStart()?.Error);
            release.Set();
            Assert.True(first.Wait(wait) && first.Result.Ok);
            Assert.Null(b.RefuseStart());
        }
        finally
        {
            free.Set();
            release.Set();
            other?.Join(wait);
            first?.Wait(wait);
            Directory.Delete(dir, true);
        }
    }

    // #1832: the probe ends nothing and starts nothing: the clean-up of a game that the error-reporting window holds stays in the locked real start
    [Fact]
    public void RefuseStartCleansUpNothingAndTheRealStartStillDoes()
    {
        var asked = new List<string>();
        var (b, started, _, _, _, processes, dir) = Running(held: true, asked: asked);
        try
        {
            processes([new(41, 0)]); // the own game, windowless, held
            Assert.Null(b.RefuseStart());
            Assert.Empty(asked);
            Assert.Empty(started);

            Assert.True(b.StartGame("srv://x").Ok);
            Assert.Equal([Path.Combine(dir, "client.exe")], asked);
            Assert.Single(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    // a stranger's windowless game that runs beside the own game that is closing is refused before the server is asked
    [Fact]
    public void RefuseStartRefusesAForeignWindowlessGameBesideTheOwnGameThatIsClosing()
    {
        var (b, started, _, _, _, processes, dir) = Running(leftOver: TimeSpan.FromSeconds(30), copies: () => [Copy(77, 41), Copy(88, 5, helper: false)]);
        try
        {
            processes([new(77, 0), new(88, 0)]);
            var waited = Stopwatch.StartNew();
            Assert.Equal("Launch.OtherGame", b.RefuseStart()?.Error);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.Empty(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1829: a game that ended without its process telling when names no run: no wall clock stands in for the exit
    [Fact]
    public async Task AGameWhoseExitIsNotKnownNamesNoRunAndNothingIsTakenForItsLeftOver()
    {
        var ended = new List<int>();
        var (b, started, _, _, running, processes, dir) = Running(exitUnknown: true, leftOver: TimeSpan.FromMilliseconds(100),
            copies: () => [Copy(77, 41, DateTime.UtcNow.AddMinutes(-15))], stopCopies: c => { ended.AddRange(c.Select(x => x.Id)); return Task.FromResult(false); });
        try
        {
            running(false);
            running(true);
            processes([new(77, 0)]);
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.Equal("Launch.OtherGame", (await b.CloseGameAsync()).Error);
            Assert.Empty(started);
            Assert.Empty(ended);
        }
        finally { Directory.Delete(dir, true); }
    }

    // a second press while the launcher is still starting is no other launcher's start
    [Fact]
    public void ASecondStartWhileTheFirstRunsIsToldItIsAlreadyStartingAndStartsNothing()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var (inside, release) = (new ManualResetEventSlim(), new ManualResetEventSlim());
            var started = new List<ProcessStartInfo>();
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => { started.Add(i); inside.Set(); release.Wait(); return LauncherFakes.Alive(); }, LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false);
            var first = Task.Run(() => b.StartGame("srv://x"));
            inside.Wait();

            Assert.Equal("Launch.AlreadyStarting", b.StartGame("srv://x").Error);

            release.Set();
            Assert.True(first.Result.Ok);
            Assert.Single(started);
            Assert.True(b.StartGame("srv://x").Ok); // free again
        }
        finally { Directory.Delete(dir, true); }
    }

    // the other launcher's game may still be loading: no window yet, and no waiting for it as if it were this launcher's closing game
    [Fact]
    public void AWindowlessGameThatThisLauncherDidNotStartRefusesTheStartAtOnceAndIsNotWaitedFor()
    {
        var (b, started, shown, stopped, _, processes, dir) = Running(own: false, leftOver: TimeSpan.FromSeconds(30));
        try
        {
            processes([new(50, 0)]);
            var told = new List<string?>();
            b.StartStateChanged += () => told.Add(b.ClosingGame);
            var waited = Stopwatch.StartNew();

            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);

            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "refused without waiting for the 30 s");
            Assert.Empty(started);
            Assert.Empty(shown);
            Assert.Empty(stopped);
            Assert.DoesNotContain("Launch.ClosingPrevious", told);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OnlyTheWindowOfThisLaunchersOwnGameIsBroughtForwardWhenAnotherRunsToo()
    {
        var (b, started, shown, _, _, processes, dir) = Running();
        try
        {
            processes([new(50, 888), new(41, 777)]);
            Assert.Equal("Launch.AlreadyRunning", b.StartGame("srv://x").Error);
            Assert.Equal<nint>([777], shown);
            Assert.Empty(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ClosingWhenNothingRunsIsOkAndNothingIsStopped()
    {
        var (b, _, _, stopped, running, _, dir) = Running(own: false);
        try
        {
            running(false);
            Assert.True((await b.CloseGameAsync()).Ok);
            Assert.Empty(stopped);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1812: the game the launcher starts becomes the one it closes; a start never closes the game of the launcher's earlier start
    [Fact]
    public async Task TheGameThisLauncherStartedIsTheOneItClosesAndWatches()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        try
        {
            var (up, exited) = (false, false);
            var game = new GameProcess(() => true, () => exited ? 0 : null) { Id = 77 };
            var stopped = new List<int>();
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => up && !exited, _ => { up = true; return game; }, LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, stopClient: (g, _) => { stopped.Add(g.Id); exited = true; return Task.FromResult(false); });
            Assert.True(b.StartGame("srv://x").Ok);

            Assert.True((await b.CloseGameAsync()).Ok);
            Assert.Equal([77], stopped);
            var exit = await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(exit);
            Assert.Equal(77, b.LastRun!.Pid);
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1812: a second launcher (or a second start) cannot begin while the first holds the start lock; it is refused and starts nothing
    [Fact]
    public void AStartWhileAnotherHoldsTheStartLockIsRefusedAndTheLockIsFreedAfterEveryStart()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var exe = Path.Combine(dir, "client.exe");
        File.WriteAllText(exe, "");
        var name = "hunter-resurgence-test-" + Guid.NewGuid().ToString("N");
        try
        {
            var started = new List<ProcessStartInfo>();
            var b = new LauncherBridge(() => new(dir, exe), Rest, _ => false, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, startLock: () => GameStartLock.TryTake(name));

            // the other launcher is in the middle of its start (a mutex belongs to the thread that took it)
            var (taken, release) = (new ManualResetEventSlim(), new ManualResetEventSlim());
            var other = new Thread(() => { using var _ = GameStartLock.TryTake(name); taken.Set(); release.Wait(); });
            other.Start();
            taken.Wait();
            Assert.Equal("Launch.OtherGame", b.StartGame("srv://x").Error);
            Assert.Empty(started);
            release.Set();
            other.Join();

            Assert.True(b.StartGame("srv://x").Ok); // free again
            Assert.Single(started);
            var freed = false;
            var after = new Thread(() => { using var l = GameStartLock.TryTake(name); freed = l is not null; }); // released by that start, not kept
            after.Start();
            after.Join();
            Assert.True(freed);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TheGameFoldersFilesAreNotMovedWhileAnotherLauncherIsStarting()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var moved = Path.Combine(dir, "moved");
            var b = new LauncherBridge(() => new(dir, Path.Combine(dir, "client.exe")), Rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null, movedFiles: moved, startLock: () => null);
            Assert.Equal("Mods.Failed", b.RestoreModFiles().Error);
            Assert.False(Directory.Exists(moved));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AClientThatIsStillClosingIsWaitedForAndTheStartGoesOn()
    {
        var log = new LogLines();
        var (b, started, shown, _, running, processes, dir) = Running(log: log, leftOver: TimeSpan.FromSeconds(10));
        try
        {
            processes([new(41, 0)]);
            var told = new List<string?>();
            b.StartStateChanged += () => told.Add(b.ClosingGame);
            _ = Task.Delay(50).ContinueWith(_ => running(false)); // Alt+F4: the process is gone a moment later

            Assert.True(b.StartGame("srv://x").Ok);
            Assert.Single(started);
            Assert.Empty(shown);
            Assert.Contains("Launch.ClosingPrevious", told);
            Assert.Null(b.ClosingGame);
            Assert.Contains(log.Seen, l => l.Contains("pid 41 (no window)"));
            Assert.Contains(log.Seen, l => l.StartsWith("The client without a window exited after ") && l.EndsWith("the start goes on"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AWindowThatShowsWhileWaitingIsTheRunningGame()
    {
        var (b, started, shown, _, _, processes, dir) = Running(leftOver: TimeSpan.FromSeconds(10));
        try
        {
            processes([new(41, 0)]);
            _ = Task.Delay(50).ContinueWith(_ => processes([new(41, 777)])); // a game started elsewhere: it was loading

            Assert.Equal("Launch.AlreadyRunning", b.StartGame("srv://x").Error);
            Assert.Equal<nint>([777], shown);
            Assert.Empty(started);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AGameThatStaysIsALeftOverAfterTheWaitAndACloseFailure()
    {
        var log = new LogLines();
        var (stuck, started, _, _, _, processes, dir) = Running(stopWorks: false, log: log);
        try
        {
            processes([new(41, 0)]);
            Assert.Equal("Launch.LeftOver", stuck.StartGame("srv://x").Error);
            Assert.Empty(started);
            Assert.Null(stuck.ClosingGame);
            Assert.Contains(log.Seen, l => l.StartsWith("The client without a window still runs after ") && l.EndsWith("a left-over copy, pid 41 (no window)"));

            var told = new List<string?>();
            stuck.StartStateChanged += () => told.Add(stuck.ClosingGame);
            Assert.Equal("Launch.CloseFailed", (await stuck.CloseGameAsync()).Error);
            Assert.Equal(["Launch.Closing", null], told);
            Assert.Contains(log.Seen, l => l == "Close the game: asked, the client runs as pid 41 (no window)");
            Assert.Contains(log.Seen, l => l == "Close the game: the client still runs (not ended)");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AKillWindowsRefusesSaysTheGameRunsWithAdministratorRights()
    {
        var log = new LogLines();
        var (b, _, _, _, _, _, dir) = Running(stopWorks: false, denied: true, log: log);
        try
        {
            Assert.Equal("Launch.CloseDenied", (await b.CloseGameAsync()).Error);
            Assert.Contains(log.Seen, l => l == "Close the game: the client still runs (access denied)");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AMissingExeOrAFailedStartIsAFailedResult()
    {
        Assert.Equal("Launch.NoGame", new LauncherBridge(() => null, Rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null).StartGame("srv://x").Error);

        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var exe = Path.Combine(dir, "client.exe");
            File.WriteAllText(exe, "");
            var failing = new LauncherBridge(() => new(dir, exe), Rest, _ => false, _ => null, LauncherFakes.Signed, null);
            Assert.Equal("Launch.StartFailed", failing.StartGame("srv://x").Error);
            Assert.Null(failing.LastStartMode); // a start that failed says nothing of Steam
        }
        finally { Directory.Delete(dir, true); }
    }

    // #1057: CreateProcess fails with 740 (ERROR_ELEVATION_REQUIRED) when the exe is set to "Run this program as an administrator": the dialog says so
    [Theory]
    [InlineData(740, "Launch.StartElevation")]
    [InlineData(5, "Launch.StartFailed")]
    [InlineData(0, "Launch.StartFailed")]
    public void AFailedStartNamesTheElevationSettingOnlyForWindowsError740(int windowsError, string error)
    {
        Assert.Equal(error, LauncherBridge.StartFailure(windowsError));
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var exe = Path.Combine(dir, "client.exe");
            File.WriteAllText(exe, "");
            var failing = new LauncherBridge(() => new(dir, exe), Rest, _ => false, _ => { GameProcess.NoteStartError(windowsError, "CreateProcess", null); return null; }, LauncherFakes.Signed, null);
            Assert.Equal(error, failing.StartGame("srv://x").Error);
            // the next start does not carry the error over
            var again = new LauncherBridge(() => new(dir, exe), Rest, _ => false, _ => null, LauncherFakes.Signed, null);
            Assert.Equal("Launch.StartFailed", again.StartGame("srv://x").Error);
        }
        finally { Directory.Delete(dir, true); }
    }

    // one game install on disk for the start tests; Started has what the client was started with
    sealed class Start : IDisposable
    {
        readonly string dir = Directory.CreateTempSubdirectory().FullName;
        public readonly List<ProcessStartInfo> Started = [];
        public readonly LogLines Log = new();
        public readonly string Exe;
        /// <summary>The bridge's Steam wait: short, so a test whose Steam never signs in ends quickly; a test that waits for a sign-in sets it long (the wait is timed).</summary>
        public TimeSpan SteamWait = TimeSpan.FromMilliseconds(50);
        public Start() { Exe = Path.Combine(dir, "client.exe"); File.WriteAllText(Exe, ""); }
        public void Dispose() => Directory.Delete(dir, true);

        /// <param name="exits">The exit code each start ends with (null: the client keeps running), in the order of the starts.</param>
        public LauncherBridge Bridge(SteamProbes steam, params int?[] exits) => new(() => new(dir, Exe), Rest, _ => false,
            i => { Started.Add(i); var code = exits.Length >= Started.Count ? exits[Started.Count - 1] : null; return new GameProcess(() => false, () => code); },
            steam, "123", poll: TimeSpan.FromMilliseconds(1), steamWait: SteamWait, quitWithin: TimeSpan.FromMilliseconds(20), log: Log);

        public string[] Modes => [.. Started.Select(i => i.Arguments.EndsWith(" /steam") ? "steam" : "nosteam")];
    }

    [Fact]
    public void SteamNotInstalledStartsWithoutSteamAtOnce()
    {
        using var s = new Start();
        var started = 0;
        var b = s.Bridge(new(() => false, () => false, () => { started++; return true; }));
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["nosteam"], s.Modes);
        Assert.Equal("nosteam", b.LastStartMode);
        Assert.Equal(0, started); // Steam is not started, nothing is waited for
        Assert.Equal("123", s.Started[0].Environment["SteamAppId"]);
    }

    [Fact]
    public void TheModeOfTheLastStartIsNotToldWhileTheNextOneWaitsForSteam()
    {
        using var s = new Start();
        bool installed = false, signedIn = false;
        var b = s.Bridge(new(() => installed, () => signedIn, () => { signedIn = true; return true; }));
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal("nosteam", b.LastStartMode);

        // the next start: Steam is installed now, not signed in, and signs in during the wait
        (installed, signedIn) = (true, false);
        var told = new List<string?>();
        b.StartStateChanged += () => told.Add(b.LastStartMode);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.DoesNotContain("nosteam", told); // the old note must not come back while this start waits and then starts with Steam
        Assert.Equal("steam", b.LastStartMode);
        Assert.Equal(["nosteam", "steam"], s.Modes);
    }

    [Fact]
    public void SteamSignedInStartsWithSteamAndIsNotStartedAgain()
    {
        using var s = new Start();
        var b = s.Bridge(new(() => true, () => true, () => throw new InvalidOperationException()));
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam"], s.Modes);
        Assert.Equal("steam", b.LastStartMode);
        Assert.False(b.WaitingForSteam);
    }

    [Fact]
    public void SteamSignedOutIsStartedAndWaitedForAndTheGameStartsWithItWhenItSignsIn()
    {
        using var s = new Start { SteamWait = TimeSpan.FromMinutes(5) }; // ends at the 5th look, not by the wait
        var (looks, started, waiting) = (0, 0, new List<bool>());
        LauncherBridge? b = null;
        b = s.Bridge(new(() => true, () => ++looks > 4, () => { started++; return true; }));
        b.StartStateChanged += () => waiting.Add(b.WaitingForSteam);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam"], s.Modes);
        Assert.Equal(1, started);
        Assert.Contains(true, waiting); // "Starting Steam…" was shown ...
        Assert.False(b.WaitingForSteam);     // ... and is gone
    }

    [Fact]
    public void ASteamThatIsLateAfterTheWaitStartsWithoutSteamAndTheNextStartTriesItAgain()
    {
        using var s = new Start();
        var late = true;
        var b = s.Bridge(new(() => true, () => !late, () => true));
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal("nosteam", b.LastStartMode);
        Assert.Contains("The game starts without Steam: nobody signed in to Steam within 0 s", s.Log.Seen); // 50 ms here, 20 s in the launcher
        late = false;
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["nosteam", "steam"], s.Modes);
    }

    [Fact]
    public async Task StartWithoutSteamEndsTheWaitAtOnce()
    {
        using var s = new Start();
        var log = new LogLines();
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => false, i => { s.Started.Add(i); return LauncherFakes.Alive(); }, new(() => true, () => false, () => true), "123",
            poll: TimeSpan.FromMilliseconds(5), steamWait: TimeSpan.FromMinutes(5), log: log);
        b.StartWithoutSteam(); // nothing waits: ignored, it must not skip the next wait
        var start = Task.Run(() => b.StartGame("srv://x"));
        while (!b.WaitingForSteam) await Task.Delay(1);
        b.StartWithoutSteam();
        Assert.True((await start.WaitAsync(TimeSpan.FromSeconds(10))).Ok);
        Assert.Equal(["nosteam"], s.Modes);
        Assert.False(b.WaitingForSteam);
        Assert.Equal("nosteam", b.LastStartMode);
        Assert.Contains("The game starts without Steam: the player pressed Start without Steam", log.Seen);
    }

    [Fact]
    public void ASteamStartThatQuitsWith16010IsTriedOnceMoreWithoutSteam()
    {
        using var s = new Start();
        var b = s.Bridge(new(() => true, () => true, () => true), 16010);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam", "nosteam"], s.Modes);
        Assert.Equal("nosteam", b.LastStartMode);
        Assert.Equal(s.Started[0].Arguments.Replace(" /steam", ""), s.Started[1].Arguments); // the same server and number

        // never in a loop: a start without Steam that quits with 16010 is not tried again, nor is the retry
        using var noSteam = new Start();
        Assert.True(noSteam.Bridge(new(() => false, () => false, () => true), 16010, 16010).StartGame("srv://x").Ok);
        Assert.Equal(["nosteam"], noSteam.Modes);
        using var twice = new Start();
        Assert.True(twice.Bridge(new(() => true, () => true, () => true), 16010, 16010, 16010).StartGame("srv://x").Ok);
        Assert.Equal(["steam", "nosteam"], twice.Modes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(0)]
    public void AnotherExitOrNoneOfASteamStartIsLeftAlone(int? code)
    {
        using var s = new Start();
        var b = s.Bridge(new(() => true, () => true, () => true), code);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam"], s.Modes);
        Assert.Equal("steam", b.LastStartMode);
    }

    [Fact]
    public void AClientThatDoesNotStartIsAFailedStartInEitherMode()
    {
        using var s = new Start();
        foreach (var installed in new[] { true, false })
            Assert.Equal("Launch.StartFailed", new LauncherBridge(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => false, _ => null, new(() => installed, () => installed, () => false), null).StartGame("srv://x").Error);
    }

    [Fact]
    public async Task EachRunInRunsJsonRecordsTheModeOfItsStart()
    {
        using var s = new Start();
        using var temp = new TempDir("resurgence-test-");
        var history = new RunHistory(Path.Combine(temp.Path, "runs.json"));
        foreach (var installed in new[] { false, true })
        {
            // the process the launcher started ended with code 4: that exit is the run's, whatever the exe's name looks up
            var b = new LauncherBridge(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => false, _ => new GameProcess(() => true, () => 4), new(() => installed, () => installed, () => true), null,
                poll: TimeSpan.FromMilliseconds(1), history: history);
            Assert.True(b.StartGame("srv://x").Ok);
            Assert.NotNull(await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(["nosteam", "steam"], history.Load().Select(r => r.Mode));
    }

    /// <summary>A bridge whose starts end as the test says (Steam installed and signed in); the watch must never look the game up by name.</summary>
    static LauncherBridge Watching(Start s, Func<ProcessStartInfo, GameProcess?> start, RunHistory? history = null, TimeSpan? earlyWithin = null, SteamProbes? steam = null, ServerClock? clock = null, Func<bool>? startWithSteam = null,
        TimeSpan? modsWithin = null) =>
        new(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => false, i => { s.Started.Add(i); return start(i); }, steam ?? LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20),
            history: history, earlyWithin: earlyWithin, clock: clock, startWithSteam: startWithSteam, modsWithin: modsWithin);

    // #1253: an abort (3221226505) within a minute with files in the game folder that a clean install does not have names them, d3d9.dll first; not in a clean folder, not after the minute, not for another exit code,
    // and not for a game whose build is unknown (no manifest: these tests have no install check) and whose exe is not the clean list's build: another build's own DLLs are not a mod's
    [Theory]
    [InlineData(3221226505, "d3d9.dll", null, null, "mods", true)]    // at once: early, the files named
    [InlineData(3221226505, "d3d9.dll", 0, null, "mods", false)]      // after the early 20 s, within the minute: still named, not early
    [InlineData(3221226505, null, null, null, "crash", true)]         // a clean folder: the generic crash
    [InlineData(3221226505, "d3d9.dll", 0, 0, null, false)]           // after the minute (90 s): nothing changes
    [InlineData(1, "d3d9.dll", null, null, "crash", true)]             // another exit code: nothing changes
    [InlineData(3221225477, "d3d9.dll", null, null, "crash", true)]
    [InlineData(3221226505, "d3d9.dll", null, null, "crash", true, 2275921254u)]  // the exe of another build, the build unknown: not judged
    public async Task AnAbortWithinAMinuteNamesTheFilesThatAreNotTheGames(long code, string? extra, int? earlySeconds, int? modsSeconds, string? cause, bool early, uint stamp = CleanDlls.ExeStamp)
    {
        using var s = new Start();
        var folder = Path.GetDirectoryName(s.Exe)!;
        InstallChecksTests.Exe(new(folder, s.Exe), stamp);
        if (extra is not null) foreach (var name in new[] { "winmm.dll", "thpatch.asi", extra }) File.WriteAllText(Path.Combine(folder, name), name);
        var b = Watching(s, _ => new GameProcess(() => true, () => unchecked((int)code)), earlyWithin: earlySeconds is { } e ? TimeSpan.FromSeconds(e) : null, modsWithin: modsSeconds is { } m ? TimeSpan.FromSeconds(m) : null);
        Assert.True(b.StartGame("srv://x").Ok);

        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;

        Assert.Equal((cause, early), (exit.Cause, exit.Early));
        Assert.Equal(cause == "mods" ? new[] { "d3d9.dll", "thpatch.asi", "winmm.dll" } : null, exit.Mods?.Extra);
        if (cause == "mods") Assert.Empty(exit.Mods!.Changed);
    }

    // #1253: nor is anything moved from such a folder
    [Fact]
    public void NothingIsMovedFromAFolderOfAnotherBuild()
    {
        using var s = new Start();
        var folder = Path.GetDirectoryName(s.Exe)!;
        InstallChecksTests.Exe(new(folder, s.Exe), 2275921254);
        File.WriteAllText(Path.Combine(folder, "d3d9.dll"), "another build's own");
        var root = Path.Combine(folder, "moved-files");
        var b = new LauncherBridge(() => new(folder, s.Exe), Rest, _ => false, _ => null, LauncherFakes.Signed, "123", movedFiles: root);

        var moved = b.MoveModFiles();
        Assert.Equal((false, "Mods.None"), (moved.Ok, moved.Error));
        Assert.True(File.Exists(Path.Combine(folder, "d3d9.dll")));
        Assert.False(Directory.Exists(root));
    }

    /// <summary>A bridge over a game folder of the clean build with the extra files <paramref name="extra"/>, its prefs in memory (and how often they were written), the backups next to the game.</summary>
    static (LauncherBridge Bridge, Prefs Prefs, string Folder, LogLines Log, Func<int> Saves) Playing(Start s, string[] extra, uint stamp = CleanDlls.ExeStamp)
    {
        var folder = Path.GetDirectoryName(s.Exe)!;
        InstallChecksTests.Exe(new(folder, s.Exe), stamp);
        foreach (var name in extra) File.WriteAllText(Path.Combine(folder, name), name);
        var (prefs, saves, log) = (new Prefs(), 0, new LogLines());
        var b = new LauncherBridge(() => new(folder, s.Exe), Rest, _ => false, _ => null, LauncherFakes.Signed, "123", movedFiles: Path.Combine(folder, "moved-files"), log: log, prefs: prefs, savePrefs: () => saves++);
        return (b, prefs, folder, log, () => saves);
    }

    // #1342: Play asks about the extra files (.dll not in the clean list, every .asi), d3d9.dll first; a clean folder, a changed game DLL alone and the folder of another build do not ask
    [Theory]
    [InlineData(new[] { "thpatch.asi" }, new[] { "thpatch.asi" })]
    [InlineData(new[] { "winmm.dll", "thpatch.asi", "d3d9.dll" }, new[] { "d3d9.dll", "thpatch.asi", "winmm.dll" })]
    [InlineData(new string[0], null)]
    public void PlayAsksAboutTheExtraFilesOnly(string[] present, string[]? asked)
    {
        using var s = new Start();
        var (b, _, folder, _, _) = Playing(s, present);
        File.WriteAllText(Path.Combine(folder, "steam_api.dll"), "an old copy"); // a changed game DLL is Steam's to put right: never asked about

        Assert.Equal(asked, b.ModsAtPlay()?.Extra);
        Assert.Empty(b.ModsAtPlay()?.Changed ?? []);
    }

    [Fact]
    public void PlayDoesNotAskInTheFolderOfAnotherBuild()
    {
        using var s = new Start();
        var (b, _, _, _, _) = Playing(s, ["d3d9.dll"], stamp: 2275921254);
        Assert.Null(b.ModsAtPlay());
    }

    // #1342: Move them moves the files and records the answer; Start anyway moves nothing; both are in launcher.log and in the prefs line the report reads
    [Fact]
    public void BothAnswersAreRecordedInTheLogAndForTheReport()
    {
        using var s = new Start();
        var (b, prefs, folder, log, saves) = Playing(s, ["d3d9.dll", "thpatch.asi"]);

        Assert.NotNull(b.ModsAtPlay());
        Assert.True(b.MoveModFiles().Ok);
        b.ModsAnswered(true, false);
        Assert.False(File.Exists(Path.Combine(folder, "d3d9.dll")));
        Assert.Contains("the player moved them out of the game folder", Assert.Single(log.Seen, l => l.Contains("Play with extra files")));
        Assert.EndsWith(": moved them out of the game folder: d3d9.dll, thpatch.asi", prefs.ModsAnswer);
        Assert.Null(prefs.ModsIgnored);

        File.WriteAllText(Path.Combine(folder, "d3d9.dll"), "d3d9.dll"); // put back by hand: asked again
        Assert.NotNull(b.ModsAtPlay());
        b.ModsAnswered(false, false);
        Assert.True(File.Exists(Path.Combine(folder, "d3d9.dll"))); // Start anyway moves nothing
        Assert.False(File.Exists(Path.Combine(folder, "thpatch.asi"))); // it went with the first move
        Assert.EndsWith(": started anyway: d3d9.dll", prefs.ModsAnswer);
        Assert.Null(prefs.ModsIgnored);
        Assert.Equal(2, saves());
    }

    // #1342: a dialog closed without an answer (Escape, a click beside it, the help link) is logged and named in the report line too; nothing moved
    [Fact]
    public void ADialogClosedWithoutAnAnswerIsLoggedAndForTheReport()
    {
        using var s = new Start();
        var (b, prefs, folder, log, _) = Playing(s, ["d3d9.dll"]);
        Assert.NotNull(b.ModsAtPlay());
        b.ModsClosed();
        Assert.Contains("the player closed the dialog, the game did not start", Assert.Single(log.Seen, l => l.Contains("Play with extra files")));
        Assert.EndsWith(": closed the dialog, the game did not start: d3d9.dll", prefs.ModsAnswer);
        Assert.Null(prefs.ModsIgnored);
        Assert.True(File.Exists(Path.Combine(folder, "d3d9.dll")));
    }

    // #1342: "Don't ask again for these files" holds for the same names and sizes only; Ask again (Game settings) undoes it
    [Fact]
    public void DontAskAgainHoldsForTheSameFilesOnly()
    {
        using var s = new Start();
        var (b, prefs, folder, log, _) = Playing(s, ["d3d9.dll", "thpatch.asi"]);
        Assert.Null(b.IgnoredMods);

        Assert.NotNull(b.ModsAtPlay());
        b.ModsAnswered(false, true);
        Assert.Equal(["d3d9.dll", "thpatch.asi"], b.IgnoredMods);
        Assert.EndsWith(": started anyway, not asking again for these files: d3d9.dll, thpatch.asi", prefs.ModsAnswer);
        Assert.Null(b.ModsAtPlay());
        Assert.Contains(log.Seen, l => l.Contains("not asked, the player chose not to be asked again"));

        File.WriteAllText(Path.Combine(folder, "thpatch.asi"), "a newer version of the mod"); // another size: another set
        Assert.NotNull(b.ModsAtPlay());
        File.WriteAllText(Path.Combine(folder, "thpatch.asi"), "thpatch.asi");
        Assert.Null(b.ModsAtPlay());
        File.WriteAllText(Path.Combine(folder, "winmm.dll"), "one more"); // one more file: another set
        Assert.NotNull(b.ModsAtPlay());
        File.Delete(Path.Combine(folder, "winmm.dll"));

        b.AskModsAgain();
        Assert.Null(b.IgnoredMods);
        Assert.NotNull(b.ModsAtPlay());
    }

    [Fact]
    public void TheStartWithSteamBoxCheckedStartsWithSteam()
    {
        using var s = new Start();
        var b = Watching(s, _ => new GameProcess(() => true, () => null), startWithSteam: () => true);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam"], s.Modes);
        Assert.EndsWith(" /steam", s.Started[0].Arguments);
    }

    [Fact]
    public void TheStartWithSteamBoxUncheckedNeverAsksSteamNorWaitsForIt()
    {
        using var s = new Start();
        var asked = new List<string>();
        // Steam is installed but nobody is signed in: with the box checked the start would start it and wait for a sign-in
        var steam = new SteamProbes(() => { asked.Add("installed"); return true; }, () => { asked.Add("signed-in"); return false; }, () => { asked.Add("start"); return true; }, () => asked.Add("stop"));
        var b = Watching(s, _ => new GameProcess(() => true, () => null), steam: steam, startWithSteam: () => false);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["nosteam"], s.Modes);
        Assert.DoesNotContain("/steam", s.Started[0].Arguments);
        Assert.Empty(asked); // Steam is neither probed, started nor waited for
        Assert.False(b.WaitingForSteam);
    }

    [Fact]
    public async Task AfterA16010FallbackTheWatchFollowsTheRetryAndTheExitedFirstProcessIsIgnored()
    {
        using var s = new Start();
        using var temp = new TempDir("resurgence-test-");
        var history = new RunHistory(Path.Combine(temp.Path, "runs.json"));
        var looks = 0;
        // the first process (with Steam) quits with 16010; the retry runs for two looks and ends with code 3
        var b = Watching(s, i => s.Started.Count == 1 ? new GameProcess(() => false, () => 16010) : new GameProcess(() => true, () => ++looks > 2 ? 3 : null), history);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam", "nosteam"], s.Modes);

        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal((3, "nosteam", true, "crash"), (exit.ExitCode, exit.Mode, exit.Early, exit.Cause));
        var run = Assert.Single(history.Load());
        Assert.Equal((3, "nosteam", true), (run.ExitCode, run.Mode, run.WindowSeen));
        Assert.Equal(run, b.LastRun);
    }

    [Fact]
    public async Task A16010OfTheRetryTooIsTheSteamCause()
    {
        using var s = new Start();
        var b = Watching(s, _ => new GameProcess(() => false, () => 16010));
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam", "nosteam"], s.Modes);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal((16010, "nosteam", true, "steam"), (exit.ExitCode, exit.Mode, exit.Early, exit.Cause));
    }

    [Fact]
    public async Task A16010OfAStartThatNeverTriedSteamIsACrash()
    {
        using var s = new Start();
        var b = Watching(s, _ => new GameProcess(() => false, () => 16010), steam: new(() => false, () => false, () => true));
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["nosteam"], s.Modes);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal((16010, "nosteam", true, "crash"), (exit.ExitCode, exit.Mode, exit.Early, exit.Cause));
    }

    /// <summary>A bridge whose game never opens a window and runs until the launcher ends it (<paramref name="ended"/> counts the ends); the first <paramref name="quits"/> starts quit at once with 16010.</summary>
    static LauncherBridge Windowless(Start s, RunHistory history, SteamProbes steam, Func<bool> running, Action<bool> set, List<string> ended, int quits = 0, bool stopDenied = false) =>
        new(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => running(), i =>
        {
            s.Started.Add(i);
            if (s.Started.Count <= quits) return new GameProcess(() => false, () => 16010);
            set(true);
            return new GameProcess(() => false, () => running() ? null : 1);
        }, steam, "123", poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), leftOverWithin: TimeSpan.FromMilliseconds(30), noWindowWithin: TimeSpan.FromMilliseconds(50), history: history,
        stopClient: (game, _) => { ended.Add(game.Id.ToString()); set(false); return Task.FromResult(stopDenied); });

    [Fact]
    public async Task AGameStartedWithoutSteamThatNeverOpensAWindowIsEndedAndTheNextStartFindsNoLeftOverCopy()
    {
        using var s = new Start();
        using var temp = new TempDir("resurgence-test-");
        var history = new RunHistory(Path.Combine(temp.Path, "runs.json"));
        var alive = false;
        var ended = new List<string>();
        var b = Windowless(s, history, new(() => false, () => false, () => true), () => alive, v => alive = v, ended);
        Assert.True(b.StartGame("srv://x").Ok);

        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(("nowindow", "nosteam", false), (exit.Cause, exit.Mode, exit.Early));
        Assert.Equal(["0"], ended); // this launcher's own game, by its handle
        var run = Assert.Single(history.Load());
        Assert.False(run.WindowSeen);
        Assert.Equal("nowindow", run.Trigger);

        // nothing is left running: the next start is not refused as a left-over copy
        Assert.False(alive);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(2, s.Started.Count);
    }

    // #1552: a stop that says "access denied" (stuck copies of an earlier game) says nothing of the new game, which was ended
    [Fact]
    public async Task AGameWithoutAWindowThatWasEndedIsTheNowindowCauseWhateverStuckCopiesMadeTheStopSay()
    {
        using var s = new Start();
        using var temp = new TempDir("resurgence-test-");
        var log = new LogLines();
        var alive = false;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => alive, i =>
        {
            s.Started.Add(i);
            alive = true;
            return new GameProcess(() => false, () => alive ? null : 1);
        }, new(() => false, () => false, () => true), "123", poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), noWindowWithin: TimeSpan.FromMilliseconds(50), log: log,
            history: new RunHistory(Path.Combine(temp.Path, "runs.json")), stopClient: (_, _) => { alive = false; return Task.FromResult(true); });
        Assert.True(b.StartGame("srv://x").Ok);

        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;

        Assert.Equal("nowindow", exit.Cause);
        Assert.DoesNotContain(log.Seen, l => l.StartsWith("The game without a window could not be ended"));
    }

    [Fact]
    public async Task AWindowlessStartWithoutSteamAfterA16010IsEndedAndNeverStartedAgain()
    {
        using var s = new Start();
        using var temp = new TempDir("resurgence-test-");
        var alive = false;
        var ended = new List<string>();
        var b = Windowless(s, new RunHistory(Path.Combine(temp.Path, "runs.json")), LauncherFakes.Signed, () => alive, v => alive = v, ended, quits: 1);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam", "nosteam"], s.Modes);

        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(("nowindow", "nosteam"), (exit.Cause, exit.Mode));
        Assert.Equal(["steam", "nosteam"], s.Modes); // no third start
        Assert.Single(ended);
    }

    /// <summary>
    /// A bridge whose game ends by itself with 0 after <paramref name="exitAfter"/> looks at its exit code (no clock), with the window <paramref name="window"/> says (called at each look); the limit is zero, so any look without a window would end
    /// it. <paramref name="stops"/> counts the calls of the stop; <paramref name="denied"/> is Windows' answer to it.
    /// </summary>
    static LauncherBridge Limited(Start s, SteamProbes steam, Func<bool> window, List<string> stops, bool denied = false, int exitAfter = 200)
    {
        var looks = 0;
        return new(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => false, i => { s.Started.Add(i); return new GameProcess(window, () => ++looks > exitAfter ? 0 : null); }, steam, "123",
            poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), noWindowWithin: TimeSpan.Zero, stopClient: (game, _) => { stops.Add(game.Id.ToString()); return Task.FromResult(denied); });
    }

    [Fact]
    public async Task AGameThatHasShownItsWindowIsNeverEnded()
    {
        using var s = new Start();
        var stops = new List<string>();
        // the limit is zero: every look without a window ends the game. The window shows at the first look only; it is gone at the later ones (a game that is closing, a window that is minimized away)
        var shown = false;
        var b = Limited(s, new(() => false, () => false, () => true), () => !Interlocked.Exchange(ref shown, true), stops);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Empty(stops);
        Assert.NotEqual("nowindow", exit.Cause);
        Assert.True(b.LastRun!.WindowSeen);
    }

    [Fact]
    public async Task OnlyAGameStartedWithoutSteamIsEndedForHavingNoWindow()
    {
        // the same windowless game, the same zero limit: with Steam (signed in) it is left alone, without Steam it is ended
        using var withSteam = new Start();
        var stops = new List<string>();
        var b = Limited(withSteam, LauncherFakes.Signed, () => false, stops);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["steam"], withSteam.Modes);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Empty(stops);
        Assert.NotEqual("nowindow", exit.Cause);

        using var without = new Start();
        var b2 = Limited(without, new(() => false, () => false, () => true), () => false, stops);
        Assert.True(b2.StartGame("srv://x").Ok);
        Assert.Equal("nowindow", (await b2.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!.Cause);
        Assert.Single(stops);
    }

    [Fact]
    public async Task WhenWindowsRefusesToEndTheWindowlessGameItIsTriedOnceAndNotToldAsEnded()
    {
        using var s = new Start();
        var stops = new List<string>();
        var b = Limited(s, new(() => false, () => false, () => true), () => false, stops, denied: true);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Single(stops);
        Assert.NotEqual("nowindow", exit.Cause);
    }

    [Fact]
    public async Task AGameThatRanLongerThanTheLimitIsNotEarly()
    {
        using var s = new Start();
        var b = Watching(s, _ => new GameProcess(() => true, () => 0), earlyWithin: TimeSpan.Zero);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal((0, "steam", false, null), (exit.ExitCode, exit.Mode, exit.Early, exit.Cause));

        // the same start with the default 20 s: exit 0 right away is "closed"
        var b2 = Watching(s, _ => new GameProcess(() => true, () => 0));
        Assert.True(b2.StartGame("srv://x").Ok);
        Assert.Equal("closed", (await b2.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!.Cause);
    }

    [Theory]
    [InlineData(16010, true, "steam")]
    [InlineData(16010, false, "crash")] // Steam was not both tried and retried: a start with Steam that quit after the retry window, or one that never tried Steam
    [InlineData(3236495362, true, "blocked")]
    [InlineData(3221225506, false, "denied")] // STATUS_ACCESS_DENIED (#1466)
    [InlineData(3221225781, false, "runtime")]
    [InlineData(3221225775, false, "runtime")] // STATUS_INVALID_IMAGE_NOT_MZ: a DLL that is no image at all (#2192)
    [InlineData(3221225595, false, "runtime")] // STATUS_INVALID_IMAGE_FORMAT: a runtime DLL of the wrong bitness (#2092)
    [InlineData(3221225785, false, "dll")] // STATUS_ENTRYPOINT_NOT_FOUND: a game file lacks a function another one imports
    [InlineData(0, false, "closed")]
    [InlineData(3221226505, false, "crash")]
    [InlineData(1, true, "crash")]
    [InlineData(16001, false, "session")]
    [InlineData(16002, true, "connect")]
    [InlineData(16003, false, "crash")] // the Windows version check: no advice
    [InlineData(16004, false, "launch")]
    [InlineData(16007, true, "running")]
    [InlineData(16008, false, "settings")]
    [InlineData(16009, true, "graphics")]
    [InlineData(16011, false, "graphics")]
    [InlineData(16005, false, "crash")] // never used by the game
    [InlineData(12345, false, "crash")]
    public void TheCauseFollowsTheExitCode(long code, bool retried, string cause) => Assert.Equal(cause, LauncherBridge.Cause(unchecked((int)code), retried));

    // #1111: the game's own codes are judged at any run time, any other code only when the game closed right away
    [Theory]
    [InlineData(16001, "session")]
    [InlineData(16002, "connect")]
    [InlineData(16004, "launch")]
    [InlineData(16007, "running")]
    [InlineData(16008, "settings")]
    [InlineData(16009, "graphics")]
    [InlineData(16011, "graphics")]
    [InlineData(16003, null)]
    [InlineData(16010, null)]
    [InlineData(12345, null)]
    public async Task AnOwnExitCodeIsJudgedAfterTheEarlyWindowToo(int code, string? cause)
    {
        using var s = new Start();
        var b = Watching(s, _ => new GameProcess(() => true, () => code), earlyWithin: TimeSpan.Zero);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal((code, false, cause), (exit.ExitCode, exit.Early, exit.Cause));
    }

    // the server's time is the one in the Date header of its answer; this PC's is fixed at 12:00
    static ServerClock ClockOff(TimeSpan pcAhead)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new ServerClock(() => now, () => TimeSpan.Zero);
        clock.Observe(new HttpResponseMessage { Headers = { Date = now - pcAhead } });
        return clock;
    }

    [Fact]
    public async Task AQuestionNobodyAnswersLetsTheGameGoOn()  // #2781
    {
        var question = new Resurgence.Services.StartQuestion { Wait = TimeSpan.FromMilliseconds(20) };
        Assert.Equal(Resurgence.Services.StartQuestion.Answer.PlayAnyway, await Task.Run(() => question.Ask(false)));
        Assert.Null(question.Open);
        Assert.True(question.CancelAsync().IsCompletedSuccessfully);
    }

    // #2781: the time stands still while the report form is open, but never past the longest wait
    [Fact]
    public async Task AHeldQuestionWaitsUntilReleasedButNotForEver()
    {
        var question = new Resurgence.Services.StartQuestion { Wait = TimeSpan.FromMilliseconds(100), Longest = TimeSpan.FromSeconds(60) };
        question.Changed += () => { if (question.Open is not null) question.Hold(true); };
        var asking = Task.Run(() => question.Ask(false));
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        Assert.False(asking.IsCompleted);
        question.Hold(false);
        Assert.Equal(Resurgence.Services.StartQuestion.Answer.PlayAnyway, await asking.WaitAsync(TimeSpan.FromSeconds(10)));

        var held = new Resurgence.Services.StartQuestion { Wait = TimeSpan.FromMinutes(1), Longest = TimeSpan.FromMilliseconds(100) };
        held.Changed += () => held.Hold(true);
        Assert.Equal(Resurgence.Services.StartQuestion.Answer.PlayAnyway, await Task.Run(() => held.Ask(false)).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // #2781: with no answer to the install check the start's own answer is what the clock is measured by; a measured one stands
    [Theory]
    [InlineData(40)]
    [InlineData(-40)]
    public void AStartsAnswerMeasuresTheClockOnlyWhileNothingElseDid(int days)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var unmeasured = new ServerClock(() => now, () => TimeSpan.Zero);
        using var s = new Start();
        Watching(s, _ => null, clock: unmeasured).StartGame(new Resurgence.Services.GameLaunch("srv://x", ClockAhead: TimeSpan.FromDays(days)));
        Assert.Equal(TimeSpan.FromDays(days), unmeasured.Offset);

        var measured = ClockOff(TimeSpan.Zero);
        using var other = new Start();
        Watching(other, _ => null, clock: measured).StartGame(new Resurgence.Services.GameLaunch("srv://x", ClockAhead: TimeSpan.FromDays(days)));
        Assert.Equal(TimeSpan.Zero, measured.Offset);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(240, null)]      // 4 minutes: in step
    [InlineData(10800, 10800)]   // 3 h ahead
    [InlineData(-600, -600)]     // 10 min behind
    public async Task AnEarlyExitZeroNamesTheClockOnlyWhenTheClockIsOff(int pcAheadSeconds, int? named)
    {
        using var s = new Start();
        var b = Watching(s, _ => new GameProcess(() => false, () => 0), clock: ClockOff(TimeSpan.FromSeconds(pcAheadSeconds)));
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(("closed", named is { } n ? TimeSpan.FromSeconds(n) : (TimeSpan?)null), (exit.Cause, exit.ClockAhead));
    }

    [Fact]
    public void ACorrectedClockIsNoLongerOff()
    {
        var (wall, up) = (new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromMinutes(7));
        var clock = new ServerClock(() => wall, () => up);
        clock.Observe(new HttpResponseMessage { Headers = { Date = wall - TimeSpan.FromHours(3) } });
        Assert.Equal(TimeSpan.FromHours(3), clock.Ahead);
        (wall, up) = (wall - TimeSpan.FromHours(3) + TimeSpan.FromMinutes(20), up + TimeSpan.FromMinutes(20)); // the player sets the clock, 20 minutes pass
        Assert.Null(clock.Ahead);
        Assert.Equal(TimeSpan.Zero, clock.Offset);
    }

    // #1748: what Play warns of: the PC's clock more than 5 minutes off either way (the game renews its token 300 s before it ends)
    [Theory]
    [InlineData(0, false)]
    [InlineData(-299, false)]
    [InlineData(-300, false)]
    [InlineData(-301, true)]
    [InlineData(-3600, true)]
    [InlineData(-33085, true)]
    [InlineData(120, false)]
    [InlineData(301, true)]
    [InlineData(10800, true)]
    public void TheClockIsOffForPlayOnlyBeyondFiveMinutesEitherWay(int pcAhead, bool off)
    {
        using var s = new Start();
        var b = Watching(s, _ => null, clock: ClockOff(TimeSpan.FromSeconds(pcAhead)));
        Assert.Equal(off ? TimeSpan.FromSeconds(pcAhead) : (TimeSpan?)null, b.ClockOff());
    }

    [Fact]
    public void AnUnknownServerTimeNeverWarnsAtPlay()
    {
        using var s = new Start();
        Assert.Null(Watching(s, _ => null, clock: new ServerClock()).ClockOff());
        Assert.Null(Watching(s, _ => null).ClockOff());
    }

    [Fact]
    public async Task OnlyAnExitZeroNamesTheClockAndAnUnmeasuredClockNeverDoes()
    {
        using var s = new Start();
        var off = ClockOff(TimeSpan.FromHours(3));
        var crash = Watching(s, _ => new GameProcess(() => false, () => 3), clock: off);
        Assert.True(crash.StartGame("srv://x").Ok);
        Assert.Null((await crash.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!.ClockAhead);
        var unmeasured = Watching(s, _ => new GameProcess(() => false, () => 0), clock: new ServerClock());
        Assert.True(unmeasured.StartGame("srv://x").Ok);
        Assert.Null((await unmeasured.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!.ClockAhead);
    }

    [Fact]
    public async Task TheRuntimesOfTheGameFolderRunOneAfterTheOtherAndNoneIsAnError()
    {
        using var temp = new TempDir("resurgence-test-");
        var game = Path.Combine(temp.Path, "game");
        Directory.CreateDirectory(game);
        var ran = new List<string>();
        var done = new SemaphoreSlim(0);
        var b = new LauncherBridge(() => new(game, Path.Combine(game, "client.exe")), Rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null, runInstaller: (f, a) => { ran.Add($"{Path.GetRelativePath(game, f).Replace('\\', '/')} {a}".Trim()); done.Release(); return Task.CompletedTask; });
        Assert.Equal("Launch.NoRuntimes", b.RunGameRuntimes().Error);

        // a tree with every year and architecture: only the 32-bit 2010 and 2005 and DirectX are run
        foreach (var year in new[] { "2005", "2008", "2010", "2012", "2013", "2015", "2022" })
            foreach (var arch in new[] { "x86", "x64" })
                Files.Touch(Path.Combine(game, "_CommonRedist", "vcredist", year, $"vcredist_{arch}.exe"));
        Files.Touch(Path.Combine(game, "_CommonRedist/vcredist/2022/VC_redist.x86.exe"));
        Files.Touch(Path.Combine(game, "_CommonRedist/DirectX/Jun2010/DXSETUP.exe"));
        Files.Touch(Path.Combine(game, "_CommonRedist/readme.txt"));
        Assert.True(b.RunGameRuntimes().Ok);
        for (var i = 0; i < 3; i++) Assert.True(await done.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["_CommonRedist/vcredist/2010/vcredist_x86.exe /passive /norestart", "_CommonRedist/vcredist/2005/vcredist_x86.exe", "_CommonRedist/DirectX/Jun2010/DXSETUP.exe /silent"], ran);
    }

    [Fact]
    public void ARuntimeThatIsNotThereIsSkippedAndTheSteamFolderIsTheLastRoot()
    {
        using var temp = new TempDir("resurgence-test-");
        var game = Path.Combine(temp.Path, "steamapps", "common", "game");
        var shared = Path.Combine(temp.Path, "steamapps", "common", "Steamworks Shared", "_CommonRedist");
        Directory.CreateDirectory(game);
        Files.Touch(Path.Combine(shared, "vcredist/2022/VC_redist.x86.exe"));
        Files.Touch(Path.Combine(shared, "vcredist/2012/vcredist_x86.exe"));
        Assert.Empty(LauncherBridge.Runtimes(game));

        Files.Touch(Path.Combine(shared, "vcredist/2005/vcredist_x86.exe"));
        Files.Touch(Path.Combine(shared, "vcredist/2010/vcredist_x64.exe"));
        Files.Touch(Path.Combine(shared, "DirectX/Jun2010/DXSETUP.exe"));
        Assert.Equal([Path.Combine(shared, "vcredist", "2005", "vcredist_x86.exe"), Path.Combine(shared, "DirectX", "Jun2010", "DXSETUP.exe")], LauncherBridge.Runtimes(game).Select(r => r.File));

        // a redist folder of the game wins over Steam's
        Files.Touch(Path.Combine(game, "redist", "vcredist", "2010", "vcredist_x86.exe"));
        Assert.Equal([Path.Combine(game, "redist", "vcredist", "2010", "vcredist_x86.exe")], LauncherBridge.Runtimes(game).Select(r => r.File));
    }

    [Fact]
    public void ThePlannedModeIsNoSteamOnlyWithoutSteamElseUnknownBecauseAStartWithSteamCanFallBack()
    {
        Assert.Equal("nosteam", new SteamProbes(() => false, () => false, () => true).PlannedMode());
        Assert.Null(new SteamProbes(() => true, () => true, () => true).PlannedMode());
        Assert.Null(new SteamProbes(() => true, () => false, () => true).PlannedMode());
    }

    [Fact]
    public async Task StartWithoutSteamWhileOurSteamIsStartingStopsItAndStartsWithoutSteam()
    {
        using var s = new Start();
        var stopped = 0;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => false, i => { s.Started.Add(i); return LauncherFakes.Alive(); }, new(() => true, () => false, () => true, () => stopped++), "123",
            poll: TimeSpan.FromMilliseconds(5), steamWait: TimeSpan.FromMinutes(5));
        var start = Task.Run(() => b.StartGame("srv://x"));
        while (!b.WaitingForSteam) await Task.Delay(1);
        b.StartWithoutSteam();
        Assert.True((await start.WaitAsync(TimeSpan.FromSeconds(10))).Ok);
        Assert.Equal(["nosteam"], s.Modes);
        Assert.Equal(1, stopped);

        // the 20 s running out leaves Steam alone (the player may be typing a sign-in code): nothing is stopped
        stopped = 0;
        using var late = new Start();
        Assert.True(late.Bridge(new(() => true, () => false, () => true, () => stopped++)).StartGame("srv://x").Ok);
        Assert.Equal(["nosteam"], late.Modes);
        Assert.Equal(0, stopped);
    }

    [Fact]
    public void ASteamThatIsSignedInIsNeverStoppedWhetherItWasThereOrSignsInDuringTheWait()
    {
        using var s = new Start();
        var stopped = 0;
        // running and signed in before the launcher: not started, not stopped
        Assert.True(s.Bridge(new(() => true, () => true, () => true, () => stopped++)).StartGame("srv://x").Ok);
        // signs in during the wait: Steam mode as before
        using var wait = new Start();
        var signedIn = false;
        Assert.True(wait.Bridge(new(() => true, () => signedIn, () => { signedIn = true; return true; }, () => stopped++)).StartGame("srv://x").Ok);
        Assert.Equal(["steam", "steam"], s.Modes.Concat(wait.Modes));
        Assert.Equal(0, stopped);
    }

    [Fact]
    public void ACarriedGraphicsFileKeepsAOneTimeBackupOfTheFileItOverwrites()
    {
        using var temp = new TempDir("resurgence-test-");
        var (steam, noSteam) = (Path.Combine(temp.Path, "pSettings_steam_live.cfg"), Path.Combine(temp.Path, "pSettings_live.cfg"));
        Write(noSteam, "N", 10);
        Write(steam, "S", 5);
        Assert.Null(GameFiles.CarryGraphics(new(null, null, "pSettings_steam_live.cfg"), temp.Path, false));
        Assert.Equal("N", File.ReadAllText(noSteam + GameFiles.BackupSuffix));
        Assert.Equal("S", File.ReadAllText(noSteam));
    }

    /// <summary>The launcher's graphics files in a temp %APPDATA%: the file of <c>/steam</c> and the one without; a start is made and the files are read back.</summary>
    static (string Steam, string NoSteam) StartWithGraphics(bool steamUp, Action<string, string> arrange, params int?[] exits)
    {
        using var s = new Start();
        using var temp = new TempDir("resurgence-test-");
        var (steam, noSteam) = (Path.Combine(temp.Path, "pSettings_steam_live.cfg"), Path.Combine(temp.Path, "pSettings_live.cfg"));
        arrange(steam, noSteam);
        var i = 0;
        var b = new LauncherBridge(() => new(Path.GetDirectoryName(s.Exe)!, s.Exe), Rest, _ => false, _ => { var code = i < exits.Length ? exits[i] : null; i++; return new GameProcess(() => false, () => code); },
            new(() => steamUp, () => steamUp, () => true), null, poll: TimeSpan.FromMilliseconds(1), quitWithin: TimeSpan.FromMilliseconds(20), appData: temp.Path, settings: new(null, null, "pSettings_steam_live.cfg"));
        Assert.True(b.StartGame("srv://x").Ok);
        return (File.Exists(steam) ? File.ReadAllText(steam) : "-", File.Exists(noSteam) ? File.ReadAllText(noSteam) : "-");
    }

    static void Write(string path, string text, int minutesAgo) { File.WriteAllText(path, text); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo)); }

    [Fact]
    public void TheGraphicsFileOfTheStartModeTakesTheOtherModesWhenMissingOrOlderAndTheNewestWins()
    {
        // missing no-steam file: copied before a start without Steam (the settings of the player's /steam file are not lost)
        Assert.Equal(("S", "S"), StartWithGraphics(false, (steam, _) => Write(steam, "S", 5)));
        // a newer /steam file replaces the older one
        Assert.Equal(("S", "S"), StartWithGraphics(false, (steam, noSteam) => { Write(noSteam, "N", 10); Write(steam, "S", 5); }));
        // a newer no-steam file is kept by a start without Steam, and carried to the /steam file before a start with Steam
        Assert.Equal(("S", "N"), StartWithGraphics(false, (steam, noSteam) => { Write(steam, "S", 10); Write(noSteam, "N", 5); }));
        Assert.Equal(("N", "N"), StartWithGraphics(true, (steam, noSteam) => { Write(steam, "S", 10); Write(noSteam, "N", 5); }));
        // a missing /steam file is made from the other before a start with Steam
        Assert.Equal(("N", "N"), StartWithGraphics(true, (_, noSteam) => Write(noSteam, "N", 5)));
        // no files: nothing is made
        Assert.Equal(("-", "-"), StartWithGraphics(false, (_, _) => { }));
        // the retry without Steam (16010) does the same before its start
        Assert.Equal(("S", "S"), StartWithGraphics(true, (steam, _) => Write(steam, "S", 5), 16010));
    }
}

/// <summary>Fakes for the bridge's seams.</summary>
static class LauncherFakes
{
    /// <summary>A client that keeps running without a window (<paramref name="id"/>: its process id, which the launcher's own game is told apart by).</summary>
    public static GameProcess Alive(int id = 0) => new(() => false, () => null) { Id = id };

    /// <summary>A game install whose exe exists (the test host's own): for a start that goes through a fake process.</summary>
    public static GameInstall Install => new(Path.GetDirectoryName(Environment.ProcessPath)!, Environment.ProcessPath!);
    public static readonly Func<ProcessStartInfo, GameProcess?> Up = _ => Alive();
    /// <summary>Steam installed and somebody signed in.</summary>
    public static readonly SteamProbes Signed = new(() => true, () => true, () => true);
}
