using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Velopack.Locators;
using ClosedOutcome = Resurgence.Launcher.HrCore.ClosedOutcome;
using ClosedState = Resurgence.Launcher.HrCore.ClosedState;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's side of the closed part: what is checked before a start, what is remembered of a failure and the second start without it.</summary>
public class ClosedPartTests
{
    /// <summary>A file Windows accepts the signature of, standing for both the launcher and its closed part: .NET's own core library.</summary>
    static readonly string Signed = typeof(object).Assembly.Location;

    /// <summary>A launcher folder whose hr_core expects a closed part (or not), with <paramref name="file"/> as that part.</summary>
    static (ClosedPart Part, string File) Folder(TempDir dir, Prefs prefs, LogLines? log = null, byte[]? file = null, bool expects = true, string version = "1.2.3", string? own = null, Func<string, int>? verify = null, Func<DateTimeOffset>? now = null)
    {
        var core = HrCoreTests.Dll(dir, expects ? "closed_expected" : "init");
        var path = Path.Combine(dir.Path, ClosedPart.Dll);
        if (file is not null) System.IO.File.WriteAllBytes(path, file);
        // an unsigned launcher (this test's own assembly) checks no signature
        return (new(prefs, () => true, version, log, core, own ?? typeof(ClosedPartTests).Assembly.Location) { Verify = verify, Now = now ?? (() => Noon) }, path);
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
        Assert.Equal(["The game's closed fixes part is left out for this file, it failed before: could not be loaded (Windows error 1114); off until 2026-03-02 00:00 UTC"], log.Seen);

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

    // a game ended for its content's species says what helps: the closed part, which loads them, when that is missing or is left out after a crash or a hang
    [Theory]
    [InlineData(true, null, "Launch.SpeciesFixes")]
    [InlineData(false, null, "Launch.SpeciesPart")]
    [InlineData(true, ClosedState.Crashed, "Launch.SpeciesPart")]
    [InlineData(true, ClosedState.Hung, "Launch.SpeciesPart")]
    public void AGameEndedForItsSpeciesNamesTheClosedPartWhenThatDoesNotWork(bool there, ClosedState? failed, string text)
    {
        using var dir = new TempDir("closed-");
        var exe = Path.Combine(dir.Path, "client.exe");
        File.WriteAllText(exe, "");
        var prefs = new Prefs { ClosedFailed = failed is { } how ? new("1.2.3", Sha(Release).ToLowerInvariant(), HrCore.Describe(new(how)), Noon.UtcDateTime.ToString("yyyy-MM-dd"), Noon) : null };
        var (part, _) = Installed(dir, prefs, there ? Release : null);
        var bridge = new LauncherBridge(() => new(dir.Path, exe), new MockLauncherBridge(NullLogger<MockLauncherBridge>.Instance), _ => false, _ => throw new InvalidOperationException("every start is direct"),
            LauncherFakes.Signed, null, poll: TimeSpan.FromMilliseconds(1), startWithSteam: () => false, closed: part,
            direct: new(new Prefs { DirectHost = "play.example.test" }, () => { }, "game.example.test", _ => KnownExe.Sha256),
            startDirect: (_, _, _, _) => new(null, HrCore.SpeciesRefused));

        Assert.Equal(text, bridge.StartGame("srv://x").Error);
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
        var now = Noon;
        var (part, _) = Folder(dir, prefs, log, [1], now: () => now);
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

        // a day later the start tries it once more, and again does without it when that fails
        now = Noon.AddHours(24);
        starts.Clear();
        Assert.Null(bridge.StartGame(answer).Error);
        Assert.Equal(tries == 2 ? [true, false] : [true], starts.Select(s => s.Loads));
        Assert.Equal(tries == 2, prefs.ClosedFailed?.Again);
    }

    // ── the file is fetched again from the installed version's package, and a failed one is tried again ──

    static readonly byte[] Release = [1, 2, 3, 4];
    static readonly DateTimeOffset Noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    /// <summary>A full package as Velopack keeps it, with <paramref name="closed"/> as its closed file (null: it holds none).</summary>
    static string Package(TempDir dir, byte[]? closed)
    {
        var path = Path.Combine(dir.Path, $"full-{Guid.NewGuid():N}.nupkg");
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        zip.CreateEntry("lib/app/hr_core.dll");
        if (closed is not null)
        {
            using var entry = zip.CreateEntry("lib/app/" + ClosedPart.Dll).Open();
            entry.Write(closed);
        }
        return path;
    }

    /// <summary>A launcher built with <paramref name="release"/> as its closed file, installed with <paramref name="package"/>, whose folder holds <paramref name="file"/>.</summary>
    static (ClosedPart Part, string File) Installed(TempDir dir, Prefs prefs, byte[]? file = null, string? package = null, byte[]? release = null, LogLines? log = null, Func<DateTimeOffset>? now = null, string version = "1.2.3", string? own = null, Func<string, int>? verify = null, Func<bool>? save = null)
    {
        var core = HrCoreTests.Dll(dir, "closed_expected");
        var path = Path.Combine(dir.Path, ClosedPart.Dll);
        if (file is not null) System.IO.File.WriteAllBytes(path, file);
        return (new(prefs, save ?? (() => true), version, log, core, own ?? typeof(ClosedPartTests).Assembly.Location) { Expected = Sha(release ?? Release), Package = () => package, Now = now ?? (() => Noon), Verify = verify }, path);
    }

    static string[] Left(TempDir dir) => [.. Directory.GetFiles(dir.Path, "*.part").Select(f => Path.GetFileName(f))];

    static readonly string Fetched = "The game's closed fixes part was fetched again from this version's package";

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    public void AMissingOrChangedFileIsFetchedFromThePackageAndLoaded(string how)
    {
        using var dir = new TempDir("closed-");
        var (log, prefs) = (new LogLines(), new Prefs());
        var (part, file) = Installed(dir, prefs, how == "changed" ? [9] : null, Package(dir, Release), log: log);
        using (var held = part.Open()) Assert.NotNull(held);
        Assert.Equal(Release, File.ReadAllBytes(file));
        Assert.Contains(Fetched, log.Seen);
        Assert.Empty(Left(dir));
        Assert.False(part.Broken());
    }

    // nothing was written, so the day is not used up: the next start tries again, and a reason that stays is logged once
    [Theory]
    [InlineData("no package")]
    [InlineData("not in the package")]
    [InlineData("another file in the package")]
    [InlineData("package held")]
    public void APackageThatDoesNotGiveTheReleasesFileLeavesThingsAsTheyWere(string how)
    {
        using var dir = new TempDir("closed-");
        var (log, prefs) = (new LogLines(), new Prefs());
        var package = how switch { "not in the package" => Package(dir, null), "another file in the package" => Package(dir, [7, 7]), "package held" => Package(dir, Release), _ => Path.Combine(dir.Path, "gone.nupkg") };
        var (part, file) = Installed(dir, prefs, package: package, log: log);
        using (how == "package held" ? new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            Assert.Null(part.Open());
            Assert.Null(part.Open());
            Assert.Equal(ClosedState.Missing, part.Last?.State);
            Assert.False(File.Exists(file));
            Assert.Single(log.Seen, l => l.StartsWith("The game's closed fixes part was not fetched again: "));
            Assert.Empty(Left(dir));
            Assert.True(part.Broken());
        }
        File.Copy(Package(dir, Release), package, overwrite: true);
        Assert.False(part.Broken());
        Assert.Equal(Release, File.ReadAllBytes(file));
    }

    // the right bytes by their SHA-256, signed by another than the launcher
    [Fact]
    public void APackagesFileThatSomeoneElseSignedIsNotPutInPlace()
    {
        using var dir = new TempDir("closed-");
        var log = new LogLines();
        var theirs = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Microsoft.Web.WebView2.Core.dll"));
        var (part, file) = Installed(dir, new Prefs(), [9], Package(dir, theirs), theirs, log, own: Signed);
        Assert.Null(part.Open());
        Assert.Equal([9], File.ReadAllBytes(file));
        Assert.Contains("The game's closed fixes part was not fetched again: it is signed by someone else", log.Seen);
        Assert.Empty(Left(dir));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    public void AFolderThatCannotBeWrittenIsLeftAsItIs(string how)
    {
        using var dir = new TempDir("closed-");
        using var packages = new TempDir("closed-");
        var log = new LogLines();
        var (part, file) = Installed(dir, new Prefs(), how == "changed" ? [9] : null, Package(packages, Release), log: log);
        var folder = new DirectoryInfo(dir.Path);
        var deny = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var rights = folder.GetAccessControl();
        rights.AddAccessRule(deny);
        folder.SetAccessControl(rights);
        try { Assert.Null(part.Open()); }
        finally
        {
            rights.RemoveAccessRule(deny);
            folder.SetAccessControl(rights);
        }
        // the refused writing used up the day: an antivirus that refuses it is not asked again at every start
        Assert.Null(part.Open());
        Assert.Equal(how == "changed", File.Exists(file));
        if (how == "changed") Assert.Equal([9], File.ReadAllBytes(file));
        Assert.Single(log.Seen, l => l.StartsWith("The game's closed fixes part was not fetched again: "));
        Assert.Empty(Left(dir));
    }

    // the launcher knows its own file's SHA-256: another one is not loaded, signed by the launcher's signer or not
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatIsNotTheReleasesIsNeverLoaded(bool signed)
    {
        using var dir = new TempDir("closed-");
        var (part, _) = Installed(dir, new Prefs(), signed ? File.ReadAllBytes(Signed) : [9], own: signed ? Signed : null);
        Assert.Null(part.Open());
        Assert.Equal(new(ClosedState.LoadFailed, "it is not this launcher's file"), part.Last);
        Assert.True(part.Broken());
    }

    // a certificate Windows cannot check yet: told after a reopening too, not kept as the file's failure, and over once Windows accepts the file
    [Fact]
    public void ARefusalIsToldByALauncherOpenedAgainOnlyAsLongAsItHolds()
    {
        using var dir = new TempDir("closed-");
        var (prefs, release, answer) = (new Prefs(), File.ReadAllBytes(Signed), unchecked((int)0x800B0109));
        var (first, _) = Installed(dir, prefs, release, release: release, own: Signed, verify: _ => answer);
        Assert.Null(first.Open());
        Assert.Equal(ClosedState.BadSignature, first.Last?.State);
        var (again, _) = Installed(dir, prefs, release: release, own: Signed, verify: _ => answer);
        Assert.True(again.Broken());
        Assert.Null(prefs.ClosedFailed);
        answer = 0;
        Assert.False(first.Broken());
        using var held = again.Open();
        Assert.NotNull(held);
    }

    [Fact]
    public void ABlockedReleaseFileThatChangedIsFetchedAndTriedAtOnce()
    {
        using var dir = new TempDir("closed-");
        var (part, file) = Installed(dir, new Prefs(), Release, Package(dir, Release));
        using (var held = part.Open()) held!.Ended(new(ClosedState.LoadFailed, "Windows error 1114"));
        File.WriteAllBytes(file, [5]);
        using var again = part.Open();
        Assert.NotNull(again);
        Assert.Equal(Release, File.ReadAllBytes(file));
    }

    [Fact]
    public void TheDefaultPackageIsTheInstalledVersionsFullOne()
    {
        var installed = new TestVelopackLocator("AnApp", "1.2.3-rc.1+build", @"C:\app\packages");
        Assert.Equal(@"C:\app\packages\AnApp-1.2.3-rc.1-full.nupkg", ClosedPart.PackageOf(installed));
        Assert.Null(ClosedPart.PackageOf(null));
    }

    // the release's build puts the file's SHA-256 where the launcher reads it (check-closed.ps1 looks at the built one)
    [Fact]
    public async Task TheBuildPutsTheClosedFilesSha256InTheLauncher()
    {
        using var dir = new TempDir("closed-");
        var file = Path.Combine(dir.Path, ClosedPart.Dll);
        File.WriteAllBytes(file, Release);
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "msbuild", Repo.Path("src", "Launcher", "Resurgence.Launcher.csproj"), "-nologo", "-t:ExpectHrClosed", "-getItem:AssemblyAttribute", "-p:HR_CLOSED_DLL=" + file },
            RedirectStandardOutput = true,
        };
        using var msbuild = Process.Start(start)!;
        var said = await msbuild.StandardOutput.ReadToEndAsync();
        await msbuild.WaitForExitAsync();
        using var items = JsonDocument.Parse(said);
        var held = items.RootElement.GetProperty("Items").GetProperty("AssemblyAttribute").EnumerateArray().Single(a => a.GetProperty("_Parameter1").GetString() == "HrClosedSha256");
        Assert.Equal(Sha(Release), held.GetProperty("_Parameter2").GetString(), ignoreCase: true);
    }

