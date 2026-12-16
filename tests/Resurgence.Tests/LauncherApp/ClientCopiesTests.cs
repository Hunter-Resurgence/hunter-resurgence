using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1552: the copies of the game exe that stay behind after a clean exit: what the problem report says of them, and which of them are no reason to refuse a start, a save, a file check or a cache clearing.</summary>
public sealed class ClientCopiesTests : IDisposable
{
    readonly List<ProbeProcess> probes = [];

    ProbeProcess Probe() { var p = new ProbeProcess(); probes.Add(p); return p; }

    public void Dispose() { foreach (var p in probes) p.Dispose(); }

    const string Helper = "\"C:\\g\\client.exe\" --type=gpu-process --field-trial-handle=1";
    const string Main = "\"C:\\g\\client.exe\" -nosentry /connect:srv://x /param:7";

    static ClientCopy Copy(string? commandLine, bool window = false, uint? exit = ClientCopies.StillActive, bool denied = false, int id = 41) =>
        new(id, 40, commandLine, new DateTime(2026, 12, 9, 10, 11, 12, DateTimeKind.Utc), 1, window, exit, denied);

    // the decision of point 2: helper vs main process, access denied vs ended
    [Theory]
    [InlineData(Helper, false, 259u, true, true)] // a windowless helper Windows will not let the launcher end: stuck
    [InlineData(Helper, false, 259u, false, false)] // the launcher can end it: it is waited for or ended, not ignored
    [InlineData(Helper, true, 259u, true, false)] // a helper with a window is not a leftover
    [InlineData(Main, false, 259u, true, false)] // the game's main process is never ignored, whatever Windows says
    [InlineData(null, false, 259u, true, false)] // no command line, no way to tell a helper: judged as the main process
    [InlineData(Main, false, 0u, false, false)] // an exiting main process can still hold the game's files and lock: it blocks
    [InlineData(Helper, false, 0u, false, true)] // an exiting helper: nothing to wait for
    [InlineData(Helper, false, 3221225477u, false, true)]
    [InlineData(Helper, true, 0u, false, false)] // with a window it is not a leftover
    [InlineData(Main, false, 259u, false, false)] // 259 is "still active", not an exit code
    public void OnlyACopyThatIsExitingOrAWindowlessHelperWindowsWillNotEndIsStuck(string? commandLine, bool window, uint? exit, bool denied, bool stuck) =>
        Assert.Equal(stuck, Copy(commandLine, window, exit, denied).Stuck);

    [Fact]
    public void AStartIsRefusedByAnyCopyThatIsNotStuckAndNeverByNone()
    {
        Assert.False(ClientCopies.Blocking([]));
        Assert.False(ClientCopies.Blocking([Copy(Helper, denied: true, id: 1), Copy(Helper, exit: 0, id: 2)]));
        Assert.True(ClientCopies.Blocking([Copy(Helper, exit: 0, id: 1), Copy(Main, exit: 0, id: 2)]));
        Assert.True(ClientCopies.Blocking([Copy(Helper, denied: true, id: 1), Copy(Main, id: 2)]));
    }

    // #1552: a copy Windows refuses even the limited-query right on has no exit code: it can neither be read nor ended, and its command line is often lost with it, so its kind is no reason to keep it
    [Theory]
    [InlineData(null, false, true)] // no command line (the WMI row was lost)
    [InlineData(Helper, false, true)]
    [InlineData(Main, false, true)] // even a command line that says main: it is not the process this launcher started
    [InlineData(null, true, false)] // with a window it is a running game
    [InlineData(Main, true, false)]
    public void ACopyWindowsRefusesEveryQueryOnIsStuckUnlessItHasAWindow(string? commandLine, bool window, bool stuck) =>
        Assert.Equal(stuck, Copy(commandLine, window, exit: null).Stuck);

