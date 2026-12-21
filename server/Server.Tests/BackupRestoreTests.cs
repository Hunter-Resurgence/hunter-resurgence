using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace Resurgence.Server.Tests;

/// <summary>`admin backups-list` and `admin backups-pull` (#1873) against a <see cref="MemoryBackupStore"/> and a temp folder; one run over the real store and a fake bucket; the entry point for the arguments.</summary>
[Collection("ProcessState")]  // the entry point swaps the console and the exit hook
public class BackupRestoreTests : IDisposable
{
    const string Old = "backups/state-20261210-010203.db", New = "backups/state-20261210-230000.db", Other = "backups/state-20261211-000000.db";
    static readonly BackupStoreConfig Config = new(FakeR2.Config, 2);

    readonly string folder = Directory.CreateTempSubdirectory("pull").FullName;
    readonly MemoryBackupStore store = new();
    readonly StringWriter output = new(), error = new();
    readonly ProgramHost host = new();
    Func<string, long> room = _ => long.MaxValue;

    public void Dispose()
    {
        Fixtures.DeleteDir(folder);
        host.Dispose();
    }

    static byte[] Bytes(int seed, int length = 5000) => new Random(seed).GetItems<byte>(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(), length);

    int Pull(string day, string? key = null, IBackupStore? with = null) => BackupRestore.Pull(Config, new BackupPull(day, key, folder), output, error, with ?? store, room);

    string Target(string key) => Path.Combine(folder, key["backups/".Length..]);

    void NothingLeftBehind(string key)
    {
        Assert.False(File.Exists(Target(key)));
        Assert.Empty(Directory.GetFileSystemEntries(folder));  // no .part, no private temp
    }

    /// <summary>A store that serves what a test makes of the download, or of the listing.</summary>
    sealed class Hooked(IBackupStore inner, Action<string, string>? get = null, Func<BackupObject, BackupObject>? list = null) : IBackupStore
    {
        public BackupObject? Stat(string key) => inner.Stat(key);
        public bool Put(string key, string file, string md5Hex) => inner.Put(key, file, md5Hex);
        public IReadOnlyList<BackupObject> List(string prefix = "backups/") => [.. inner.List(prefix).Select(o => list?.Invoke(o) ?? o)];
        public void Get(string key, string toFile) { if (get is null) inner.Get(key, toFile); else get(key, toFile); }
        public bool Delete(string key) => inner.Delete(key);
    }

