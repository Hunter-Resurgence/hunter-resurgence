using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

public class ProblemReportTests
{
    // fictional: header, payload and signature of a made-up token
    const string Jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ0ZXN0LWFjY291bnQifQ.c2lnbmF0dXJlLW9ubHktYS10ZXN0";
    static readonly Regex JwtShape = new(@"eyJ[\w-]+\.[\w-]+\.[\w-]*");

    sealed record Game(string Folder, string Exe)
    {
        public GameInstall Install => new(Folder, Exe);
    }

    static Game NewGame(TempDir temp)
    {
        var folder = Path.Combine(temp.Path, "game");
        Files.Touch(Path.Combine(folder, "client.exe"));
        return new(folder, Path.Combine(folder, "client.exe"));
    }

    static Diagnostics Make(TempDir temp, GameInstall? install, string[]? settings = null, Func<IEnumerable<string>>? processes = null, Func<IReadOnlyList<GameRun>>? runs = null, string? outFolder = null, Func<string, IEnumerable<string>>? dumps = null,
        string? launcherLog = null, Func<IReadOnlyList<string>, IEnumerable<string>>? events = null, Func<IReadOnlyList<string>, IEnumerable<Diagnostics.WinEvent>>? faults = null, Func<Prefs?>? launcherSettings = null) =>
        new(() => install, settings ?? [], "1.2.3", runs ?? (() => []), outFolder ?? Path.Combine(temp.Path, "out"), processes ?? (() => ["explorer"]), () => ["Test Antivirus"], () => ["Graphics: Test GPU"],
            events ?? (names => names.Select(n => $"event 1000 {n} crashed")), dumps: dumps, launcherLog: launcherLog, faults: faults ?? (_ => []), launcherSettings: launcherSettings);

    static Dictionary<string, string> Read(string zip)
    {
        using var z = ZipFile.OpenRead(zip);
        return z.Entries.ToDictionary(e => e.FullName, e => { using var r = new StreamReader(e.Open(), System.Text.Encoding.Latin1); return r.ReadToEnd(); });
    }

    [Theory]
    [InlineData(@"open C:\Users\Jane Doe\AppData\Local\x.log failed", @"open C:\Users\<user>\AppData\Local\x.log failed")]
    [InlineData(@"\\pc\share\Users\jane\Desktop", @"\\pc\share\Users\<user>\Desktop")]
    [InlineData("cwd C:\\Users\\Bob, size 3 (ok)", "cwd C:\\Users\\<user>, size 3 (ok)")]
    [InlineData("D:/Users/jane/x", "D:/Users/<user>/x")]
    public void TheProfileFolderNameIsReplacedAndTheRestOfTheLineStays(string line, string expected) => Assert.Equal(expected, Diagnostics.Scrub(line));

    [Theory]
    [InlineData("Jane Doe", @"C:\Users\Jane Doe", "\"C:\\Users\\Jane Doe\", by Jane Doe <jane doe@x>", "\"C:\\Users\\<user>\", by <user> <<user>@x>")]
    [InlineData("José", @"D:\Profiles\José", "José at D:\\Profiles\\José\\x, Joséphine", "<user> at D:\\Profiles\\<user>\\x, Joséphine")]
    [InlineData("José", @"D:\Profiles\José", "Jos\u00c3\u00a9 started", "<user> started")]
    [InlineData("user", @"C:\Users\user", "C:\\Users\\user\\a user", "C:\\Users\\<user>\\a <user>")]
    public void TheOwnNameAndProfilePathAreReplaced(string name, string profile, string line, string expected) => Assert.Equal(expected, Diagnostics.Scrub(line, Diagnostics.OwnNames(name, profile)));