    [Fact]
    public void UnreadableCopiesWithoutAWindowDoNotRefuseAStartButAReadableMainProcessStillDoes()
    {
        Assert.False(ClientCopies.Blocking([Copy(null, exit: null, id: 1), Copy(null, exit: null, id: 2)]));
        Assert.True(ClientCopies.Blocking([Copy(null, exit: null, id: 1), Copy(Main, id: 2)]));
        Assert.True(ClientCopies.Blocking([Copy(null, exit: null, id: 1), Copy(null, window: true, exit: null, id: 2)]));
    }

    [Fact]
    public void TheLogLineSaysWhyACopyIsStuckAndWhyItsRowWasDropped()
    {
        var line = ClientCopies.Describe([Copy(null, exit: null, id: 41) with { NoRow = "WMI lists no row for it" }]);
        Assert.Equal("pid 41 (kind unknown, parent 40, cannot be read or ended: access denied; WMI lists no row for it)", line);
    }

    [Theory]
    [InlineData(Helper, "gpu-process")]
    [InlineData("\"C:\\g\\client.exe\" --type=renderer --lang=en", "renderer")]
    [InlineData(Main, null)]
    [InlineData("client.exe --type=utility", "utility")]
    [InlineData("client.exe x--type=utility", null)]
    [InlineData(null, null)]
    public void TheTypeIsTheSwitchOfABrowserHelper(string? commandLine, string? type) => Assert.Equal(type, Copy(commandLine).Type);

    [Fact]
    public void TheReportNamesEachCopyWithItsTypeParentStartSessionAndState()
    {
        using var temp = new TempDir("resurgence-test-");
        var exe = Path.Combine(temp.Path, "game", "client.exe");
        Files.Touch(exe);
        ClientCopy[] copies =
        [
            Copy(Helper, exit: 0, id: 41) with { Overlays = [] },
            Copy("\"C:\\Users\\Jane Doe\\g\\client.exe\" --type=gpu-process --user-data-dir=C:\\Users\\Jane Doe\\AppData\\x", exit: 259, denied: true, id: 42) with { Overlays = ["DiscordHook.dll (Discord overlay)"] },
            Copy(null, id: 43) with { ExitCode = null, Overlays = null },
        ];
        var d = new Diagnostics(() => new(Path.GetDirectoryName(exe)!, exe), [], "1.2.3", () => [], Path.Combine(temp.Path, "out"), () => [], () => [], () => [], _ => [], clientCopies: _ => copies);

        using var zip = ZipFile.OpenRead(d.Build("manual").Path);
        using var r = new StreamReader(zip.GetEntry("system.txt")!.Open());
        var system = r.ReadToEnd();

        Assert.Contains("Copies of the game running: 3", system);
        Assert.Contains("  pid 41: helper (--type=gpu-process), parent 40, started 2026-12-09 10:11:12Z, session 1, no window, already exiting (exit code 0)", system);
        Assert.Contains("  pid 42: helper (--type=gpu-process), parent 40, started 2026-12-09 10:11:12Z, session 1, no window, running, Windows refuses to end it (access denied)", system);
        Assert.Contains("    overlay modules: DiscordHook.dll (Discord overlay)", system);
        Assert.Contains("    overlay modules: none known", system);
        Assert.Contains("  pid 43: kind unknown, parent 40, started 2026-12-09 10:11:12Z, session 1, no window, state not readable", system);
        Assert.Contains("    overlay modules: not readable", system);
        Assert.Contains("    command line: --type=gpu-process --user-data-dir=C:\\Users\\<user>\\AppData\\x", system); // the exe's path (the player's name in it) is not there, and a path in an argument is scrubbed
        Assert.DoesNotContain("Jane", system);
    }