    // an antivirus that removes the file again would tell the player at every start otherwise
    [Fact]
    public void TheFileIsFetchedOnceADay()
    {
        using var dir = new TempDir("closed-");
        var (prefs, now) = (new Prefs(), Noon);
        var (part, file) = Installed(dir, prefs, package: Package(dir, Release), now: () => now);
        using (var held = part.Open()) Assert.NotNull(held);
        File.Delete(file);
        Assert.Null(part.Open());
        Assert.Equal(ClosedState.Missing, part.Last?.State);
        Assert.False(File.Exists(file));
        now = Noon.AddDays(1);
        using (var held = part.Open()) Assert.NotNull(held);
    }

    [Theory]
    [InlineData("LoadFailed")]
    [InlineData("BadSignature")]
    public void ABlockedFileIsLeftOutForTheDayAndTriedTheNextOne(string how)
    {
        using var dir = new TempDir("closed-");
        var (prefs, now) = (new Prefs(), Noon);
        var (part, _) = Installed(dir, prefs, Release, now: () => now);
        using (var held = part.Open()) held!.Ended(new(Enum.Parse<ClosedState>(how), "why"));
        now = Noon.AddHours(11);
        Assert.Null(part.Open());
        Assert.Equal(ClosedState.LeftOut, part.Last?.State);
        Assert.True(part.Broken());
        now = Noon.AddHours(12);  // the next UTC day
        using (var held = part.Open())
        {
            Assert.NotNull(held);
            held.Ended(new(ClosedState.Ran));
        }
        Assert.Null(prefs.ClosedFailed);
        Assert.False(part.Broken());
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("gone and back")]
    public void ABlockedFileThatChangedOnDiskIsTriedAtOnce(string how)
    {
        using var dir = new TempDir("closed-");
        var (part, file) = Folder(dir, new Prefs(), file: Release);
        using (var held = part.Open()) held!.Ended(new(ClosedState.LoadFailed, "Windows error 1114"));
        if (how == "changed") File.WriteAllBytes(file, [5]);
        else
        {
            File.Delete(file);
            Assert.Null(part.Open());
            File.WriteAllBytes(file, Release);
        }
        using var again = part.Open();
        Assert.NotNull(again);
    }

