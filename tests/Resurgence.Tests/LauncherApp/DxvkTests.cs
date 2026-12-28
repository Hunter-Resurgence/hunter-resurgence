using System.Security.Cryptography;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The Vulkan renderer (docs/launcher.md#vulkan-renderer-dxvk, #1637): its files in the game folder, the PC check, the fallback and the foreign-file check's view of its DLL. The test DLL is a few bytes with a pin of its own: no file has the official hash but the release's.</summary>
public sealed class DxvkTests : IDisposable
{
    static readonly byte[] Bytes = "pretend this is DXVK's d3d9.dll"u8.ToArray();
    static readonly DxvkPin Pin = new(Bytes.Length, Convert.ToHexString(SHA256.HashData(Bytes)));
    internal static readonly VulkanCheck Gpu = new("Test GPU", Vulkan.Required | 289);

    readonly TempDir dir = new("dxvk-");
    readonly Prefs prefs = new() { Dxvk = true };
    int saves;

    public DxvkTests() => Directory.CreateDirectory(Game);

    string Game => Path.Combine(dir.Path, "game");
    string D3d9 => Path.Combine(Game, "d3d9.dll");
    string Conf => Path.Combine(Game, "dxvk.conf");

    /// <summary>A launcher that ships <see cref="Bytes"/> as its DXVK, with the given PC check (a 1.4 GPU by default).</summary>
    internal static Dxvk Make(Prefs prefs, string root, Action? saved = null, Func<VulkanCheck>? vulkan = null, TimeSpan? within = null, bool ships = true, Microsoft.Extensions.Logging.ILogger? log = null, Action<string>? afterCopy = null)
    {
        var source = Path.Combine(root, "launcher", "dxvk");
        Directory.CreateDirectory(source);
        if (ships) File.WriteAllBytes(Path.Combine(source, "d3d9.dll"), Bytes);
        Directory.CreateDirectory(Path.Combine(root, "game"));
        return new(prefs, saved ?? (() => { }), source, Path.Combine(root, "data"), vulkan ?? (() => Gpu), log, Pin, within, afterCopy);
    }

    Dxvk Make(Func<VulkanCheck>? vulkan = null, TimeSpan? within = null, bool ships = true) => Make(prefs, dir.Path, () => saves++, vulkan, within, ships);

    [Fact]
    public void OnPutsItsTwoFilesInTheGameFolderAndGivesTheGameItsLogFolder()
    {
        var dxvk = Make();
        var plan = dxvk.Prepare(Game);
        Assert.True(plan.On);
        Assert.Equal($"on, DXVK {Dxvk.Version}, Test GPU, Vulkan 1.4.289", plan.Text);
        Assert.Equal(Bytes, File.ReadAllBytes(D3d9));
        Assert.Equal("# written by the launcher for the Vulkan renderer (DXVK); it removes this file when the renderer is off\r\ndxvk.enableDescriptorHeap = False\r\nd3d9.textureMemory = 32\r\n", File.ReadAllText(Conf));
        // its own log and state cache go to the launcher's data folder, not into the game folder
        Assert.Equal(Path.Combine(dir.Path, "data", "dxvk"), dxvk.Env["DXVK_LOG_PATH"]);
        Assert.Equal(dxvk.Env["DXVK_LOG_PATH"], dxvk.Env["DXVK_SHADER_CACHE_PATH"]);
        Assert.True(Directory.Exists(dxvk.Env["DXVK_LOG_PATH"]));
        Assert.Equal(plan, dxvk.Last);
    }

    [Fact]
    public void OffTakesTheFilesAwayAndSaysWhy()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        prefs.Dxvk = false;
        var plan = dxvk.Prepare(Game);
        Assert.False(plan.On);
        Assert.Equal("off, the setting is off", plan.Text);
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf));
    }

    // #1812: the real launcher and a staging one write the same game folder, each with its own record of what it wrote: neither takes the other's files away, whatever its setting or its fallback says
    [Fact]
    public void ALauncherNeverRemovesTheFilesAnotherLauncherWroteInTheSameGameFolder()
    {
        using var otherDir = new TempDir("dxvk-other-");
        var other = new Prefs { Dxvk = true };
        var first = Make();
        var second = Make(other, otherDir.Path); // the same DXVK, its own preferences, data folder and record
        first.Prepare(Game);

        Assert.True(second.Prepare(Game).On); // the files are there and identical: the game runs on them, and nothing is written or recorded
        Assert.Null(other.DxvkWritten);

        other.Dxvk = false;
        Assert.True(second.Prepare(Game).PlayersDll);
        second.Fallback("the game closed while it started");
        Assert.True(File.Exists(D3d9) && File.Exists(Conf));
        Assert.Null(other.DxvkWritten);

        prefs.Dxvk = false; // the launcher that wrote them takes them away
        first.Prepare(Game);
        Assert.False(File.Exists(D3d9) || File.Exists(Conf));
    }

    [Fact]
    public void AnotherD3d9DllIsNeverTouched()
    {
        // a mod's d3d9.dll: the start is native, and it is not removed when the renderer is off either
        File.WriteAllText(D3d9, "a mod");
        var dxvk = Make();
        var on = dxvk.Prepare(Game);
        Assert.False(on.On);
        Assert.Equal("native: the game folder has another d3d9.dll", on.Text);
        prefs.Dxvk = false;
        dxvk.Prepare(Game);
        Assert.Equal("a mod", File.ReadAllText(D3d9));
        Assert.False(File.Exists(Conf));
    }

    [Fact]
    public void APlayersConfRunsOnDxvkAndStaysWhenTheDllGoes()
    {
        // somebody's own dxvk.conf: not overwritten; the game runs on DXVK with it, reported so (never as native), with the log folder set
        File.WriteAllText(Conf, "dxvk.logLevel = debug");
        var dxvk = Make();
        var on = dxvk.Prepare(Game);
        Assert.True(on.On);
        Assert.Equal("on, DXVK 3.2.1, player's dxvk.conf, Test GPU, Vulkan 1.4.289", on.Text);
        Assert.Equal(Bytes, File.ReadAllBytes(D3d9));
        Assert.Equal("dxvk.logLevel = debug", File.ReadAllText(Conf));
        Assert.Null(prefs.DxvkWritten!.Conf); // not the launcher's: never removed
        // the fallback stays active: it removes the launcher's DLL and leaves the player's conf
        dxvk.Fallback("the game closed 3 s after its start");
        Assert.False(File.Exists(D3d9));
        Assert.Equal("dxvk.logLevel = debug", File.ReadAllText(Conf));
    }

    [Fact]
    public void OnlyFilesTheLauncherWroteAreRemoved()
    {
        // an identical DLL and conf that the player put there: no record, so they stay (and the report says the game runs on the DLL)
        File.WriteAllBytes(D3d9, Bytes);
        File.WriteAllText(Conf, Dxvk.ConfText);
        var dxvk = Make();
        prefs.Dxvk = false;
        var off = dxvk.Prepare(Game);
        Assert.False(off.On);
        Assert.True(off.RunsOnDxvk); // #1679: the game goes through that DLL, so the graphics file is held to 4x MSAA
        Assert.Contains("a d3d9.dll identical to DXVK's that the launcher did not write stays", off.Text);
        Assert.True(File.Exists(D3d9));
        Assert.True(File.Exists(Conf));
        // on: nothing is written over them and nothing is recorded; a fallback leaves them too
        prefs.Dxvk = true;
        Assert.True(dxvk.Prepare(Game).On);
        Assert.Null(prefs.DxvkWritten?.Dll);
        dxvk.Fallback("x");
        Assert.True(File.Exists(D3d9));
        Assert.True(File.Exists(Conf));
    }

    // #1679: a start with the box off and no DLL in the game folder is native: no cap
    [Fact]
    public void AStartWithoutAnyDxvkDllDoesNotRunOnDxvk()
    {
        var dxvk = Make();
        prefs.Dxvk = false;
        Assert.False(dxvk.Prepare(Game).RunsOnDxvk);
        prefs.Dxvk = true;
        Assert.True(dxvk.Prepare(Game).RunsOnDxvk);
    }

    [Fact]
    public void AFileTheLauncherWroteAndThePlayerChangedStaysAndIsForgotten()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        Assert.NotNull(prefs.DxvkWritten!.Dll);
        Assert.NotNull(prefs.DxvkWritten.Conf);
        File.WriteAllText(Conf, "the player edited it");
        prefs.Dxvk = false;
        dxvk.Prepare(Game);
        Assert.False(File.Exists(D3d9)); // still what the launcher wrote
        Assert.Equal("the player edited it", File.ReadAllText(Conf));
        Assert.Null(prefs.DxvkWritten); // both records are gone: the conf is the player's now
    }

    [Fact]
    public void TheRecordSurvivesALauncherRestartAndRemovesTheFilesAtUninstall()
    {
        Make().Prepare(Game);
        // a new launcher run (and the uninstall hook) reads the record back from launcher.json
        var path = Path.Combine(dir.Path, "launcher.json");
        prefs.Save(path);
        var later = Prefs.Load(path);
        new Dxvk(later, () => later.Save(path), "", "").Remove();
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf));
        Assert.Null(Prefs.Load(path).DxvkWritten);
    }

    string Game2 => Path.Combine(dir.Path, "game2");

    [Fact]
    public void SwitchingTheGameFolderCleansTheOldOneAndNeverTouchesTheNewOnesDll()
    {
        // the launcher installs in A; B, the folder chosen next, already has a copy of the same official DLL that the player put there
        var dxvk = Make();
        dxvk.Prepare(Game);
        Directory.CreateDirectory(Game2);
        File.WriteAllBytes(Path.Combine(Game2, "d3d9.dll"), Bytes);
        Assert.Equal(Game, prefs.DxvkWritten!.Folder);
        // off, with B as the game folder: A's files go (they still match), B's DLL stays
        prefs.Dxvk = false;
        dxvk.Prepare(Game2);
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf));
        Assert.True(File.Exists(Path.Combine(Game2, "d3d9.dll")));
        Assert.Null(prefs.DxvkWritten);
        // on in B: the DLL is the player's (never recorded), the conf is written and recorded in B
        prefs.Dxvk = true;
        Assert.True(dxvk.Prepare(Game2).On);
        Assert.Equal(Game2, prefs.DxvkWritten!.Folder);
        Assert.Null(prefs.DxvkWritten.Dll);
        prefs.Dxvk = false;
        dxvk.Prepare(Game2);
        Assert.True(File.Exists(Path.Combine(Game2, "d3d9.dll")));
        Assert.False(File.Exists(Path.Combine(Game2, "dxvk.conf")));
    }

    [Fact]
    public void ALockedFileKeepsItsRecordSoTheNextStartTriesAgain()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        var dllHash = prefs.DxvkWritten!.Dll;
        prefs.Dxvk = false;
        // the DLL is held open without sharing (an antivirus scan): it can be neither read nor deleted
        using (new FileStream(D3d9, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            dxvk.Prepare(Game);
            Assert.True(File.Exists(D3d9));
            Assert.Equal(dllHash, prefs.DxvkWritten?.Dll); // ownership is kept
        }
        // a read-only share that blocks the delete: the record stays too
        using (new FileStream(D3d9, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            dxvk.Prepare(Game);
            Assert.Equal(dllHash, prefs.DxvkWritten?.Dll);
        }
        // unlocked: the next start removes it and forgets the record
        dxvk.Prepare(Game);
        Assert.False(File.Exists(D3d9));
        Assert.Null(prefs.DxvkWritten);
    }

    [Fact]
    public void ALockedFileInTheOldFolderHoldsBackTheNewFolderUntilItIsCleaned()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        Directory.CreateDirectory(Game2);
        using (new FileStream(D3d9, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.StartsWith("native: files this launcher wrote in the earlier game folder could not be removed yet", dxvk.Prepare(Game2).Text);
        Assert.False(File.Exists(Path.Combine(Game2, "d3d9.dll")));
        Assert.Equal(Game, prefs.DxvkWritten!.Folder);
        Assert.True(dxvk.Prepare(Game2).On);
        Assert.False(File.Exists(D3d9));
        Assert.Equal(Game2, prefs.DxvkWritten!.Folder);
    }

    [Fact]
    public void ADllThatReadsBackDifferentlyIsRemovedAndTheStartIsNative()
    {
        var dxvk = Make(prefs, dir.Path, afterCopy: path => File.WriteAllBytes(path, [.. Bytes.Select(b => (byte)(b ^ 1))]));
        var plan = dxvk.Prepare(Game);
        Assert.False(plan.On);
        Assert.Equal("native: d3d9.dll read back from the game folder differs from what was written, it was removed", plan.Text);
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf)); // the conf written first goes with it
        Assert.Null(prefs.DxvkWritten);
    }

    [Fact]
    public void TheBytesInstalledAreCheckedNotAMetadataGuess()
    {
        var dxvk = Make();
        var shipped = Path.Combine(dir.Path, "launcher", "dxvk", "d3d9.dll");
        Assert.True(dxvk.Prepare(Game).On);
        // the shipped file is replaced by other bytes of the same size with the same write time: the pin still decides
        var stamp = File.GetLastWriteTimeUtc(shipped);
        File.Delete(D3d9);
        File.WriteAllBytes(shipped, [.. Bytes.Select(b => (byte)(b ^ 1))]);
        File.SetLastWriteTimeUtc(shipped, stamp);
        var plan = dxvk.Prepare(Game);
        Assert.False(plan.On);
        Assert.Equal("native: the d3d9.dll shipped with this launcher is not the expected one", plan.Text);
        Assert.False(File.Exists(D3d9));
    }

    [Fact]
    public void AnOptOutWithTheLaunchersDllLockedKeepsBothFilesAndStartsAsItReallyRuns()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        prefs.Dxvk = false;
        // the DLL is open for shared reading but not for deleting (a scan): it cannot go, so the conf must not go either
        using (new FileStream(D3d9, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var plan = dxvk.Prepare(Game);
            Assert.True(plan.On); // the game would load DXVK: told so, with its log folder set and the fallback active
            Assert.Contains("the d3d9.dll the launcher wrote could not be removed, this start runs on DXVK", plan.Text);
            Assert.True(File.Exists(D3d9));
            Assert.True(File.Exists(Conf));
            Assert.NotNull(prefs.DxvkWritten!.Conf);
        }
        // the lock is gone: the DLL first, then the conf; the start is native
        var later = dxvk.Prepare(Game);
        Assert.False(later.On);
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf));
    }

    [Fact]
    public void AHandInstalledPairLeavesNoRecordThatBlocksTheNextFolder()
    {
        // A has a pinned DLL and a conf the player put there: nothing is written, so nothing is recorded
        File.WriteAllBytes(D3d9, Bytes);
        File.WriteAllText(Conf, Dxvk.ConfText);
        var dxvk = Make();
        Assert.True(dxvk.Prepare(Game).On);
        Assert.Null(prefs.DxvkWritten);
        // the player chooses B, a clean folder: DXVK is installed there, A is untouched
        Directory.CreateDirectory(Game2);
        Assert.True(dxvk.Prepare(Game2).On);
        Assert.Equal(Game2, prefs.DxvkWritten!.Folder);
        Assert.True(File.Exists(Path.Combine(Game2, "d3d9.dll")));
        Assert.Equal(Bytes, File.ReadAllBytes(D3d9));
        Assert.True(File.Exists(Conf));
        // and a record that holds no hash (an older launcher.json) is dropped by the cleanup
        prefs.DxvkWritten = new() { Folder = Game2 };
        prefs.Dxvk = false;
        Assert.True(dxvk.Prepare(Game).Text.StartsWith("off", StringComparison.Ordinal));
        Assert.Null(prefs.DxvkWritten);
    }

    [Fact]
    public void AccessDeniedOnTheRecordedFileKeepsItsRecord()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        var recorded = prefs.DxvkWritten!.Dll;
        prefs.Dxvk = false;
        var info = new FileInfo(D3d9);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(user, System.Security.AccessControl.FileSystemRights.ReadData, System.Security.AccessControl.AccessControlType.Deny);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(deny);
        info.SetAccessControl(acl);
        try
        {
            var plan = dxvk.Prepare(Game);
            Assert.True(plan.On); // it could not be taken away: this start really runs on it
            Assert.Equal(recorded, prefs.DxvkWritten!.Dll);
            Assert.True(File.Exists(Conf)); // the pair stays
        }
        finally
        {
            acl = info.GetAccessControl();
            acl.RemoveAccessRule(deny);
            info.SetAccessControl(acl);
        }
        Assert.False(dxvk.Prepare(Game).On);
        Assert.False(File.Exists(D3d9));
        Assert.Null(prefs.DxvkWritten);
    }

    [Fact]
    public void ADllThatAppearsWhileThePcIsCheckedIsNeverOverwritten()
    {
        // another installer puts its d3d9.dll in the game folder during the Vulkan check (after the foreign-file check)
        var dxvk = Make(() =>
        {
            File.WriteAllText(D3d9, "a mod");
            return Gpu;
        });
        var plan = dxvk.Prepare(Game);
        Assert.False(plan.On);
        Assert.Equal("native: the game folder has another d3d9.dll", plan.Text);
        Assert.Equal("a mod", File.ReadAllText(D3d9));
        Assert.False(File.Exists(Conf)); // the conf written first was rolled back
        Assert.False(File.Exists(D3d9 + ".part"));
        Assert.Null(prefs.DxvkWritten);
    }

    [Fact]
    public void ADllThatReadsBackDifferentlyAndCannotBeRemovedStaysTheLaunchersToRemoveLater()
    {
        FileStream? held = null;
        byte[] broken = [.. Bytes.Select(b => (byte)(b ^ 1))];
        var dxvk = Make(prefs, dir.Path, afterCopy: path =>
        {
            if (held is not null) return;
            File.WriteAllBytes(path, broken);
            held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); // a scan holds it: it cannot be deleted
        });
        var plan = dxvk.Prepare(Game);
        Assert.True(plan.Blocked); // the game does not start on a DLL nobody checked
        Assert.False(plan.On);
        Assert.Contains("could not be removed", plan.Text);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(broken)), prefs.DxvkWritten!.Dll); // ownership is kept
        Assert.NotNull(prefs.DxvkWritten.Conf);
        held!.Dispose();
        // the next start removes the launcher's broken file and installs the DLL again
        var again = dxvk.Prepare(Game);
        Assert.True(again.On && !again.Blocked);
        Assert.Equal(Bytes, File.ReadAllBytes(D3d9));
    }

    [Fact]
    public void AShippedDllThatFailsThePinRollsBackTheConfJustWritten()
    {
        var shipped = Path.Combine(dir.Path, "launcher", "dxvk", "d3d9.dll");
        // the file passes the first look and fails when its bytes are read for the install (it changed in between)
        var plan = Make(prefs, dir.Path, vulkan: () =>
        {
            File.WriteAllBytes(shipped, [.. Bytes.Select(b => (byte)(b ^ 1))]);
            return Gpu;
        }).Prepare(Game);
        Assert.False(plan.On);
        Assert.Equal("native: the d3d9.dll shipped with this launcher is not the expected one", plan.Text);
        Assert.False(File.Exists(Conf));
        Assert.False(File.Exists(D3d9));
        Assert.Null(prefs.DxvkWritten);
    }

    [Fact]
    public void AStagingFileIsNeverAnExistingFile()
    {
        // a file of the player's that has the old staging name: kept, untouched, and nothing of the install is left beside it
        var staged = Path.Combine(Game, "d3d9.dll.part");
        File.WriteAllText(staged, "the player's own file");
        Assert.True(Make().Prepare(Game).On);
        Assert.Equal("the player's own file", File.ReadAllText(staged));
        Assert.Equal(["d3d9.dll", "d3d9.dll.part", "dxvk.conf"], Directory.GetFiles(Game).Select(Path.GetFileName).Order().ToArray());
    }

    [Fact]
    public void ANewFolderWithTheOfficialDllIsJudgedOnItsOwnWhileTheOldOnesCleanupWaits()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        Directory.CreateDirectory(Game2);
        var theirs = Path.Combine(Game2, "d3d9.dll");
        File.WriteAllBytes(theirs, Bytes);
        File.WriteAllText(Path.Combine(Game2, "dxvk.conf"), "the player's conf");
        using (new FileStream(D3d9, FileMode.Open, FileAccess.Read, FileShare.None)) // A's DLL is held: A cannot be cleaned yet
        {
            var plan = dxvk.Prepare(Game2);
            Assert.True(plan.On); // B runs on DXVK: told so
            Assert.Contains("does not own", plan.Text);
            Assert.Equal(Game, prefs.DxvkWritten!.Folder); // nothing of B became the launcher's
            Assert.Equal(Bytes, File.ReadAllBytes(theirs));
            Assert.Equal("the player's conf", File.ReadAllText(Path.Combine(Game2, "dxvk.conf")));
            // a B without the DLL is native while A's cleanup waits
            Directory.CreateDirectory(Path.Combine(dir.Path, "game3"));
            Assert.StartsWith("native: files this launcher wrote in the earlier game folder", dxvk.Prepare(Path.Combine(dir.Path, "game3")).Text);
        }
    }

    [Fact]
    public void TheProbeProcessAnswersInAFileThatReadsBack()
    {
        var ok = new VulkanCheck("Test GPU", Vulkan.Required | 289);
        var path = Path.Combine(dir.Path, "answer.txt");
        File.WriteAllText(path, Vulkan.Write(ok));
        Assert.Equal(ok, Vulkan.Read(path));
        File.WriteAllText(path, Vulkan.Write(new(null, 0, "no vulkan-1.dll on this PC")));
        Assert.Equal("no vulkan-1.dll on this PC", Vulkan.Read(path)!.Failure);
        // a process that died halfway leaves nothing or half a file: no answer
        File.WriteAllText(path, "ok\n123");
        Assert.Null(Vulkan.Read(path));
        File.Delete(path);
        Assert.Null(Vulkan.Read(path));
    }

    [Fact]
    public void ThePcCheckThatFailsStartsNativeAndTakesTheOldFilesAway()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        Assert.True(File.Exists(D3d9));
        // the graphics card was changed for an old one: native, the reason from the check, and the files of the last start go
        var plan = Make(() => new(null, 0, "no vulkan-1.dll on this PC")).Prepare(Game);
        Assert.False(plan.On);
        Assert.Equal("native: no vulkan-1.dll on this PC", plan.Text);
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf));
        // not a failure of the renderer: the setting stays on, the next start asks the PC again
        Assert.True(prefs.Dxvk);
        Assert.Null(prefs.DxvkFallback);
    }

    [Fact]
    public void ACheckThatThrowsOrHangsStartsNative()
    {
        Assert.Equal("native: the Vulkan check failed (InvalidOperationException)", Make(() => throw new InvalidOperationException("driver")).Prepare(Game).Text);
        using var never = new ManualResetEventSlim();
        var hung = Make(() => { never.Wait(TimeSpan.FromSeconds(30)); return Gpu; }, TimeSpan.FromMilliseconds(50)).Prepare(Game);
        never.Set();
        Assert.False(hung.On);
        Assert.StartsWith("native: the Vulkan check did not finish within ", hung.Text);
        Assert.False(File.Exists(D3d9));
    }

    [Fact]
    public void ADllThatIsNotTheOfficialOneIsNeverInstalled()
    {
        // the launcher's own d3d9.dll was damaged or replaced: it is checked against the pin at each start
        var dxvk = Make();
        File.WriteAllText(Path.Combine(dir.Path, "launcher", "dxvk", "d3d9.dll"), "damaged, and another length");
        Assert.Equal("native: the d3d9.dll shipped with this launcher is not the expected one", dxvk.Prepare(Game).Text);
        Assert.False(File.Exists(D3d9));
        // a build without it (a dev build is not a publish)
        Assert.Equal("native: this launcher has no DXVK to install", Make(new Prefs { Dxvk = true }, Path.Combine(dir.Path, "bare"), ships: false).Prepare(Game).Text);
    }

    [Fact]
    public void AFallbackTurnsItOffForThisPcUntilThePlayerTurnsItOnAgain()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        dxvk.Fallback("the game closed 3 s after its start (exit code 3221225477, crash)");
        Assert.False(prefs.Dxvk);
        Assert.True(saves > 0); // launcher.json is written
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf));
        // the next starts are native and say why, in the report too
        var plan = dxvk.Prepare(Game);
        Assert.False(plan.On);
        Assert.Equal("off, fallback: the game closed 3 s after its start (exit code 3221225477, crash)", plan.Text);
        Assert.Equal(plan.Text, dxvk.Describe());
        Assert.False(File.Exists(D3d9));
        // the player checks the box again (GameSettingsService clears the reason): DXVK is back at the next start
        (prefs.Dxvk, prefs.DxvkFallback) = (true, null);
        Assert.True(dxvk.Prepare(Game).On);
        Assert.True(File.Exists(D3d9));
    }

    [Fact]
    public void ADllThatIsThereAlreadyIsNotWrittenAgain()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        var written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(D3d9, written);
        Assert.True(dxvk.Prepare(Game).On);
        Assert.Equal(written, File.GetLastWriteTimeUtc(D3d9));
    }

    [Fact]
    public void TheFileCheckIgnoresTheDxvkDllAndFlagsAnyOther()
    {
        File.WriteAllBytes(D3d9, Bytes);
        File.WriteAllText(Path.Combine(Game, "mod.asi"), "x");
        // the pinned DLL is not listed; the other file still is
        Assert.Equal(["mod.asi"], CleanDlls.Foreign(Game, new Dictionary<string, (long, string)>(), Pin).Select(f => f.File.Name));
        // the same name with other bytes of the same length and the same write time is a mod's d3d9.dll: Extra (the exemption is not inherited by path, size and time)
        var stamp = File.GetLastWriteTimeUtc(D3d9);
        File.WriteAllBytes(D3d9, [.. Bytes.Select(b => (byte)(b ^ 1))]);
        File.SetLastWriteTimeUtc(D3d9, stamp);
        Assert.Contains((D3d9, CleanDlls.State.Extra), CleanDlls.Foreign(Game, new Dictionary<string, (long, string)>(), Pin).Select(f => (f.File.FullName, f.State)));
        // and with the real pin nothing but the official release's file passes: the test DLL is flagged
        File.WriteAllBytes(D3d9, Bytes);
        Assert.Contains(D3d9, CleanDlls.Foreign(Game, CleanDlls.Files).Select(f => f.File.FullName));
    }

    [Fact]
    public void TheOfficialDllsHashIsTheOneThePublishChecks()
    {
        var csproj = File.ReadAllText(Repo.Path("src", "Launcher", "Resurgence.Launcher.csproj"));
        Assert.Contains($"<DxvkSha256>{Dxvk.Sha256}</DxvkSha256>", csproj);
        Assert.Contains($"<DxvkVersion>{Dxvk.Version}</DxvkVersion>", csproj);
        Assert.Equal(Dxvk.Sha256, Dxvk.Official.Sha256);
        // the licence the launcher ships with it
        Assert.Contains("zlib/libpng license", File.ReadAllText(Repo.Path("src", "Launcher", "dxvk", "LICENSE.txt")));
    }

    const uint V11 = (1u << 22) | (1u << 12) | 126, V13a = (1u << 22) | (3u << 12) | 215, V13b = (1u << 22) | (3u << 12) | 260, V14 = Vulkan.Required | 289, Integrated = 1, Discrete = 2, Cpu = 4;

    [Fact]
    public void TheVulkanCheckWantsAVulkan14Gpu()
    {
        // #1663: DXVK 3.x does not run on a 1.3 driver. The discrete GPU of the two that qualify; a CPU device or a 1.3 GPU never does
        var pick = Vulkan.Pick([("Software", V14, Cpu), ("Old", V13b, Discrete), ("Intel", V14, Integrated), ("Nvidia", V14, Discrete)]);
        Assert.True(pick.Ok);
        Assert.Equal(("Nvidia", "1.4.289"), (pick.Device, pick.Api));
        Assert.Equal("Intel, Vulkan 1.4.289", Vulkan.Pick([("Software", V14, Cpu), ("Intel", V14, Integrated)]).Text);
        // a 1.4 discrete GPU next to a 1.3 integrated one: the 1.4 one
        Assert.Equal("Radeon, Vulkan 1.4.289", Vulkan.Pick([("Intel", V13a, Integrated), ("Radeon", V14, Discrete)]).Text);
        var none = Vulkan.Pick([("Old", V13a, Discrete), ("Software", V14, Cpu)]);
        Assert.False(none.Ok);
        Assert.Equal("no Vulkan 1.4 GPU (found: Old 1.3.215; Software 1.4.289 (not a GPU))", none.Text);
        // only a software or virtual device: no GPU at all, a newer driver would not help
        var soft = Vulkan.Pick([("Software", V14, Cpu)]);
        Assert.Equal("no Vulkan GPU (found: Software 1.4.289 (not a GPU))", soft.Text);
        Assert.False(soft.TooOld);
    }

    [Theory]
    [InlineData(V13a, Integrated, "no Vulkan 1.4 GPU (found: Intel HD 1.3.215)")]
    [InlineData(V13b, Discrete, "no Vulkan 1.4 GPU (found: Intel HD 1.3.260)")]
    public void AVulkan13PcIsToldItsDeviceAndItsApiVersion(uint api, uint type, string text)
    {
        var check = Vulkan.Pick([("Intel HD", api, type)]);
        Assert.Equal(text, check.Text);
        Assert.True(check.TooOld);
    }

    [Fact]
    public void AnOldNvidiaCardAloneIsToldItsDeviceAndItsApiVersion()
    {
        // #1663 acceptance 1(d): a PC whose only GPU is a Vulkan 1.1 NVIDIA card
        var check = Vulkan.Pick([("NVIDIA GeForce GTX 1050", V11, Discrete)]);
        Assert.False(check.Ok);
        Assert.Equal("no Vulkan 1.4 GPU (found: NVIDIA GeForce GTX 1050 1.1.126)", check.Text);
        Assert.True(check.TooOld);
    }

    [Fact]
    public void AHybridLaptopWithAnOldNvidiaNamesEveryDevice()
    {
        var check = Vulkan.Pick([("Intel HD Graphics 630", V13a, Integrated), ("NVIDIA GeForce GTX 1050", V11, Discrete)]);
        Assert.Equal("no Vulkan 1.4 GPU (found: Intel HD Graphics 630 1.3.215; NVIDIA GeForce GTX 1050 1.1.126)", check.Text);
        Assert.True(check.TooOld);
        // the other failures are no driver age
        Assert.False(new VulkanCheck(null, 0, "no vulkan-1.dll on this PC").TooOld);
        Assert.False(Gpu.TooOld);
    }

    [Fact]
    public void TheGameRunsOnTheDeviceTheCheckPicked()
    {
        var dxvk = Make(vulkan: () => new("Intel(R) HD Graphics 630", Vulkan.Required));
        Assert.False(dxvk.Env.ContainsKey("DXVK_FILTER_DEVICE_NAME")); // before a start there is no pick
        Assert.True(dxvk.Prepare(Game).On);
        Assert.Equal("Intel(R) HD Graphics 630", dxvk.Env["DXVK_FILTER_DEVICE_NAME"]);
        // a start where the PC cannot run it carries no device
        prefs.Dxvk = false;
        dxvk.Prepare(Game);
        Assert.False(dxvk.Env.ContainsKey("DXVK_FILTER_DEVICE_NAME"));
    }

    [Fact]
    public void ALockedFileLetsGoWithinTheRetryTimeAndIsRemoved()
    {
        var dxvk = Make();
        dxvk.Prepare(Game);
        prefs.Dxvk = false;
        // the crashed game's last process or a scan holds the DLL for 300 ms: the removal waits for it (#1663)
        var held = new FileStream(D3d9, FileMode.Open, FileAccess.Read, FileShare.None);
        // its own thread, not the pool's: the parallel tests block the pool's threads, and a queued release then comes after the removal has given up (as in NetLogTests, #1751)
        new Thread(() => { Thread.Sleep(300); held.Dispose(); }).Start();
        dxvk.Remove();
        Assert.False(File.Exists(D3d9));
        Assert.False(File.Exists(Conf));
        Assert.Null(prefs.DxvkWritten);
    }

    [Fact]
    public void TheFallbackLogsTheLastThirtyLinesOfDxvksOwnLog()
    {
        var log = new LogLines();
        var dxvk = Make(prefs, dir.Path, () => saves++, log: log);
        dxvk.Prepare(Game);
        // the shader cache is no log; the older log is not the newest
        File.WriteAllText(Path.Combine(dxvk.Logs, "game_d3d9.dxvk-cache"), "binary cache");
        File.WriteAllText(Path.Combine(dxvk.Logs, "old_d3d9.log"), "OLD LOG");
        File.SetLastWriteTimeUtc(Path.Combine(dxvk.Logs, "old_d3d9.log"), DateTime.UtcNow.AddHours(-1));
        File.WriteAllText(Path.Combine(dxvk.Logs, "game_d3d9.log"), string.Join("\r\n", Enumerable.Range(1, 40).Select(i => $"line {i}")) + "\r\n");
        dxvk.Fallback("the game closed 3 s after its start");
        var tail = log.Seen.Single(l => l.StartsWith("DXVK's own log, last lines:"));
        Assert.DoesNotContain("line 10", tail);
        Assert.Contains("line 11", tail);
        Assert.EndsWith("line 40", tail);
        Assert.DoesNotContain("OLD LOG", tail);
        Assert.DoesNotContain("binary cache", tail);
    }

    public void Dispose() => dir.Dispose();
}