    [Fact]
    public void TheReportSaysNoCopyRanAndHasNoSectionWithoutTheProbe()
    {
        using var temp = new TempDir("resurgence-test-");
        var exe = Path.Combine(temp.Path, "client.exe");
        Files.Touch(exe);
        Diagnostics Make(Func<string, IReadOnlyList<ClientCopy>>? copies) => new(() => new(temp.Path, exe), [], "1", () => [], Path.Combine(temp.Path, "out" + (copies is null)), () => [], () => [], () => [], _ => [], clientCopies: copies);
        string System(Diagnostics d) { using var z = ZipFile.OpenRead(d.Build("manual").Path); using var r = new StreamReader(z.GetEntry("system.txt")!.Open()); return r.ReadToEnd(); }

        Assert.Contains("Copies of the game running: none", System(Make(_ => [])));
        Assert.DoesNotContain("Copies of the game running", System(Make(null)));
        Assert.Contains("game copies", Make(_ => throw new InvalidOperationException("x")).Build("manual").Missing);
    }

    // the real read, on a stand-in process named like the game: its command line, parent, start and session
    [Fact]
    public void AClientProcessIsReadWithItsTypeParentStartAndSession()
    {
        var probe = Probe();
        using var helper = probe.Start("--type=gpu-process");
        using var main = probe.Start();

        var copies = ClientCopies.Read(probe.Exe);

        var h = Assert.Single(copies, c => c.Id == helper.Id);
        Assert.Equal(("gpu-process", Environment.ProcessId, Process.GetCurrentProcess().SessionId), (h.Type, h.Parent, h.Session));
        Assert.InRange(h.Started!.Value, DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(1));
        Assert.False(h.HasWindow);
        Assert.False(h.Exiting);
        Assert.False(h.EndDenied); // the launcher's own child: it can end it
        Assert.False(h.Stuck);
        Assert.Null(Assert.Single(copies, c => c.Id == main.Id).Type);
        Assert.True(ClientCopies.Blocking(copies));
        Assert.Empty(ClientCopies.Read(null));
    }

    [Fact]
    public void WindowsRefusingTheRightToEndAProcessIsAccessDeniedAndOurOwnChildIsNot()
    {
        using var child = Probe().Start();
        Assert.False(ClientCopies.TerminateDenied(child.Id));
        Assert.True(ClientCopies.TerminateDenied(4)); // the System process: no user may end it
    }

    [Fact]
    public void AnEndedProcessThatIsStillHeldHasAnExitCodeAndARunningOneDoesNot()
    {
        using var p = Probe().Start();
        Assert.Equal(259u, ClientCopies.ExitCodeOf(p.Id)); // still active
        p.Kill();
        p.WaitForExit(5000);
        Assert.NotEqual(259u, ClientCopies.ExitCodeOf(p.Id)); // the handle this test holds keeps the ended process readable
        Assert.Null(ClientCopies.ExitCodeOf(int.MaxValue)); // not a process
    }