    [Theory]
    [InlineData("Crashed")]
    [InlineData("Hung")]
    public void AFileThatCrashedOrHungIsTriedOnceMoreOnALaterDayAndFailingThenNeverByThisVersion(string how)
    {
        using var dir = new TempDir("closed-");
        var (prefs, now) = (new Prefs(), Noon);
        var (part, file) = Installed(dir, prefs, Release, Package(dir, Release), now: () => now);
        var failed = new ClosedOutcome(Enum.Parse<ClosedState>(how), "last fix reported: a");
        using (var held = part.Open()) held!.Ended(failed);
        Assert.False(part.Broken());  // nothing the player could do about it

        // not within 24 hours, whatever the day, and a clock set back brings no try either
        foreach (var at in new[] { Noon.AddHours(12.5), Noon.AddHours(23.9), Noon.AddDays(-30) })
        {
            now = at;
            Assert.Null(part.Open());
            Assert.Equal(ClosedState.LeftOut, part.Last?.State);
        }

        now = Noon.AddDays(1);
        using (var held = part.Open()) held!.Ended(failed);
        now = Noon.AddDays(30);
        Assert.Null(part.Open());
        Assert.Equal(ClosedState.LeftOut, part.Last?.State);
        File.Delete(file);  // gone and fetched again: still the file that crashed
        Assert.Null(part.Open());
        Assert.Equal((ClosedState.LeftOut, true), (part.Last!.State, File.Exists(file)));
        // another file that fails does not make the crash forgotten
        using (var other = Folder(dir, prefs, file: [5]).Part.Open()) other!.Ended(new(ClosedState.LoadFailed, "Windows error 5"));
        File.WriteAllBytes(file, Release);
        Assert.Null(Folder(dir, prefs).Part.Open());
        using var newer = Folder(dir, prefs, version: "1.2.4").Part.Open();
        Assert.NotNull(newer);
    }

