using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The direct connection (docs/launcher.md#direct-connection): the decision at each start, the starts it refuses, the remote switch and the verdict of a session.</summary>
public class DirectStartTests
{
    const string Canonical = "game.example.test", Host = "play.example.test";
    static readonly MockLauncherBridge Rest = new(NullLogger<MockLauncherBridge>.Instance);

    /// <summary>A PC with the known exe and the server's name announced; what each start did is in <see cref="Starts"/>.</summary>
    sealed class Pc : IDisposable
    {
        readonly TempDir dir = new("direct-");
        public readonly Prefs Prefs = new() { DirectHost = Host, Dxvk = true };
        public string? Sha = KnownExe.Sha256;
        public bool Steam;
        /// <summary>The fresh read of the server's switch at each start; null: none.</summary>
        public Func<Task<bool>>? Read;
        /// <summary>The pre-flight of the announced name; null: none.</summary>
        public Func<string, Task<Preflight>>? Probe;
        public TimeSpan? PreflightWithin;
        public ILogger? Log;
        /// <summary>"plain" (a start without the direct connection) or "direct:&lt;name&gt;" for each start.</summary>
        public readonly List<string> Starts = [];
        /// <summary>The game's arguments of each start.</summary>
        public readonly List<string> Args = [];
        /// <summary>The <c>DXVK_LOG_PATH</c> the game of each start was given (#1637); null: none.</summary>
        public readonly List<string?> DxvkLogs = [];
        /// <summary>A direct start; by default a session that connected (its netlog's connect answered 200) and exited 0.</summary>
        public Func<GameStart> Direct;
        public readonly string Exe;
        public readonly RunHistory History;

        public Pc()
        {
            Exe = Path.Combine(dir.Path, "client.exe");
            // the archive set, so that the install check passes
            for (var i = 0; i < 12; i++)
                foreach (var ext in new[] { ".arc", ".tab" }) Files.Touch(Path.Combine(dir.Path, "game", "archives", $"pc{i}{ext}"));
            File.WriteAllText(Exe, "");
            History = new(Path.Combine(dir.Path, "runs.json"));
            Direct = () => Session(200);
        }

        int netlogs;

        /// <summary>A direct game that wrote its netlog (<see cref="Netlog"/>, then <paramref name="tail"/>) beside the exe and exited with <paramref name="code"/>.</summary>
        public GameStart Session(int? status, int code = 0, string tail = "") => Logged(Netlog(status) + tail, Exited(code));

        /// <summary><paramref name="game"/>, which wrote <paramref name="netlog"/> beside the exe.</summary>
        public GameStart Logged(string netlog, GameProcess game)
        {
            var path = Path.Combine(dir.Path, $"{++netlogs}_20261101_1200.netlog");
            File.WriteAllText(path, netlog);
            // written after the start, whatever this PC's clock says
            File.SetLastWriteTimeUtc(path, new DateTime(2100, 1, 1, 0, 0, netlogs, DateTimeKind.Utc));
            return new(game);
        }

        public string Folder => dir.Path;
        public DirectMode Mode() => new(Prefs, () => { }, Canonical, _ => Sha, read: Read, probe: Probe, preflightWithin: PreflightWithin, log: Log);

        /// <summary>Another copy of the game runs (started by the player, Steam or the launcher's next start), started after the last game ended.</summary>
        public bool Running;
        /// <summary>
        /// As on Windows: a game the launcher started stays listed by name after its exit while the launcher holds its handle (until the watch disposes it), with its <see cref="Helpers"/>. Off by default: most tests start twice
        /// without a watch between.
        /// </summary>
        public bool Zombies;
        /// <summary>With <see cref="Zombies"/>: the helper processes of the game's embedded browser (the same exe name), started with the game, still listed a moment after it ended.</summary>
        public int Helpers;
        readonly List<int> listed = [];

        /// <summary>Before any game ended, and after: the start times of the processes listed.</summary>
        static readonly DateTime Before = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), After = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>The client processes listed by name: the games this launcher started and their helpers while their handles are open (<see cref="Zombies"/>), and another copy (<see cref="Running"/>).</summary>
        IReadOnlyList<ClientProcess> Listed() => [.. listed.Select(id => new ClientProcess(id, 0, Before)), .. Running ? [new ClientProcess(1, 0, After)] : Array.Empty<ClientProcess>()];

        GameProcess Listing(GameProcess game)
        {
            if (!Zombies) return game;
            var id = 1000 * (Starts.Count + 1);
            int[] ids = [id, .. Enumerable.Range(id + 1, Helpers)];
            listed.AddRange(ids);
            return new(game.WindowVisible, game.ExitCode, () => listed.RemoveAll(ids.Contains)) { Id = id, Image = game.Image, Read = game.Read };
        }

        /// <summary>How often the PC's WinHTTP setup was asked for (#1150); it answers with a fixed text.</summary>
        public int WinHttpCalls;
        public const string WinHttp = "proxy 64-bit none, 32-bit none; DefaultSecureProtocols 64-bit not set, 32-bit 2048";
        public LauncherBridge Bridge(ProblemReporter? reports = null, TimeSpan? earlyWithin = null, InstallChecks? checks = null, ILogger? log = null, Func<GameProcess, TimeSpan, Task<bool>>? stopClient = null, TimeSpan? noWindowWithin = null, TimeSpan? routerWithin = null, Func<string?, TimeSpan, bool>? legacyDue = null, Func<bool, (bool, string?)>? display = null, Dxvk? dxvk = null, Prefs? prefs = null) => new(() => new(dir.Path, Exe), Rest, _ => Listed().Count > 0,
            i => { Starts.Add("plain"); Args.Add(i.Arguments); return Listing(Exited(0)); }, LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), history: History, reports: reports, startWithSteam: () => Steam,
            direct: Mode(), earlyWithin: earlyWithin, checks: checks, processes: _ => Listed(), log: log, connectEvery: TimeSpan.FromMilliseconds(1), winHttp: () => { WinHttpCalls++; return WinHttp; }, stopClient: stopClient, noWindowWithin: noWindowWithin, routerWithin: routerWithin, legacyDue: legacyDue, display: display, dxvk: dxvk, prefs: prefs, lostCardAfter: TimeSpan.Zero,
            startDirect: (i, host, _, _) => { Starts.Add("direct:" + host); Args.Add(i.Arguments); DxvkLogs.Add(i.Environment.TryGetValue("DXVK_LOG_PATH", out var logPath) ? logPath : null); var s = Direct(); return s.Game is { } game ? s with { Game = Listing(game) } : s; })
        { CleanFiles = CleanFiles };

        public IReadOnlyDictionary<string, (long Size, string Sha256)> CleanFiles { get; set; } = CleanDlls.Files;

        /// <summary>A problem reporter that sends by itself (consent auto) into this PC's folder, to <paramref name="server"/>; without one every send fails.</summary>
        public ProblemReporter Reports(HttpMessageHandler? server = null)
        {
            Prefs.ReportConsent = "auto";
            var diagnostics = new Diagnostics(() => new(dir.Path, Exe), [], "1.0.0", History.Load, ReportsFolder, () => [], () => [], () => [], _ => [], dumps: _ => [], popups: _ => []);
            return new(diagnostics, Prefs, () => { }, server is null ? null : new HttpClient(server) { BaseAddress = new("https://server.example.test") }, new ServerCookie { Value = "session" });
        }

        public string ReportsFolder => Path.Combine(dir.Path, "reports");

        /// <summary>The report.json of the first report built, waiting for it: the bridge builds it off the start's thread, and the zip is listed while it is still being written (it cannot be opened then).</summary>
        public async Task<string> SentReport()
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    if ((Directory.Exists(ReportsFolder) ? Directory.GetFiles(ReportsFolder, "*.zip").FirstOrDefault() : null) is { } zip)
                    {
                        using var z = ZipFile.OpenRead(zip);
                        using var json = new StreamReader(z.GetEntry("report.json")!.Open());
                        return json.ReadToEnd();
                    }
                }
                catch (IOException) when (i < 1000) { } // still being written
                if (i >= 1000) throw new TimeoutException("no report was built");
                await Task.Delay(10);
            }
        }

        public void Dispose() => dir.Dispose();
    }

    /// <summary>A game that has exited with <paramref name="code"/> after showing a window.</summary>
    static GameProcess Exited(int code) => new(() => true, () => code);

    /// <summary>
    /// A netlog as the game writes it (times in UTC, the first line says so): its connect request, answered with <paramref name="status"/> (0: no reply, an empty body, then the game's local error page), null: no answer.
    /// </summary>
    static string Netlog(int? status) =>
        "12:00:00.100\tLog initialized at local time: TZ(Romance Standard Time) 13:00:00.100 + Bias(-60)min = UTC\n" +
        "12:00:01.200\tCGameStateInit::OnEnter()\n" +
        $"12:00:01.201\tV1 -> POST https://{Host}/v1/json/client/connect\n" +
        "12:00:01.201\tV1 -> body: {\"client_version\":1}\n" +
        (status is { } s ? $"12:00:01.450\tV1 <- {s}: https://{Host}/v1/json/client/connect | body: {(s == 200 ? "{\"account\": {\"account_id\": 1}}" : "")}\n" : "") +
        (status == 200 ? "12:00:01.460\tApplyLoadCompletion - success: true\n" : "12:00:01.460\tApplyLoadCompletion - success: false\n12:00:01.461\tLoadBrowserSite: webgui/error_loading.html\n");

    /// <summary>A hunt, then the player's own quit: a clean quit (<see cref="GameLog.QuitCleanly"/>).</summary>
    const string Hunted = "12:00:05.000\tCGameStateRun::OnEnter()\n12:00:10.000\tCGame::m_ExitGameEvent\n";

    // a support skip is for a start that fails: its line names the patches left out too
    [Fact]
    public void AStartThatFailsNamesTheSkippedPatches()
    {
        using var pc = new Pc();
        var log = new LogLines();
        var b = pc.Bridge(log: log);
        pc.Direct = () => { GameProcess.SkipNote = ", skipped patches log_lock"; return new(null); };
        try { Assert.False(b.StartGame("srv://x").Ok); }
        finally { GameProcess.SkipNote = null; } // the thread's, and the next test on it has a fake start that sets none
        Assert.EndsWith(", skipped patches log_lock", log.Seen.Last(l => l.StartsWith("The game did not start", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task EveryDirectStartTurnsTheCrashReporterOffAndRedirectsItsReports()
    {
        using var pc = new Pc();
        var log = new LogLines();
        var b = pc.Bridge(log: log);
        bool? retargeted = true; // the patch's own result: the call written and read back
        pc.Direct = () => new(new GameConnectTests.Fake(200).Game(), CrashRedirected: retargeted);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.StartsWith(LauncherBridge.NoCrashReports + " " + LauncherBridge.BrowserSwitches + " /connect:srv://x ", pc.Args[^1]);
        await b.WhenGameExitsAsync();
        Assert.Equal(true, pc.History.Load()[^1].CrashRedirected);
        Assert.Contains(log.Seen, l => l.StartsWith("Game process started", StringComparison.Ordinal) && l.EndsWith("crash reporter redirected", StringComparison.Ordinal));
        retargeted = false; // the redirect refused: the reporter stays off
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.Equal(false, pc.History.Load()[^1].CrashRedirected);
        Assert.EndsWith("crash reporter off", log.Seen.Last(l => l.StartsWith("Game process started", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ADirectStartPointsTheGameAtTheAnnouncedNameAndRecordsIt()
    {
        using var pc = new Pc();
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["direct:" + Host], pc.Starts);
        var exit = await b.WhenGameExitsAsync();
        Assert.Null(exit!.Direct);
        var run = Assert.Single(pc.History.Load());
        Assert.Equal(("direct", "applied"), (run.Connection, run.HostPatch));
    }

    [Fact]
    public async Task ARefusedDirectStartFailsAndSendsAReport()
    {
        using var pc = new Pc { Direct = () => new(null, "the game's built-in host name is not game_web_host") };
        var b = pc.Bridge(pc.Reports());
        Assert.Equal("Launch.Unsupported", b.StartGame("srv://x").Error);
        Assert.Equal(["direct:" + Host], pc.Starts);
        var run = Assert.Single(pc.History.Load());
        Assert.Equal(("direct", "refused: the game's built-in host name is not game_web_host", false), (run.Connection, run.HostPatch, run.WindowSeen));
        Assert.Contains("\"trigger\": \"patch\"", await pc.SentReport());
    }

    // #1930: the game ended by itself while hr_core ran: a code that names a cause gets that cause's dialog, the refusal stays one text, and the run keeps the code and the time
    [Theory]
    [InlineData(3236495362, null, "blocked", null)]         // Windows app control
    [InlineData(3221225781, null, "runtime", null)]         // a DLL not found
    [InlineData(3221225595, null, "runtime", null)]         // a DLL of the wrong bitness
    [InlineData(3221225506, null, "denied", null)]          // access denied, every start file opens (#1466)
    [InlineData(3221225781, "steam_api.dll", "dll", "steam_api.dll")] // with a changed game DLL: that file
    [InlineData(3221225785, null, "dll", null)]
    [InlineData(3221225785, "steam_api.dll", "dll", "steam_api.dll")]
    [InlineData(3221225781, "-steam_api.dll", "dll", "steam_api.dll")] // #2192: an absent game DLL: named, never "install the components"
    [InlineData(3221225775, "steam_api.dll", "dll", "steam_api.dll")] // #2192: not a valid image, as the wrong bitness
    [InlineData(3221225775, null, "runtime", null)]
    [InlineData(3236495362, "steam_api.dll", "blocked", "steam_api.dll")] // app control with a changed game DLL: its verify comes first
    [InlineData(3221225477, null, null, null)]              // any other code: the refusal's own text
    [InlineData(3221225781, "-minimal.dll", "runtime", null)] // #2266: an absent DLL the game does not use is not blamed
    public async Task ARefusalWhoseGameEndedNamesItsCause(long code, string? changed, string? cause, string? file)
    {
        const string why = "the game ended while hr_core ran";
        var (exit, ran) = (unchecked((int)code), TimeSpan.FromSeconds(2));
        using var pc = new Pc { Direct = () => new(null, why, ExitCode: exit, Ran: ran) };
        InstallChecksTests.Exe(new(pc.Folder, pc.Exe), CleanDlls.ExeStamp);
        // the folder's clean set is one DLL: present, replaced, or (a leading "-") removed; "-name" of another one adds it to the set, absent
        var dll = Path.Combine(pc.Folder, "steam_api.dll");
        File.WriteAllText(dll, "clean");
        var clean = (5L, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dll))));
        pc.CleanFiles = new Dictionary<string, (long, string)> { ["steam_api.dll"] = clean };
        if (changed == "-minimal.dll") pc.CleanFiles = new Dictionary<string, (long, string)> { ["steam_api.dll"] = clean, ["minimal.dll"] = clean };
        else if (changed?.StartsWith('-') == true) File.Delete(dll);
        else if (changed is not null) File.WriteAllText(dll, "not the game's");

        var result = pc.Bridge(pc.Reports()).StartGame("srv://x");

        Assert.Equal("Launch.Unsupported", result.Error);
        Assert.Equal(cause is null ? null : new GameExit(exit, 2, "nosteam", true, cause, File: file, Refused: true, FileKind: changed == "-steam_api.dll" ? RefusedFileKind.Missing : default), result.Exit);
        var run = Assert.Single(pc.History.Load());
        Assert.Equal((exit, ran, "refused: " + why), (run.ExitCode, run.Ran, run.HostPatch));
        Assert.Contains("\"trigger\": \"patch\"", await pc.SentReport());
    }

    // Windows can block a file while hr_core runs or right after: one answer, with the code the start is tried again for, and no second game of the bridge's own
    [Theory]
    [InlineData("while hr_core ran")]
    [InlineData("while the closed part ran")]
    [InlineData("right after the start")]
    public async Task AGameWindowsBlockedFailsTheStartWithItsCode(string when)
    {
        using var pc = new Pc();
        pc.Direct = () =>
        {
            if (when == "right after the start") return new(new(() => false, () => LauncherBridge.Blocked));
            if (when == "while the closed part ran") GameProcess.Closed = new(HrCore.ClosedState.Crashed, null);
            return new(null, "the game ended while hr_core ran", ExitCode: LauncherBridge.Blocked);
        };
        var result = pc.Bridge(pc.Reports()).StartGame("srv://x");
        Assert.False(result.Ok);
        Assert.Equal((GameExit.WindowsBlocked, "blocked"), (result.Exit?.ExitCode, result.Exit?.Cause));
        Assert.Single(pc.Starts);
        Assert.Single(pc.History.Load());
        Assert.Contains("\"trigger\": \"patch\"", await pc.SentReport());  // the player agreed: the dialog offers no button then
    }

    // #1466: the file Windows refuses to read and run is named in the dialog, a file of the game folder by its name there
    [Fact]
    public void ARefusalForAccessDeniedNamesTheRefusedFileAndWhereItLies()
    {
        using var pc = new Pc { Direct = () => new(null, "the game ended while hr_core ran", ExitCode: LauncherBridge.AccessDenied) };
        var dll = Path.Combine(pc.Folder, "own.dll");
        StartFilesTests.Pe(pc.Exe, "own.dll");
        StartFilesTests.Pe(dll);
        StartFilesTests.Deny(dll);

        Assert.Equal(("denied", dll, RefusedFileKind.Game), pc.Bridge().StartGame("srv://x").Exit is { } exit ? (exit.Cause, exit.File, exit.FileKind) : default);

        // the build's clean install has no own.dll: a mod's file, which Steam cannot restore
        var exe = File.ReadAllBytes(pc.Exe);
        BitConverter.GetBytes(CleanDlls.ExeStamp).CopyTo(exe, 0x48);
        File.WriteAllBytes(pc.Exe, exe);
        Assert.Equal(RefusedFileKind.Mod, pc.Bridge().StartGame("srv://x").Exit!.FileKind);
    }

    // #2078: the same refusal again sends no report, another one does; a report that was not sent does not count
    [Fact]
    public async Task TenIdenticalRefusalsSendOneReport()
    {
        var why = "the game ended while hr_core ran";
        using var pc = new Pc { Direct = () => new(null, why) };
        var log = new LogLines();
        var b = pc.Bridge(pc.Reports(new Stub(HttpStatusCode.OK, """{"reference":"R-1"}""")), log: log);
        int Lines(string part) => log.Seen.ToArray().Count(l => l.Contains(part, StringComparison.Ordinal));
        async Task Until(string part, int count) { for (var i = 0; Lines(part) < count && i < 1000; i++) await Task.Delay(10); Assert.Equal(count, Lines(part)); }

        for (var i = 0; i < 10; i++) b.StartGame("srv://x");

        Assert.Equal(9, Lines("not sent again"));
        await Until("sent by itself: R-1", 1);
        why = "hr_core did not answer";
        b.StartGame("srv://x");
        await Until("sent by itself: R-1", 2);
        // the same text with another exit code is another cause
        foreach (var code in new[] { LauncherBridge.Blocked, LauncherBridge.DllNotFound })
        {
            pc.Direct = () => new(null, why, ExitCode: code);
            b.StartGame("srv://x");
        }
        await Until("sent by itself: R-1", 4);

        var offline = pc.Bridge(pc.Reports(), log: log);
        offline.StartGame("srv://x");
        await Until("sent by itself: Report.ErrNetwork", 1);
        offline.StartGame("srv://x");
        await Until("sent by itself: Report.ErrNetwork", 2);
    }

    // a game ended because the content's species cannot be had (GameLaunch.SpeciesReport said no) fails with its own text: no problem report, no Steam retry
    [Fact]
    public void AGameEndedForItsSpeciesFixesFailsWithItsOwnTextAndSendsNoReport()
    {
        using var pc = new Pc { Direct = () => new(null, HrCore.SpeciesRefused) };
        var b = pc.Bridge(pc.Reports());
        Assert.Equal("Launch.SpeciesFixes", b.StartGame("srv://x").Error);
        Assert.Equal(["direct:" + Host], pc.Starts);
        Assert.Equal(("direct", "refused: " + HrCore.SpeciesRefused), (pc.History.Load()[0].Connection, pc.History.Load()[0].HostPatch));
    }

    // a game ended because the server did not take its species report says so (the fixes may be fine): its own text, nothing blamed on the patches
    [Fact]
    public void AGameEndedForAReportTheServerDidNotTakeFailsWithItsOwnText()
    {
        using var pc = new Pc { Direct = () => new(null, HrCore.SpeciesUnconfirmed) };
        var b = pc.Bridge(pc.Reports());
        Assert.Equal("Launch.SpeciesUnconfirmed", b.StartGame("srv://x").Error);
        Assert.Equal(["direct:" + Host], pc.Starts);
        Assert.Equal(("direct", "refused: " + HrCore.SpeciesUnconfirmed), (pc.History.Load()[0].Connection, pc.History.Load()[0].HostPatch));
    }

    [Fact]
    public void ARefusedDirectRetryWithoutSteamFailsLikeTheFirstTry()
    {
        // the Steam start quits with 16010; its retry without Steam is refused by the host patch
        var tries = new Queue<GameStart>([new(Exited(16010)), new(null, "place 3 holds other values")]);
        using var pc = new Pc { Steam = true, Direct = tries.Dequeue };
        Assert.Equal("Launch.Unsupported", pc.Bridge().StartGame("srv://x").Error);
        Assert.Equal(["direct:" + Host, "direct:" + Host], pc.Starts);
    }

    [Fact]
    public void TheSwitchOffOrAnExeThatIsNotTheKnownOneFailTheStartAndStartNothing()
    {
        using var off = new Pc();
        off.Prefs.DirectHost = null;
        using var unknown = new Pc { Sha = new string('0', 64) };
        using var unreadable = new Pc { Sha = null };
        foreach (var (pc, error) in new[] { (off, "Launch.NoDirect"), (unknown, "Launch.UnknownGame"), (unreadable, "Launch.UnknownGame") })
        {
            Assert.Equal(error, pc.Bridge().StartGame("srv://x").Error);
            Assert.Empty(pc.Starts);
        }
        // a launcher without the direct connection starts as before
        using var none = new Pc();
        var plain = new LauncherBridge(() => new(none.Folder, none.Exe), Rest, _ => false, _ => { none.Starts.Add("plain"); return Exited(0); }, LauncherFakes.Signed, null, startWithSteam: () => false);
        Assert.True(plain.StartGame("srv://x").Ok);
        Assert.Equal(["plain"], none.Starts);
    }

    // #1311: the join reports what the process of THIS start has; a start that is not patched (another exe) and a replacement process never inherit the last answer
    [Fact]
    public void AStartThatIsNotPatchedNeverInheritsTheLastStartsLodgePatches()
    {
        using var pc = new Pc();
        pc.Direct = () => { GameProcess.LodgePatches = true; return pc.Session(200); };  // the patched exe: Patch left the answer true
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.True(b.JoinsLodges);
        pc.Direct = () => pc.Session(200);  // another exe: nothing calls Patch
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.False(b.JoinsLodges);
    }

    [Fact]
    public async Task ADirectGameThatNeverOpensAWindowIsEndedAndNotStartedAgain()
    {
        var ended = false;
        using var pc = new Pc { Direct = () => new(new GameProcess(() => false, () => ended ? 1 : null)) };
        var b = pc.Bridge(stopClient: (_, _) => { ended = true; return Task.FromResult(false); }, noWindowWithin: TimeSpan.FromMilliseconds(30));
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(("nowindow", null), (exit.Cause, exit.Direct));
        Assert.Equal(["direct:" + Host], pc.Starts); // no second start
    }

    // #1970: the end of the hunt on the server and the UI's dialogs watch the same game: a second caller of the same start gets the same answer, and a new start has a new watch
    [Fact]
    public async Task EveryCallerOfAStartsWatchGetsTheSameExitAndANewStartWatchesItsOwnGame()
    {
        var ended = false;
        using var pc = new Pc { Direct = () => new(new GameProcess(() => false, () => ended ? 1 : null)) };
        var b = pc.Bridge(stopClient: (_, _) => { ended = true; return Task.FromResult(false); }, noWindowWithin: TimeSpan.FromMilliseconds(30));
        Assert.True(b.StartGame("srv://x").Ok);
        var (first, second) = (b.WhenGameExitsAsync(), b.WhenGameExitsAsync());
        Assert.Same(first, second);
        Assert.NotNull(await first.WaitAsync(TimeSpan.FromSeconds(10)));
        ended = false;
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.NotSame(first, b.WhenGameExitsAsync());
    }

    // #2734: the game is closed only for both: DXVK's log of this start says the card is lost, and the window does not respond
    [Theory]
    [InlineData("err:   DxvkSubmissionQueue: Command submission failed: VK_ERROR_DEVICE_LOST", true, true, true)]
    [InlineData("err:   DxvkSubmissionQueue: Timeout occured, GPU likely hung.", true, true, true)]
    [InlineData("err:   DxvkSubmissionQueue: Command submission failed: VK_ERROR_DEVICE_LOST", false, true, false)] // it still answers
    [InlineData("info:  DXVK: 3.2.1", true, true, false)] // hung, the log says nothing of the card
    [InlineData("err:   DxvkSubmissionQueue: Command submission failed: VK_ERROR_DEVICE_LOST", true, false, false)] // an earlier start's log
    public async Task TheGameIsClosedOnlyWhenTheCardIsLostAndItDoesNotRespond(string line, bool hung, bool thisStart, bool closed)
    {
        using var pc = new Pc();
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        var (stops, looks, ended) = (0, 0, false);
        pc.Direct = () =>
        {
            Directory.CreateDirectory(dxvk.Logs);
            var log = Path.Combine(dxvk.Logs, "client_d3d9.log");
            File.WriteAllText(log, line + "\r\n");
            File.SetLastWriteTimeUtc(log, new DateTime(thisStart ? 2100 : 2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            // the game ends by itself after a few looks when the launcher leaves it alone
            return new(new GameProcess(() => true, () => ended ? 1 : ++looks > 40 ? 0 : null) { Hung = () => hung });
        };
        var b = pc.Bridge(earlyWithin: TimeSpan.Zero, dxvk: dxvk, prefs: pc.Prefs, stopClient: (_, _) => { stops++; ended = true; return Task.FromResult(false); });
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync())!;
        Assert.Equal((closed ? 1 : 0, closed ? "cardlost" : null), (stops, exit.Cause));
        // an end the launcher had no part in still brings the offer, without saying the launcher closed the game, when the log of this start proves the loss
        var lost = thisStart && line.StartsWith("err:");
        Assert.Equal(closed ? "CardLost.Offer" : lost ? "CardLost.OfferFroze" : null, b.RendererOffer());
        // nothing is switched by itself
        Assert.True(pc.Prefs.Dxvk);
        Assert.False(exit.DxvkOff);
    }

    // the dump of a hung game is written first: the game is not ended under it
    [Fact]
    public async Task AGameWhoseHangRecordIsBeingWrittenIsClosedOnlyAfterwards()
    {
        using var pc = new Pc();
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        var record = new TaskCompletionSource();
        var (looks, stoppedAt, ended) = (0, 0, false);
        pc.Direct = () =>
        {
            LostCardLog(dxvk);
            return new(new GameProcess(() => true, () => ended ? 1 : null)
            {
                Hung = () => { if (++looks == 20) record.SetResult(); return true; },
                Record = record.Task,
            });
        };
        var b = pc.Bridge(dxvk: dxvk, prefs: pc.Prefs, stopClient: (_, _) => { stoppedAt = looks; ended = true; return Task.FromResult(false); });
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal("cardlost", (await b.WhenGameExitsAsync())!.Cause);
        Assert.True(stoppedAt >= 20, $"ended at look {stoppedAt}, while the record was being written");
    }

    // on the game's own renderer a lost-card line left in the log folder means nothing
    [Fact]
    public async Task AGameOnItsOwnRendererIsNeverClosedForALostCard()
    {
        using var pc = new Pc();
        pc.Prefs.Dxvk = false;
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        var (stops, looks) = (0, 0);
        pc.Direct = () =>
        {
            LostCardLog(dxvk);
            return new(new GameProcess(() => true, () => ++looks > 40 ? 0 : null) { Hung = () => true });
        };
        var b = pc.Bridge(dxvk: dxvk, prefs: pc.Prefs, stopClient: (_, _) => { stops++; return Task.FromResult(false); });
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.Equal((0, (string?)null), (stops, pc.Prefs.CardLost));
    }

    // the player (or the failed-start fallback) turning the renderer off answers an open offer: turning it on again asks nothing
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARendererTurnedOffAndOnAgainAsksNothing(bool inSettings)
    {
        using var pc = new Pc();
        pc.Prefs.CardLost = "froze";
        if (inSettings)
        {
            var settings = new GameSettingsService(new Settings("1", "client.exe", "g.cfg", "o.bin"), pc.Prefs, pc.Folder, () => { });
            var options = (await settings.ReadAsync()).Options;
            await settings.SaveAsync(options with { Dxvk = false });
        }
        else DxvkTests.Make(pc.Prefs, pc.Folder).Fallback("exit 5");
        pc.Prefs.Dxvk = true;
        Assert.Null(pc.Bridge(prefs: pc.Prefs).RendererOffer());
    }

    static void LostCardLog(Dxvk dxvk)
    {
        Directory.CreateDirectory(dxvk.Logs);
        var log = Path.Combine(dxvk.Logs, "client_d3d9.log");
        File.WriteAllText(log, "err:   DxvkSubmissionQueue: Command submission failed: VK_ERROR_DEVICE_LOST\r\n");
        File.SetLastWriteTimeUtc(log, new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheRendererOfferComesOnceAndOnlyTheAnswerTurnsItOff(bool off)
    {
        using var pc = new Pc();
        pc.Prefs.CardLost = "froze";
        var b = pc.Bridge(prefs: pc.Prefs);
        Assert.NotNull(b.RendererOffer());
        b.AnswerRendererOffer(off);
        Assert.Equal(((string?)null, !off), (b.RendererOffer(), pc.Prefs.Dxvk));
    }

    // #1217 with #1215: a game the watch ended for showing no window exits 1 too, in the netlog's network start-up: it is told as nowindow, never as a router close
    [Fact]
    public async Task AGameTheWatchEndedForNoWindowIsNeverARouterClose()
    {
        var ended = false;
        using var pc = new Pc();
        pc.Direct = () => { pc.Session(200, 1, Searching); return new(new GameProcess(() => false, () => ended ? 1 : null)); };
        var b = pc.Bridge(stopClient: (_, _) => { ended = true; return Task.FromResult(false); }, noWindowWithin: TimeSpan.FromMilliseconds(30));
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal((1, "nowindow", false), (exit.ExitCode, exit.Cause, exit.Router));
    }

    [Fact]
    public async Task AFallbackGameWithoutSteamThatQuitsWithoutAWindowHasNoConnectionVerdict()
    {
        // the start with Steam quits with 16010, the direct fallback without Steam quits by itself with the could-not-connect code and never showed a window
        var tries = 0;
        using var pc = new Pc { Steam = true, Direct = () => new(++tries == 1 ? Exited(16010) : new GameProcess(() => false, () => DirectMode.CouldNotConnect)) };
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(["direct:" + Host, "direct:" + Host], pc.Starts); // no third start
        Assert.Null(exit.Direct); // it never got as far as the connection: the dialog does not say it could not connect
        Assert.Equal("connect", exit.Cause);
    }

    [Fact]
    public async Task AFailedDirectStartTellsWhetherTheServerAnswersTheLauncher()
    {
        var answers = true;
        using var pc = new Pc { Direct = () => new(Exited(DirectMode.CouldNotConnect)), Read = () => Task.FromResult(answers) };
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal("online", (await b.WhenGameExitsAsync())!.Direct); // the server answers the launcher: the game could not reach it
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["direct:" + Host, "direct:" + Host], pc.Starts);
        answers = false;
        Assert.Equal("offline", (await b.WhenGameExitsAsync())!.Direct);
    }

    [Fact]
    public void EachStartReadsTheSwitchOnceAndTheServerTurnsItOffAtOnce()
    {
        var reads = 0;
        string? announced = Host;
        using var pc = new Pc();
        var mode = pc.Mode();
        pc.Read = () => { reads++; mode.Announce(announced); return Task.FromResult(true); };
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(1, reads);
        announced = null; // the operator turns it off: the very next start fails
        Assert.Equal("Launch.NoDirect", b.StartGame("srv://x").Error);
        Assert.Equal(2, reads);
        Assert.Equal(["direct:" + Host], pc.Starts);

        // a server that does not answer: the saved name is used
        using var down = new Pc { Read = () => throw new HttpRequestException("no route") };
        Assert.True(down.Bridge().StartGame("srv://x").Ok);
        Assert.Equal(["direct:" + Host], down.Starts);
    }

    // #1637: the Vulkan renderer. Its files are put in the game folder before the start (or taken away), the game gets its log folder, the run and the log say which
    [Fact]
    public async Task TheVulkanRendererIsPutInBeforeTheStartAndTheRunSaysSo()
    {
        using var pc = new Pc();
        var log = new LogLines();
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder, log: log);
        var d3d9 = Path.Combine(pc.Folder, "d3d9.dll");
        var b = pc.Bridge(dxvk: dxvk, log: log);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.True(File.Exists(d3d9));
        Assert.True(File.Exists(Path.Combine(pc.Folder, "dxvk.conf")));
        Assert.Equal(dxvk.Env["DXVK_LOG_PATH"], pc.DxvkLogs[^1]);
        var exit = await b.WhenGameExitsAsync();
        Assert.False(exit!.DxvkOff);
        Assert.Equal("on, DXVK 3.2.1, Test GPU, Vulkan 1.4.289", pc.History.Load()[^1].Renderer);
        Assert.Contains(log.Seen, l => l == "Vulkan renderer (DXVK): on, DXVK 3.2.1, Test GPU, Vulkan 1.4.289");
        // the player turns it off: the next start takes the files away and gives the game nothing of DXVK's
        pc.Prefs.Dxvk = false;
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.False(File.Exists(d3d9));
        Assert.False(File.Exists(Path.Combine(pc.Folder, "dxvk.conf")));
        Assert.Null(pc.DxvkLogs[^1]);
        Assert.Equal("off, the setting is off", pc.History.Load()[^1].Renderer);
    }

    // #1679: the decision of the renderer is made before the graphics file is written for the start, so the file can be held to 4x MSAA when the start runs on DXVK
    [Theory]
    [InlineData(true, "on, DXVK 3.2.1, Test GPU, Vulkan 1.4.289")]
    [InlineData(false, "off, the setting is off")]
    public void TheRendererIsDecidedBeforeTheGraphicsFileIsWritten(bool on, string decided)
    {
        using var pc = new Pc();
        pc.Prefs.Dxvk = on;
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        string? seen = null;
        var b = pc.Bridge(dxvk: dxvk, display: _ => { seen = dxvk.Last?.Text; return (false, null); });
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(decided, seen);
    }

    [Fact]
    public async Task APcWithoutAVulkan14DeviceStartsTheGameNative()
    {
        using var pc = new Pc();
        var log = new LogLines();
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder, vulkan: () => new(null, 0, "no Vulkan 1.4 GPU (found: Old GPU 1.3.215)"), log: log);
        var b = pc.Bridge(dxvk: dxvk, log: log);
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.False(File.Exists(Path.Combine(pc.Folder, "d3d9.dll")));
        Assert.Null(pc.DxvkLogs[^1]);
        Assert.Equal("native: no Vulkan 1.4 GPU (found: Old GPU 1.3.215)", pc.History.Load()[^1].Renderer);
        Assert.Contains(log.Seen, l => l == "Vulkan renderer (DXVK): native: no Vulkan 1.4 GPU (found: Old GPU 1.3.215)");
        Assert.True(pc.Prefs.Dxvk); // the PC, not the renderer, is why: the setting stays and the next start asks the PC again
    }

    [Theory]
    [InlineData(-1073741819, true)] // an access violation within the start
    [InlineData(16009, true)] // the game's own graphics codes
    [InlineData(16011, true)]
    [InlineData(0, false)] // the player closed it
    [InlineData(16002, false)] // it could not connect: the network's, not the renderer's
    [InlineData(16010, false)] // it wants Steam
    [InlineData(1, false)] // Task Manager's End task
    [InlineData(-805306369, false)] // Windows ending a window that does not respond
    [InlineData(-1073741790, false)] // the loader refused a file (access denied, #1466)
    public async Task AGameThatClosesWhileItStartsOnVulkanTurnsItOffForThisPc(int code, bool fallback)
    {
        using var pc = new Pc { Direct = () => new(Exited(code)) };
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        var d3d9 = Path.Combine(pc.Folder, "d3d9.dll");
        var b = pc.Bridge(dxvk: dxvk);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync())!;
        Assert.Equal((fallback, !fallback, !fallback), (exit.DxvkOff, pc.Prefs.Dxvk, File.Exists(d3d9)));
        Assert.StartsWith("on, DXVK", pc.History.Load()[^1].Renderer); // that start did run on it
        if (!fallback) return;
        // the reason is kept, and the next start is native and says so
        Assert.StartsWith($"the game closed 0 s after its start (exit code {(uint)code}, ", pc.Prefs.DxvkFallback);
        Assert.True(b.StartGame("srv://x").Ok);
        exit = (await b.WhenGameExitsAsync())!;
        Assert.False(exit.DxvkOff);
        Assert.StartsWith("off, fallback: the game closed 0 s after its start", pc.History.Load()[^1].Renderer);
        Assert.Null(pc.DxvkLogs[^1]);
    }

    [Fact]
    public async Task AnExitAfterCloseTheGameIsNoStartUpFailureOfTheRenderer()
    {
        // the game runs until the launcher closes it, then it has crashed with the code
        var closed = false;
        using var pc = new Pc { Direct = () => new(new GameProcess(() => true, () => closed ? -1073741819 : null)) };
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        var b = pc.Bridge(dxvk: dxvk, stopClient: (_, _) => { closed = true; return Task.FromResult(false); });
        Assert.True(b.StartGame("srv://x").Ok);
        await b.CloseGameAsync();
        var exit = (await b.WhenGameExitsAsync())!;
        Assert.False(exit.DxvkOff);
        Assert.True(pc.Prefs.Dxvk);
        // the next start is judged anew
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.True((await b.WhenGameExitsAsync())!.DxvkOff);
    }

    [Theory]
    [InlineData(false, true, "crash", -1073741819, false, false, true)]
    [InlineData(false, true, "crash", -1073741819, true, false, false)] // the close in the network start-up (#1217)
    [InlineData(false, true, "crash", -1073741819, false, true, false)] // the launcher's own close
    [InlineData(false, true, "mods", -1073741819, false, false, false)] // a cause of its own
    [InlineData(false, false, "crash", -1073741819, false, false, false)] // after the early window
    [InlineData(true, false, "nowindow", 1, false, false, true)] // ended by the launcher for showing no window
    public void OnlyAStartUpExitWithNoOtherCauseCounts(bool windowless, bool early, string? cause, int code, bool router, bool closedByLauncher, bool counts) =>
        Assert.Equal(counts, LauncherBridge.StartUpFailure(windowless, early, cause, code, router, closedByLauncher));

    [Fact]
    public void ADllThatCannotBeCheckedOrRemovedStopsTheStartAndTellsThePlayerToTryAgain()
    {
        using var pc = new Pc();
        FileStream? held = null;
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder, afterCopy: path =>
        {
            File.WriteAllText(path, "damaged"); // reads back differently, and a scan holds it
            held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        });
        var b = pc.Bridge(dxvk: dxvk);
        var result = b.StartGame("srv://x");
        held?.Dispose();
        Assert.Equal((false, "Launch.DxvkRetry"), (result.Ok, result.Error));
        Assert.Empty(pc.Starts); // the game did not start
    }

    [Fact]
    public async Task AGameThatNeverShowsAWindowOnVulkanTurnsItOffToo()
    {
        var ended = false;
        using var pc = new Pc { Direct = () => new(new GameProcess(() => false, () => ended ? 1 : null)) };
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        var b = pc.Bridge(stopClient: (_, _) => { ended = true; return Task.FromResult(false); }, noWindowWithin: TimeSpan.FromMilliseconds(30), dxvk: dxvk);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Equal(("nowindow", true, false), (exit.Cause, exit.DxvkOff, pc.Prefs.Dxvk));
        Assert.StartsWith("the game showed no window within ", pc.Prefs.DxvkFallback);
    }

    [Fact]
    public async Task ACrashAfterTheStartWindowStaysOnVulkan()
    {
        // 20 s into a hunt is no start-up failure: the early window is what the fallback is for
        using var pc = new Pc { Direct = () => new(Exited(-1073741819)) };
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        var b = pc.Bridge(earlyWithin: TimeSpan.Zero, dxvk: dxvk);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync())!;
        Assert.False(exit.DxvkOff);
        Assert.True(pc.Prefs.Dxvk);
        Assert.True(File.Exists(Path.Combine(pc.Folder, "d3d9.dll")));
    }

    [Fact]
    public async Task ASlowCouldNotConnectExitOpensTheDialogAfterTheEarlyWindow()
    {
        using var pc = new Pc { Direct = () => new(Exited(DirectMode.CouldNotConnect)) };
        var b = pc.Bridge(earlyWithin: TimeSpan.Zero); // the exit comes after the early window
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = await b.WhenGameExitsAsync();
        Assert.False(exit!.Early);
        Assert.Equal("online", exit.Direct);
    }

    [Fact]
    public void TheNetlogTellsWhetherTheConnectRequestWasAnswered()
    {
        Assert.Equal((true, (int?)200), GameLog.Connect(Netlog(200)));
        Assert.Equal((true, (int?)0), GameLog.Connect(Netlog(0))); // the incident: no reply, an empty body
        Assert.Equal((true, (int?)null), GameLog.Connect(Netlog(null)));
        Assert.Equal((false, (int?)null), GameLog.Connect("12:00:00.100\tLog initialized at local time: TZ() 12:00:00.100 + Bias(0)min = UTC\n12:00:01.200\tCGameStateInit::OnEnter()\n"));
        // another call's answer is not the connect's
        Assert.Equal((true, (int?)null), GameLog.Connect(Netlog(null) + $"12:00:02.000\tV1 <- 200: https://{Host}/v1/json/client/other | body: {{}}\n"));
        // the evidence, in its order
        Assert.Equal(new(false, "netlog status 0"), DirectMode.Verdict((true, 0), 0, TimeSpan.FromSeconds(3)));
        Assert.Equal(new(false, "netlog status 0"), DirectMode.Verdict((true, 0), 0, TimeSpan.FromMinutes(10)));
        Assert.Equal(new(false, "netlog connect without answer"), DirectMode.Verdict((true, null), 0, TimeSpan.FromMinutes(4)));
        Assert.Equal(new(null, "netlog connect without answer, over 5 minutes"), DirectMode.Verdict((true, null), 0, TimeSpan.FromMinutes(10)));
        Assert.Equal(new(true, "netlog status 200"), DirectMode.Verdict((true, 200), DirectMode.CouldNotConnect, TimeSpan.FromSeconds(3)));
        Assert.Equal(new(false, "exit code 16002"), DirectMode.Verdict((false, null), DirectMode.CouldNotConnect, TimeSpan.FromSeconds(40)));
        Assert.Equal(new(null, "exit code 3236495362, the game did not start"), DirectMode.Verdict((true, 0), LauncherBridge.Blocked, TimeSpan.FromSeconds(3)));
        // no evidence that the game tried: unknown, however short the session
        Assert.Equal(new(null, "none"), DirectMode.Verdict(null, 0, TimeSpan.FromSeconds(3)));
        Assert.Equal(new(null, "none"), DirectMode.Verdict((false, null), 1, TimeSpan.FromSeconds(3)));
        Assert.Equal(new(null, "none"), DirectMode.Verdict(null, 1, TimeSpan.FromSeconds(90)));
    }

    /// <summary>An invented connect address, in the shape the game logs it.</summary>
    const string ConnectUrl = "https://" + Host + "/v1/json/client/connect";

    [Fact]
    public void TheIncidentsAndAHealthySessionsLineShapesAreRead()
    {
        // the incident's shape: tab-separated, no reply a moment after the request, "| body: " with nothing after it, then the game's local error page
        var incident = $"08:15:02.100\tV1 -> POST {ConnectUrl}\n08:15:02.100\tV1 -> body: {{\"client_version\":1,\"g_data\":{{\"_is64bit\":true}}}}\n" +
            $"08:15:02.220\tV1 <- 0: {ConnectUrl} | body: \n08:15:02.260\tLoadBrowserSite: webgui/error_loading.html\n";
        Assert.Equal((true, (int?)0), GameLog.Connect(incident));
        Assert.Equal((true, (int?)0), GameLog.Connect(incident.Replace("\n", "\r\n"))); // Windows line ends
        Assert.Equal((true, (int?)0), GameLog.Connect(incident.Replace("| body: \n", "| body:\n"))); // the line trimmed
        // a healthy session's shape: its answer's body cut where the line ends
        var healthy = $"09:40:10.300\tV1 -> POST {ConnectUrl}\n09:40:11.050\tV1 <- 200: {ConnectUrl} | body: {{\"account\": {{\"account_id\": 1\n";
        Assert.Equal((true, (int?)200), GameLog.Connect(healthy));
    }

    [Fact]
    public void ARequestLineCutShortIsNoRequestWithoutAnAnswer()
    {
        // the game's debug line can be cut short and logged again whole in the same millisecond
        const string Cut = "08:15:02.100\tV1 -> POST https://" + Host + "/v1/json/cli\n";
        Assert.Equal((true, (int?)200), GameLog.Connect(Cut + $"08:15:02.100\tV1 -> POST {ConnectUrl}\n08:15:02.220\tV1 <- 200: {ConnectUrl} | body: {{}}\n"));
        Assert.Equal((true, (int?)200), GameLog.Connect($"08:15:02.100\tV1 -> POST {ConnectUrl}\n08:15:02.220\tV1 <- 200: {ConnectUrl} | body: {{}}\n" + Cut));
        Assert.Equal((false, (int?)null), GameLog.Connect(Cut)); // alone it is no connect request: the other evidence decides
    }

    [Fact]
    public void OnlyANetlogWrittenSinceTheStartCountsInUtc()
    {
        using var dir = new TempDir("netlog-");
        // the start, in this PC's local time (UTC+1): 12:00:00 UTC
        var start = new DateTimeOffset(2026, 3, 4, 13, 0, 0, TimeSpan.FromHours(1));
        var older = Path.Combine(dir.Path, "100_20260304_1159.netlog");
        File.WriteAllText(older, Netlog(200));
        File.SetLastWriteTimeUtc(older, new DateTime(2026, 3, 4, 11, 59, 0, DateTimeKind.Utc));
        Assert.Null(GameLog.Connect(dir.Path, start)); // an older session's 200 never counts
        var mine = Path.Combine(dir.Path, "200_20260304_1200.netlog");
        File.WriteAllText(mine, Netlog(0));
        File.SetLastWriteTimeUtc(mine, new DateTime(2026, 3, 4, 12, 0, 4, DateTimeKind.Utc));
        Assert.Equal((true, (int?)0), GameLog.Connect(dir.Path, start));
        Assert.Null(GameLog.Connect(dir.Path, start.AddSeconds(5)));
        Assert.Null(GameLog.Connect(Path.Combine(dir.Path, "gone"), start));
    }

    [Fact]
    public async Task TheIncidentReplayOpensTheCouldNotConnectDialog()
    {
        using var pc = new Pc { Read = () => Task.FromResult(true) };
        pc.Direct = () => pc.Session(0);
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = await b.WhenGameExitsAsync();
        Assert.Equal(("online", true), (exit!.Direct, exit.Early));
        Assert.Equal(["direct:" + Host], pc.Starts);
    }

    // #1118: the connect answer that only comes at the game's 60 s receive time-out (a network that freezes the CDN connection after its first 16 KB). The shape of a real start with an invented host and body:
    // the request, the game's WAITING line every 15 s, the status line at the time-out, the game quits
    const string CutWaits =
        $"12:00:16.200\tV1 WAITING: {ConnectUrl} | 15000 ms elapsed...\n12:00:31.200\tV1 WAITING: {ConnectUrl} | 30000 ms elapsed...\n" +
        $"12:00:46.200\tV1 WAITING: {ConnectUrl} | 45000 ms elapsed...\n12:01:01.200\tV1 WAITING: {ConnectUrl} | 60000 ms elapsed...\n";

    static string CutNetlog(int status = 200) =>
        "12:00:00.100\tLog initialized at local time: TZ(Romance Standard Time) 13:00:00.100 + Bias(-60)min = UTC\n12:00:01.200\tCGameStateInit::OnEnter()\n" +
        $"12:00:01.201\tV1 -> POST {ConnectUrl}\n12:00:01.201\tV1 -> body: {{\"client_version\":1}}\n" + CutWaits +
        $"12:01:01.250\tV1 <- {status}: {ConnectUrl} | body: {{\"account\": {{\"acc\n12:01:01.300\tApplyLoadCompletion - success: false\n";

    /// <summary>A slow connect that did arrive, at 20 s, and led to a hunt: its heartbeats follow.</summary>
    const string SlowButComplete =
        $"12:00:01.201\tV1 -> POST {ConnectUrl}\n12:00:16.200\tV1 WAITING: {ConnectUrl} | 15000 ms elapsed...\n12:00:21.250\tV1 <- 200: {ConnectUrl} | body: {{\"account\": {{\"acc\n" +
        "12:00:25.000\tCGameStateRun::OnEnter()\n12:00:30.000\tV1 -> POST https://" + Host + "/v1/json/client/heartbeat\n12:00:30.200\tV1 <- 200: https://" + Host + "/v1/json/client/heartbeat | body: {}\n";

    [Fact]
    public void AConnectThatWaitedTheWholeReceiveTimeOutWithoutAHeartbeatIsACutReply()
    {
        Assert.True(GameLog.ReplyCut(CutNetlog()));
        Assert.True(GameLog.ReplyCut(CutNetlog(0))); // the game's own 0 at the time-out
        Assert.True(GameLog.ReplyCut(CutNetlog().Replace("\n", "\r\n"))); // Windows line ends
        Assert.Equal((true, (int?)200), GameLog.Connect(CutNetlog())); // the old reading: connected
        // not cut: a slow connect that arrived (a WAITING line of 15 s only) and led to a hunt, a connect that waited 60 s and still led to one, the heartbeat's own wait, a quick connect
        Assert.False(GameLog.ReplyCut(SlowButComplete));
        Assert.False(GameLog.ReplyCut(CutNetlog() + $"12:01:05.000\tV1 -> POST https://{Host}/v1/json/client/heartbeat\n"));
        // the 60000 line is the request's whole wait: a reply that trickled in after 61 s was read all the same, whatever came next (a tutorial's own calls, a game closed in its start-up, a failed join)
        var read = "12:01:01.260\tread_from_json: clients=1 local_index=0 host_index=0 host_user_id=1 user_id=1 is_host=1 singleplayer=1\n";
        Assert.False(GameLog.ReplyCut(CutNetlog() + $"12:01:09.000\tV1 -> POST https://{Host}/v1/json/client/heartbeatScenario\n12:01:12.000\tV1 -> POST https://{Host}/v1/json/client/ping\n"));
        Assert.False(GameLog.ReplyCut(CutNetlog() + read + "12:01:08.000\tCGameStateInit::OnExit()\n12:01:09.000\tCGameStateNetworkStartup::OnEnter()\n12:01:12.000\tWM_CLOSE\n"));
        Assert.False(GameLog.ReplyCut(CutNetlog() + "12:01:08.000\tCGameStateInit::OnExit()\n"));
        Assert.False(GameLog.ReplyCut(CutNetlog() + read));
        // the server's own answers anywhere in the connect's tries are no cut: 503s, then the final 0 at the time-out
        Assert.False(GameLog.ReplyCut(CutNetlog(0).Replace("12:00:01.201\tV1 -> body", $"12:00:01.250\tV1 <- 503: {ConnectUrl} | body: \n12:00:01.201\tV1 -> body")));
        Assert.False(GameLog.ReplyCut(SlowButComplete.Replace("15000 ms", "60000 ms").Replace("/connect |", "/heartbeat |")));
        Assert.False(GameLog.ReplyCut(Netlog(200)));
        Assert.False(GameLog.ReplyCut(""));
    }

    [Fact]
    public void ACutReplyIsNotConnectedWithItsOwnReasonWhateverTheAnswerWas()
    {
        var ran = TimeSpan.FromSeconds(62);
        foreach (int? status in new int?[] { 200, 0 })
        {
            var verdict = DirectMode.Verdict((true, status), 0, ran, replyCut: true);
            Assert.Equal((false, true), (verdict.Connected, verdict.Cut));
            Assert.StartsWith("reply cut", verdict.Evidence);
        }
        // a start that never got going (0, or no answer line) and whose game memory read names a connect-phase error keeps its own verdict; a read that timed out, 200 or missing is the cut
        Assert.Equal(new DirectVerdict(false, "netlog status 0"), DirectMode.Verdict((true, 0), 0, ran, new ConnectResult(0, 12029), replyCut: true)); // the game's own 0 at the connect's failure: not a cut
        Assert.Equal(new DirectVerdict(false, "game memory status 0, Windows error 12029 (cannot connect)"), DirectMode.Verdict((true, null), 0, ran, new ConnectResult(0, 12029), replyCut: true));
        Assert.Equal(new DirectVerdict(false, "game memory status 0, Windows error 12007 (name not resolved)"), DirectMode.Verdict((true, null), 0, ran, new ConnectResult(0, 12007), replyCut: true));
        Assert.True(DirectMode.Verdict((true, 0), 0, ran, new ConnectResult(0, 12002), replyCut: true).Cut);
        Assert.True(DirectMode.Verdict((true, 0), 0, ran, new ConnectResult(200, 0), replyCut: true).Cut);
        Assert.True(DirectMode.Verdict((true, 200), 0, ran, new ConnectResult(0, 12029), replyCut: true).Cut); // the netlog's 200 wins over the read, as before
        // the evidence keeps the answer
        Assert.Equal("reply cut (netlog status 200): the connect waited the game's 60 s receive time-out and nothing followed it", DirectMode.Verdict((true, 200), 0, ran, replyCut: true).Evidence);
        Assert.StartsWith("reply cut (netlog status 0)", DirectMode.Verdict((true, 0), 0, ran, replyCut: true).Evidence);
        // no answer line (a 90 s wait, the game then closed or the server dead) is no cut: the old verdict
        Assert.Equal(new DirectVerdict(false, "netlog connect without answer"), DirectMode.Verdict((true, null), 0, TimeSpan.FromSeconds(90), replyCut: true));
        // the same answers without the cut keep their old verdicts; the server's own answers and a game that never started are no cut
        Assert.Equal(new DirectVerdict(true, "netlog status 200"), DirectMode.Verdict((true, 200), 0, ran));
        Assert.Equal(new DirectVerdict(null, "netlog status 503, the server's own answer"), DirectMode.Verdict((true, 503), 0, ran, replyCut: true));
        Assert.Equal(new DirectVerdict(null, "exit code 3236495362, the game did not start"), DirectMode.Verdict((true, 200), LauncherBridge.Blocked, ran, replyCut: true));
    }

    [Fact]
    public async Task ACutReplyOpensTheDialogWithTheAdviceAndIsRecorded()
    {
        using var pc = new Pc { Read = () => Task.FromResult(true) };
        pc.Direct = () => pc.Session(200, 0, CutWaits);
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = await b.WhenGameExitsAsync();
        Assert.Equal("cut", exit!.Direct); // not "online": a report cannot help, a full-tunnel VPN can
        Assert.Equal(["direct:" + Host], pc.Starts);
        var run = pc.History.Load()[0];
        Assert.Equal("false", run.Connected);
        Assert.StartsWith("reply cut", run.ConnectEvidence);
    }

    /// <summary>A connect that got no reply: the request, the game's WAITING line every 15 s for <paramref name="waits"/> of them, then <paramref name="end"/>.</summary>
    static string NoReply(int waits, string end) =>
        "12:00:00.100\tLog initialized at local time: TZ(Romance Standard Time) 13:00:00.100 + Bias(-60)min = UTC\n12:00:01.200\tCGameStateInit::OnEnter()\n" +
        $"12:00:01.201\tV1 -> POST {ConnectUrl}\n12:00:01.201\tV1 -> body: {{\"client_version\":1}}\n" + string.Concat(CutWaits.Split('\n').Take(waits).Select(l => l + "\n")) + end;

    static string Failed(string at, int status = 0) => $"{at}\tV1 <- {status}: {ConnectUrl} | body: \n{at}\tApplyLoadCompletion - success: false\n";

    // #1118: the advice by the connect's own result, 12002 (or, unread, the netlog's times), not by its "60000 ms elapsed" line. reach: whether the server answers the launcher
    public static TheoryData<string, string, int, uint?, int, bool, string?> ConnectEnds => new()
    {
        { "timed out before 60 s", NoReply(3, Failed("12:00:48.000")), 0, 12002u, DirectMode.CouldNotConnect, true, "timeout" },
        { "timed out at 60 s without the elapsed line", NoReply(3, Failed("12:01:01.210")), 0, 12002u, DirectMode.CouldNotConnect, true, "timeout" },
        { "the reply cut on its way", CutNetlog(0), 0, 12002u, 0, true, "cut" },
        { "the game closed before the connect ended", NoReply(2, "12:00:40.000\tWM_CLOSE\n"), 0, null, 0, true, null },
        { "a crash before the connect ended", NoReply(1, ""), 0, null, unchecked((int)3221225477u), true, null },
        { "a refused sign-in", NoReply(0, Failed("12:00:01.450", 401)), 401, 0u, 0, true, null },
        { "timed out, the launcher's check failing too", NoReply(1, Failed("12:00:22.000")), 0, 12002u, DirectMode.CouldNotConnect, false, "timeout" },
        { "timed out at 60 s, no result read", NoReply(3, Failed("12:01:01.210")), 0, null, DirectMode.CouldNotConnect, false, "timeout" },
        { "no reply before 60 s, no result read", NoReply(3, Failed("12:00:48.000")), 0, null, DirectMode.CouldNotConnect, true, "online" },
        { "a server that is down: refused", NoReply(1, Failed("12:00:22.000")), 0, 12029u, DirectMode.CouldNotConnect, false, "offline" },
        { "a server that is down: 502", NoReply(3, Failed("12:00:51.000", 502)), 502, 0u, DirectMode.CouldNotConnect, false, null },
        { "a server that refuses the connection", NoReply(1, Failed("12:00:22.000")), 0, 12029u, DirectMode.CouldNotConnect, true, "online" },
    };

    [Theory]
    [MemberData(nameof(ConnectEnds))]
    public async Task OnlyAConnectThatTimedOutGetsTheTimeOutAdvice(string name, string netlog, int status, uint? error, int code, bool reach, string? direct)
    {
        var answers = true;
        using var pc = new Pc { Read = () => Task.FromResult(answers) };
        pc.Direct = () => pc.Logged(netlog, new GameConnectTests.Fake(error is null ? null : status, error ?? 0).Game(code: code));
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok, name);
        answers = reach;
        Assert.Equal((name, direct), (name, (await b.WhenGameExitsAsync())?.Direct));
    }

    [Fact]
    public void ATimeOutIsTheConnectsOwnResultAloneWhateverTheNetlogHolds()
    {
        var ran = TimeSpan.FromSeconds(48);
        var timedOut = new ConnectResult(0, 12002);
        foreach (var netlog in new (bool, int?)?[] { null, (false, null), (true, null), (true, 0) })
        {
            var verdict = DirectMode.Verdict(netlog, 0, ran, timedOut);
            Assert.Equal((false, false, true), (verdict.Connected, verdict.Cut, verdict.TimedOut));
        }
        // an answer in the netlog wins over the read; without a result (closed or crashed while it waited) there is no time-out
        Assert.False(DirectMode.Verdict((true, 200), 0, ran, timedOut).TimedOut);
        Assert.False(DirectMode.Verdict((true, 503), 0, ran, timedOut).TimedOut);
        Assert.False(DirectMode.Verdict((true, 403), 0, ran, timedOut).TimedOut);
        Assert.False(DirectMode.Verdict((true, null), 0, ran).TimedOut);
        Assert.False(DirectMode.Verdict((true, null), DirectMode.CouldNotConnect, ran).TimedOut);
        // the netlog's times count only for a result that was not read
        Assert.True(DirectMode.Verdict((true, 0), 0, ran, netlogTimedOut: true).TimedOut);
        Assert.False(DirectMode.Verdict((true, 0), 0, ran, new ConnectResult(0, 12029), netlogTimedOut: true).TimedOut);
        Assert.True(GameLog.ConnectTimedOut($"23:59:30.000\tV1 -> POST {ConnectUrl}\n00:00:30.009\tV1 <- 0: {ConnectUrl} | body: \n")); // over midnight
        Assert.False(GameLog.ConnectTimedOut(NoReply(3, Failed("12:00:31.000", 503) + Failed("12:01:01.210"))));
    }

    [Fact]
    public async Task ASlowButCompleteConnectStaysConnected()
    {
        using var pc = new Pc { Read = () => Task.FromResult(true) };
        pc.Direct = () => pc.Session(200, 0, SlowButComplete + Hunted);
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Null((await b.WhenGameExitsAsync())!.Direct);
        var run = pc.History.Load()[0];
        Assert.Equal(("true", "netlog status 200"), (run.Connected, run.ConnectEvidence));
    }

    // #1217: the game looks for the router in CGameStateNetworkStartup (up to ~30 s, the window not responding) and the player closes it there
    const string Searching = "12:00:02.000\tCGameStateInit::OnExit()\n12:00:02.000\tCGameStateNetworkStartup::OnEnter()\n12:00:02.010\tFindFirstFreePort port: 32303\n";
    const string Searched = Searching + "12:00:08.000\tUPNP_GetValidIGD\n12:00:08.010\tCGameStateNetworkStartup::OnExit()\n12:00:08.010\tCGameStateLoad::OnEnter() - substate 0\n";

    [Fact]
    public void ARunIsInNetworkStartupWhenItEnteredTheStateAndNeverLeftIt()
    {
        Assert.True(GameLog.InNetworkStartup(Netlog(200) + Searching)); // closed during the search: the search's own lines are not written yet
        Assert.True(GameLog.InNetworkStartup(Netlog(200) + Searching + "12:00:08.000\tUPNP_GetValidIGD\n12:00:08.100\tWM_CLOSE\n")); // closed while it waits for the punch-through server
        Assert.False(GameLog.InNetworkStartup(Netlog(200) + Searched));
        Assert.False(GameLog.InNetworkStartup(Netlog(200) + Searched + Hunted));
        Assert.False(GameLog.InNetworkStartup(Netlog(200))); // closed before the state
    }

    [Theory]
    [InlineData(Searching, 0, true, true)] // closed
    [InlineData(Searching, -805306369, true, true)] // Windows ended the game that did not respond (AppHang)
    [InlineData(Searching, 0, false, true)] // closed after the early window
    [InlineData(Searched, 0, true, false)] // left the state: the router search is not what it waited for
    [InlineData(Searching, 1, true, true)] // Task Manager's End task
    [InlineData(Searching, 16002, true, false)] // the game's own code names its cause
    [InlineData(Searching, -1073741819, true, false)] // a real crash (an access violation) keeps its crash advice
    [InlineData(Searching, -1073740791, false, false)] // a real crash after the early window
    public async Task AGameClosedInNetworkStartupNamesTheRouterSearch(string tail, int code, bool early, bool router)
    {
        using var pc = new Pc();
        pc.Direct = () => pc.Session(200, code, tail);
        var b = pc.Bridge(earlyWithin: early ? null : TimeSpan.Zero);
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = (await b.WhenGameExitsAsync())!;
        Assert.Equal((early, router), (exit.Early, exit.Router));
    }

    /// <summary>A hunt's heartbeats as the netlog has them: an answer's status, after a 0 the error the game logs (t: time-out, s: 12175, c: refused, n: name not found), F: the game gave up.</summary>
    static string Heartbeats(string beats) => string.Concat(beats.Split(' ').Select(b => b == "F" ? "12:14:00.000\tSTATUS_HEARTBEAT_FAILED\n"
        : $"12:13:00.000\tV1 -> POST https://{Host}/v1/json/client/heartbeat\n12:14:00.000\tV1 <- {b.TrimEnd('t', 's', 'c', 'n')}: https://{Host}/v1/json/client/heartbeat | body: \n" + b[^1] switch
        {
            't' => "12:14:00.000\tERROR_WINHTTP_TIMEOUT\n",
            's' => "12:14:00.000\tERROR_WINHTTP: 12175\n",
            'c' => "12:14:00.000\tERROR_WINHTTP_CANNOT_CONNECT\n",
            'n' => "12:14:00.000\tERROR_WINHTTP: 12007\n",
            _ => "",
        }));

    // #1662: a hunt that connected and then lost its heartbeats gets the network advice only for time-outs and broken secure connections
    [Theory]
    [InlineData("200 0t 0t 0t F", 0, "timeout")]
    [InlineData("200 0s 0s 0s F", 0, "timeout")]
    [InlineData("200 0t 0s 0t F 0t F", 0, "timeout")]
    [InlineData("200 0c 0c 0c F", 0, null)] // a router, Wi-Fi or wake-up drop
    [InlineData("200 0n 0n 0n F", 0, null)]
    [InlineData("200 0t 0t 0t F 0c", 0, null)]
    [InlineData("200 200", 0, null)] // a normal end
    [InlineData("200 0t 200 0t 200", 0, null)] // failures the game got over
    [InlineData("200 0t 0t 0t F 200", 0, null)] // it gave up, then got an answer and carried on
    [InlineData("200 502 502 502 F", 0, null)] // the server restarts
    [InlineData("200 502 502 0t F", 0, null)]
    [InlineData("200 0t 0t 0t F 503", 0, null)]
    [InlineData("200 403 403 403 F", 0, null)] // the server ends the session
    [InlineData("200 0t 0t 0t F", -1073741819, null)] // a crash has its own advice
    public async Task AHuntEndedByUnansweredHeartbeatsGetsTheNetworkAdvice(string beats, int code, string? direct)
    {
        using var pc = new Pc();
        pc.Direct = () => pc.Session(200, code, Heartbeats(beats));
        var b = pc.Bridge(earlyWithin: TimeSpan.Zero);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(direct, (await b.WhenGameExitsAsync())!.Direct);
        var run = pc.History.Load()[^1];
        Assert.Equal("true", run.Connected);
        Assert.Equal(direct is not null, run.ConnectEvidence!.Contains("STATUS_HEARTBEAT_FAILED"));
    }

    // a server that hangs ends every hunt with time-outs: no VPN advice while it does not answer the launcher either
    [Fact]
    public async Task AHeartbeatEndWithAServerThatDoesNotAnswerSaysSo()
    {
        var answers = true;
        using var pc = new Pc { Read = () => Task.FromResult(answers) };
        pc.Direct = () => pc.Session(200, 0, Heartbeats("200 0t 0t 0t F"));
        var b = pc.Bridge(earlyWithin: TimeSpan.Zero);
        Assert.True(b.StartGame("srv://x").Ok);
        answers = false;
        Assert.Equal("offline", (await b.WhenGameExitsAsync())!.Direct);
    }

    // the connect's answer line lost, the game's memory says it connected: the same advice
    [Fact]
    public async Task AHeartbeatEndAfterAConnectKnownFromTheMemoryGetsTheAdvice()
    {
        using var pc = new Pc();
        pc.Direct = () =>
        {
            pc.Session(null, 0, Heartbeats("0t 0t 0t F"));
            return new(new GameConnectTests.Fake(200).Game());
        };
        var b = pc.Bridge(earlyWithin: TimeSpan.Zero);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal("timeout", (await b.WhenGameExitsAsync())!.Direct);
        Assert.StartsWith("game memory status 200, then STATUS_HEARTBEAT_FAILED", pc.History.Load()[^1].ConnectEvidence);
    }

    [Fact]
    public async Task ARunOfAMinuteOrMoreIsNotARouterClose()
    {
        using var pc = new Pc();
        pc.Direct = () => pc.Session(200, 0, Searching);
        var b = pc.Bridge(earlyWithin: TimeSpan.Zero, routerWithin: TimeSpan.Zero); // any run lasts as long as the limit
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.False((await b.WhenGameExitsAsync())!.Router);
    }

    // #654: only a session that connected (a verdict of true) hands the old connection setup's removal its turn; an unknown one (no answer, the server's own 401) or a failed one never does
    [Theory]
    [InlineData(200, true)]
    [InlineData(null, false)]
    [InlineData(401, false)]
    [InlineData(0, false)]
    public async Task OnlyAConnectedSessionIsHandedToTheOldSetupsRemoval(int? status, bool due)
    {
        using var pc = new Pc();
        var asked = new List<string?>();
        pc.Direct = () => pc.Session(status);
        var b = pc.Bridge(legacyDue: (connection, _) => { asked.Add(connection); return true; });
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(due, (await b.WhenGameExitsAsync())!.LegacyCleanup);
        Assert.Equal(due ? 1 : 0, asked.Count);
    }

    [Fact]
    public async Task AConnectedSessionHasNoDialog()
    {
        using var pc = new Pc { Probe = _ => Task.FromResult(new Preflight(true, "HTTP 404")) };
        pc.Direct = () => pc.Session(200, 0, Hunted);
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Null((await b.WhenGameExitsAsync())!.Direct);
        Assert.Equal(["direct:" + Host], pc.Starts);
        var run = Assert.Single(pc.History.Load());
        Assert.Equal(("true", "netlog status 200", true, "reachable: HTTP 404"), (run.Connected, run.ConnectEvidence, run.QuitCleanly, run.Preflight));
        Assert.Null(run.Trigger);
    }

    // #1150: the game's connect result read from its memory (no netlog here): status 0 with the Windows error is logged at once, recorded with the PC's WinHTTP setup, and decides
    [Fact]
    public async Task TheGamesConnectErrorIsLoggedAndRecordedWithTheWinHttpSetup()
    {
        using var pc = new Pc();
        pc.Direct = () => new(new GameConnectTests.Fake(0, 12175).Game());
        var log = new LogLines();
        var b = pc.Bridge(log: log);
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.Equal(["direct:" + Host], pc.Starts);
        var runs = pc.History.Load();
        Assert.Equal(("false", "game memory status 0, Windows error 12175 (secure failure)"), (runs[0].Connected, runs[0].ConnectEvidence));
        Assert.Equal((0, "12175 secure failure", Pc.WinHttp), (runs[0].ConnectStatus, runs[0].ConnectError, runs[0].WinHttp));
        Assert.Equal(1, pc.WinHttpCalls);
        Assert.Contains("\"connect_error\": \"12175 secure failure\"", File.ReadAllText(Path.Combine(pc.Folder, "runs.json")));
        Assert.Contains("The game's connect: status 0, Windows error 12175 (secure failure)", log.Seen);
        Assert.Contains("The PC's WinHTTP setup: " + Pc.WinHttp, log.Seen);
    }

    [Fact]
    public async Task AGameThatReadsStatus200IsConnectedWithoutError()
    {
        using var pc = new Pc();
        pc.Direct = () => new(new GameConnectTests.Fake(200).Game());
        var log = new LogLines();
        var b = pc.Bridge(log: log);
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Null((await b.WhenGameExitsAsync())!.Direct);
        Assert.Equal(["direct:" + Host], pc.Starts);
        var run = Assert.Single(pc.History.Load());
        Assert.Equal(("true", "game memory status 200", 200, (string?)null, (string?)null), (run.Connected, run.ConnectEvidence, run.ConnectStatus, run.ConnectError, run.WinHttp));
        Assert.Equal(0, pc.WinHttpCalls);
        Assert.Contains("The game's connect: status 200", log.Seen);
    }

    // a chain that never becomes valid (a null pointer, memory that cannot be read, a reader that throws): nothing is recorded and the netlog decides as before, without an exception
    [Theory]
    [InlineData("null")]
    [InlineData("unreadable")]
    [InlineData("throws")]
    public async Task WithoutAReadTheNetlogDecides(string why)
    {
        using var pc = new Pc();
        var fake = new GameConnectTests.Fake(0, 12175);
        if (why == "null") fake.Values[GameConnectTests.Client + GameConnect.Known.Connection] = 0;
        if (why == "unreadable") fake.Values.Clear();
        if (why == "throws") fake.Throws = new InvalidOperationException("the process is gone");
        pc.Direct = () =>
        {
            pc.Session(0);
            return new(fake.Game());
        };
        var log = new LogLines();
        var b = pc.Bridge(log: log);
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.True(fake.Reads > 0);
        Assert.Equal(["direct:" + Host], pc.Starts);
        var run = pc.History.Load()[0];
        Assert.Equal(("false", "netlog status 0", (int?)null, (string?)null, Pc.WinHttp), (run.Connected, run.ConnectEvidence, run.ConnectStatus, run.ConnectError, run.WinHttp));
        Assert.Contains(log.Seen, l => l.StartsWith("The game's connect result was not read", StringComparison.Ordinal));
    }

    // the order of the evidence: the netlog's answer line first (200, the server's own answers, any other status), then a failed read (0 with an error), then the exit code 16002 within 5 minutes, then a read of 200, then a
    // request without answer and the rest; never against a game that did not start
    [Fact]
    public void TheNetlogsAnswerComesBeforeTheRead()
    {
        var twoHundred = new ConnectResult(200, 0);
        var failed = new ConnectResult(0, 12029);
        var five = TimeSpan.FromSeconds(5);
        Assert.Equal(new DirectVerdict(false, "netlog status 0"), DirectMode.Verdict((true, 0), 0, five, twoHundred));
        Assert.Equal(new DirectVerdict(true, "netlog status 200"), DirectMode.Verdict((true, 200), 0, five, failed));
        Assert.Equal(new DirectVerdict(null, "netlog status 401, the server's own answer"), DirectMode.Verdict((true, 401), 0, five, twoHundred));
        // only the request line: the read decides (the game's threads can lose the answer line)
        Assert.Equal(new DirectVerdict(true, "game memory status 200"), DirectMode.Verdict((true, null), 0, five, twoHundred));
        Assert.Equal(new DirectVerdict(false, "game memory status 0, Windows error 12029 (cannot connect)"), DirectMode.Verdict((true, null), 0, five, failed));
        Assert.Equal(new DirectVerdict(false, "game memory status 0, Windows error 12029 (cannot connect)"), DirectMode.Verdict(null, 0, TimeSpan.FromMinutes(30), failed));
        // the game's own could-not-connect exit, whatever the read says (something on the PC may answer the game in the server's place); a read of 200 decides without it
        Assert.Equal(new DirectVerdict(false, "exit code 16002 (game memory status 200)"), DirectMode.Verdict(null, DirectMode.CouldNotConnect, TimeSpan.FromSeconds(30), twoHundred));
        Assert.Equal(new DirectVerdict(true, "game memory status 200"), DirectMode.Verdict(null, 0, five, twoHundred));
        Assert.Equal(new DirectVerdict(true, "game memory status 200"), DirectMode.Verdict((true, null), 0, TimeSpan.FromMinutes(30), twoHundred)); // a long session whose answer line was lost
        // another read status leaves it to the rest
        Assert.Equal(new DirectVerdict(false, "netlog connect without answer"), DirectMode.Verdict((true, null), 0, TimeSpan.FromSeconds(40), new ConnectResult(403, 0)));
        Assert.Equal(new DirectVerdict(null, "none"), DirectMode.Verdict(null, 0, five, new ConnectResult(403, 0)));
        Assert.Equal(new DirectVerdict(null, "exit code 3221225781, the game did not start"), DirectMode.Verdict(null, LauncherBridge.DllNotFound, TimeSpan.FromSeconds(1), failed));
    }

    // a game whose connect something on the PC answered 200 in the server's place: the game exits 16002 after its 30 s, with the request and no answer in the netlog or no netlog; the read does not hide it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadOf200DoesNotHideTheCouldNotConnectExit(bool request)
    {
        using var pc = new Pc();
        pc.Direct = () =>
        {
            if (request) pc.Session(null);
            return new(new GameConnectTests.Fake(200).Game(code: DirectMode.CouldNotConnect));
        };
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.Equal(["direct:" + Host], pc.Starts);
        var run = pc.History.Load()[0];
        Assert.Equal(("false", "exit code 16002 (game memory status 200)", 200), (run.Connected, run.ConnectEvidence, run.ConnectStatus));
    }

    // a short session whose answer line the game lost, its read 200, ended without 16002: connected
    [Fact]
    public async Task ALostAnswerLineWithARead200IsConnected()
    {
        using var pc = new Pc();
        pc.Direct = () =>
        {
            pc.Session(null);
            return new(new GameConnectTests.Fake(200).Game());
        };
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.Equal(["direct:" + Host], pc.Starts);
        Assert.Equal(("true", "game memory status 200"), (pc.History.Load()[0].Connected, pc.History.Load()[0].ConnectEvidence));
    }

    // a start the watch never took is disposed by the next start: its read ends with it, though that game never says it exited
    [Fact]
    public async Task ADisposedStartsReadEnds()
    {
        using var pc = new Pc();
        var running = new GameConnectTests.Fake(16170, 0);
        var games = new Queue<GameProcess>([running.Game(() => false), new GameConnectTests.Fake(0, 12029).Game()]);
        pc.Direct = () => new(games.Dequeue());
        var log = new LogLines();
        var b = pc.Bridge(log: log);
        async Task Until(Func<bool> reached) { for (var i = 0; !reached() && i < 1000; i++) await Task.Delay(10); Assert.True(reached()); }
        Assert.True(b.StartGame("srv://x").Ok);
        await Until(() => running.Reads > 0); // the read runs beside the start: under load the next start could come first
        Assert.True(b.StartGame("srv://x").Ok);
        await Until(() => log.Seen.ToArray().Any(l => l.StartsWith("The game's connect result was not read", StringComparison.Ordinal))); // the first game's read says it ended: the second one has a result
        var reads = running.Reads;
        Assert.True(reads > 0);
        await Task.Delay(200);
        Assert.Equal(reads, running.Reads);
        await b.WhenGameExitsAsync();
    }

    [Theory]
    [InlineData(LauncherBridge.Blocked, "blocked")]
    [InlineData(LauncherBridge.DllNotFound, "runtime")]
    [InlineData(LauncherBridge.AccessDenied, "denied")]
    [InlineData(LauncherBridge.BadImage, "runtime")]
    [InlineData(LauncherBridge.EntryPointNotFound, "dll")]
    [InlineData(unchecked((int)3221226505u), "crash")]
    [InlineData(0, "closed")]
    public async Task AGameThatNeverReachedTheNetworkIsNoConnectionFailure(int code, string cause)
    {
        // no netlog of this start: the game never tried; its own cause dialog decides
        using var bare = new Pc { Read = () => Task.FromResult(true), Direct = () => new(Exited(code)) };
        var b = bare.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        var exit = await b.WhenGameExitsAsync();
        Assert.Equal((null, cause), (exit!.Direct, exit.Cause));
        Assert.Equal("unknown", bare.History.Load()[^1].Connected);
        Assert.Equal(["direct:" + Host], bare.Starts);
    }

    [Fact]
    public async Task AStartUpExitIsNoConnectionFailureEvenWithAConnectLine()
    {
        using var pc = new Pc();
        pc.Direct = () => pc.Session(0, LauncherBridge.Blocked);
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.Equal(["direct:" + Host], pc.Starts);
    }

    [Fact]
    public void AConnectAnswerCountsWithoutItsRequestLine()
    {
        // the game's threads interleave: the request line may be lost or mangled, its answer is there
        Assert.Equal((true, (int?)200), GameLog.Connect($"09:40:11.050\tV1 <- 200: {ConnectUrl} | body: {{\"account\": {{\"account_id\": 1\n"));
        Assert.Equal((true, (int?)0), GameLog.Connect($"08:15:02.220\tV1 <- 0: {ConnectUrl} | body: \n"));
        Assert.Equal((true, (int?)200), GameLog.Connect($"09:40:11.050\tV1 <- 200: {ConnectUrl} | body: {{}}\n09:40:11.051\tV1 -> POST {ConnectUrl}\n")); // logged after its answer
    }

    [Fact]
    public void ALongSessionWhoseAnswerLineWasLostIsNotAFailure()
    {
        Assert.Null(DirectMode.Verdict((true, null), 0, TimeSpan.FromMinutes(6)).Connected);
        Assert.False(DirectMode.Verdict((true, null), 0, TimeSpan.FromMinutes(4)).Connected);
    }

    [Theory]
    [InlineData(401, null)] // the server's own answer: an expired, unknown or banned token
    [InlineData(500, null)] // the server is down or deploying
    [InlineData(503, null)]
    [InlineData(403, false)]
    [InlineData(0, false)] // no reply
    [InlineData(600, false)] // past the server errors
    [InlineData(1332820337, false)] // not an HTTP status: what a failed connect may log
    public async Task TheServersOwnAnswersAreNoConnectionFailure(int status, bool? connected)
    {
        Assert.Equal(connected, DirectMode.Verdict((true, status), 0, TimeSpan.FromSeconds(3)).Connected);
        using var pc = new Pc();
        pc.Direct = () => pc.Session(status);
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync();
        Assert.Equal(["direct:" + Host], pc.Starts);
    }

    [Fact]
    public async Task TheStartDoesNotWaitForThePreflight()
    {
        using var pc = new Pc { PreflightWithin = TimeSpan.FromSeconds(30) };
        pc.Probe = _ => new TaskCompletionSource<Preflight>().Task; // never answers
        var b = pc.Bridge();
        Assert.True((await Task.Run(() => b.StartGame("srv://x")).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Ok);
        Assert.Equal(["direct:" + Host], pc.Starts);
        await b.WhenGameExitsAsync();
        Assert.Null(pc.History.Load()[^1].Preflight); // not there in time: not recorded
    }

    [Fact]
    public async Task AnUnreachableDirectHostStaysDirectAndTheReportRecordsWhy()
    {
        static Task<Preflight> Unreachable(string _) => throw new HttpRequestException(HttpRequestError.NameResolutionError, null, new System.Net.Sockets.SocketException(11001));
        const string Recorded = "unreachable: HttpRequestException(NameResolutionError)/SocketException 11001";
        using var pc = new Pc { Probe = Unreachable };
        var b = pc.Bridge();
        Assert.True(b.StartGame("srv://x").Ok);
        Assert.Equal(["direct:" + Host], pc.Starts); // the game may get through where the launcher did not
        await b.WhenGameExitsAsync();
        Assert.Equal(("direct", Recorded), (pc.History.Load()[^1].Connection, pc.History.Load()[^1].Preflight));

        // a TLS failure names its Windows error, never a message
        Assert.Equal("HttpRequestException(SecureConnectionError)/AuthenticationException/Win32Exception 2148074277", DirectMode.Failure(new HttpRequestException(HttpRequestError.SecureConnectionError, "at a host",
            new System.Security.Authentication.AuthenticationException("at a host", new System.ComponentModel.Win32Exception(unchecked((int)2148074277u))))));
    }

    [Fact]
    public async Task ASlowPreflightRunsBesideTheSwitchReadAndEndsAtItsTimeOut()
    {
        var probed = new TaskCompletionSource();
        var beside = false;
        using var pc = new Pc { PreflightWithin = TimeSpan.Zero }; // over at once: the start takes the pre-flight's result only when it is there as the read ends, and a time-out in the read's time needs a thread a loaded PC may give too late
        pc.Probe = _ => { probed.TrySetResult(); return new TaskCompletionSource<Preflight>().Task; }; // never answers
        pc.Read = async () => { beside = await Task.WhenAny(probed.Task, Task.Delay(TimeSpan.FromSeconds(5))) == probed.Task; return true; };
        var b = pc.Bridge();
        Assert.True((await Task.Run(() => b.StartGame("srv://x")).WaitAsync(TimeSpan.FromSeconds(10))).Ok);
        Assert.True(beside);
        Assert.Equal(["direct:" + Host], pc.Starts); // no answer in time: unreachable, the start stays direct
        await b.WhenGameExitsAsync();
        Assert.Equal("unreachable: TimeoutException", pc.History.Load()[^1].Preflight);
    }

    [Theory]
    [InlineData("Play.example.test")]
    [InlineData("dev.example.test")]
    [InlineData("play.example.test/path")]
    public void AMalformedAnnouncedNameIsNotAnnounced(string name)
    {
        using var pc = new Pc();
        pc.Prefs.DirectHost = name;
        var mode = pc.Mode();
        Assert.Null(mode.Announced);
        Assert.Equal(("the announced name is not a plain host name", "Launch.NoDirect"), mode.Refusal(pc.Exe));
        Assert.Equal("Launch.NoDirect", pc.Bridge().StartGame("srv://x").Error);
        Assert.Empty(pc.Starts);
        Assert.Equal(name, mode.Describe(pc.Exe).Host); // the report still names what the server sent
    }

    [Fact]
    public async Task TheServerAnnouncesTheNameAnAnswerWithoutItTurnsItOffAndNoAnswerKeepsTheSavedOne()
    {
        using var pc = new Pc();
        var mode = pc.Mode();
        pc.Prefs.DirectHost = null;
        Assert.Equal<long?>(7, await InstallChecks.FetchBuild(Reply(HttpStatusCode.OK, "{\"build\": 7, \"direct_host\": \"" + Host + "\"}"), direct: mode));
        Assert.Equal(Host, mode.Announced);
        Assert.Null(mode.Refusal(pc.Exe));
        // the server does not answer, or answers nothing readable: the saved name is used
        foreach (var (code, body) in new[] { (HttpStatusCode.InternalServerError, "{}"), (HttpStatusCode.OK, "not json"), (HttpStatusCode.OK, "[1]") })
        {
            // the start's fresh read says the server did not answer (the exit dialog then says it cannot be reached)
            Assert.False(await InstallChecks.ReadSwitchAsync(Reply(code, body), null, mode));
            Assert.Equal(Host, pc.Prefs.DirectHost);
        }
        Assert.True(await InstallChecks.ReadSwitchAsync(Reply(HttpStatusCode.OK, "{\"build\": 7, \"direct_host\": \"" + Host + "\"}"), null, mode));
        // a reply without the field: off
        Assert.Equal<long?>(7, await InstallChecks.FetchBuild(Reply(HttpStatusCode.OK, "{\"build\": 7}"), direct: mode));
        Assert.Null(pc.Prefs.DirectHost);
        Assert.Equal(("the server does not announce it", "Launch.NoDirect"), mode.Refusal(pc.Exe));
    }

    [Fact]
    public async Task TheServerTurnsTheDecompressionPatchOffWithFalseOnlyAndNoAnswerKeepsTheSavedSwitch()
    {
        using var pc = new Pc();
        var mode = pc.Mode();
        Assert.True(pc.Prefs.Compression);
        Assert.True(await InstallChecks.ReadSwitchAsync(Reply(HttpStatusCode.OK, "{\"build\": 7, \"direct_host\": \"" + Host + "\", \"compression\": false}"), null, mode));
        Assert.False(pc.Prefs.Compression);
        Assert.Equal(Host, mode.Announced);
        Assert.False(await InstallChecks.ReadSwitchAsync(Reply(HttpStatusCode.InternalServerError, "{}"), null, mode));
        Assert.False(pc.Prefs.Compression);
        foreach (var on in new[] { "{\"build\": 7}", "{\"build\": 7, \"compression\": true}", "{\"build\": 7, \"compression\": \"false\"}", "{\"build\": 7, \"compression\": 0}" })
        {
            Assert.True(await InstallChecks.ReadSwitchAsync(Reply(HttpStatusCode.OK, "{\"build\": 7, \"compression\": false}"), null, mode));
            Assert.True(await InstallChecks.ReadSwitchAsync(Reply(HttpStatusCode.OK, on), null, mode));
            Assert.True(pc.Prefs.Compression);
        }
    }

    [Fact]
    public void TheReportSaysTheModeTheAnnouncedNameAndTheExeHash()
    {
        using var pc = new Pc();
        var mode = pc.Mode();
        var report = new Diagnostics(() => new(pc.Folder, pc.Exe), [], "1.0.0", () => [], Path.Combine(pc.Folder, "out"), () => [], () => [], () => [], _ => [], dumps: _ => [], popups: _ => [],
            connection: () => mode.Describe(pc.Exe)).Build("manual");
        using var z = ZipFile.OpenRead(report.Path);
        string Entry(string name) { using var r = new StreamReader(z.GetEntry(name)!.Open()); return r.ReadToEnd(); }
        Assert.Contains($"Connection of the next start: direct (the server announces it), announced host: {Host}", Entry("system.txt"));
        var json = Entry("report.json");
        Assert.Contains("\"connection\": \"direct\"", json);
        Assert.Contains($"\"direct_host\": \"{Host}\"", json);
        Assert.Contains($"\"exe_sha256\": \"{KnownExe.Sha256}\"", json);
    }

    // #1637: the report says whether the Vulkan renderer is on, native or off by fallback, with the reason and the device
    [Fact]
    public void TheReportSaysTheVulkanRendererAndItsDevice()
    {
        using var pc = new Pc();
        var dxvk = DxvkTests.Make(pc.Prefs, pc.Folder);
        dxvk.Prepare(pc.Folder);
        var report = new Diagnostics(() => new(pc.Folder, pc.Exe), [], "1.0.0", () => [], Path.Combine(pc.Folder, "out"), () => [], () => [], () => [], _ => [], dumps: _ => [], popups: _ => [],
            renderer: dxvk.Describe).Build("manual");
        using var z = ZipFile.OpenRead(report.Path);
        string Entry(string name) { using var r = new StreamReader(z.GetEntry(name)!.Open()); return r.ReadToEnd(); }
        Assert.Contains("Vulkan renderer (DXVK): on, DXVK 3.2.1, Test GPU, Vulkan 1.4.289", Entry("system.txt"));
        Assert.Contains("\"renderer\": \"on, DXVK 3.2.1, Test GPU, Vulkan 1.4.289\"", Entry("report.json"));
    }

    // #1663: DXVK's log files go into the report (they say why a game died in DXVK), its shader cache does not, and the Windows user name is gone from them
    [Fact]
    public void TheReportHoldsDxvksLogsButNotItsShaderCache()
    {
        using var pc = new Pc();
        var logs = Path.Combine(pc.Folder, "dxvk");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "game_d3d9.log"), "info:  Game: game.exe\r\nerr:   cannot open C:\\Users\\Someone\\AppData\\Roaming\\x\r\n");
        File.WriteAllText(Path.Combine(logs, "game_d3d9.dxvk-cache"), "SHADERCACHE");
        File.WriteAllText(Path.Combine(logs, "game_d3d9.dxvk-cache.tmp"), "SHADERCACHE");
        var report = new Diagnostics(() => new(pc.Folder, pc.Exe), [], "1.0.0", () => [], Path.Combine(pc.Folder, "out"), () => [], () => [], () => [], _ => [], dumps: _ => [], popups: _ => [], dxvkLogs: logs).Build("manual");
        using var z = ZipFile.OpenRead(report.Path);
        Assert.Equal(["dxvk/game_d3d9.log"], z.Entries.Select(e => e.FullName).Where(n => n.StartsWith("dxvk/")));
        using var r = new StreamReader(z.GetEntry("dxvk/game_d3d9.log")!.Open());
        var text = r.ReadToEnd();
        Assert.Contains("cannot open C:\\Users\\<user>\\AppData", text);
        Assert.DoesNotContain("Someone", text);
        Assert.DoesNotContain(report.Missing, m => m.StartsWith("dxvk"));
    }

    static Func<string, Task<Preflight>> Probes(params Task<Preflight>[] answers)
    {
        var next = 0;
        return _ => answers[Math.Min(next++, answers.Length - 1)];
    }

    static readonly Task<Preflight> Never = new TaskCompletionSource<Preflight>().Task;
    static readonly Task<Preflight> Reached = Task.FromResult(new Preflight(true, "HTTP 200"));

    /// <summary>A game that exited 0 after 8 s: its netlog has only the first line and the WinHTTP connection to the server, no connect request (the shape of a real report).</summary>
    const string NoConnectLine = "08:15:02.100\tLog initialized at local time: TZ(Romance Standard Time) 09:15:02.100 + Bias(-60)min = UTC\n08:15:02.900\tWINHTTP - Connected to server successfully\n";

    [Fact]
    public void AnExitZeroSessionWithNoConnectRequestIsNoFailure()
    {
        var netlog = GameLog.Connect(NoConnectLine);
        Assert.Equal((false, (int?)null), netlog);
        Assert.Equal(new(null, "none"), DirectMode.Verdict(netlog, 0, TimeSpan.FromSeconds(8)));
        // even a connect request that is there is no failure in a session shorter than the game's connect wait: the player may have closed it
        Assert.Equal(new(null, "netlog connect without answer, under 30 seconds"), DirectMode.Verdict((true, null), 0, TimeSpan.FromSeconds(8)));
        // it outlived the wait without an answer: failed
        Assert.Equal(new(false, "netlog connect without answer"), DirectMode.Verdict((true, null), 0, TimeSpan.FromSeconds(31)));
    }

    [Fact]
    public void ANetlogTwoStartsWroteIsReadFromTheLastSessionsFirstLine()
    {
        using var dir = new TempDir("netlog-");
        var start = new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);
        // the earlier start's connect request and answer are in the file before the last start's first line
        var path = Path.Combine(dir.Path, "100_20260304_1200.netlog");
        File.WriteAllText(path, Netlog(200) + NoConnectLine);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 3, 4, 12, 0, 20, DateTimeKind.Utc));
        Assert.Equal((false, (int?)null), GameLog.Connect(dir.Path, start));
        File.WriteAllText(path, NoConnectLine + Netlog(0));
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 3, 4, 12, 0, 20, DateTimeKind.Utc));
        Assert.Equal((true, (int?)0), GameLog.Connect(dir.Path, start));
    }

    static HttpClient Reply(HttpStatusCode code, string body) => new(new Stub(code, body)) { BaseAddress = new("https://server.example.test") };

    sealed class Stub(HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
    }
}