    // the stuck copy of the issue as far as it can be stood in for: a windowless browser helper that the launcher is refused the right to end (access denied), running beside a game that starts.
    // Windows' answer is fed through the seam: what a PC grants depends on its rights (the CI runner's administrator can end anything), the decision must not
    [Fact]
    public void AWindowlessHelperWindowsWillNotLetTheLauncherEndBlocksNothingAndANewGameStartsAndRunsWithItThere()
    {
        var probe = Probe();
        using var stuck = probe.Start("--type=gpu-process");
        Func<int, bool> denied = id => id == stuck.Id;
        var log = new LogLines();
        try
        {
            var copy = Assert.Single(ClientCopies.Read(probe.Exe, endDenied: denied));
            Assert.True(copy is { Type: "gpu-process", EndDenied: true, HasWindow: false, Stuck: true } && !copy.Exiting, copy.ToString());
            Assert.True(GameFiles.ClientRunning(probe.Exe)); // Windows lists it: this is what refused every Play
            Assert.False(GameFiles.ClientBlocks(probe.Exe, log, denied));
            Assert.Single(log.Seen, l => l.StartsWith("Only copies of the game that cannot keep it from starting are left") && l.Contains($"pid {stuck.Id} (helper gpu-process, parent {Environment.ProcessId}, cannot be ended: access denied)"));

            // Play: no 20 s wait, no left-over refusal; the game it would start (a stand-in: the exe is not the game) then runs beside the stuck copy
            var started = new List<ProcessStartInfo>();
            var b = new LauncherBridge(() => new(Path.GetDirectoryName(probe.Exe)!, probe.Exe), new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), GameFiles.ClientRunning, i => { started.Add(i); return LauncherFakes.Alive(); }, LauncherFakes.Signed, null,
                processes: GameFiles.ClientProcesses, blocks: e => GameFiles.ClientBlocks(e, log, denied), poll: TimeSpan.FromMilliseconds(1), leftOverWithin: TimeSpan.FromSeconds(30));
            var waited = Stopwatch.StartNew();
            Assert.True(b.StartGame("srv://x").Ok);
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), "a stuck copy is not waited for");
            Assert.Single(started);
            using var game = probe.Start();
            var running = ClientCopies.Read(probe.Exe, endDenied: denied);
            Assert.Equal(2, running.Count);
            Assert.Contains(running, c => c.Id != stuck.Id && c.Type is null && !c.Exiting && !c.Stuck); // the new game: the game itself, running
            Assert.True(GameFiles.ClientBlocks(probe.Exe, log, denied)); // and it is a reason to refuse again
        }
        finally { stuck.Kill(true); }
    }

    // the main process of the game is never ignored, even when Windows refuses to let the launcher end it (it runs with administrator rights)
    // Windows reuses ids: a WMI row belongs to a process only when both started at the same time
    [Fact]
    public void AWmiRowIsTheProcessesOnlyWhenBothStartedAtTheSameTime()
    {
        var at = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        Assert.True(ClientCopies.SameProcess(at, at.AddMilliseconds(300)));
        Assert.False(ClientCopies.SameProcess(at, at.AddSeconds(30))); // a new process with the id of the helper that went
        Assert.False(ClientCopies.SameProcess(null, at));
        Assert.True(ClientCopies.SameProcess(at, null)); // the process refuses its start (#1552): the row read milliseconds before is kept by id
        Assert.False(ClientCopies.SameProcess(null, null));
        using var p = Probe().Start("--type=gpu-process");
        Assert.True(ClientCopies.SameProcess(Process.GetProcessById(p.Id).StartTime.ToUniversalTime(), GameFiles.StartTime(p))); // the real read
    }

    static ClientCopy Leftover(Process p, DateTime? started) => new(p.Id, 0, "client.exe --type=gpu-process", started, 1, false, ClientCopies.StillActive, false);

    // #1829: a leftover is ended only when its handle's creation time is the one that was read, to the microsecond: no tolerance, no missing time
    [Fact]
    public async Task ALeftOverIsEndedOnlyWhenItsCreationTimeIsExactlyTheOneRead()
    {
        using var p = Probe().Start("--type=gpu-process");
        var created = p.StartTime.ToUniversalTime();
        foreach (var wrong in new DateTime?[] { null, created.AddSeconds(1), created.AddMilliseconds(-1), created.AddMilliseconds(1), created.AddSeconds(-30) })
        {
            Assert.False(await GameFiles.StopCopiesAsync([Leftover(p, wrong)], TimeSpan.FromMilliseconds(50)));
            Assert.False(p.HasExited, $"ended with the time read as {wrong:O}");
        }
        Assert.False(await GameFiles.StopCopiesAsync([Leftover(p, created)], TimeSpan.FromMilliseconds(50)));
        Assert.True(p.WaitForExit(10000));
    }

    // #1829: the leftover is ended alone: a helper that survives the grace period loses no child of its own (a child it started after the game quit is no verified leftover)
    [Fact]
    public async Task EndingASurvivingLeftOverNeverEndsItsChildren()
    {
        var probe = Probe();
        using var parent = Process.Start(new ProcessStartInfo(probe.Exe, "/c ping -n 100 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true })!;
        Process? child = null;
        try
        {
            for (var tries = 0; tries < 100 && child is null; tries++)
            {
                using var search = new System.Management.ManagementObjectSearcher($"SELECT ProcessId FROM Win32_Process WHERE ParentProcessId = {parent.Id}");
                foreach (System.Management.ManagementObject o in search.Get()) using (o) child = Process.GetProcessById(Convert.ToInt32(o["ProcessId"]));
                if (child is null) await Task.Delay(100);
            }
            Assert.NotNull(child);

            await GameFiles.StopCopiesAsync([Leftover(parent, parent.StartTime.ToUniversalTime())], TimeSpan.FromMilliseconds(100));

            Assert.True(parent.WaitForExit(10000));
            Assert.False(child!.HasExited);
        }
        finally
        {
            try { child?.Kill(); } catch (InvalidOperationException) { }
            child?.Dispose();
        }
    }

    [Fact]
    public void AMainProcessWindowsWillNotLetTheLauncherEndStillBlocks()
    {
        var probe = Probe();
        using var main = probe.Start();
        Func<int, bool> denied = _ => true;
        var copy = Assert.Single(ClientCopies.Read(probe.Exe, endDenied: denied));
        Assert.True(copy.Type is null && copy.EndDenied && !copy.Stuck);
        Assert.True(GameFiles.ClientBlocks(probe.Exe, endDenied: denied));
    }

    // the real thing, where this PC can deny it: a process whose security descriptor takes PROCESS_TERMINATE away is read as denied by Windows itself
    [Fact]
    public void AProcessWindowsRefusesTheLauncherToEndIsReadAsDeniedByWindowsItself()
    {
        var probe = Probe();
        using var stuck = probe.Start("--type=gpu-process");
        try
        {
            ProbeProcess.RefuseEnding(stuck);
            Assert.SkipUnless(ClientCopies.TerminateDenied(stuck.Id), "this account may end any process (an administrator with the debug privilege), so the denial cannot be had here");
            var copy = Assert.Single(ClientCopies.Read(probe.Exe));
            Assert.True(copy is { EndDenied: true, Stuck: true }, copy.ToString());
            Assert.False(GameFiles.ClientBlocks(probe.Exe));
        }
        finally { stuck.Kill(true); }
    }

    // #1552 as Windows itself gives it: a process that grants the launcher no right at all (not even PROCESS_QUERY_LIMITED_INFORMATION). Neither exit code nor start can be read, WMI still lists it (without its command line, which it
    // cannot read either): the row is kept by id, so the start and parent are known
    [Fact]
    public void AWindowlessProcessWindowsGrantsNoRightOnIsStuckKeepsItsWmiRowAndBlocksNothing()
    {
        var probe = Probe();
        using var hidden = probe.Start();
        try
        {
            ProbeProcess.RefuseEnding(hidden, everything: true);
            Assert.SkipUnless(ClientCopies.ExitCodeOf(hidden.Id) is null, "this account may open any process (an administrator with the debug privilege), so the denial cannot be had here");
            Assert.True(GameFiles.ClientRunning(probe.Exe)); // a process the launcher cannot open is never taken as ended
            Assert.Single(GameFiles.ClientProcesses(probe.Exe));
            var log = new LogLines();

            var copy = Assert.Single(ClientCopies.Read(probe.Exe));

            Assert.True(copy is { Unreadable: true, HasWindow: false, Stuck: true, NoRow: null } && copy.Started is not null && copy.Parent == Environment.ProcessId, copy.ToString());
            Assert.False(GameFiles.ClientBlocks(probe.Exe, log));
            Assert.Single(log.Seen, l => l.StartsWith("Only copies of the game that cannot keep it from starting are left") && l.Contains($"pid {hidden.Id}") && l.Contains("cannot be read or ended"));
        }
        finally { hidden.Kill(true); }
    }
}
