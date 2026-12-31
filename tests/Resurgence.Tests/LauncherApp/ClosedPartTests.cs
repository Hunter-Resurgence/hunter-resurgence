using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using ClosedOutcome = Resurgence.Launcher.HrCore.ClosedOutcome;
using ClosedState = Resurgence.Launcher.HrCore.ClosedState;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's side of the closed part: what is checked before a start, what is remembered of a failure and the second start without it.</summary>
public class ClosedPartTests
{
    /// <summary>A file Windows accepts the signature of, standing for both the launcher and its closed part: .NET's own core library.</summary>
    static readonly string Signed = typeof(object).Assembly.Location;

    /// <summary>A launcher folder whose hr_core expects a closed part (or not), with <paramref name="file"/> as that part.</summary>
    static (ClosedPart Part, string File) Folder(TempDir dir, Prefs prefs, LogLines? log = null, byte[]? file = null, bool expects = true, string version = "1.2.3", string? own = null, Func<string, int>? verify = null)
    {
        var core = HrCoreTests.Dll(dir, expects ? "closed_expected" : "init");
        var path = Path.Combine(dir.Path, ClosedPart.Dll);
        if (file is not null) System.IO.File.WriteAllBytes(path, file);
        // an unsigned launcher (this test's own assembly) checks no signature
        return (new(prefs, () => { }, version, log, core, own ?? typeof(ClosedPartTests).Assembly.Location) { Verify = verify }, path);
    }

    [Fact]
    public void ALauncherThatExpectsNoneLoadsNoneWhateverLiesThereAndSaysSoOnlyWhenOneDoes()
    {
        using var dir = new TempDir("closed-");
        var (log, prefs) = (new LogLines(), new Prefs());
        var (part, file) = Folder(dir, prefs, log, expects: false);
        Assert.Null(part.Open());
        Assert.Equal((null, null, 0), (part.Last, part.Summary, log.Seen.Count));

        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.Null(part.Open());
        Assert.Equal(ClosedState.NotExpected, part.Last?.State);
        Assert.Null(part.TakeReport(DateTimeOffset.UtcNow));  // nothing for the server from such a launcher
        Assert.Null(prefs.ClosedFailed);
    }

    [Fact]
    public void AFileThatIsNotThereIsSaidAndCountedAsMissingAndNotRemembered()
    {
        using var dir = new TempDir("closed-");
        var prefs = new Prefs();
        var (part, _) = Folder(dir, prefs);
        Assert.Null(part.Open());
        Assert.Equal(ClosedState.Missing, part.Last?.State);
        Assert.Equal("missing", part.TakeReport(DateTimeOffset.UtcNow)?.Value);
        Assert.Null(prefs.ClosedFailed);
    }

    [Theory]
    [InlineData("unsigned")]
    [InlineData("changed after signing")]
    public void ASignedLauncherRefusesAFileThatIsNotSignedAsItIsAndTriesItNoMore(string how)
    {
        using var dir = new TempDir("closed-");
        var bytes = File.ReadAllBytes(how == "unsigned" ? typeof(ClosedPartTests).Assembly.Location : Signed);
        if (how != "unsigned") bytes[0x2000] ^= 1;
        var (log, prefs) = (new LogLines(), new Prefs());
        var (part, _) = Folder(dir, prefs, log, bytes, own: Signed);

        Assert.Null(part.Open());
        Assert.Equal(ClosedState.BadSignature, part.Last?.State);
        Assert.Contains(log.Seen, l => l.StartsWith("The game's closed fixes part is not accepted (signature: "));
        Assert.NotNull(prefs.ClosedFailed);

        Assert.Null(part.Open());
        Assert.Equal(ClosedState.LeftOut, part.Last?.State);
        Assert.Equal("failed", part.TakeReport(DateTimeOffset.UtcNow)?.Value);
    }

