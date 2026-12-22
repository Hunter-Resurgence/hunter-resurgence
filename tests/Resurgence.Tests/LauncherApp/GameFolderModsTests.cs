using System.Security.Cryptography;
using System.Text.Json;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>#1253: the files a mod put next to the game's exe move to a backup in the launcher's data folder and back, byte for byte, never deleted, never over a file, never a changed game DLL, and not at all while one is in use.</summary>
public sealed class GameFolderModsTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory().FullName;
    string Game => Path.Combine(dir, "game");
    string Root => Path.Combine(dir, "data", "moved-files");
    readonly Dictionary<string, (long Size, string Sha256)> clean;
    // a mod's set, d3d9.dll last by name; a clean game DLL; a changed one (another size than the clean list's)
    static readonly string[] Mod = ["thpatch.asi", "winmm.dll", "d3d9.dll"];

    public GameFolderModsTests()
    {
        Directory.CreateDirectory(Game);
        File.WriteAllText(Path.Combine(Game, "client.exe"), "");
        foreach (var name in Mod) File.WriteAllBytes(Path.Combine(Game, name), RandomNumberGenerator.GetBytes(4096 + name.Length));
        var msvcp = RandomNumberGenerator.GetBytes(1000);
        File.WriteAllBytes(Path.Combine(Game, "msvcp140.dll"), msvcp);
        File.WriteAllBytes(Path.Combine(Game, "steam_api.dll"), RandomNumberGenerator.GetBytes(2000));
        clean = new(StringComparer.OrdinalIgnoreCase) { ["msvcp140.dll"] = (1000, Convert.ToHexString(SHA256.HashData(msvcp))), ["steam_api.dll"] = (107432, new string('0', 64)) };
    }

    public void Dispose() => Directory.Delete(dir, true);

    static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>Every file of the game folder and of the backups, by name, with its SHA-256 (the list files left out).</summary>
    Dictionary<string, string> Everywhere() => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(p => Path.GetFileName(p) != GameFolderMods.ListName).ToDictionary(p => Path.GetFileName(p), Sha);

    [Fact]
    public void TheExtraFilesAreNamedWithD3d9FirstAndTheChangedGameDllApart()
    {
        var found = GameFolderMods.Find(Game, clean)!;
        Assert.Equal(["d3d9.dll", "thpatch.asi", "winmm.dll"], found.Extra);
        Assert.Equal(["steam_api.dll"], found.Changed);

        foreach (var name in Mod) File.Delete(Path.Combine(Game, name));
        File.WriteAllBytes(Path.Combine(Game, "steam_api.dll"), new byte[107432]);
        clean["steam_api.dll"] = (107432, Sha(Path.Combine(Game, "steam_api.dll")));
        Assert.Null(GameFolderMods.Find(Game, clean)); // a clean folder: nothing
    }

    [Fact]
    public void MovedOutAndBackTheFilesAreByteIdenticalAndNothingIsDeleted()
    {
        var before = Everywhere();
        var lines = new LogLines();

        var moved = GameFolderMods.Move(Game, Root, new DateTimeOffset(2026, 12, 1, 18, 4, 5, TimeSpan.Zero), lines, clean);

        Assert.True(moved.Ok);
        Assert.Equal(["d3d9.dll", "thpatch.asi", "winmm.dll"], moved.Moved!.Names);
        Assert.Equal(Path.Combine(Root, "2026-12-01_18-04-05"), moved.Moved.Folder);
        Assert.All(Mod, n => Assert.False(File.Exists(Path.Combine(Game, n))));
        Assert.True(File.Exists(Path.Combine(Game, "steam_api.dll"))); // a changed game DLL is never moved
        Assert.True(File.Exists(Path.Combine(Game, "msvcp140.dll")));
        Assert.Equal(before, Everywhere()); // every file once, with its bytes: in the game folder or the backup
        Assert.Equal(3, lines.Seen.Count(l => l.StartsWith("Moved out of the game folder: ")));
        // the list: name, size and SHA-256 of each, where they came from
        using (var list = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(moved.Moved.Folder, GameFolderMods.ListName))))
        {
            Assert.Equal(Game, list.RootElement.GetProperty("from").GetString());
            var files = list.RootElement.GetProperty("files").EnumerateArray().Select(f => $"{f.GetProperty("name").GetString()} {f.GetProperty("size").GetInt64()} {f.GetProperty("sha256").GetString()}");
            Assert.Equal(moved.Moved.Names.Select(n => $"{n} {new FileInfo(Path.Combine(moved.Moved.Folder, n)).Length} {before[n]}"), files);
        }
        Assert.Equal(moved.Moved.Names, GameFolderMods.Newest(Root, Game)!.Names);

        var back = GameFolderMods.Restore(Game, Root, lines);

        Assert.True(back.Ok);
        Assert.Equal(before, Everywhere());
        Assert.All(Mod, n => Assert.Equal(before[n], Sha(Path.Combine(Game, n))));
        Assert.False(Directory.Exists(moved.Moved.Folder)); // the empty backup and its list go
        Assert.Null(GameFolderMods.Newest(Root, Game));
        Assert.Equal(3, lines.Seen.Count(l => l.StartsWith("Put back into the game folder: ")));

        // every line reaches the launcher's log and the problem report: the log's scrub removes a line with a whole SHA-256 as a possible credential, so only its first 12 digits are logged
        var moves = lines.Seen.Where(l => l.StartsWith("Moved out of the game folder: ") || l.StartsWith("Put back into the game folder: ")).ToList();
        Assert.Equal(6, moves.Count);
        Assert.All(moves, l => Assert.StartsWith(l[..(l.IndexOf("…, ") + 1)], Diagnostics.Scrub(l))); // not removed: name, size and hash start kept; only the user name in the folder may change
        Assert.Contains(moves, l => l.StartsWith($"Moved out of the game folder: d3d9.dll, 4104 bytes, SHA-256 {before["d3d9.dll"][..12]}…, to "));
    }

    [Fact]
    public void AFileThatIsInTheGameFolderAgainIsNeverOverwrittenAndNothingIsPutBack()
    {
        var moved = GameFolderMods.Move(Game, Root, DateTimeOffset.Now, null, clean).Moved!;
        var before = Everywhere();
        File.WriteAllText(Path.Combine(Game, "d3d9.dll"), "the player's own copy");

        var back = GameFolderMods.Restore(Game, Root, null);

        Assert.Equal((false, "Mods.Exists", "d3d9.dll"), (back.Ok, back.Error, back.File));
        Assert.Equal("the player's own copy", File.ReadAllText(Path.Combine(Game, "d3d9.dll")));
        Assert.False(File.Exists(Path.Combine(Game, "winmm.dll"))); // all or nothing
        Assert.All(Mod, n => Assert.Equal(before[n], Sha(Path.Combine(moved.Folder, n))));
        Assert.Equal(moved.Names, GameFolderMods.Newest(Root, Game)!.Names); // still offered
    }

    [Fact]
    public void AFileInUseRefusesTheWholeMoveWithItsName()
    {
        var before = Everywhere();
        // as the running game holds a DLL it loaded: read, shared for reading
        using (new FileStream(Path.Combine(Game, "winmm.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var moved = GameFolderMods.Move(Game, Root, DateTimeOffset.Now, null, clean);
            Assert.Equal((false, "Mods.Locked", "winmm.dll"), (moved.Ok, moved.Error, moved.File));
        }
        Assert.Equal(before, Everywhere());
        Assert.All(Mod, n => Assert.True(File.Exists(Path.Combine(Game, n))));
        Assert.True(!Directory.Exists(Root) || !Directory.EnumerateFileSystemEntries(Root).Any()); // no backup was left
        Assert.Null(GameFolderMods.Newest(Root, Game));
    }

    [Theory]
    [InlineData("steam_api.dll", "steam_api_o.dll")]
    [InlineData("msvcp140.dll", "msvcp140_original.dll")]
    public void TheRenamedOriginalOfAChangedDllIsNotOfferedOrMovedAnUnrelatedExtraFileIs(string dll, string renamed)
    {
        var original = RandomNumberGenerator.GetBytes(3000);
        clean[dll] = (original.Length, Convert.ToHexString(SHA256.HashData(original)));
        File.WriteAllBytes(Path.Combine(Game, dll), new byte[3000]); // changed, at the clean file's size
        File.WriteAllBytes(Path.Combine(Game, renamed), original);

        // the changed DLL is held by another program and was never hashed: unsure, so its original is not offered
        using (new FileStream(Path.Combine(Game, dll), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.DoesNotContain(renamed, GameFolderMods.Find(Game, clean)!.Extra);

        Assert.Equal(["d3d9.dll", "thpatch.asi", "winmm.dll"], GameFolderMods.Find(Game, clean)!.Extra);
        Assert.True(GameFolderMods.Move(Game, Root, DateTimeOffset.Now, null, clean).Ok);
        Assert.True(File.Exists(Path.Combine(Game, renamed)));
        Assert.Empty(GameFolderMods.Find(Game, clean)!.Extra);

        File.WriteAllBytes(Path.Combine(Game, dll), original); // Steam's verify: now it is an ordinary extra file
        File.SetLastWriteTimeUtc(Path.Combine(Game, dll), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal([renamed], GameFolderMods.Find(Game, clean)!.Extra);
    }

    [Fact]
    public void AChangedGameDllAloneIsNeverMoved()
    {
        foreach (var name in Mod) File.Delete(Path.Combine(Game, name));
        var sha = Sha(Path.Combine(Game, "steam_api.dll"));

        var moved = GameFolderMods.Move(Game, Root, DateTimeOffset.Now, null, clean);

        Assert.Equal((false, "Mods.None"), (moved.Ok, moved.Error));
        Assert.Equal(sha, Sha(Path.Combine(Game, "steam_api.dll")));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void TheNewestBackupIsPutBackFirstAndTwoMovesInOneSecondKeepApart()
    {
        var at = new DateTimeOffset(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
        var first = GameFolderMods.Move(Game, Root, at, null, clean).Moved!;
        File.WriteAllText(Path.Combine(Game, "dxgi.dll"), "another mod");
        var second = GameFolderMods.Move(Game, Root, at, null, clean).Moved!;

        Assert.NotEqual(first.Folder, second.Folder);
        Assert.Equal(["dxgi.dll"], GameFolderMods.Newest(Root, Game)!.Names);
        Assert.True(GameFolderMods.Restore(Game, Root, null).Ok);
        Assert.Equal("another mod", File.ReadAllText(Path.Combine(Game, "dxgi.dll")));
        Assert.Equal(first.Names, GameFolderMods.Newest(Root, Game)!.Names);
    }

    // the launcher stopped after a move's list but before its deletes: every file is in both places. Not offered (a restore would refuse it every time), not in the report, and the duplicates in the backup go
    [Fact]
    public void ABackupWhoseFilesAreAllStillInTheGameFolderIsDroppedNotOffered()
    {
        var before = Everywhere();
        var moved = GameFolderMods.Move(Game, Root, DateTimeOffset.Now, null, clean).Moved!;
        foreach (var name in moved.Names) File.Copy(Path.Combine(moved.Folder, name), Path.Combine(Game, name));

        Assert.Null(GameFolderMods.Newest(Root, Game));

        Assert.False(Directory.Exists(moved.Folder));
        Assert.Equal(before, Everywhere()); // each file once again, in the game folder, with its bytes
        Assert.True(GameFolderMods.Restore(Game, Root, null) is { Ok: true, Moved: null }); // nothing left to put back
    }

    // the deletes stopped part way: the files still in the game folder with the list's SHA-256 count as back, the others are put back
    [Fact]
    public void ARestoreTakesAFileThatIsStillInTheGameFolderUnchangedAsBack()
    {
        var before = Everywhere();
        var moved = GameFolderMods.Move(Game, Root, DateTimeOffset.Now, null, clean).Moved!;
        File.Copy(Path.Combine(moved.Folder, "winmm.dll"), Path.Combine(Game, "winmm.dll"));
        Assert.Equal(moved.Names, GameFolderMods.Newest(Root, Game)!.Names); // two are still out: offered

        Assert.True(GameFolderMods.Restore(Game, Root, null).Ok);

        Assert.Equal(before, Everywhere());
        Assert.False(Directory.Exists(moved.Folder));
    }

    // #1253 review: a game whose Steam build is unknown (a folder without a manifest) is judged only when its exe is the clean list's build
    [Theory]
    [InlineData(null, CleanDlls.ExeStamp, true)]
    [InlineData(null, 2275921254u, false)]    // another exe
    [InlineData(null, null, false)]           // not a PE file
    [InlineData("26432499", 2275921254u, true)] // the manifest says the list's build: the exe check judges the exe
    [InlineData("1", CleanDlls.ExeStamp, false)] // another build by its manifest
    public void AnUnknownBuildIsJudgedOnlyByTheExeOfTheListsBuild(string? build, uint? stamp, bool judged)
    {
        var exe = Path.Combine(Game, "client.exe");
        if (stamp is { } s) InstallChecksTests.Exe(new(Game, exe), s);
        Assert.Equal(judged, GameFolderMods.Judges(exe, build));
    }
}