    [Fact]
    public void TheEventQueryIsValidForWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        _ = Diagnostics.ReadEvents(["no-such-game.exe", "resurgence-launcher.exe"]).ToList(); // must not throw "The specified query is invalid"
        _ = Diagnostics.ReadPopups("no-such-game.exe").ToList();
    }

    // #1443: a hang Windows notes itself (Application Hang, 1002) is in events.txt. The event is written to this PC's Application log, naming an exe that does not exist
    // CI only: the entry stays in the Windows log of the PC that runs this, among the real hangs somebody may look for
    public static bool OnCi => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    [Fact(SkipUnless = nameof(OnCi), Skip = "writes to the Windows event log, so only on the CI runner")]
    public void WindowsApplicationHangEventIsRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        var exe = $"hr-test-{Guid.NewGuid().ToString("N")[..8]}.exe"; // short: the scrub removes long hex runs
        var log = RegisterEventSource(null, "Application Hang");
        Assert.NotEqual(0, log);
        try { Assert.True(ReportEvent(log, 1 /* error */, 0, 1002, 0, 2, 0, [exe, "1.0.0.0"], 0)); }
        finally { DeregisterEventSource(log); }
        var read = new List<string>();
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); read.Count == 0 && waited.Elapsed < TimeSpan.FromSeconds(30); Thread.Sleep(100))
            read = Diagnostics.ReadEvents([exe]).ToList();
        Assert.Contains(exe, Assert.Single(read));
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterEventSourceW")] static extern nint RegisterEventSource(string? server, string source);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ReportEventW")] static extern bool ReportEvent(nint log, ushort type, ushort category, uint id, nint user, ushort strings, uint dataSize, string[] texts, nint data);
    [DllImport("advapi32.dll")] static extern bool DeregisterEventSource(nint log);

    /// <summary>A clean install of one DLL, steam_api.dll of "steam", as the table of a clean install lists it.</summary>
    static readonly Dictionary<string, (long, string)> CleanTable = new() { ["steam_api.dll"] = (5, Convert.ToHexString(SHA256.HashData("steam"u8))) };

    static Diagnostics Direct(TempDir temp, GameInstall install, Func<IReadOnlyList<GameRun>>? runs = null, Func<string, IEnumerable<string>>? popups = null, Func<IReadOnlyList<InstallCheck>>? checks = null,
        Func<IReadOnlyList<string>, IEnumerable<string>>? events = null, Func<MovedFiles?>? movedFiles = null, Func<string?>? webView2 = null, Func<Prefs?>? launcherSettings = null) =>
        new(() => install, [], "1.2.3", runs ?? (() => []), Path.Combine(temp.Path, "out"), () => [], () => [], () => [], events ?? (_ => []), installChecks: checks, popups: popups, cleanDlls: CleanTable, movedFiles: movedFiles, webView2: webView2, launcherSettings: launcherSettings);

    // #1683: support sees the launcher's own settings: the allowlisted fields in a fixed order, no other field, the user name scrubbed
    [Fact]
    public void TheReportHasTheAllowlistedLauncherSettingsInAFixedOrder()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var prefs = new Prefs
        {
            Language = "fr", GameFolder = @"C:\Users\someone\Games\hunter", StartWithSteam = false, MinimizeWhileRunning = false, Dxvk = true, DxvkFallback = "exit 5", CardLost = "froze", DxvkWritten = new() { Folder = "dxvk-folder-marker" },
            ModsIgnored = "d3d9.dll:1", ModsAnswer = "started anyway\r\n  disable_gpu: false\nfake: line", DirectHost = "direct-host-marker", Compression = false, GameSettingsSaved = true, GameLanguage = "de", HostLanguage = "pt-BR", LastStart = new(3, 2, 14),
            DisplayMode = DisplayMode.Fullscreen, SteamOptionSet = "/steam", SteamOptionBefore = "before-marker", SteamOptionFile = "file-marker", SteamOptionAsked = new(2026, 12, 3, 20, 0, 0, TimeSpan.Zero), SteamOptionNever = true,
            ReportConsent = "ask", Window = new(11111, 22222, 33333, 44444, true), DisableGpu = true, OldSetupCleanup = new(true, ["old-setup-marker"]), SkipPatches = ["log_lock", "goose call"],
        };
        var system = Read(Direct(temp, g.Install, launcherSettings: () => prefs).Build("manual").Path)["system.txt"].Replace("\r", "").Split('\n');
        var block = system.SkipWhile(l => l != "Launcher settings:").Skip(1).TakeWhile(l => l.StartsWith("  ")).ToList();
        Assert.Equal([
            "  language: fr", "  game_language: de", "  host_language: pt-BR", "  start_with_steam: false", "  minimize_while_running: false", "  dxvk_opt_in: true", "  dxvk_fallback: exit 5", "  dxvk_written: set", "  card_lost: froze",
            "  display_mode: fullscreen", "  disable_gpu: true", "  compression: false", "  skip_patches: log_lock, goose call", "  game_settings_saved: true", "  report_consent: ask", "  report_text: 0", "  report_without_dump: false", "  mods_answer: started anyway   disable_gpu: false fake: line", "  mods_ignored: d3d9.dll:1",
            "  steam_option_set: /steam", "  steam_option_never: true", "  steam_option_asked: 2026-12-03", @"  game_folder: C:\Users\<user>\Games\hunter", "  last_start: reserve 3, start 2, hour 14"], block);
        var all = string.Join('\n', system);
        foreach (var left in new[] { "direct-host-marker", "before-marker", "file-marker", "old-setup-marker", "dxvk-folder-marker", "11111", "44444" }) Assert.DoesNotContain(left, all);
    }

    /// <summary>A report of <paramref name="runs"/> with the launcher's log, and next to it what the hang record left.</summary>
    static (ProblemReport Report, string Folder) HungReport(TempDir temp, byte[] dump, IReadOnlyList<GameRun> runs, string trigger = "manual", int pid = 4242, Func<Prefs?>? settings = null)
    {
        var folder = Path.Combine(temp.Path, "data");
        var log = Path.Combine(folder, "launcher.log");
        Files.Write(log, "a line");
        File.WriteAllBytes(HangWatch.DumpPath(folder, pid), dump);
        return (Make(temp, NewGame(temp).Install, runs: () => runs, launcherLog: log, launcherSettings: settings).Build(trigger), folder);
    }

    static GameRun Run(TimeSpan started, TimeSpan ran, int? pid) => new(DateTimeOffset.Now - started, ran, -805306369, true, Pid: pid);

    // #1836: the dump goes into the report of the run it is of, and into no other
    [Theory]
    [InlineData(60, 50, 4242, "manual", true)]  // the last run's own process
    [InlineData(60, 50, null, "manual", true)]  // a run that kept no process id
    [InlineData(60, 50, 4242, "exitcode", false)] // an automatic report never takes it
    [InlineData(60, 50, 4242, "nowindow", false)]
    [InlineData(60, 50, 4242, "short", false)]
    [InlineData(7200, 100, 7, "manual", true)]  // written after the last recorded run ended: a game that still hangs
    [InlineData(60, 90, 7, "manual", false)]    // another process than the last run's, and not after it
    [InlineData(-60, 1, 4242, "manual", false)] // written before the last run started: an earlier game's
    [InlineData(60, 50, 4242, "patch", false)]  // a start that never ran
    public void TheHangDumpIsInTheReportOfItsRunOnly(int startedAgo, int ran, int? pid, string trigger, bool included)
    {
        using var temp = new TempDir("resurgence-test-");
        var (report, _) = HungReport(temp, "MDMP-hang"u8.ToArray(), [Run(TimeSpan.FromSeconds(startedAgo), TimeSpan.FromSeconds(ran), pid)], trigger);
        Assert.Equal(included, report.Files.Contains("game/hang.dmp"));
        if (included) Assert.Equal("MDMP-hang", Read(report.Path)["game/hang.dmp"]);
        Assert.DoesNotContain(report.Missing, m => m.Contains("hang", StringComparison.Ordinal));
    }

    // the window menu's "Report a problem" shows nothing before it sends: with the dump it asks, and the dump goes only with a Yes
    [Theory]
    [InlineData(MessageBoxResult.Yes, true)]
    [InlineData(MessageBoxResult.No, false)]
    [InlineData(MessageBoxResult.Cancel, null)]
    public async Task TheWindowMenuAsksBeforeItSendsAHangDump(MessageBoxResult answer, bool? withDump)
    {
        using var temp = new TempDir("resurgence-test-");
        var (built, _) = HungReport(temp, "MDMP-hang"u8.ToArray(), [Run(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(50), 4242)]);
        var asked = 0;
        ProblemReport? sent = null;
        var result = await MainWindow.ReportFromMenu(() => Task.FromResult(built), r => { sent = r; return Task.FromResult(new ReportSent("p1-0a1b2c3d", null)); }, () => { asked++; return answer; });
        Assert.Equal(1, asked);
        Assert.Equal(withDump is null, result is null);
        Assert.Equal(withDump is not null, File.Exists(built.Path)); // Cancel leaves no packed report behind
        Assert.Equal(withDump, sent?.Files.Contains("game/hang.dmp"));
        if (sent is null) return;
        Assert.Equal(withDump, Read(sent.Path).ContainsKey("game/hang.dmp"));
        Assert.Contains("launcher.log", Read(sent.Path).Keys);
        Assert.Equal(withDump, Read(sent.Path)["report.json"].Contains("game/hang.dmp"));
    }

    [Fact]
    public async Task TheWindowMenuSendsAReportWithoutAHangDumpAtOnce()
    {
        var report = new ProblemReport("none.zip", ["launcher.log"], [], 1, "manual");
        var result = await MainWindow.ReportFromMenu(() => Task.FromResult(report), _ => Task.FromResult(new ReportSent("p1-0a1b2c3d", null)), () => throw new InvalidOperationException("asked"));
        Assert.NotNull(result);
    }

    // an automatic report takes the dump only of a player who allowed it knowing that; one sent by hand always does
    [Theory]
    [InlineData("auto", 0, false, "exitcode", false)] // allowed under the old text, not told yet
    [InlineData("auto", 1, false, "exitcode", true)]
    [InlineData("auto", 1, false, "nowindow", true)]
    [InlineData("auto", 1, true, "exitcode", false)]  // kept automatic reports without it
    [InlineData("ask", 1, false, "exitcode", false)]
    [InlineData("auto", 1, false, "patch", false)]
    [InlineData("auto", 0, false, "manual", true)]
    [InlineData("auto", 1, true, "manual", true)]
    public void AnAutomaticReportTakesTheHangDumpOnlyAfterTheNotice(string consent, int text, bool without, string trigger, bool included)
    {
        using var temp = new TempDir("resurgence-test-");
        var prefs = new Prefs { ReportConsent = consent, ReportText = text, ReportWithoutDump = without };
        var (report, _) = HungReport(temp, "MDMP-hang"u8.ToArray(), [Run(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(50), 4242)], trigger, settings: () => prefs);
        Assert.Equal(included, report.Files.Contains("game/hang.dmp"));
    }

    [Fact]
    public void TheNoticeIsDueOnlyForAutomaticReportsOfTheOldTextAndItsAnswerIsKept()
    {
        using var temp = new TempDir("resurgence-test-");
        var prefs = new Prefs { ReportConsent = "auto" };
        var saved = 0;
        var reporter = new ProblemReporter(Make(temp, null), prefs, () => saved++);
        Assert.True(reporter.NoticeDue);
        reporter.AnswerNotice("auto", false);
        Assert.Equal((false, "auto", true, 1), (reporter.NoticeDue, prefs.ReportConsent, prefs.ReportWithoutDump, saved));
        prefs.ReportText = 0;
        reporter.AnswerNotice("ask", false);
        Assert.Equal((false, "ask", true), (reporter.NoticeDue, prefs.ReportConsent, prefs.ReportWithoutDump));
        reporter.Consent = "auto"; // the box of "Report a problem" later: still without the dump
        Assert.Equal((false, true), (reporter.NoticeDue, prefs.ReportWithoutDump));

        // the page reaches this through the bridge
        prefs.ReportText = 0;
        var rest = new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance);
        var bridge = new LauncherBridge(() => null, rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null, reports: reporter);
        Assert.True(bridge.ReportNoticeDue);
        bridge.AnswerReportNotice("auto", true);
        Assert.Equal((false, "auto", false), (bridge.ReportNoticeDue, prefs.ReportConsent, prefs.ReportWithoutDump));
        Assert.False(new ProblemReporter(Make(temp, null), new Prefs(), () => { }).NoticeDue); // never asked: the choice comes instead
    }

    [Fact]
    public void AHangEventIsNeverAHelperExit()
    {
        // the values of a helper exit at the places Windows Error Reporting has them
        var values = new string?[] { null, null, "APPCRASH", null, null, null, null, null, "client.exe", null, CleanDlls.ExeStamp.ToString("x8"), "c0000005", "00005c5a" };
        Assert.True(Diagnostics.HelperExit(new(null, 1001, "Windows Error Reporting", "", values), ["client.exe"]));
        Assert.False(Diagnostics.HelperExit(new(null, 1002, "Application Hang", "", values), ["client.exe"]));
    }

    [Fact]
    public void AHangDumpOverTheLimitIsLeftOutAndListedAsMissing()
    {
        using var temp = new TempDir("resurgence-test-");
        var dump = RandomNumberGenerator.GetBytes((int)Diagnostics.Limit + 1);
        var (report, _) = HungReport(temp, dump, [Run(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(50), 4242)]);
        Assert.DoesNotContain("game/hang.dmp", report.Files);
        Assert.Contains("game/hang.dmp (the report would be over the size limit)", report.Missing);
        Assert.True(report.Bytes <= Diagnostics.Limit);
        Assert.Contains("launcher.log", report.Files); // the rest is there
    }

    [Fact]
    public void TheLauncherSettingsBlockSaysWhenThereIsNoFileOrItCannotBeRead()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Assert.DoesNotContain("Launcher settings", Read(Direct(temp, g.Install).Build("manual").Path)["system.txt"]);
        Assert.Single(Read(Direct(temp, g.Install, launcherSettings: () => null).Build("manual").Path)["system.txt"].Split('\n'), l => l.TrimEnd('\r') == "Launcher settings: none saved");
        var broken = Direct(temp, g.Install, launcherSettings: () => throw new IOException()).Build("manual");
        Assert.Single(Read(broken.Path)["system.txt"].Split('\n'), l => l.TrimEnd('\r') == "Launcher settings: unknown");
        Assert.Contains("launcher settings", Read(broken.Path)["report.json"]);
    }

    // #1256: support sees which WebView2 Runtime the launcher runs on
    [Fact]
    public void TheReportHasOneLineForTheWebView2RuntimeVersion()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Assert.DoesNotContain("WebView2", Read(Direct(temp, g.Install).Build("manual").Path)["system.txt"]);
        Assert.Single(Read(Direct(temp, g.Install, webView2: () => "143.0.3650.96").Build("manual").Path)["system.txt"].Split('\n'), l => l.TrimEnd('\r') == "WebView2: 143.0.3650.96");
        // no Runtime: the call throws; the report says unknown and lists it as missing
        var none = Direct(temp, g.Install, webView2: () => throw new InvalidOperationException()).Build("manual");
        Assert.Single(Read(none.Path)["system.txt"].Split('\n'), l => l.TrimEnd('\r') == "WebView2: unknown");
        Assert.Contains("WebView2 version", Read(none.Path)["report.json"]);
    }

    // #1253: support sees when the launcher moved files out of the game folder and they are not back
    [Fact]
    public void TheReportHasOneLineForFilesMovedOutOfTheGameFolder()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var root = Path.Combine(temp.Path, "moved-files");
        Files.Write(Path.Combine(g.Folder, "d3d9.dll"), "old copy");
        Files.Write(Path.Combine(g.Folder, "thpatch.asi"), "mod");
        Assert.DoesNotContain("Files moved out", Read(Direct(temp, g.Install, movedFiles: () => GameFolderMods.Newest(root, g.Folder)).Build("manual").Path)["system.txt"]);

        Assert.True(GameFolderMods.Move(g.Folder, root, new DateTimeOffset(2026, 12, 1, 18, 4, 0, TimeSpan.Zero), null, CleanTable).Ok);
        var system = Read(Direct(temp, g.Install, movedFiles: () => GameFolderMods.Newest(root, g.Folder)).Build("manual").Path)["system.txt"];
        Assert.Single(system.Split('\n'), l => l.StartsWith("Files moved out of the game folder by the launcher on 2026-12-01 18:04 +00:00, not put back: d3d9.dll, thpatch.asi"));
    }

    [Fact]
    public void TheReportListsEveryExtraOrChangedDllWithItsSizeAndVersionElseSaysAsInstalled()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Files.Write(Path.Combine(g.Folder, "steam_api.dll"), "steam");
        Assert.Contains("Game folder DLLs: as installed", Read(Direct(temp, g.Install).Build("manual").Path)["system.txt"]);

        Files.Write(Path.Combine(g.Folder, "d3d9.dll"), "wrapper");
        Files.Write(Path.Combine(g.Folder, "dinput8.asi"), "mod");
        Files.Write(Path.Combine(g.Folder, "steam_api.dll"), "steam, old");
        var system = Read(Direct(temp, g.Install).Build("manual").Path)["system.txt"];
        Assert.Contains("Game folder DLL: d3d9.dll, extra, 7 bytes, version none", system);
        Assert.Contains("Game folder DLL: dinput8.asi, extra, 3 bytes, version none", system);
        Assert.Contains("Game folder DLL: steam_api.dll, changed, 10 bytes, version none", system);
        Assert.DoesNotContain("as installed", system);
    }

    [Theory]
    [InlineData(unchecked((int)3221225785), true)] // STATUS_ENTRYPOINT_NOT_FOUND
    [InlineData(unchecked((int)3221225781), true)] // STATUS_DLL_NOT_FOUND
    [InlineData(1, false)]
    [InlineData(null, false)]
    public void TheApplicationPopupOfTheLastRunIsInTheEventsOnlyAfterAMissingDllOrEntryPoint(int? exit, bool shown)
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var runs = () => (IReadOnlyList<GameRun>)[new(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), exit, false)];
        var report = Direct(temp, g.Install, runs, exe => [$"2026-11-22 10:00:00Z  event 26  Application Popup\n{exe} - Entry Point Not Found: the entry point could not be located in d3d9.dll"]).Build("manual");
        var events = Read(report.Path)["events.txt"];
        Assert.Equal(shown, events.Contains("could not be located in d3d9.dll"));
        Assert.Equal(shown, events.Contains("client.exe - Entry Point Not Found"));
    }

    [Fact]
    public void TheReportNamesTheCompatibilitySettingsOfTheGamesExe()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var row = new InstallCheck("compat", "warn", "Check.Compat.On", new Dictionary<string, string> { ["file"] = "client.exe", ["settings"] = "RUNASADMIN, WIN7RTM" }, "open-folder");

        var report = Read(Direct(temp, g.Install, checks: () => [row]).Build("manual").Path);

        Assert.Contains("compat: warn Check.Compat.On (file=client.exe, settings=RUNASADMIN, WIN7RTM)", report["system.txt"]);
        Assert.Contains("RUNASADMIN, WIN7RTM", report["report.json"]);
    }

    [Fact]
    public void AGameOfAnotherBuildIsNotComparedAndADllNamedLikeACredentialKeepsTheManifestValid()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Files.Write(Path.Combine(g.Folder, "token-helper.dll"), "x");
        Files.Write(Path.Combine(g.Folder, "jwté.dll"), "x");
        InstallCheck Version(long build) => new("version", "ok", "Check.Ok", new Dictionary<string, string> { ["build"] = build.ToString() });
        InstallCheck Dlls = new("dlls", "warn", "Check.Dlls.Extra", new Dictionary<string, string> { ["files"] = "token-helper.dll", ["more"] = "jwté.dll" }, "open-folder");

        var other = Read(Direct(temp, g.Install, checks: () => [Version(CleanDlls.Build + 1), Dlls]).Build("manual").Path);
        Assert.Contains($"Game folder DLLs: not compared (the game is build {CleanDlls.Build + 1}", other["system.txt"]);
        Assert.DoesNotContain("as installed", other["system.txt"]);

        var same = Read(Direct(temp, g.Install, checks: () => [Version(CleanDlls.Build), Dlls]).Build("manual").Path);
        Assert.Contains("[line removed", same["system.txt"]); // the DLL's line: its name looks like a credential
        using var manifest = JsonDocument.Parse(same["report.json"]); // the name in the check's arguments is replaced by value, not by line: still valid JSON
        Assert.DoesNotContain("token-helper", same["report.json"]);
        Assert.Equal("jwté.dll", manifest.RootElement.GetProperty("checks").EnumerateArray().Last().GetProperty("args").GetProperty("more").GetString()); // not a credential by itself: kept, as an escaped string
        Assert.Equal("dlls", manifest.RootElement.GetProperty("checks").EnumerateArray().Last().GetProperty("id").GetString());
    }

    [Fact]
    public void ADllThatCannotBeReadIsNamedAndTheFolderIsNotCalledAsInstalled()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var known = Path.Combine(g.Folder, "steam_api.dll");
        Files.Write(known, "steam");
        using var held = new FileStream(known, FileMode.Open, FileAccess.Read, FileShare.None); // the size of the clean file, so it must be read to be judged
        var system = Read(Direct(temp, g.Install).Build("manual").Path)["system.txt"];
        Assert.Contains("Game folder DLL: steam_api.dll, not readable, not compared", system);
        Assert.DoesNotContain("as installed", system);
    }

    [Fact]
    public void TheApplicationPopupStaysWhenTheApplicationLogCannotBeRead()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var report = Direct(temp, g.Install, () => [new(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), unchecked((int)3221225781), false)], exe => [$"{exe} - System Error: the code execution cannot proceed because x.dll was not found"],
            events: _ => throw new InvalidOperationException("no Application log")).Build("manual");
        Assert.Contains("events.txt", report.Missing);
        Assert.Contains("x.dll was not found", Read(report.Path)["events.txt"]);
    }

    [Fact]
    public void AnApplicationPopupProbeThatFailsIsListedAndTheReportStillBuilds()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var report = Direct(temp, g.Install, () => [new(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), unchecked((int)3221225785), false)], _ => throw new InvalidOperationException("no System log")).Build("manual");
        Assert.Contains("application popup", report.Missing);
        Assert.Contains("events.txt", report.Files);
    }

    [Fact]
    public void AnEventIsScrubbedBeforeItIsCutSoACredentialOnTheCutIsNotLeftHalf()
    {
        // a fictional session id that the 2000-character cut would split into a prefix too short for the line scrub
        var text = "resurgence-launcher.exe " + new string('x', 1950) + " 0123456789abcdef0123456789abcdef0123";
        var formatted = Diagnostics.FormatEvent(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), 1000, "Application Error", text);
        Assert.DoesNotContain("0123456789", formatted);
        Assert.Contains("event 1000  Application Error", formatted);
    }

    // #1256: the event log gives local times; the "Z" must be true, else the events do not line up with launcher.log. A fixed offset, so that the test also fails on a PC set to UTC
    [Fact]
    public void AnEventTimeIsWrittenInUtcWhateverThePcsTimeZone()
    {
        var time = new DateTimeOffset(2026, 1, 2, 8, 4, 5, TimeSpan.FromHours(5));
        Assert.StartsWith("2026-01-02 03:04:05Z  event 1000", Diagnostics.FormatEvent(time, 1000, "Application Error", "x"));
    }

    [Fact]
    public void ALauncherCrashEventIsListedInEventsTxtEvenWithoutAGame()
    {
        using var temp = new TempDir("resurgence-test-");
        // a made-up event log: one launcher crash, one WebView2 crash, one of another program; only what names an asked exe is returned (as ReadEvents does)
        string[] log = ["event 1000 Application Error: Faulting application name: resurgence-launcher.exe", "event 1001 Windows Error Reporting: msedgewebview2.exe stopped", "event 1000 other.exe crashed"];
        var events = Read(Make(temp, null, events: names => log.Where(l => names.Any(n => l.Contains(n)))).Build("manual").Path)["events.txt"];
        Assert.Contains(log[0], events); // the records themselves, not the "none found" text that also names the exes
        Assert.Contains(log[1], events);
        Assert.DoesNotContain("other.exe", events);
        Assert.Contains("client.exe", Read(Make(temp, NewGame(temp).Install, events: _ => []).Build("manual").Path)["events.txt"]); // none found: the text names every exe asked for
    }

    [Fact]
    public void AKnownHelperExitIsLeftOutAndARealCrashStaysInTheList()
    {
        // made-up events with the property values Windows gives them: Application Error 1000 (module, stamp, code, offset at 3, 5, 6, 7) and the Windows Error Reporting APPCRASH (1001) beside it (8, 10, 11, 12)
        var supported = CleanDlls.ExeStamp.ToString("x8");
        static Diagnostics.WinEvent Crash(string exe, string offset, string stamp, string code = "c0000005") =>
            new(null, 1000, "Application Error", $"Faulting application name: {exe}, stamp {stamp}, code {code}, offset {offset}", [exe, "1.0.0.1", stamp, exe, "1.0.0.1", stamp, code, offset]);
        static Diagnostics.WinEvent Report(string exe, string offset, string stamp, string name = "APPCRASH") =>
            new(null, 1001, "Windows Error Reporting", $"{name} {exe} {offset}", ["1", "1", name, "", "0", exe, "1.0.0.1", stamp, exe, "1.0.0.1", stamp, "c0000005", offset]);
        string[] names = ["client.exe", .. Diagnostics.OwnExes];
        // three sessions of helper exits, newer than the real crashes: before, they filled the 20 places
        var log = Enumerable.Range(0, 12).SelectMany(_ => new[] { Crash("client.exe", "00005c5a", supported), Report("client.exe", "00005c5a", supported) })
            .Append(Crash("client.exe", "0012abcd", supported))
            .Append(Crash("resurgence-launcher.exe", "00005c5a", supported))
            .Append(Crash("client.exe", "00005c5a", supported, "c0000409"))
            .Append(Crash("client.exe", "00005c5a", "12345678"))
            .Append(Report("client.exe", "00005c5a", supported, "BEX")).ToList();

        var picked = Diagnostics.PickEvents(log, names);
        Assert.Equal(5, picked.Count);
        Assert.Contains("0012abcd", picked[0]); // the game's real crash
        Assert.Contains("resurgence-launcher.exe", picked[1]); // the same fault in another exe is not the helper's
        Assert.Contains("c0000409", picked[2]); // another code at the same offset
        Assert.Contains("stamp 12345678", picked[3]); // the same offset in another build of the exe
        Assert.Contains("BEX", picked[4]); // a Windows Error Reporting event that is not APPCRASH
    }

    [Fact]
    public void TheLauncherLogAndItsOlderCopyGoIntoTheReport()
    {
        using var temp = new TempDir("resurgence-test-");
        var log = new LauncherLog(Path.Combine(temp.Path, "appdata", "launcher.log"));
        var report = Make(temp, null, launcherLog: log.FilePath).Build("manual");
        Assert.Contains("launcher.log", report.Missing); // not written yet: listed, the report still builds
        Assert.DoesNotContain("launcher.1.log", report.Missing);

        log.Write(Microsoft.Extensions.Logging.LogLevel.Error, "something failed", new InvalidOperationException("boom"));
        File.WriteAllText(LauncherLog.OlderOf(log.FilePath), "older entry\n");
        var entries = Read(Make(temp, null, launcherLog: log.FilePath).Build("manual").Path);
        Assert.Contains("something failed", entries["launcher.log"]);
        Assert.Contains("boom", entries["launcher.log"]);
        Assert.Equal("older entry\n", entries["launcher.1.log"]);
    }

    // #1725: the game's netlogs sit in logs\ except the current run's in the root; the report takes the 5 newest of both
    [Fact]
    public void TheReportTakesTheNewestNetlogsFromTheRootAndFromLogs()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var names = new[] { ("logs", "a"), ("logs", "b"), ("logs", "c"), ("logs", "d"), ("logs", "e"), ("logs", "f"), ("", "now") };
        for (var i = 0; i < names.Length; i++)
        {
            var path = Path.Combine(g.Folder, names[i].Item1, names[i].Item2 + ".netlog");
            Files.Write(path, names[i].Item2);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(i - 10));
        }
        var files = Make(temp, g.Install).Build("manual").Files.Where(f => f.EndsWith(".netlog")).Order();
        Assert.Equal(["game/c.netlog", "game/d.netlog", "game/e.netlog", "game/f.netlog", "game/now.netlog"], files); // a and b are the oldest two

        // the same name in both places: one entry, the newer file's text
        Files.Write(Path.Combine(g.Folder, "logs", "twin.netlog"), "archived");
        Files.Write(Path.Combine(g.Folder, "twin.netlog"), "in the root");
        File.SetLastWriteTimeUtc(Path.Combine(g.Folder, "logs", "twin.netlog"), DateTime.UtcNow.AddMinutes(-30));
        var twin = Make(temp, g.Install).Build("manual");
        Assert.Single(twin.Files, "game/twin.netlog");
        Assert.Equal("in the root", Read(twin.Path)["game/twin.netlog"]);
    }

    // a logs junction leads out of the game folder: the report never reads through it
    [Fact]
    public void TheReportDoesNotReadNetlogsThroughALogsJunction()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var elsewhere = Path.Combine(temp.Path, "elsewhere");
        Files.Write(Path.Combine(elsewhere, "outside.netlog"), "not the game's");
        Files.Write(Path.Combine(g.Folder, "inside.netlog"), "the game's");
        var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(g.Folder, "logs")}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        link.WaitForExit();
        Assert.Equal(0, link.ExitCode);
        var files = Make(temp, g.Install).Build("manual").Files.Where(f => f.EndsWith(".netlog")).ToArray();
        Assert.Equal(["game/inside.netlog"], files);
    }

    // the root netlog is locked: the report says it is missing, it does not put the older archived file of the same name in its place
    [Fact]
    public void ALockedRootNetlogIsMissingNotReplacedByAnArchivedOneOfTheSameName()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Files.Write(Path.Combine(g.Folder, "logs", "run.netlog"), "archived");
        File.SetLastWriteTimeUtc(Path.Combine(g.Folder, "logs", "run.netlog"), DateTime.UtcNow.AddHours(-1));
        var root = Path.Combine(g.Folder, "run.netlog");
        Files.Write(root, "in the root");
        using var hold = new FileStream(root, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var report = Make(temp, g.Install).Build("manual");
        Assert.DoesNotContain("game/run.netlog", report.Files);
        Assert.Contains("game/run.netlog", report.Missing);
    }

    [Fact]
    public void TheZipHasNoSignInAndNoJwtFile()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Files.Write(Path.Combine(g.Folder, "jwt.json"), $"{{\"jwt\": \"{Jwt}\"}}");
        Files.Write(Path.Combine(g.Folder, "debug.log"), $"start\nrequest /x?a={Jwt}&b=1\nAuthorization: Bearer abc.def\nCookie: hr_session=abc\nthe end\n");
        // the game's own session id is 40 hex digits and sits in a header or a reply field, without any of the usual words
        var id = string.Concat(Enumerable.Repeat("0123456789", 4)); // built, not written: the push check refuses a 40-digit literal
        Files.Write(Path.Combine(g.Folder, "a.netlog"), $"line one\n{{\"x\":\"{Jwt}\"}}\nGET /x id: {id}\n{{\"session_id\":\"{id}\"}}\nline two\n");
        var report = Make(temp, g.Install).Build("manual");

        var entries = Read(report.Path);
        Assert.DoesNotContain(entries.Keys, k => k.Contains("jwt.json"));
        Assert.All(entries, e => Assert.False(JwtShape.IsMatch(e.Value), e.Key));
        Assert.DoesNotContain("Bearer", string.Concat(entries.Values));
        Assert.Contains("start", entries["game/debug.log"]);
        Assert.Contains("the end", entries["game/debug.log"]);
        Assert.Contains("line one", entries["game/a.netlog"]);
        Assert.Contains("line two", entries["game/a.netlog"]);
        Assert.DoesNotContain(id, string.Concat(entries.Values));
        Assert.Equal(entries.Keys.Order(), report.Files.Order());
        Assert.Equal(new FileInfo(report.Path).Length, report.Bytes);
        Assert.Equal("manual", report.Trigger);
    }

    [Fact]
    public void AUtf16LogIsDecodedAndScrubbedLikeAnyOther()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var text = $"alpha\nGET /x?a={Jwt}\nline three\n";
        // with a byte order mark, and big-endian without one (found by its zero bytes)
        File.WriteAllBytes(Path.Combine(g.Folder, "debug.log"), [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)]);
        File.WriteAllBytes(Path.Combine(g.Folder, "console.log"), Encoding.BigEndianUnicode.GetBytes(text));
        var big = string.Concat(Enumerable.Repeat(new string('z', 99) + "\n", 15_000)) + "last line\n"; // 3 MB in UTF-16
        File.WriteAllBytes(Path.Combine(g.Folder, "cef.log"), Encoding.Unicode.GetBytes(big));
        var entries = Read(Make(temp, g.Install).Build("manual").Path);
        foreach (var name in new[] { "game/debug.log", "game/console.log" })
        {
            Assert.Equal("alpha", entries[name].Split('\n')[0]);
            Assert.Contains("line three", entries[name]);
            Assert.DoesNotContain("eyJ", entries[name]);
            Assert.DoesNotContain('\0', entries[name]);
        }
        // a one-byte log that starts with zeros (a file the game was still filling) is not UTF-16: its token line is still scrubbed
        File.WriteAllBytes(Path.Combine(g.Folder, "debug.log"), [.. new byte[4096], .. Encoding.ASCII.GetBytes($"x\nGET /x?a={Jwt}\nkept line\n")]);
        var zeros = Read(Make(temp, g.Install).Build("manual").Path)["game/debug.log"];
        Assert.DoesNotContain("eyJ", zeros);
        Assert.Contains("kept line", zeros);
        var cef = entries["game/cef.log"]; // cut at 2 MB of bytes = 1 M characters, at a line
        Assert.InRange(cef.Length, 900_000, 1_050_000);
        Assert.StartsWith("zzzz", cef);
        Assert.EndsWith("last line\n", cef);
        Assert.DoesNotContain('\0', cef);
    }

    [Fact]
    public async Task AZipThatCannotBeWrittenIsAReportWithoutAFileThatSendAndSaveRefuse()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Files.Touch(Path.Combine(temp.Path, "blocked"));
        var diagnostics = Make(temp, g.Install, outFolder: Path.Combine(temp.Path, "blocked", "sub")); // a folder below a file: it cannot be made
        var report = diagnostics.Build("manual");
        Assert.Equal("", report.Path);
        Assert.Equal(0, report.Bytes);
        Assert.Contains("report zip", report.Missing);
        Assert.Contains("system.txt", report.Files);

        var handler = new Handler((_, _) => new(HttpStatusCode.OK));
        var reporter = new ProblemReporter(diagnostics, new Prefs(), () => { }, new HttpClient(handler) { BaseAddress = new("http://127.0.0.1/") }, new ServerCookie { Value = "abc" }, Path.Combine(temp.Path, "downloads"));
        Assert.Equal(new ReportSent(null, "Report.ErrSave"), await reporter.SendAsync(report));
        Assert.Empty(handler.Seen);
        Assert.Throws<FileNotFoundException>(() => reporter.Save(report));
    }

    [Fact]
    public void ARunningBoosterAndTheAntivirusAreNamedAndTheEventsAndRunsAreIn()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var run = new GameRun(DateTimeOffset.Parse("2026-01-02T03:04:05Z"), TimeSpan.FromSeconds(20), 0, false);
        var entries = Read(Make(temp, g.Install, processes: () => ["explorer", "razercortex"], runs: () => [run]).Build("nowindow").Path);
        Assert.Contains("Razer Cortex", entries["system.txt"]);
        Assert.Contains("Test Antivirus", entries["system.txt"]);
        Assert.Contains("Test GPU", entries["system.txt"]);
        Assert.Contains("1.2.3", entries["system.txt"]);
        Assert.Contains("event 1000 client.exe crashed", entries["events.txt"]);
        Assert.Contains("nowindow", entries["runs.json"]);
        Assert.Contains("nowindow", entries["report.json"]);

        Assert.Contains("none running", Read(Make(temp, g.Install).Build("manual").Path)["system.txt"]);
    }

    [Fact]
    public void AMissingOrLockedFileIsListedNotAnError()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        Files.Write(Path.Combine(g.Folder, "debug.log"), "fine");
        var cef = Path.Combine(g.Folder, "cef.log");
        Files.Write(cef, "locked");
        var settings = Path.Combine(temp.Path, "appdata", "graphics.cfg");
        using var hold = new FileStream(cef, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var report = Make(temp, g.Install, [settings]).Build("manual");
        Assert.Contains("game/debug.log", report.Files);
        Assert.DoesNotContain("game/cef.log", report.Files);
        Assert.Contains("game/cef.log", report.Missing);
        Assert.Contains("game/console.log", report.Missing);
        Assert.Contains("game/*.netlog", report.Missing);
        Assert.Contains("settings/graphics.cfg", report.Missing);

        // no game folder at all: still a zip
        var none = Make(temp, null).Build("manual");
        Assert.Contains("game folder", none.Missing);
        Assert.Contains("system.txt", none.Files);
        var gone = Make(temp, new(Path.Combine(temp.Path, "nothing"), Path.Combine(temp.Path, "nothing", "client.exe"))).Build("manual");
        Assert.Contains("game folder", gone.Missing);
    }

    [Fact]
    public void ALogIsCutToItsLastTwoMegabytesAtALineAndTheZipStaysUnderFiveMegabytes()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var line = new string('z', 99) + "\n";
        File.WriteAllText(Path.Combine(g.Folder, "debug.log"), string.Concat(Enumerable.Repeat(line, 30_000)) + "last line\n"); // 3 MB
        var small = Read(Make(temp, g.Install).Build("manual").Path)["game/debug.log"];
        Assert.InRange(small.Length, 1_900_000, 2 * 1024 * 1024);
        Assert.StartsWith("zzzz", small);
        Assert.EndsWith("last line\n", small);
        Assert.Equal(0, (small.Length - "last line\n".Length) % line.Length);

        // five newest netlogs of random text do not compress: the files are cut until the zip fits
        var rnd = new Random(1);
        for (var i = 0; i < 7; i++)
        {
            var path = Path.Combine(g.Folder, $"{i}.netlog");
            File.WriteAllText(path, string.Create(2 * 1024 * 1024, rnd, (span, r) => { for (var k = 0; k < span.Length; k++) span[k] = k % 80 == 79 ? '\n' : (char)r.Next('b', 'z'); }));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(i));
        }
        var big = Make(temp, g.Install).Build("manual");
        Assert.InRange(big.Bytes, 1, Diagnostics.Limit);
        Assert.Equal(5, big.Files.Count(f => f.EndsWith(".netlog")));
        Assert.DoesNotContain("game/0.netlog", big.Files); // the oldest two are left out
        Assert.DoesNotContain("game/1.netlog", big.Files);
    }

    [Fact]
    public void ARunLooksFailedWhenItShowedNoWindowExitedWithACodeOrWasShort()
    {
        var start = DateTimeOffset.UnixEpoch;
        var minute = TimeSpan.FromMinutes(1);
        Assert.Null(new GameRun(start, minute, 0, true).Trigger);
        Assert.Null(new GameRun(start, minute, null, true).Trigger);
        Assert.Equal("short", new GameRun(start, minute - TimeSpan.FromSeconds(1), 0, true).Trigger);
        Assert.Equal("exitcode", new GameRun(start, minute, 3, true).Trigger);
        Assert.Equal("exitcode", new GameRun(start, TimeSpan.FromSeconds(2), -1, true).Trigger);
        Assert.Equal("nowindow", new GameRun(start, minute, 0, false).Trigger);
        Assert.Equal("nowindow", new GameRun(start, TimeSpan.FromSeconds(2), 5, false).Trigger);
    }

    [Fact]
    public void AShortRunThatQuitAfterAHuntIsNormal()
    {
        var start = DateTimeOffset.UnixEpoch;
        var shortRun = TimeSpan.FromSeconds(20);
        Assert.Null(new GameRun(start, shortRun, 0, true, null, true).Trigger);
        Assert.Equal("short", new GameRun(start, shortRun, 0, true, null, false).Trigger);
        Assert.Equal("short", new GameRun(start, shortRun, 0, true, null, null).Trigger);
        Assert.Equal("exitcode", new GameRun(start, shortRun, 3, true, null, true).Trigger);

        using var temp = new TempDir("resurgence-test-");
        var since = DateTimeOffset.UtcNow.AddMinutes(-1);
        Assert.Null(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, since)); // no log
        Assert.Null(Resurgence.Launcher.GameLog.QuitCleanly("", since)); // no game folder
        Assert.Null(Resurgence.Launcher.GameLog.QuitCleanly(Path.Combine(temp.Path, "gone"), since));
        File.WriteAllText(Path.Combine(temp.Path, "1.netlog"), "CGameStateInit::OnEnter()\nCGameStateRun::OnEnter()\nWM_CLOSE\n");
        Assert.True(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, since));
        File.WriteAllText(Path.Combine(temp.Path, "1.netlog"), "CGameStateInit::OnEnter()\nCGameStateLoad::OnEnter()\nWM_CLOSE\n");
        Assert.False(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, since)); // never reached a hunt
        File.WriteAllText(Path.Combine(temp.Path, "1.netlog"), "CGameStateRun::OnEnter()\n");
        Assert.False(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, since)); // no WM_CLOSE
        Assert.Null(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, DateTimeOffset.UtcNow.AddMinutes(1))); // log is older than the run
        // the game's own Quit writes the exit event and no window message
        File.WriteAllText(Path.Combine(temp.Path, "1.netlog"), "CGameStateRun::OnEnter()\nCGameStatePause::OnEnter()\nCGame::m_ExitGameEvent\n");
        Assert.True(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, since));
        File.WriteAllText(Path.Combine(temp.Path, "1.netlog"), "CGameStateInit::OnEnter()\nCGame::m_ExitGameEvent\n");
        Assert.False(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, since)); // never reached a hunt
        // an exit forced by a lost connection, a kick or a version mismatch is not a quit
        foreach (var dropped in new[] { "CGameStateLostConnectionToHost::OnEnter()", "LOST CONNECTION DEBUG OnKickPlayer", "LOST CONNECTION DEBUG OnHostLostConnection", "Incompatible game versions!" })
            foreach (var closing in new[] { "CGame::m_ExitGameEvent", "WM_CLOSE", "WM_DESTROY" })
            {
                File.WriteAllText(Path.Combine(temp.Path, "1.netlog"), $"CGameStateRun::OnEnter()\n{dropped}\n{closing}\n");
                Assert.False(Resurgence.Launcher.GameLog.QuitCleanly(temp.Path, since), $"{dropped} then {closing}");
            }
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(3, true, null)] // an exit code is its own trigger: the log is not read
    [InlineData(0, false, null)] // no window: not read
    public async Task TheWatcherReadsTheGameLogOnlyForAShortCleanExit(int code, bool window, bool? expected)
    {
        using var temp = new TempDir("resurgence-test-");
        var netlog = Path.Combine(temp.Path, "1.netlog");
        File.WriteAllText(netlog, "CGameStateRun::OnEnter()\nWM_CLOSE\n");
        File.SetLastWriteTimeUtc(netlog, DateTime.UtcNow.AddMinutes(1)); // the game writes its log while the run lasts: newer than the run's start
        var rest = new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance);
        var exe = Path.Combine(temp.Path, "client.exe");
        File.WriteAllText(exe, "");
        var b = new LauncherBridge(() => new(temp.Path, exe), rest, _ => false, _ => new GameProcess(() => window, () => code), LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false);
        Assert.True(b.StartGame("srv://x").Ok);
        await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expected, b.LastRun!.QuitCleanly);
    }

    [Fact]
    public void ARunIsKeptWhileAReportReadsTheHistory()
    {
        // the automatic report of a failed direct run reads runs.json while the watch records the next run (the start again with the kit)
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "runs.json");
        var history = new RunHistory(path);
        var at = DateTimeOffset.Parse("2026-01-02T03:04:05Z");
        history.Add(new(at, TimeSpan.FromSeconds(3), 0, true, Connection: "direct"));
        using (FileSwap.OpenRead(path)) history.Add(new(at, TimeSpan.FromSeconds(9), 0, true, Connection: "kit"));
        Assert.Equal(["direct", "kit"], history.Load().Select(r => r.Connection));
    }

    // #1149: a failed write is one log line (per file and cause), never an exception into the watch
    [Fact]
    public void AFailedRecordIsLoggedOnceAndNeverThrown()
    {
        using var temp = new TempDir("resurgence-test-");
        var path = Path.Combine(temp.Path, "runs.json");
        var log = new LauncherLog(Path.Combine(temp.Path, "launcher.log"));
        var history = new RunHistory(path, log.CreateLogger("Resurgence.Launcher.Test"));
        var run = new GameRun(DateTimeOffset.Parse("2026-01-02T03:04:05Z"), TimeSpan.FromSeconds(3), 0, true, Connection: "direct");
        history.Add(run);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            history.Add(run);
            history.Add(run);
        }
        Assert.Single(File.ReadAllLines(log.FilePath), l => l.Contains("runs.json was not saved"));
    }

    [Fact]
    public async Task TheWatcherRecordsTheRunAndKeepsTheLastTen()
    {
        using var temp = new TempDir("resurgence-test-");
        var history = new RunHistory(Path.Combine(temp.Path, "runs.json"));
        var rest = new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance);
        var shown = 0;
        for (var i = 0; i < 12; i++)
        {
            // the game shows a window on the third look and ends with code 3 a few looks later
            var (looks, exitLooks) = (0, 0);
            var b = new LauncherBridge(() => LauncherFakes.Install, rest, _ => false, _ => new GameProcess(() => ++looks > 2, () => ++exitLooks > 6 ? 3 : null), LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, history: history);
            Assert.Null(b.LastRun);
            Assert.True(b.StartGame("srv://x").Ok);
            Assert.NotNull(await b.WhenGameExitsAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            var run = b.LastRun!;
            Assert.True(run.WindowSeen);
            Assert.Equal(3, run.ExitCode);
            Assert.Equal("exitcode", run.Trigger);
            shown++;
        }
        Assert.Equal(12, shown);
        var saved = history.Load();
        Assert.Equal(RunHistory.Keep, saved.Count);
        Assert.Equal(3, saved[^1].ExitCode);
        Assert.True(saved[^1].WindowSeen);

        // a game that never shows a window, and a launcher that started no game records nothing more
        var polls = 0;
        var quiet = new LauncherBridge(() => LauncherFakes.Install, rest, _ => false, _ => new GameProcess(() => false, () => ++polls > 3 ? 0 : null), LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, history: history);
        Assert.True(quiet.StartGame("srv://x").Ok);
        await quiet.WhenGameExitsAsync();
        Assert.Equal("nowindow", quiet.LastRun!.Trigger);
        var never = new LauncherBridge(() => LauncherFakes.Install, rest, _ => false, LauncherFakes.Up, LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), history: history);
        Assert.Null(await never.WhenGameExitsAsync());
        Assert.Null(never.LastRun);
        Assert.Equal("nowindow", history.Load()[^1].Trigger);
    }

    [Fact]
    public void TheNewestCrashDumpOfTheGameIsInTheZipAndListed()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var dumps = Path.Combine(temp.Path, "dumps");
        Files.Write(Path.Combine(dumps, "client.exe.1.dmp"), "older dump");
        Files.Write(Path.Combine(dumps, "client.exe.2.dmp"), "newer dump");
        File.SetLastWriteTimeUtc(Path.Combine(dumps, "client.exe.1.dmp"), DateTime.UtcNow.AddHours(-1));
        string? asked = null;
        // the failed run started 30 minutes ago: the dump of an hour ago is another crash's
        IReadOnlyList<GameRun> ran = [new(DateTimeOffset.UtcNow.AddMinutes(-30), TimeSpan.FromSeconds(3), 3, true)];
        var report = Make(temp, g.Install, runs: () => ran, dumps: exe => { asked = exe; return Directory.GetFiles(dumps); }).Build("exitcode");

        Assert.Equal("client.exe", asked); // the exe's file name: only that program's dumps
        var entries = Read(report.Path);
        Assert.Equal("newer dump", entries["game/client.exe.2.dmp"]);
        Assert.DoesNotContain("game/client.exe.1.dmp", entries.Keys);
        Assert.Contains("game/client.exe.2.dmp", report.Files);
        Assert.Contains("\"game/client.exe.2.dmp\"", entries["report.json"]);

        // no dump, no run, a run that started after the dump, or a probe that fails: no entry and no failure
        Assert.DoesNotContain(Read(Make(temp, g.Install, runs: () => ran, dumps: _ => []).Build("manual").Path).Keys, k => k.EndsWith(".dmp"));
        // with no dump to judge the Windows log is not read for faults
        Assert.DoesNotContain("crash events", Make(temp, g.Install, runs: () => ran, dumps: _ => [], faults: _ => throw new InvalidOperationException()).Build("manual").Missing);
        Assert.DoesNotContain(Read(Make(temp, g.Install, dumps: _ => Directory.GetFiles(dumps)).Build("manual").Path).Keys, k => k.EndsWith(".dmp"));
        IReadOnlyList<GameRun> later = [new(DateTimeOffset.UtcNow.AddMinutes(5), TimeSpan.FromSeconds(3), 3, true)];
        Assert.DoesNotContain(Read(Make(temp, g.Install, runs: () => later, dumps: _ => Directory.GetFiles(dumps)).Build("manual").Path).Keys, k => k.EndsWith(".dmp"));
        Assert.Contains("crash dump", Make(temp, g.Install, runs: () => ran, dumps: _ => throw new IOException()).Build("manual").Missing);
    }

    // #1812: with two launchers on one PC a dump of the exe's name can be the other launcher's game: only the dump of the process this run started goes in
    [Fact]
    public void OnlyTheCrashDumpOfTheProcessTheRunStartedIsAttached()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        var dir = Path.Combine(temp.Path, "dumps");
        var start = DateTimeOffset.UtcNow.AddMinutes(-30);
        string Dump(string name, int minutesAfterStart)
        {
            var path = Path.Combine(dir, name);
            Files.Write(path, name);
            File.SetLastWriteTimeUtc(path, start.UtcDateTime.AddMinutes(minutesAfterStart));
            return path;
        }
        IReadOnlyList<GameRun> ran = [new(start, TimeSpan.FromSeconds(3), 3, true, Pid: 100)];
        var mine = Dump("client.exe.100.dmp", 1);
        var another = Dump("client.exe.200.dmp", 2); // newer, named for another process: another launcher's game
        var late = Dump("memory.dmp", 20); // names no process, written long after this run ended: a later game's

        var report = Make(temp, g.Install, runs: () => ran, dumps: _ => [another, late, mine]).Build("exitcode");
        Assert.Contains("game/client.exe.100.dmp", report.Files);
        Assert.DoesNotContain(report.Files, f => f.EndsWith("200.dmp") || f.EndsWith("memory.dmp"));

        // a dump that names no process counts while it is the run's time (one game runs at a time), and the other process's still does not
        var within = Dump("memory.dmp", 1);
        var inRun = Make(temp, g.Install, runs: () => ran, dumps: _ => [another, within]).Build("exitcode");
        Assert.Contains("game/memory.dmp", inRun.Files);
        Assert.DoesNotContain("game/client.exe.200.dmp", inRun.Files);

        // an older record has no process id: every dump since the start counts, as before
        IReadOnlyList<GameRun> older = [new(start, TimeSpan.FromSeconds(3), 3, true)];
        Assert.Contains("game/client.exe.200.dmp", Make(temp, g.Install, runs: () => older, dumps: _ => [mine, another]).Build("exitcode").Files);
    }

    /// <summary>Application Error (1000) as the event reader gives its values: the exe at 0, module, stamp, code, offset at 3, 5, 6, 7 and the process id at 8, a number (its text is decimal, the event viewer's XML shows it in hex).</summary>
    static Diagnostics.WinEvent Fault(string offset, int pid, string stamp, DateTime? time = null, string exe = "client.exe") =>
        new(time ?? DateTime.Now.AddMinutes(-2), 1000, "Application Error", $"Faulting application name: {exe}, code c0000005, offset {offset}", [exe, "1.0.0.1", stamp, exe, "1.0.0.1", stamp, "c0000005", offset, pid.ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    [Fact]
    public void ALargeGameDumpIsKeptCompressedBesideASmallerNewerHelperDumpAndTheReportFitsTheLimit()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        IReadOnlyList<GameRun> ran = [new(DateTimeOffset.UtcNow.AddHours(-1), TimeSpan.FromSeconds(3), 3, true)];
        var dir = Path.Combine(temp.Path, "dumps");
        Directory.CreateDirectory(dir);
        // 40 MiB of memory: pages of which a tenth is data and the rest zeros, which deflates about 10 to 1 as the game's dumps do; the helper's dump, a second after the crash, is small
        var memory = new byte[40 << 20];
        var rnd = new Random(3);
        var data = new byte[400];
        for (var at = 0; at < memory.Length; at += 4096) { rnd.NextBytes(data); data.CopyTo(memory, at); }
        var game = Path.Combine(dir, "client.exe.100.dmp");
        var helper = Path.Combine(dir, "client.exe.200.dmp");
        File.WriteAllBytes(game, memory);
        File.WriteAllBytes(helper, memory[..(3 << 20)]);
        File.SetLastWriteTimeUtc(game, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(helper, DateTime.UtcNow.AddMinutes(-2).AddSeconds(1));
        var stamp = CleanDlls.ExeStamp.ToString("x8");

        var report = Make(temp, g.Install, runs: () => ran, dumps: _ => [helper, game], faults: _ => [Fault("00005c5a", 200, stamp), Fault("0012abcd", 100, stamp)]).Build("exitcode");

        Assert.InRange(report.Bytes, 1, Diagnostics.Limit);
        Assert.Contains("game/client.exe.100.dmp", report.Files);
        Assert.DoesNotContain("game/client.exe.200.dmp", report.Files);
        using var zip = ZipFile.OpenRead(report.Path);
        using var kept = zip.GetEntry("game/client.exe.100.dmp")!.Open();
        var back = new byte[memory.Length];
        kept.ReadExactly(back);
        Assert.True(memory.AsSpan().SequenceEqual(back)); // the whole dump, not a cut one
        Assert.Contains(report.Missing, m => m.StartsWith("game/client.exe.200.dmp") && m.Contains("fault offset 00005c5a") && m.Contains("process id 200"));
    }

    [Fact]
    public void ADumpLeftOutForTheSizeLimitIsListedWithItsFaultOffsetAndProcessId()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        IReadOnlyList<GameRun> ran = [new(DateTimeOffset.UtcNow.AddHours(-1), TimeSpan.FromSeconds(3), 3, true)];
        // 40 MiB that do not compress: the zip would pass the limit, the rest of the report stays full
        var noise = new byte[40 << 20];
        new Random(7).NextBytes(noise);
        var big = Path.Combine(temp.Path, "dumps", "client.exe.4444.dmp");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        File.WriteAllBytes(big, noise);

        // the newest event of the list is the launcher's own fault with the same id: another exe, not this dump's
        var report = Make(temp, g.Install, runs: () => ran, dumps: _ => [big], faults: _ => [Fault("00000001", 4444, "12345678", exe: "resurgence-launcher.exe"), Fault("0012abcd", 4444, CleanDlls.ExeStamp.ToString("x8"))]).Build("exitcode");

        Assert.InRange(report.Bytes, 1, Diagnostics.Limit);
        Assert.DoesNotContain(report.Files, f => f.EndsWith(".dmp"));
        Assert.Contains(report.Missing, m => m.StartsWith("game/client.exe.4444.dmp") && m.Contains("size limit") && m.Contains("fault offset 0012abcd") && m.Contains("process id 4444"));
    }

    [Fact]
    public void AReusedProcessIdOfAnEarlierRunDoesNotHideTheHelperOrGiveTheGameAnotherOffset()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        IReadOnlyList<GameRun> ran = [new(DateTimeOffset.UtcNow.AddHours(-1), TimeSpan.FromSeconds(3), 3, true)];
        var dir = Path.Combine(temp.Path, "dumps");
        Directory.CreateDirectory(dir);
        var game = Path.Combine(dir, "client.exe.100.dmp");
        var helper = Path.Combine(dir, "client.exe.200.dmp");
        Files.Write(game, "game dump");
        Files.Write(helper, "helper dump");
        File.SetLastWriteTimeUtc(game, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(helper, DateTime.UtcNow.AddMinutes(-2).AddSeconds(1));
        var stamp = CleanDlls.ExeStamp.ToString("x8");
        var yesterday = DateTime.Now.AddDays(-1);
        // newest first: this run's helper quit, then yesterday's real crash of the game that had the same id 200, and a fault of the launcher with the game's id
        var report = Make(temp, g.Install, runs: () => ran, dumps: _ => [helper, game], faults: _ => [Fault("00005c5a", 200, stamp), Fault("0012abcd", 100, stamp, exe: "resurgence-launcher.exe"), Fault("0099aaaa", 200, stamp, yesterday), Fault("0012abcd", 100, stamp)]).Build("exitcode");

        Assert.Equal("game dump", Read(report.Path)["game/client.exe.100.dmp"]);
        Assert.DoesNotContain("game/client.exe.200.dmp", report.Files);
        Assert.Contains(report.Missing, m => m.StartsWith("game/client.exe.200.dmp") && m.Contains("fault offset 00005c5a") && m.Contains("process id 200"));
    }

    [Fact]
    public void TheLogsAreCutBeforeTheCrashDumpIsGivenUp()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        IReadOnlyList<GameRun> ran = [new(DateTimeOffset.UtcNow.AddHours(-1), TimeSpan.FromSeconds(3), 3, true)];
        // two logs of 2 MiB of text that deflates to about three quarters, and a 30 MiB dump of about 3 MiB: each fits the limit alone, not together
        var rnd = new Random(5);
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        foreach (var log in new[] { "debug.log", "console.log" })
            File.WriteAllText(Path.Combine(g.Folder, log), string.Concat(Enumerable.Range(0, 2 * 1024 * 1024 / 64).Select(_ => new string(Enumerable.Range(0, 63).Select(_ => Alphabet[rnd.Next(Alphabet.Length)]).ToArray()) + "\n")));
        var memory = new byte[30 << 20];
        var data = new byte[400];
        for (var at = 0; at < memory.Length; at += 4096) { rnd.NextBytes(data); data.CopyTo(memory, at); }
        var dump = Path.Combine(temp.Path, "dumps", "client.exe.100.dmp");
        Directory.CreateDirectory(Path.GetDirectoryName(dump)!);
        File.WriteAllBytes(dump, memory);
        long deflated;
        using (var counted = new MemoryStream())
        {
            using (var d = new DeflateStream(counted, CompressionLevel.Optimal, true)) d.Write(memory);
            deflated = counted.Length;
        }
        var logsOnly = Make(temp, g.Install, runs: () => ran, dumps: _ => []).Build("exitcode");
        Assert.InRange(logsOnly.Bytes, 1, Diagnostics.Limit);
        Assert.InRange(deflated, 1, Diagnostics.Limit);
        Assert.True(logsOnly.Bytes + deflated > Diagnostics.Limit); // the precondition: with whole logs the dump does not fit

        var report = Make(temp, g.Install, runs: () => ran, dumps: _ => [dump]).Build("exitcode");

        Assert.InRange(report.Bytes, 1, Diagnostics.Limit);
        Assert.Contains("game/client.exe.100.dmp", report.Files);
        Assert.DoesNotContain(report.Missing, m => m.Contains(".dmp"));
        using var zip = ZipFile.OpenRead(report.Path);
        Assert.True(zip.GetEntry("game/debug.log")!.Length < 2 * 1024 * 1024); // the log tail is shorter than the 2 MiB of the file
    }

    [Fact]
    public void ADumpThatDoesNotFitGivesWayToTheNextNewestAndAHeapDumpBesideASmallOneIsLeftOut()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        IReadOnlyList<GameRun> ran = [new(DateTimeOffset.UtcNow.AddHours(-1), TimeSpan.FromSeconds(3), 3, true)];
        var dir = Path.Combine(temp.Path, "dumps");
        Directory.CreateDirectory(dir);
        var noise = new byte[6 * 1024 * 1024]; // does not compress: over the zip limit
        new Random(7).NextBytes(noise);
        File.WriteAllBytes(Path.Combine(dir, "client.exe.2.dmp"), noise);
        Files.Write(Path.Combine(dir, "client.exe.1.dmp"), "small dump");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "client.exe.1.dmp"), DateTime.UtcNow.AddMinutes(-5));
        var report = Make(temp, g.Install, runs: () => ran, dumps: _ => Directory.GetFiles(dir)).Build("exitcode");
        Assert.Equal("small dump", Read(report.Path)["game/client.exe.1.dmp"]);
        Assert.Contains(report.Missing, m => m.Contains("client.exe.2.dmp") && m.Contains("size limit"));

        // the heap dump of the same crash is not worth a second copy of the memory
        var crash = Path.Combine(temp.Path, "wer");
        Files.Write(Path.Combine(crash, "a.hdmp"), "heap");
        Files.Write(Path.Combine(crash, "a.mdmp"), "mini");
        File.SetLastWriteTimeUtc(Path.Combine(crash, "a.hdmp"), DateTime.UtcNow.AddMinutes(-1)); // the newest of the two, so only the rule leaves it out
        File.SetLastWriteTimeUtc(Path.Combine(crash, "a.mdmp"), DateTime.UtcNow.AddMinutes(-2));
        var entries = Read(Make(temp, g.Install, runs: () => ran, dumps: _ => Directory.GetFiles(crash)).Build("exitcode").Path);
        Assert.Equal("mini", entries["game/a.mdmp"]);
        Assert.DoesNotContain("game/a.hdmp", entries.Keys);
    }

    [Fact]
    public void ADumpThatVanishedOrCannotBeOpenedGivesWayToTheNextOneAndTheReportStillBuilds()
    {
        using var temp = new TempDir("resurgence-test-");
        var g = NewGame(temp);
        IReadOnlyList<GameRun> ran = [new(DateTimeOffset.UtcNow.AddHours(-1), TimeSpan.FromSeconds(3), 3, true)];
        var dir = Path.Combine(temp.Path, "dumps");
        string Dump(string name, string text, int minutesAgo)
        {
            var path = Path.Combine(dir, name);
            Files.Write(path, text);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
            return path;
        }
        var gone = Dump("client.exe.3.dmp", "gone", 1);
        var locked = Dump("client.exe.2.dmp", "locked", 2);
        Dump("client.exe.1.dmp", "third", 3);
        // the newest is deleted after it was listed and the next one is locked: the report does not fail, the third is used
        IEnumerable<string> Listing(string _) { yield return gone; yield return locked; yield return Path.Combine(dir, "client.exe.1.dmp"); File.Delete(gone); }
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // listed and measured, but cannot be read
        {
            var report = Make(temp, g.Install, runs: () => ran, dumps: Listing, faults: _ => [Fault("0012abcd", 2, "12345678"), Fault("0012abce", 3, "12345678")]).Build("exitcode");
            Assert.Equal("third", Read(report.Path)["game/client.exe.1.dmp"]);
            Assert.Contains(report.Missing, m => m.StartsWith("game/client.exe.3.dmp") && m.Contains("process id 3"));
            // a locked dump is listed with what the Windows log says of its crash, in the report as well
            Assert.Contains(report.Missing, m => m.StartsWith("game/client.exe.2.dmp") && m.Contains("fault offset 0012abcd") && m.Contains("process id 2"));
            Assert.Contains("client.exe.2.dmp (it could not be read, fault offset 0012abcd, process id 2)", Read(report.Path)["report.json"]);
        }
    }

    sealed class Handler(Func<HttpRequestMessage, byte[], HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, byte[] Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            Seen.Add((request, body));
            return answer(request, body);
        }
    }

    static (ProblemReporter Reporter, Handler Handler, Prefs Prefs, ProblemReport Report, string Downloads, int Saves) Reporter(TempDir temp, Func<HttpRequestMessage, byte[], HttpResponseMessage> answer, string? session = "abc")
    {
        var g = NewGame(temp);
        var diagnostics = Make(temp, g.Install);
        var handler = new Handler(answer);
        var prefs = new Prefs();
        var saves = 0;
        var reporter = new ProblemReporter(diagnostics, prefs, () => saves++, new HttpClient(handler) { BaseAddress = new("http://127.0.0.1/") }, new ServerCookie { Value = session }, Path.Combine(temp.Path, "downloads"));
        return (reporter, handler, prefs, diagnostics.Build("short"), Path.Combine(temp.Path, "downloads"), saves);
    }

    [Fact]
    public async Task SendingPostsTheZipWithTheSessionAndAnswersAReferenceOrAKey()
    {
        using var temp = new TempDir("resurgence-test-");
        var (reporter, handler, _, report, _, _) = Reporter(temp, (_, _) => new(HttpStatusCode.OK) { Content = new StringContent("""{"reference":"p1-abcd1234"}""") });
        var sent = await reporter.SendAsync(report);
        Assert.Equal(new ReportSent("p1-abcd1234", null), sent);
        var (request, body) = Assert.Single(handler.Seen);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/account/report", request.RequestUri!.AbsolutePath);
        Assert.Equal("hr_session=abc", request.Headers.GetValues("Cookie").Single());
        Assert.Equal("launcher", request.Headers.GetValues("X-Requested-With").Single());
        Assert.Equal("short", request.Headers.GetValues("X-Report-Trigger").Single());
        Assert.Equal("application/zip", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal(File.ReadAllBytes(report.Path), body);

        foreach (var (status, key) in new[] { (HttpStatusCode.Unauthorized, "Report.ErrSignIn"), (HttpStatusCode.BadRequest, "Report.ErrFormat"), (HttpStatusCode.RequestEntityTooLarge, "Report.ErrSize"),
            (HttpStatusCode.TooManyRequests, "Report.ErrLimit"), (HttpStatusCode.InsufficientStorage, "Report.ErrDisk"), (HttpStatusCode.BadGateway, "Report.ErrNetwork") })
        {
            using var t = new TempDir("resurgence-test-");
            var (r, _, _, rep, _, _) = Reporter(t, (_, _) => new(status));
            Assert.Equal(new ReportSent(null, key), await r.SendAsync(rep));
        }

        // no answer, an answer without a reference, and not signed in (nothing is sent then)
        using var t2 = new TempDir("resurgence-test-");
        var (down, _, _, rep2, _, _) = Reporter(t2, (_, _) => throw new HttpRequestException("down"));
        Assert.Equal("Report.ErrNetwork", (await down.SendAsync(rep2)).Error);
        using var t3 = new TempDir("resurgence-test-");
        var (odd, _, _, rep3, _, _) = Reporter(t3, (_, _) => new(HttpStatusCode.OK) { Content = new StringContent("{}") });
        Assert.Equal("Report.ErrNetwork", (await odd.SendAsync(rep3)).Error);
        using var t4 = new TempDir("resurgence-test-");
        var (out_, h4, _, rep4, _, _) = Reporter(t4, (_, _) => new(HttpStatusCode.OK), session: null);
        Assert.Equal("Report.ErrSignIn", (await out_.SendAsync(rep4)).Error);
        Assert.Empty(h4.Seen);
    }

    [Fact]
    public void SaveCopiesToDownloadsAndConsentStartsUnsetAndIsKept()
    {
        using var temp = new TempDir("resurgence-test-");
        var (reporter, _, prefs, report, downloads, _) = Reporter(temp, (_, _) => new(HttpStatusCode.OK));
        var to = reporter.Save(report);
        Assert.Equal(Path.Combine(downloads, Path.GetFileName(report.Path)), to);
        Assert.Equal(File.ReadAllBytes(report.Path), File.ReadAllBytes(to));

        Assert.Equal("unset", reporter.Consent);
        reporter.Consent = "auto";
        Assert.Equal("auto", prefs.ReportConsent);
        reporter.Consent = "whatever";
        Assert.Equal("auto", reporter.Consent);
        prefs.ReportConsent = "damaged";
        Assert.Equal("unset", reporter.Consent);

        // the choice survives launcher.json
        var file = Path.Combine(temp.Path, "launcher.json");
        new Prefs { ReportConsent = "ask" }.Save(file);
        Assert.Equal("ask", Prefs.Load(file).ReportConsent);
    }

    [Fact]
    public void ABuildKeepsTheNewestThreeEarlierRecentZipsAndDeletesTheOldOnes()
    {
        using var temp = new TempDir("report-keep-");
        var g = NewGame(temp);
        var folder = Path.Combine(temp.Path, "out");
        Directory.CreateDirectory(folder);
        string Zip(string name, int minutesAgo)
        {
            var path = Path.Combine(folder, $"hunter-resurgence-report-{name}.zip");
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
            return path;
        }
        string[] recent = [Zip("a", 1), Zip("b", 2), Zip("c", 3), Zip("d", 4)];
        var old = Zip("old", 30);
        var made = Make(temp, g.Install).Build("manual").Path;
        Assert.True(File.Exists(made));
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(recent[3]));  // past the newest three
        Assert.All(recent[..3], f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public void TheReportNamesTheSectorSizeOfTheGamesDriveAndOfTheContentFoldersDrive()
    {
        using var temp = new TempDir("report");
        var g = NewGame(temp);
        string[] Lines(Func<string, int?>? size) =>
            Read(new Diagnostics(() => g.Install, [], "1.2.3", () => [], Path.Combine(temp.Path, "out"), () => [], () => [], () => [], _ => [], contentFolder: @"Q:\none\content", sectorSize: size).Build("manual").Path)["system.txt"]
                .Replace("\r", "").Split('\n').Where(l => l.StartsWith("Sector size", StringComparison.Ordinal)).ToArray();

        Assert.Equal(["Sector size of the game's drive: 4096 bytes", "Sector size of the content folder's drive: 512 bytes"], Lines(p => p == g.Install.ClientExe ? 4096 : 512));
        Assert.Equal(["Sector size of the game's drive: unknown", "Sector size of the content folder's drive: unknown"], Lines(_ => null));
        Assert.Matches("^Sector size of the game's drive: (512|4096) bytes$", Lines(null)[0]);
        Assert.True(DriveSectors.Size(Path.Combine(temp.Path, "not", "there")) is 512 or 4096);
        // the archives linked to another drive
        Files.Touch(Path.Combine(g.Folder, "archives", "a.arc"));
        Assert.Equal("Sector size of the game's drive: 512 bytes, 4096 bytes", Lines(p => p.EndsWith("a.arc", StringComparison.Ordinal) ? 4096 : 512)[0]);
    }
}