    // the file's signature holds, so only the comparison with the launcher's signer refuses it
    [Fact]
    public void AFileSignedBySomeoneElseIsRefusedForGood()
    {
        using var dir = new TempDir("closed-");
        var prefs = new Prefs();
        // a library of the launcher's folder that another certificate signed than .NET's own
        var (part, _) = Folder(dir, prefs, file: File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Microsoft.Web.WebView2.Core.dll")), own: Signed);
        Assert.Null(part.Open());
        Assert.Equal(new ClosedOutcome(ClosedState.BadSignature, "it is signed by someone else"), part.Last);
        Assert.NotNull(prefs.ClosedFailed);
    }

    // what this PC cannot say yet says nothing about the file: it is left out for that start and checked again at the next
    [Theory]
    [InlineData("the root is not known yet")]
    [InlineData("the launcher's own file cannot be read")]
    public void AnAnswerThatMayDifferLaterLeavesTheFileOutForThatStartOnly(string why)
    {
        using var dir = new TempDir("closed-");
        var own = Path.Combine(dir.Path, "launcher.dll");
        File.Copy(Signed, own);
        var (log, prefs) = (new LogLines(), new Prefs());
        var locked = why == "the launcher's own file cannot be read";
        var (part, file) = Folder(dir, prefs, log, File.ReadAllBytes(Signed), own: own, verify: locked ? null : _ => -2146762487);  // CERT_E_UNTRUSTEDROOT
        using (locked ? new FileStream(own, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            Assert.Null(part.Open());
        Assert.Equal(ClosedState.BadSignature, part.Last?.State);
        Assert.StartsWith("The game's closed fixes part is not accepted (signature: ", Assert.Single(log.Seen));
        Assert.Null(prefs.ClosedFailed);

        using var later = Folder(dir, prefs, own: own).Part.Open();
        Assert.NotNull(later);
    }

    [Fact]
    public void AFileSignedAsTheLauncherIsAcceptedAndCannotBeSwappedWhileTheStartHoldsIt()
    {
        using var dir = new TempDir("closed-");
        var (part, file) = Folder(dir, new Prefs(), file: File.ReadAllBytes(Signed), own: Signed);
        using (var held = part.Open())
        {
            Assert.NotNull(held);
            Assert.Throws<IOException>(() => File.WriteAllBytes(file, [1]));
            using var read = File.OpenRead(file);  // as the game's loader reads it
        }
        File.WriteAllBytes(file, [1]);
    }

    [Fact]
    public void AFailureHoldsForThisLauncherVersionAndThisFileOnly()
    {
        using var dir = new TempDir("closed-");
        var prefs = new Prefs();
        var (part, file) = Folder(dir, prefs, file: [1, 2, 3]);
        using (var held = part.Open()) held!.Ended(new(ClosedState.LoadFailed, "Windows error 1114"));
        Assert.Equal("could not be loaded (Windows error 1114)", part.Summary);
        Assert.Equal("failed in an earlier run: could not be loaded (Windows error 1114)", Folder(dir, prefs).Part.Summary);

        var log = new LogLines();
        var again = Folder(dir, prefs, log).Part;
        Assert.Null(again.Open());
        Assert.Equal(["The game's closed fixes part is left out for this file, it failed before: could not be loaded (Windows error 1114)"], log.Seen);

        using (var newVersion = Folder(dir, prefs, version: "1.2.4").Part.Open()) Assert.NotNull(newVersion);
        File.WriteAllBytes(file, [1, 2, 3, 4]);  // repaired
        using (var repaired = Folder(dir, prefs).Part.Open()) Assert.NotNull(repaired);
    }

    [Fact]
    public void TheServerHearsOnceAUtcDayAndLauncherVersionHowItDid()
    {
        using var dir = new TempDir("closed-");
        var prefs = new Prefs();
        var (part, _) = Folder(dir, prefs, file: [1]);
        var day = new DateTimeOffset(2026, 3, 1, 23, 30, 0, TimeSpan.Zero);
        Assert.Null(part.TakeReport(day));  // no start yet
        using (var held = part.Open()) held!.Ended(new(ClosedState.Ran));
        Assert.Null(prefs.ClosedFailed);
        var first = part.TakeReport(day)!;
        Assert.Equal("ran", first.Value);
        Assert.Null(part.TakeReport(day));  // on its way
        part.ReportAnswered(first, false);
        var again = part.TakeReport(day)!;  // the server did not count it
        Assert.Equal(first, again);
        part.ReportAnswered(again, true);
        Assert.Null(part.TakeReport(day.ToOffset(TimeSpan.FromHours(2))));  // the same UTC day
        var next = part.TakeReport(day.AddHours(1))!;
        Assert.Equal("ran", next.Value);
        part.ReportAnswered(next, true);
        var newer = Folder(dir, prefs, version: "1.2.4").Part;
        using (var held = newer.Open()) held!.Ended(new(ClosedState.Ran));
        Assert.Equal("ran", newer.TakeReport(day.AddHours(1))?.Value);
    }

    // a start before and one after UTC midnight, both reports on their way: each answer is about its own day
    [Fact]
    public void AnAnswerThatComesAfterTheNextDaysReportLeftDoesNotTouchThatDay()
    {
        using var dir = new TempDir("closed-");
        var prefs = new Prefs();
        var (part, _) = Folder(dir, prefs, file: [1]);
        var before = new DateTimeOffset(2026, 3, 1, 23, 59, 58, TimeSpan.Zero);
        var after = before.AddSeconds(4);
        using (var held = part.Open()) held!.Ended(new(ClosedState.Ran));
        var old = part.TakeReport(before)!;
        var first = part.TakeReport(after)!;

        part.ReportAnswered(old, true);  // counted, but it says nothing of the new day
        Assert.Null(prefs.ClosedReported);
        Assert.Null(part.TakeReport(after));  // whose report is still on its way
        part.ReportAnswered(first, false);
        var again = part.TakeReport(after)!;
        part.ReportAnswered(old, false);
        Assert.Null(part.TakeReport(after));
        part.ReportAnswered(again, true);
        Assert.Equal(again.Day, prefs.ClosedReported);
        Assert.Null(part.TakeReport(after));
    }

    // exactly one more start without it, with the same launch answer, after a crash or a hang; a load failure needs none: the game of that start runs
    [Theory]
    [InlineData("Crashed", 2)]
    [InlineData("Hung", 2)]
    [InlineData("LoadFailed", 1)]
    public void AStartTheClosedPartEndedIsDoneOnceMoreWithoutItAndTheNextStartsLeaveItOut(string how, int tries)
    {
        using var dir = new TempDir("closed-");
        var exe = Path.Combine(dir.Path, "client.exe");
        File.WriteAllText(exe, "");
        var state = Enum.Parse<ClosedState>(how);
        var (log, prefs, history) = (new LogLines(), new Prefs(), new RunHistory(Path.Combine(dir.Path, "runs.json")));
        var (part, _) = Folder(dir, prefs, log, [1]);
        var starts = new List<(GameLaunch Launch, bool Loads)>();
        var bridge = new LauncherBridge(() => new(dir.Path, exe), new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), _ => false, _ => throw new InvalidOperationException("every start is direct"),
            LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), history: history, startWithSteam: () => false, log: log, closed: part,
            direct: new(new Prefs { DirectHost = "play.example.test" }, () => { }, "game.example.test", _ => KnownExe.Sha256),
            startDirect: (_, _, launch, _) =>
            {
                starts.Add((launch, GameProcess.LoadClosed));
                GameProcess.Closed = GameProcess.LoadClosed ? new ClosedOutcome(state) : null;
                return GameProcess.LoadClosed && state != ClosedState.LoadFailed ? new(null, "the game was ended") : new(new GameProcess(() => true, () => null) { Id = starts.Count });
            });
        var answer = new GameLaunch("srv://x", new byte[16], "launch-1");

        Assert.Null(bridge.StartGame(answer).Error);
        Assert.Equal(tries, starts.Count);
        Assert.All(starts, s => Assert.Same(answer, s.Launch));
        Assert.Equal(tries == 2 ? [true, false] : [true], starts.Select(s => s.Loads));
        Assert.Equal(("1.2.3", HrCore.Describe(new(state))), (prefs.ClosedFailed?.Version, prefs.ClosedFailed?.Why));
        Assert.Equal("failed", bridge.TakeClosedReport()?.Value);
        // the ended game is not told as a refusal of the host patch
        Assert.DoesNotContain(log.Seen, l => l.Contains("refused", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(history.Load(), r => r.HostPatch?.StartsWith("refused", StringComparison.Ordinal) == true);

        starts.Clear();
        Assert.Null(bridge.StartGame(answer).Error);
        Assert.False(Assert.Single(starts).Loads);
        Assert.Equal(ClosedState.LeftOut, part.Last?.State);
    }
}