    // what the one more try ends in: null is a start that never says (the game or the launcher ended first)
    [Theory]
    [InlineData("Ran", true, true)]
    [InlineData(null, false, true)]
    [InlineData("LoadFailed", false, true)]  // blocked: off for that day only
    public void TheOneMoreTryAfterACrashIsNotRepeatedThatDay(string? how, bool sameDay, bool nextDay)
    {
        using var dir = new TempDir("closed-");
        var (prefs, now) = (new Prefs(), Noon);
        var (part, _) = Installed(dir, prefs, Release, now: () => now);
        using (var held = part.Open()) held!.Ended(new(ClosedState.Crashed));

        now = Noon.AddDays(1);
        using (var held = part.Open()) held!.Ended(how is null ? null : new(Enum.Parse<ClosedState>(how)));
        using (var held = part.Open()) Assert.Equal(sameDay, held is not null);
        now = Noon.AddDays(2);
        using (var held = part.Open()) Assert.Equal(nextDay, held is not null);
        Assert.Equal(how == "Ran", prefs.ClosedFailed is null);
    }

    // blocked in the one more try: said like any blocked file and tried again, and the crash before it still counts
    [Fact]
    public void AFileBlockedInTheOneMoreTryShowsAsBlockedAndIsNotOffForGood()
    {
        using var dir = new TempDir("closed-");
        var (log, prefs, now) = (new LogLines(), new Prefs(), Noon);
        var (part, file) = Installed(dir, prefs, Release, Package(dir, Release), log: log, now: () => now);
        using (var held = part.Open()) held!.Ended(new(ClosedState.Hung));
        Assert.Null(part.Open());
        Assert.EndsWith("off until 2026-03-02 12:00 UTC", part.Last?.Why);

        now = Noon.AddDays(1);
        using (var held = part.Open()) held!.Ended(new(ClosedState.LoadFailed, "Windows error 5"));
        Assert.True(part.Broken());
        Assert.Null(part.Open());
        Assert.EndsWith("off until 2026-03-03 00:00 UTC", part.Last?.Why);

        File.Delete(file);  // fetched again: tried at once, as a blocked file is
        using (var held = part.Open()) held!.Ended(new(ClosedState.Crashed));
        now = Noon.AddDays(30);
        Assert.Null(part.Open());
        Assert.EndsWith("off until the next launcher version", part.Last?.Why);
    }