    [Fact]
    public void TheListIsInKeyOrderWithATotalAndIgnoresProbesAndOtherShapes()
    {
        store.Seed(Other, Bytes(3, 30), new DateTime(2026, 12, 11, 0, 0, 5, DateTimeKind.Utc));
        store.Seed(Old, Bytes(1, 10), new DateTime(2026, 12, 10, 1, 2, 3, DateTimeKind.Utc));
        store.Seed("backups/check-20261210-010203-ab12cd34.txt", Bytes(9, 256));
        store.Seed("backups/state-20261210.db", Bytes(9, 7));
        store.Seed("backups/readme.txt", Bytes(9, 7));
        Assert.Equal(0, BackupRestore.List(Config, output, error, store));
        var md5 = (byte[] b) => Convert.ToHexStringLower(MD5.HashData(b));
        Assert.Equal([
            $"{Old}  10 bytes  2026-12-10T01:02:03Z  md5 {md5(Bytes(1, 10))}",
            $"{Other}  30 bytes  2026-12-11T00:00:05Z  md5 {md5(Bytes(3, 30))}",
            "2 objects, 40 bytes"], output.ToString().ReplaceLineEndings("\n").TrimEnd().Split('\n'));
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public void AnEmptyBucketIs0Objects()
    {
        Assert.Equal(0, BackupRestore.List(Config, output, error, store));
        Assert.Equal("0 objects, 0 bytes", output.ToString().Trim());
    }

    [Fact]
    public void AMultipartObjectShowsAQuestionMarkForItsMd5()
    {
        store.Seed(Old, Bytes(1, 10));
        Assert.Equal(0, BackupRestore.List(Config, output, error, new Hooked(store, list: o => o with { Md5 = null })));
        Assert.Contains("  md5 ?", output.ToString());
    }

    [Fact]
    public void AFailedListIsExit2WithTheStoresMessage()
    {
        store.Fault = (_, _) => new R2Exception("R2 ListObjectsV2: HTTP 403 AccessDenied");
        Assert.Equal(2, BackupRestore.List(Config, output, error, store));
        Assert.Contains("backups-list: FAILED: R2 ListObjectsV2: HTTP 403 AccessDenied", error.ToString());
    }

    [Fact]
    public void ThePullWritesTheObjectsBytesAndSaysSo()
    {
        store.Seed(Old, Bytes(1));
        Assert.Equal(0, Pull("20261210"));
        Assert.Equal(Bytes(1), File.ReadAllBytes(Target(Old)));
        Assert.Equal([$"backups-pull: {Target(Old)} 5000 bytes md5 ok"], output.ToString().Trim().Split('\n').Select(l => l.TrimEnd()));
        Assert.Equal([Path.GetFileName(Target(Old))], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
        Assert.DoesNotContain(store.Calls, c => c.StartsWith("Put") || c.StartsWith("Delete"));  // read only
    }

    [Fact]
    public void ASecondPullOfTheSameDayRefusesAndLeavesTheFile()
    {
        store.Seed(Old, Bytes(1));
        Assert.Equal(0, Pull("20261210"));
        store.Calls.Clear();
        File.WriteAllText(Target(Old), "the operator's own edit");
        Assert.Equal(1, Pull("20261210"));
        Assert.Equal("the operator's own edit", File.ReadAllText(Target(Old)));
        Assert.Contains("exists: nothing is overwritten", error.ToString());
        Assert.DoesNotContain(store.Calls, c => c.StartsWith("Get"));
    }

    [Fact]
    public void TwoObjectsThatDayPullTheNewestAndNameTheOtherAndKeyPullsTheOlder()
    {
        store.Seed(Old, Bytes(1));
        store.Seed(New, Bytes(2));
        store.Seed(Other, Bytes(3));
        Assert.Equal(0, Pull("20261210"));
        Assert.Equal(Bytes(2), File.ReadAllBytes(Target(New)));
        Assert.False(File.Exists(Target(Old)));
        Assert.Contains($"not pulled: {Old}", output.ToString());
        Assert.DoesNotContain(Other, output.ToString());

        Assert.Equal(0, Pull("20261210", Old));
        Assert.Equal(Bytes(1), File.ReadAllBytes(Target(Old)));
    }

    [Fact]
    public void ANoObjectForTheDayOrKeyIsExit1WithAMessage()
    {
        store.Seed(Old, Bytes(1));
        Assert.Equal(1, Pull("20261212"));
        Assert.Contains("no backup of 20261212", error.ToString());
        Assert.Equal(1, Pull("20261210", "backups/state-20261210-111111.db"));
        Assert.Equal(1, Pull("20261211", Old));  // a key of another day
        Assert.DoesNotContain(store.Calls, c => c.StartsWith("Get"));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void OtherBytesOfTheSameLengthLeaveNothingAndExit2()
    {
        store.Seed(Old, Bytes(1));
        Assert.Equal(2, Pull("20261210", with: new Hooked(store, (key, to) => File.WriteAllBytes(to, Bytes(99)))));
        Assert.Contains("MD5 is not the bucket's", error.ToString());
        NothingLeftBehind(Old);
    }

    [Fact]
    public void AShortBodyLeavesNothingAndExit2()
    {
        store.Seed(Old, Bytes(1));
        Assert.Equal(2, Pull("20261210", with: new Hooked(store, (key, to) => File.WriteAllBytes(to, Bytes(1)[..4000]))));
        Assert.Contains("the file has 4000 bytes, the bucket says 5000", error.ToString());
        NothingLeftBehind(Old);
    }

    [Fact]
    public void ADownloadThatThrowsMidwayLeavesNothingAndExit2()
    {
        store.Seed(Old, Bytes(1));
        var secret = "AKIA-never-printed";
        Assert.Equal(2, Pull("20261210", with: new Hooked(store, (key, to) =>
        {
            File.WriteAllBytes(to, Bytes(1)[..100]);
            throw new IOException(secret + " at C:\\private");
        })));
        Assert.Contains("backups-pull: FAILED: IOException", error.ToString());
        Assert.DoesNotContain(secret, error.ToString());
        NothingLeftBehind(Old);

        store.Fault = (method, _) => method == "Get" ? new R2Exception("R2 GetObject: HTTP 500 InternalError") : null;
        Assert.Equal(2, Pull("20261210"));
        Assert.Contains("R2 GetObject: HTTP 500 InternalError", error.ToString());
        NothingLeftBehind(Old);
    }

    [Fact]
    public void AnObjectWithoutAnMd5IsNotTrustedAndExit2()
    {
        store.Seed(Old, Bytes(1));
        Assert.Equal(2, Pull("20261210", with: new Hooked(store, list: o => o with { Md5 = null })));
        Assert.Contains("no MD5", error.ToString());
        NothingLeftBehind(Old);
    }

    [Fact]
    public void ALeftoverPartOfAnEarlierPullIsReplaced()
    {
        store.Seed(Old, Bytes(1));
        var name = Path.GetFileName(Target(Old));
        string[] mine = [Target(Old) + ".part", Target(Old) + ".1a2b3c4d.part", Path.Combine(folder, $".{name}.0123456789abcdef.part"), Path.Combine(folder, $".{name}.1a2b3c4d.part.0123456789abcdef.part")];
        string[] others = [Path.Combine(folder, "state-20261211-000000.db.part"), Path.Combine(folder, ".state-20261211-000000.db.0123456789abcdef.part"), Path.Combine(folder, "notes.part")];
        foreach (var left in mine.Concat(others)) File.WriteAllText(left, "half");
        Assert.Equal(0, Pull("20261210"));
        Assert.Equal(Bytes(1), File.ReadAllBytes(Target(Old)));
        Assert.Equal(others.Append(Target(Old)).Order(), Directory.GetFileSystemEntries(folder).Order());  // this file's leftovers gone, another file's kept
    }

    [Fact]
    public void EachRunDownloadsToAPartOfItsOwn()
    {
        store.Seed(Old, Bytes(1));
        var parts = new List<string>();
        var hooked = new Hooked(store, (key, to) => { parts.Add(to); store.Get(key, to); });
        Assert.Equal(0, Pull("20261210", with: hooked));
        File.Delete(Target(Old));
        Assert.Equal(0, Pull("20261210", with: hooked));
        Assert.Equal(2, parts.Distinct().Count());
        Assert.All(parts, p => Assert.Matches(@"state-20261210-010203\.db\.[0-9a-f]{8}\.part$", p));
    }

    [Fact]
    public void ThePartThatAnotherRunReplacedIsNeverPublished()
    {
        store.Seed(Old, Bytes(1));
        // another run's sweep deletes this run's part and puts its own, unchecked bytes under the target: this run must not publish them
        var code = Pull("20261210", with: new Hooked(store, (key, to) =>
        {
            store.Get(key, to);
            File.Delete(to);
            File.WriteAllBytes(Target(Old), Bytes(77));
        }));
        Assert.Equal(2, code);
        Assert.DoesNotContain("md5 ok", output.ToString());
    }

    [Theory]
    [InlineData("/backups", 1L)]
    [InlineData("/backups/pulls", 1L)]
    [InlineData("/backups/", 1L)]
    [InlineData("/backupsX/pulls", 2L)]
    [InlineData("/data", 2L)]
    public void TheMountOfAFolderIsTheLongestParentAtAPathBoundary(string folder, long free)
    {
        var s = Path.DirectorySeparatorChar;
        string Mount(string m) => Path.GetFullPath(m).TrimEnd(s, '/');
        var root = Path.GetPathRoot(Path.GetFullPath("/"))!;
        var mounts = new[] { (root, 2L), (Mount("/backups") + s, 1L) };
        Assert.Equal(free, BackupRestore.FreeSpace(Path.GetFullPath(folder), mounts));
        Assert.Equal(2L, BackupRestore.FreeSpace(Path.Combine(Mount("/backups") + "X", "pulls"), mounts));
    }

    [Fact]
    public void TooLittleFreeSpaceRefusesBeforeDownloadingAndTheLimitIsTheSizePlus1GiB()
    {
        store.Seed(Old, Bytes(1));
        room = _ => 5000 + (1L << 30) - 1;
        Assert.Equal(1, Pull("20261210"));
        Assert.Contains("1 GiB", error.ToString());
        Assert.DoesNotContain(store.Calls, c => c.StartsWith("Get"));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
        room = _ => 5000 + (1L << 30);
        Assert.Equal(0, Pull("20261210"));
    }

    [Fact]
    public void ALeftoverThatTheSweepFreesDoesNotCauseARefusal()
    {
        store.Seed(Old, Bytes(1));
        var leftover = Path.Combine(folder, $".{Path.GetFileName(Target(Old))}.0123456789abcdef.part");
        File.WriteAllText(leftover, "half");
        room = _ => File.Exists(leftover) ? 0 : 5000 + (1L << 30);  // enough only once the leftover is gone
        Assert.Equal(0, Pull("20261210"));
        Assert.False(File.Exists(leftover));
    }

    [Fact]
    public void TheRealFreeSpaceOfAFolderIsPositive() => Assert.True(BackupRestore.FreeSpace(folder) > 0);

    [Fact]
    public void ThePulledCopyPassesTheRestoreDrill()
    {
        var data = Path.Combine(folder, "data");
        Directory.CreateDirectory(data);
        var live = new Store(Path.Combine(data, "state.db"));
        live.CreateAccount(1, "one", new JsonObject { ["user_id"] = 1, ["handle"] = "one" });
        var copies = Path.Combine(folder, "daily");
        DbBackup.Run(data, copies, 1);
        store.Seed(Old, File.ReadAllBytes(Directory.GetFiles(copies).Single()));
        var pulled = Path.Combine(folder, "pulled");
        Directory.CreateDirectory(pulled);
        Assert.Equal(0, BackupRestore.Pull(Config, new BackupPull("20261210", null, pulled), output, error, store, room));

        var scratch = Path.Combine(folder, "scratch");  // the drill: the pulled file as state.db, then `backup <folder> 1`
        Directory.CreateDirectory(scratch);
        File.Copy(Path.Combine(pulled, "state-20261210-010203.db"), Path.Combine(scratch, "state.db"));
        var check = Path.Combine(folder, "check");
        DbBackup.Run(scratch, check, 1);
        Assert.True(new Store(Directory.GetFiles(check, "state-*.db").Single()).AccountExists(1));
    }

    [Fact]
    public void TheRealStoreOverAFakeBucketPullsAndNoLineHoldsTheKeysSecretOrASignature()
    {
        var bucket = new FakeR2();
        var bytes = Bytes(5, 70_000);
        bucket.Seed(Old, bytes);
        var real = FakeR2.BackupStore(bucket);
        Assert.Equal(0, BackupRestore.List(Config, output, error, real));
        Assert.Equal(0, Pull("20261210", with: real));
        Assert.Equal(bytes, File.ReadAllBytes(Target(Old)));
        Assert.All(bucket.Requests, r => Assert.StartsWith("GET", r));  // GET only, no PUT or DELETE
        File.Delete(Target(Old));
        bucket.Fault = request => request.StartsWith("GET backups/", StringComparison.Ordinal) ? FakeR2.Error(System.Net.HttpStatusCode.Forbidden, FakeR2.AccessKey) : null;
        Assert.Equal(2, Pull("20261210", with: real));
        NothingLeftBehind(Old);
        foreach (var text in new[] { output.ToString(), error.ToString() })
        {
            Assert.DoesNotContain(FakeR2.Secret, text);
            Assert.DoesNotContain(FakeR2.AccessKey, text);
            Assert.DoesNotContain("Signature=", text);
        }
    }

    [Fact]
    public void WithoutABlockBothSaySoAndExit1()
    {
        Assert.Equal(1, BackupRestore.List(null, output, error));
        Assert.Equal(1, BackupRestore.Pull(null, new BackupPull("20261210", null, folder), output, error));
        Assert.Equal(2, Regex.Matches(output.ToString(), "no backup_store block").Count);
        foreach (var words in new[] { new[] { "admin", "backups-list" }, ["admin", "backups-pull", "20261210"] })
        {
            var (code, text, _) = host.Run(words);
            Assert.Equal(1, code);
            Assert.Contains("no backup_store block", text);
        }
    }

    [Theory]
    [InlineData("backups-list", "now")]
    [InlineData("backups-pull")]
    [InlineData("backups-pull", "2026-12-10")]
    [InlineData("backups-pull", "20261310")]
    [InlineData("backups-pull", "20261210", "20261211")]
    [InlineData("backups-pull", "20261210", "--key")]
    [InlineData("backups-pull", "20261210", "--to", "a", "--to", "b")]
    [InlineData("backups-pull", "20261210", "--force")]
    public void AWrongCommandLineIsExit1WithTheUsage(params string[] words)
    {
        host.Config["backup_store"] = new JsonObject { ["endpoint"] = "https://127.0.0.1:1", ["bucket"] = FakeR2.Bucket, ["access_key_id"] = FakeR2.AccessKey, ["secret_access_key"] = FakeR2.Secret };
        var (code, _, err) = host.Run(["admin", .. words]);
        Assert.Equal(1, code);
        Assert.Contains("admin backups-pull <yyyymmdd>", err);
    }

    [Fact]
    public void TheArgumentsInAnyOrder()
    {
        Assert.Equal(new BackupPull("20261210", Old, "/x"), BackupRestore.ParsePull(["--to", "/x", "20261210", "--key", Old]));
        Assert.Equal(new BackupPull("20261210", null, "/backups"), BackupRestore.ParsePull(["20261210"]));
    }
}
