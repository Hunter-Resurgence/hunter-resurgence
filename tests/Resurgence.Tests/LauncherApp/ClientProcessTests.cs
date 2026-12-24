using System.Diagnostics;
using Resurgence.Launcher;
using Resurgence.Services;

namespace Resurgence.Tests.LauncherApp;

/// <summary>What the launcher does with the game's process, on a stand-in process of its own name (<see cref="ProbeProcess"/>): looking it up, ending it, ending the error-reporting window that holds it, starting and finding it.</summary>
public sealed class ClientProcessTests : IDisposable
{
    readonly List<ProbeProcess> probes = [];

    ProbeProcess Probe(string? name = null, string? folder = null) { var p = new ProbeProcess(name, folder); probes.Add(p); return p; }

    public void Dispose() { foreach (var p in probes) p.Dispose(); }

    static bool Gone(int id)
    {
        try { using var p = Process.GetProcessById(id); return p.HasExited; }
        catch (ArgumentException) { return true; }
    }

    /// <summary>
    /// The child processes of <paramref name="parent"/>, a probe that runs <c>ping</c>, once its ping is there (its console host comes first).
    /// Windows gives a process id out again and leaves it as the parent of the processes the id's last owner started: only what was created after <paramref name="parent"/> is its child, and ends with it.
    /// </summary>
    static List<(int Id, string Name)> Children(int parent)
    {
        using var p = Process.GetProcessById(parent);
        var started = p.StartTime;
        List<(int Id, string Name)> found = [];
        Assert.True(SpinWait.SpinUntil(() =>
        {
            using var s = new System.Management.ManagementObjectSearcher($"SELECT ProcessId, Name, CreationDate FROM Win32_Process WHERE ParentProcessId = {parent}");
            found = [.. s.Get().Cast<System.Management.ManagementObject>().Where(o => o["CreationDate"] is string at && System.Management.ManagementDateTimeConverter.ToDateTime(at) >= started)
                .Select(o => (Convert.ToInt32(o["ProcessId"]), (string)o["Name"]))];
            return found.Any(IsPing);
        }, TimeSpan.FromSeconds(10)), $"no ping among the children: {string.Join(", ", found)}");
        return found;
    }