    [Fact]
    public void AGameWindowsBlockedDoesNotUseUpTheOneMoreTry()  // #2793
    {
        using var dir = new TempDir("closed-");
        var (prefs, now) = (new Prefs(), Noon);
        var (part, _) = Installed(dir, prefs, Release, now: () => now);
        using (var held = part.Open()) held!.Ended(new(ClosedState.Crashed));
        var crashed = prefs.ClosedFailed;

        now = Noon.AddDays(1);
        using (var held = part.Open()) held!.Blocked();

        Assert.Equal(crashed, prefs.ClosedFailed);
        using var again = part.Open();
        Assert.NotNull(again);
    }

    [Fact]
    public void TheOneMoreTryIsNotedBeforeTheGameRunsAndNotMadeWhenItCannotBe()
    {
        using var dir = new TempDir("closed-");
        var (prefs, now, writable) = (new Prefs(), Noon, true);
        DateTimeOffset? saved = null;
        var (part, _) = Installed(dir, prefs, Release, now: () => now, save: () =>
        {
            if (writable) saved = prefs.ClosedFailed?.Crashed;
            return writable;
        });
        using (var held = part.Open()) held!.Ended(new(ClosedState.Crashed));

        (now, writable) = (Noon.AddDays(1), false);
        Assert.Null(part.Open());
        Assert.Null(part.Open());
        Assert.Equal((ClosedState.LeftOut, (DateTimeOffset?)Noon), (part.Last!.State, prefs.ClosedFailed!.Crashed));

        writable = true;
        using var retry = part.Open();
        Assert.NotNull(retry);
        Assert.Equal(now, saved);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "version": "1.2.3" }""")]
    [InlineData("""{ "version": "1.2.3", "sha256": "SHA" }""")]
    [InlineData("""{ "version": "1.2.3", "sha256": "SHA", "why": null, "crashed": "9999-12-31T23:59:59Z" }""")]
    public void ADamagedEntryCountsAsNone(string entry)
    {
        using var dir = new TempDir("closed-");
        var settings = Path.Combine(dir.Path, "launcher.json");
        File.WriteAllText(settings, $$"""{ "closed_failed": {{entry.Replace("SHA", Sha(Release).ToLowerInvariant())}} }""");
        var (part, file) = Installed(dir, Prefs.Read(settings)!);
        Assert.Null(part.Open());  // not there
        File.WriteAllBytes(file, Release);
        using var held = part.Open();
        Assert.NotNull(held);
    }

    // two starts that both loaded it before either knew: that is one failure, not the one more try failing too
    [Fact]
    public void TwoStartsThatCrashBeforeEitherKnewLeaveTheOneMoreTry()
    {
        using var dir = new TempDir("closed-");
        var (prefs, now) = (new Prefs(), Noon);
        var (part, _) = Installed(dir, prefs, Release, now: () => now);
        using (var first = part.Open())
        using (var second = part.Open())
        {
            first!.Ended(new(ClosedState.Crashed));
            second!.Ended(new(ClosedState.Crashed));
        }

        now = Noon.AddDays(1);
        using var held = part.Open();
        Assert.NotNull(held);
    }

    // each with its own settings, as two processes read them: both end up with the release's file and neither leaves a half file
    [Fact]
    public async Task TwoLaunchersAtTheSameTimeBothEndUpWithTheReleasesFile()
    {
        using var dir = new TempDir("closed-");
        var package = Package(dir, Release);
        for (var round = 0; round < 20; round++)
        {
            var logs = new LogLines();
            var (one, file) = Installed(dir, new Prefs(), package: package, log: logs);
            var two = Installed(dir, new Prefs(), package: package, log: logs).Part;
            File.Delete(file);
            var held = await Task.WhenAll(Task.Run(one.Open), Task.Run(two.Open));
            Assert.True(held.All(h => h is not null), string.Join(" | ", logs.Seen));
            Assert.Equal(Release, File.ReadAllBytes(file));
            foreach (var h in held) h!.Dispose();
        }
        Assert.Empty(Left(dir));
    }

    [Fact]
    public void AFileAStartHoldsIsNotReplaced()
    {
        using var dir = new TempDir("closed-");
        var (old, file) = Folder(dir, new Prefs(), file: [9]);
        using var held = old.Open();
        var log = new LogLines();
        var (part, _) = Installed(dir, new Prefs(), package: Package(dir, Release), log: log);
        Assert.Null(part.Open());
        Assert.Equal(ClosedState.LoadFailed, part.Last?.State);
        Assert.Equal([9], File.ReadAllBytes(file));
        Assert.Single(log.Seen, l => l.StartsWith("The game's closed fixes part was not fetched again: "));
        Assert.Empty(Left(dir));
        // the start that lost the race has not used up the day
        held!.Dispose();
        using var later = part.Open();
        Assert.NotNull(later);
    }

    [Theory]
    [InlineData("could not be loaded (Windows error 1114)", true)]
    [InlineData("crashed", true)]  // without a day: the one more try is open
    [InlineData("hung (last fix reported: a, running or next: b)", true)]
    public void TheSettingsFileAnOlderLauncherWroteIsRead(string why, bool tried)
    {
        using var dir = new TempDir("closed-");
        var settings = Path.Combine(dir.Path, "launcher.json");
        File.WriteAllText(settings, $$"""{ "closed_failed": { "version": "1.2.3", "sha256": "{{Sha(Release).ToLowerInvariant()}}", "why": "{{why}}" }, "closed_reported": "1.2.3 2026-02-28" }""");
        var prefs = Prefs.Read(settings)!;
        Assert.Equal("1.2.3 2026-02-28", prefs.ClosedReported);
        using var held = Installed(dir, prefs, Release).Part.Open();
        Assert.Equal(tried, held is not null);
    }

    [Fact]
    public void ALauncherBuiltWithoutTheFileSaysNothingOfIt()
    {
        using var dir = new TempDir("closed-");
        Assert.False(Folder(dir, new Prefs()).Part.Broken());
    }
}