    static bool IsPing((int Id, string Name) child) => child.Name.Equals("ping.exe", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void ProcessesNamedLikeTheClientExeAreListedWithTheirIdAndStartTimeAndEndedOnesAreNot()
    {
        var probe = Probe();
        Assert.Empty(GameFiles.ClientProcesses(probe.Exe));
        Assert.False(GameFiles.ClientRunning(probe.Exe));
        Assert.Empty(GameFiles.ClientProcesses(null));
        Assert.Empty(GameFiles.ClientProcesses(""));

        using var p = probe.Start();
        var found = Assert.Single(GameFiles.ClientProcesses(probe.Exe));
        Assert.Equal((p.Id, (nint)0), (found.Id, found.Window)); // a console process has no main window
        Assert.InRange(found.Started!.Value, DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(1));
        Assert.True(GameFiles.ClientRunning(probe.Exe));

        p.Kill();
        p.WaitForExit(5000);
        Assert.Empty(GameFiles.ClientProcesses(probe.Exe));
    }

    // the game's browser helpers are its children: ending the game ends them too (by parent, so another game's helpers stay), and Play then needs no wait for leftovers
    [Fact]
    public async Task StoppingTheGameAlsoEndsItsChildProcessesAndNotThoseOfAnotherGame()
    {
        var probe = Probe();
        var info = probe.Info();
        info.Arguments = "/c ping -n 60 127.0.0.1 >nul & rem x";
        using var game = GameProcess.Start(info, null)!;
        var other = probe.Info();
        other.Arguments = "/c ping -n 60 127.0.0.1 >nul & rem y";
        using var foreign = Process.Start(other)!;
        var mine = Children(game.Id);
        var theirs = Children(foreign.Id);

        await GameFiles.StopGameAsync(game, TimeSpan.FromMilliseconds(300));

        Assert.True(Gone(game.Id));
        Assert.All(mine, c => Assert.True(SpinWait.SpinUntil(() => Gone(c.Id), TimeSpan.FromSeconds(10)), $"child {c} still runs"));
        Assert.All(theirs, c => Assert.False(Gone(c.Id)));
        Assert.False(Gone(foreign.Id));
        foreach (var (id, _) in theirs) { using var p = Process.GetProcessById(id); p.Kill(); }
    }

    // Windows refusing the end of a child (an elevated helper) is the same "access denied" as for the game itself: reported, never thrown into Close the game
    [Fact]
    public async Task AChildWindowsRefusesToEndMakesTheStopSayAccessDeniedAndNeverThrows()
    {
        var probe = Probe();
        var info = probe.Info();
        info.Arguments = "/c ping -n 60 127.0.0.1 >nul & rem x";
        var log = new LogLines();
        using var game = GameProcess.Start(info, log)!;
        using var child = Process.GetProcessById(Children(game.Id).First(IsPing).Id); // its handle keeps the right to end it
        ProbeProcess.RefuseEnding(child);
        Assert.SkipUnless(ClientCopies.TerminateDenied(child.Id), "this account may end any process (an administrator with the debug privilege), so the denial cannot be had here");

        Assert.True(await GameFiles.StopGameAsync(game, TimeSpan.FromMilliseconds(300), log));

        Assert.Contains(log.Seen, l => l.StartsWith($"Close the game: the kill of {game.Id} failed for part of its process tree"));
        child.Kill();
        child.WaitForExit(5000);
    }

    // the leftover copies named to it are ended, another process of the same name is not, and a copy whose id went to another process meanwhile is not either
    [Fact]
    public async Task StoppingCopiesEndsOnlyTheOnesNamedAndStillTheProcessThatWasRead()
    {
        var probe = Probe();
        using var a = probe.Start();
        using var b = probe.Start();
        using var c = probe.Start();
        var read = ClientCopies.Read(probe.Exe);
        var (copyA, copyC) = (read.Single(x => x.Id == a.Id), read.Single(x => x.Id == c.Id));

        Assert.False(await GameFiles.StopCopiesAsync([copyA, copyC with { Started = DateTime.UtcNow.AddHours(-5) }], TimeSpan.FromMilliseconds(300))); // C's start time says it is another process by now

        Assert.True(Gone(a.Id));
        Assert.False(Gone(b.Id));
        Assert.False(Gone(c.Id));
    }

    // #1812: a process of the same name that this launcher did not start (another launcher's game) is never ended
    [Fact]
    public async Task StoppingTheGameEndsOnlyThatProcessNotAnotherOfTheSameName()
    {
        var probe = Probe();
        var other = Probe();
        var log = new LogLines();
        using var game = GameProcess.Start(probe.Info(), log)!;
        using var foreign = probe.Start();
        using var bystander = other.Start();

        Assert.False(await GameFiles.StopGameAsync(game, TimeSpan.FromMilliseconds(300), log));

        Assert.True(Gone(game.Id));
        Assert.False(Gone(foreign.Id));
        Assert.False(Gone(bystander.Id));
        Assert.Contains($"Close the game: killed {game.Id}", log.Seen);
        Assert.True(game.Gone);
        Assert.False(await GameFiles.StopGameAsync(game, TimeSpan.Zero)); // gone: nothing to stop
    }

    // #1325: a crashed client stays alive behind Windows' error-reporting window (WerFault.exe -p <id>); the window goes first, then the client
    [Fact]
    public async Task AClientHeldByAnErrorReportingWindowIsEndedWithThatWindowAndAnotherClientIsLeftAlone()
    {
        var client = Probe();
        var free = Probe();
        var reporter = Probe("WerFault"); // found by the name WerFault.exe, as Windows' own
        using var held = client.Start();
        using var running = free.Start();
        using var window = reporter.Start($"-p {held.Id}");
        var log = new LogLines();

        var ended = await GameFiles.EndHeldByErrorReportingAsync([held.Id, running.Id], TimeSpan.FromMilliseconds(300), log);

        Assert.Equal(new[] { held.Id }, ended);
        Assert.True(Gone(held.Id));
        Assert.True(Gone(window.Id));
        Assert.False(Gone(running.Id));
        Assert.Contains(log.Seen, l => l == $"Ended the error-reporting window {window.Id}");
    }

    [Fact]
    public async Task NoClientsOrNoErrorReportingWindowEndsNothing()
    {
        var client = Probe();
        using var p = client.Start();
        Assert.Empty(await GameFiles.EndHeldByErrorReportingAsync([], TimeSpan.Zero));
        Assert.Empty(await GameFiles.EndHeldByErrorReportingAsync([p.Id], TimeSpan.Zero));
        Assert.False(Gone(p.Id));
    }

    [Fact]
    public async Task StoppingTheGameAlsoEndsTheErrorReportingWindowThatHoldsIt()
    {
        var client = Probe();
        var reporter = Probe("WerFault");
        using var game = GameProcess.Start(client.Info(), null)!;
        using var window = reporter.Start($"-p {game.Id}");

        Assert.False(await GameFiles.StopGameAsync(game, TimeSpan.FromMilliseconds(300)));

        Assert.True(Gone(game.Id));
        Assert.True(Gone(window.Id));
    }

    // #1551: the one helper every refusing caller shares: a client held by the error-reporting window is a crashed game and never blocks; it is ended and logged once
    [Fact]
    public void AClientHeldByAnErrorReportingWindowDoesNotBlockAndIsEndedAndLoggedOnce()
    {
        var client = Probe();
        var reporter = Probe("WerFault");
        using var held = client.Start();
        using var window = reporter.Start($"-p {held.Id}");
        var log = new LogLines();

        Assert.False(GameFiles.ClientBlocks(client.Exe, log, reporterAge: TimeSpan.Zero, own: [held.Id]));

        Assert.True(Gone(held.Id) && Gone(window.Id));
        Assert.Single(log.Seen, l => l == $"The client was held by Windows' error reporting, a crashed game: ended pid {held.Id}");
        Assert.False(GameFiles.ClientBlocks(client.Exe, log)); // nothing left: not asked again, not logged again
        Assert.Single(log.Seen, l => l.StartsWith("The client was held by Windows' error reporting"));
    }

    // #1812: a crashed game that this launcher did not start (another launcher's) stays behind its error-reporting window and keeps blocking: only its own launcher cleans it up
    [Fact]
    public void AHeldClientThatIsNotTheLaunchersOwnIsNeitherEndedNorForgotten()
    {
        var client = Probe();
        var reporter = Probe("WerFault");
        using var held = client.Start();
        using var window = reporter.Start($"-p {held.Id}");
        using var mine = client.Start();
        var log = new LogLines();

        Assert.True(GameFiles.ClientBlocks(client.Exe, log, reporterAge: TimeSpan.Zero, own: [mine.Id]));
        Assert.True(GameFiles.ClientBlocks(client.Exe, log, reporterAge: TimeSpan.Zero));

        Assert.False(Gone(held.Id) || Gone(window.Id) || Gone(mine.Id));
        Assert.DoesNotContain(log.Seen, l => l.StartsWith("The client was held by Windows' error reporting"));
    }

    // a window that has just appeared is still collecting what the problem report reads: callers that are no player's action leave it, and its game blocks for now
    [Fact]
    public void AnErrorReportingWindowIsEndedOnlyOnceItHasRunForTheMinimumAge()
    {
        var client = Probe();
        var reporter = Probe("WerFault");
        using var held = client.Start();
        using var window = reporter.Start($"-p {held.Id}");

        Assert.True(GameFiles.ClientBlocks(client.Exe, own: [held.Id])); // the default age is 10 s
        Assert.False(Gone(held.Id) || Gone(window.Id));
        Assert.False(GameFiles.ClientBlocks(client.Exe, reporterAge: TimeSpan.FromMilliseconds(1), own: [held.Id])); // old enough by now
        Assert.True(Gone(held.Id) && Gone(window.Id));
    }

    [Fact]
    public void ARunningClientBlocksAndIsLeftAloneAndNoClientBlocksNothing()
    {
        var client = Probe();
        Assert.False(GameFiles.ClientBlocks(client.Exe));
        Assert.False(GameFiles.ClientBlocks(null));
        using var running = client.Start();
        using var otherReporter = Probe("WerFault").Start($"-p {running.Id + 1}"); // another process's window: no hold
        Assert.True(GameFiles.ClientBlocks(client.Exe));
        Assert.False(Gone(running.Id));
    }

    [Fact]
    public void AnUnknownExeIsStartedAsItIsAndItsProcessCanBeRead()
    {
        var probe = Probe();
        var log = new LogLines();
        using var game = GameProcess.Start(probe.Info(), log)!;
        Assert.True(game.Id > 0);
        Assert.False(game.WindowVisible());
        Assert.Null(game.ExitCode());
        Assert.False(game.Gone);
        Assert.True(game.Memory!()!.Value.Private > 0);
        Assert.Contains(log.Seen, l => l.StartsWith("The game's patches are not applied, the game starts without them: not the known exe"));

        using (var ended = Process.GetProcessById(game.Id)) { ended.Kill(); ended.WaitForExit(5000); }
        Assert.NotNull(game.ExitCode());
        Assert.True(game.Gone);
    }

    // #1836: a start that fails leaves no dump of an earlier hung game for its report
    [Fact]
    public void AStartThatFailsAlsoDeletesTheRecordOfAnEarlierHungGame()
    {
        var folder = Directory.CreateDirectory(LauncherProfile.Current.DataDir).FullName;
        var dump = Path.Combine(folder, "hang-999999999.dmp");
        File.WriteAllText(dump, "MDMP");
        Assert.Null(GameProcess.Start(new ProcessStartInfo(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe")), null));
        Assert.False(File.Exists(dump));
    }

    [Fact]
    public void AnExeThatCannotStartGivesNoProcessAndTheWindowsError()
    {
        var log = new LogLines();
        GameProcess.StartError = 0;
        Assert.Null(GameProcess.Start(new ProcessStartInfo(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe")), log));
        Assert.Equal(2, GameProcess.StartError); // ERROR_FILE_NOT_FOUND
        Assert.Contains(log.Seen, l => l.StartsWith("Process.Start failed: Windows error 2"));

        using var dir = new TempDir("notexe-");
        var text = Path.Combine(dir.Path, "client.exe");
        File.WriteAllText(text, "this is not a program");
        Assert.Null(GameProcess.Start(new ProcessStartInfo(text), log));
        Assert.Contains(GameProcess.StartError, new[] { 193, 216 }); // a bad exe format: Windows says which of its two errors
    }
}
