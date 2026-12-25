using System.Text;

namespace Resurgence.Server.Tests;

/// <summary>`admin photos-move` (#1851): a real local folder (`DiskPhotoStore`) against a `MemoryPhotoStore` bucket, no network. The bucket is wrapped twice over: once as an S3 listing that carries the MD5 (the ETag
/// of a single PUT) and once as one that does not (the bytes are then downloaded and compared).</summary>
public sealed class PhotoMoveTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("photomove").FullName;
    readonly DiskPhotoStore disk;
    readonly MemoryPhotoStore memory = new();
    readonly StringWriter output = new(), error = new();

    public PhotoMoveTests() => disk = new DiskPhotoStore(root);

    public void Dispose() => Directory.Delete(root, recursive: true);

    static byte[] B(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A local file; its time is an hour ahead unless given, so the bucket's object (written just now) is the older one: a different object is then "different", not "superseded".</summary>
    void Local(long account, string name, string content, DateTime? at = null)
    {
        disk.Write(account, name, B(content));
        File.SetLastWriteTimeUtc(Path.Combine(root, account.ToString(), name), at ?? DateTime.UtcNow.AddHours(1));
    }

    static DateTime Older => DateTime.UtcNow.AddHours(-1);

    void Remote(IPhotoStore bucket, long account, string name, string content) => bucket.Write(account, name, B(content));

    string? LocalText(long account, string name) => disk.Read(account, name) is { } b ? Encoding.UTF8.GetString(b) : null;

    int Run(IPhotoStore bucket, int parallelism = 8, params string[] args) =>
        PhotoMove.Run(PhotoMove.Parse(args) ?? throw new InvalidOperationException("usage"), root, bucket, output, error, parallelism);

    int Run(IPhotoStore bucket, params string[] args) => Run(bucket, 8, args);

    TestBucket Bucket(bool etag) => new(memory, etag);

    /// <summary>The bucket as the S3 API shows it: `List` carries the MD5 when `etag`, and a test can act while a call is in progress.</summary>
    sealed class TestBucket(IPhotoStore inner, bool etag) : IPhotoStore
    {
        public int WritesAllowed = int.MaxValue;
        public Action? OnList, OnRead, OnStat, OnWrite;
        public Func<byte[], byte[]>? ReadAs;
        int writes;

        public PhotoInfo? Stat(long account, string name)
        {
            OnStat?.Invoke();
            return inner.Stat(account, name);
        }

        public byte[]? Read(long account, string name)
        {
            var bytes = inner.Read(account, name);
            OnRead?.Invoke();
            return bytes is not null && ReadAs is { } change ? change(bytes) : bytes;
        }

        public bool Write(long account, string name, byte[] bytes, bool overwrite = true)
        {
            if (++writes > WritesAllowed) throw new IOException("the connection broke");
            var written = inner.Write(account, name, bytes, overwrite);
            OnWrite?.Invoke();
            return written;
        }

        public bool Delete(long account, string name) => inner.Delete(account, name);

        public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
        {
            var list = inner.List(account, prefix);
            OnList?.Invoke();
            return etag ? [.. list.Select(p => p with { Md5 = inner.Stat(account, p.Name)!.Md5 })] : list;
        }

        public int DeleteAccount(long account) => inner.DeleteAccount(account);

        public IEnumerable<long> Accounts() => inner.Accounts();
    }

    [Fact]
    public void AFileErasedWhileItsUploadRanDoesNotStayInTheBucket()
    {
        Local(1, "a.jpg", "aaaa");
        var bucket = Bucket(etag: true);
        bucket.OnWrite = () => File.Delete(Path.Combine(root, "1", "a.jpg"));
        Run(bucket, "--apply");
        Assert.Null(memory.Stat(1, "a.jpg"));
        Assert.Contains("taken away meanwhile: 1", output.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADryRunCountsEverythingExactlyAndWritesNothing(bool etag)
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");   // same
        Local(1, "b.jpg", "bbbb");                                      // missing
        Local(1, "c.jpg", "cccc"); Remote(memory, 1, "c.jpg", "cc");     // other size
        Local(1, "d.jpg", "dddd"); Remote(memory, 1, "d.jpg", "DDDD");   // same size, other bytes
        Remote(memory, 1, "e.jpg", "ee");                               // only in the bucket
        Remote(memory, 2, "f.jpg", "fff");
        File.WriteAllText(Path.Combine(root, "1", "x.jpg.tmp"), "tmp");
        File.WriteAllText(Path.Combine(root, "1", "y.part"), "part");

        var writes = memory.Calls("Write");

        Assert.Equal(2, Run(Bucket(etag)));  // a different object is a problem

        var text = output.ToString();
        Assert.Contains("dry run", text);
        Assert.Contains("account 1: local 4 files 16 bytes, in the bucket as is 1, superseded in the bucket 0, missing 1, different 2, only in the bucket 1", text);
        Assert.Contains("account 2: local 0 files 0 bytes, in the bucket as is 0, superseded in the bucket 0, missing 0, different 0, only in the bucket 1", text);
        Assert.Contains("total: local 4 files 16 bytes", text);
        Assert.Contains("in the bucket with the same size and MD5: 1 files 4 bytes", text);
        Assert.Contains("missing in the bucket: 1 files 4 bytes", text);
        Assert.Contains("different in the bucket (never overwritten): 2", text);
        Assert.Contains("only in the bucket: 2 files 5 bytes", text);
        Assert.Contains("would copy: 1 files 4 bytes", text);
        Assert.Matches(@"different: 1/c\.jpg: local 4 bytes modified \d{4}-\d\d-\d\dT[\d:]{8}Z, bucket 2 bytes modified \d{4}-\d\d-\d\dT[\d:]{8}Z: left alone", text);
        Assert.Matches(@"different: 1/d\.jpg: local 4 bytes modified \S+, bucket 4 bytes modified \S+ \(same size, other bytes\): left alone", text);
        Assert.Equal(etag, !text.Contains("compared by downloading"));
        Assert.Equal(writes, memory.Calls("Write"));
        Assert.Null(memory.Stat(1, "b.jpg"));
        Assert.Equal("bbbb", LocalText(1, "b.jpg"));
        Assert.Equal(4, disk.List(1).Count);
    }

    [Fact]
    public void OnlyTheFirstTwentyProblemsAreListed()
    {
        for (var i = 0; i < 25; i++) { Local(1, $"p{i:00}.jpg", "xx"); Remote(memory, 1, $"p{i:00}.jpg", "yy"); }
        Assert.Equal(2, Run(Bucket(true)));
        var text = output.ToString();
        Assert.Contains("problems: 25 (first 20):", text);
        Assert.Contains("1/p19.jpg", text);
        Assert.DoesNotContain("1/p20.jpg", text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApplyCopiesEveryMissingFileAndASecondRunCopiesNone(bool etag)
    {
        Local(1, "a.jpg", "aaaa"); Local(1, "a-thumb.jpg", "t"); Local(2, "avatar.jpg", "av"); Local(3, "kills_1.html", "<p>");
        File.WriteAllText(Path.Combine(root, "1", "z.jpg.tmp"), "tmp");
        File.WriteAllText(Path.Combine(root, "1", "z.part"), "part");
        var bucket = Bucket(etag);

        Assert.Equal(0, Run(bucket, "--apply"));
        Assert.Contains("copied: 4 files 10 bytes", output.ToString());
        Assert.Equal("aaaa", Encoding.UTF8.GetString(memory.Read(1, "a.jpg")!));
        Assert.Equal("<p>", Encoding.UTF8.GetString(memory.Read(3, "kills_1.html")!));
        Assert.Equal(4, memory.Accounts().SelectMany(a => memory.List(a)).Count());  // no temporary file went over
        Assert.Equal(0, memory.Calls("Stat"));  // one listing per account, not a Stat per file
        Assert.Equal(4, disk.Accounts().SelectMany(a => disk.List(a)).Count());  // nothing was deleted locally

        output.GetStringBuilder().Clear();
        var writes = memory.Calls("Write");
        Assert.Equal(0, Run(bucket, "--apply"));
        Assert.Contains("copied: 0 files 0 bytes", output.ToString());
        Assert.Equal(writes, memory.Calls("Write"));
    }

    [Fact]
    public void AProgressLineComesEveryThousandFilesWithTheRate()
    {
        for (var i = 0; i < 1001; i++) Local(1, $"p{i}.jpg", "x");
        Assert.Equal(0, Run(Bucket(true), "--apply"));
        Assert.Matches(@"(?m)^progress: copied 1000 files, \d+ bytes, \d+ files/s, [\d.]+ MB/s\r?$", output.ToString());
        Assert.Contains("copied: 1001 files", output.ToString());
    }

    [Fact]
    public void ARunThatBreaksAfterSomeFilesIsFinishedByTheNextOne()
    {
        for (var i = 0; i < 8; i++) Local(1, $"p{i}.jpg", $"file {i}");
        var broken = Bucket(true);
        broken.WritesAllowed = 3;

        Assert.Equal(2, Run(broken, 1, "--apply"));
        Assert.Contains("stopped at the first error", error.ToString());
        Assert.Equal(3, memory.List(1).Count);

        output.GetStringBuilder().Clear();
        Assert.Equal(0, Run(Bucket(true), "--apply"));
        Assert.Contains("copied: 5 files", output.ToString());
        Assert.Equal(8, memory.List(1).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADifferentObjectIsReportedAndLeftAloneAndVerifyFailsOnIt(bool etag)
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "AAAA");
        Local(1, "b.jpg", "bbbb");

        Assert.Equal(2, Run(Bucket(etag), "--apply"));
        Assert.Equal("AAAA", Encoding.UTF8.GetString(memory.Read(1, "a.jpg")!));  // never overwritten
        Assert.Equal("bbbb", Encoding.UTF8.GetString(memory.Read(1, "b.jpg")!));  // the rest was copied
        Assert.Contains("different: 1/a.jpg", output.ToString());

        output.GetStringBuilder().Clear();
        Assert.Equal(2, Run(Bucket(etag), "--verify"));
        Assert.Contains("verify: ok 1, superseded 0, missing 0, different 1, only in the bucket 0", output.ToString());
        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifyIsExit0WhenEverythingIsThereWhateverElseTheBucketHolds(bool etag)
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        Remote(memory, 1, "new.jpg", "made after the switch");
        var writes = memory.Calls("Write");

        Assert.Equal(0, Run(Bucket(etag), "--verify"));
        Assert.Contains("verify: ok 1, superseded 0, missing 0, different 0, only in the bucket 1", output.ToString());
        Assert.Equal(writes, memory.Calls("Write"));
        Assert.Equal(0, memory.Calls("Delete"));
    }

    [Fact]
    public void VerifyFailsOnAMissingObject()
    {
        Local(1, "a.jpg", "aaaa");
        Assert.Equal(2, Run(Bucket(true), "--verify"));
        Assert.Contains("verify: ok 0, superseded 0, missing 1, different 0, only in the bucket 0", output.ToString());
        Assert.Contains("missing in the bucket: 1/a.jpg", output.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeleteLocalDeletesOnlyWhatTheBucketHoldsIdentically(bool etag)
    {
        Local(1, "ok.jpg", "okok"); Remote(memory, 1, "ok.jpg", "okok");
        Local(1, "gone.jpg", "gggg");                                         // not in the bucket
        Local(1, "trunc.jpg", "tttt"); Remote(memory, 1, "trunc.jpg", "tt");   // truncated
        Local(1, "other.jpg", "oooo"); Remote(memory, 1, "other.jpg", "OOOO"); // other bytes
        Local(2, "all.jpg", "all"); Remote(memory, 2, "all.jpg", "all");

        Assert.Equal(2, Run(Bucket(etag), "--delete-local", "--apply"));

        Assert.Null(disk.Stat(1, "ok.jpg"));
        Assert.Equal("gggg", LocalText(1, "gone.jpg"));
        Assert.Equal("tttt", LocalText(1, "trunc.jpg"));
        Assert.Equal("oooo", LocalText(1, "other.jpg"));
        Assert.False(Directory.Exists(Path.Combine(root, "2")));  // emptied, so removed
        Assert.True(Directory.Exists(Path.Combine(root, "1")));
        var text = output.ToString();
        Assert.Contains("deleted: 2 files 7 bytes (of them superseded: 0)", text);
        Assert.Contains("kept, not verified: 3", text);
        Assert.Contains("empty folders removed: 1", text);
        Assert.Contains("the local folder still holds 3 files 12 bytes", text);
        Assert.Equal(0, memory.Calls("Delete"));  // the bucket is never deleted from
        Assert.Equal(4, memory.Accounts().SelectMany(a => memory.List(a)).Count());
    }

    [Fact]
    public void DeleteLocalWithAFailingListingDeletesNothing()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        Local(2, "b.jpg", "bbbb"); Remote(memory, 2, "b.jpg", "bbbb");
        memory.Fail("List", new IOException("listing failed"));

        Assert.Equal(2, Run(Bucket(true), "--delete-local", "--apply"));

        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
        Assert.Equal("bbbb", LocalText(2, "b.jpg"));
        Assert.Contains("stopped at the first error", error.ToString());
        Assert.Contains("deleted: 0 files", output.ToString());
    }

    [Fact]
    public void DeleteLocalThatCannotDownloadTheObjectDeletesNothing()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        memory.Fail("Read", new IOException("no answer"));  // the listing has no MD5, so the bytes are needed

        Assert.Equal(2, Run(Bucket(false), "--delete-local", "--apply"));
        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
    }

    [Fact]
    public void DeleteLocalStopsAtTheFirstErrorAndLeavesTheOtherAccountsAlone()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        Local(2, "b.jpg", "bbbb"); Remote(memory, 2, "b.jpg", "bbbb");
        var bucket = Bucket(true);
        var lists = 0;
        bucket.OnList = () => { if (++lists == 2) throw new IOException("the second listing failed"); };

        Assert.Equal(2, Run(bucket, "--delete-local", "--apply"));
        Assert.Null(disk.Stat(1, "a.jpg"));  // verified by its own listing
        Assert.Equal("bbbb", LocalText(2, "b.jpg"));
    }

    [Fact]
    public void DeleteLocalWithoutApplyOnlySaysWhatItWouldDo()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        Local(1, "b.jpg", "bbbb");

        Assert.Equal(2, Run(Bucket(true), "--delete-local"));  // b is not in the bucket
        Assert.Contains("would delete: 1 files 4 bytes (of them superseded: 0); kept, not verified: 1", output.ToString());
        Assert.Equal(2, disk.List(1).Count);
    }

    [Fact]
    public void AFileThatChangedAfterItWasComparedIsKept()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        var bucket = Bucket(false);  // the bytes are downloaded: a window between the compare and the delete
        bucket.OnRead = () => Local(1, "a.jpg", "a longer picture made meanwhile");

        Assert.Equal(0, Run(bucket, "--delete-local", "--apply"));
        Assert.Equal("a longer picture made meanwhile", LocalText(1, "a.jpg"));
        Assert.Contains("changed or gone meanwhile: 1", output.ToString());
    }

    [Fact]
    public void ADeletedFolderThatStillHoldsATemporaryFileStays()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        File.WriteAllText(Path.Combine(root, "1", "b.jpg.tmp"), "being written");

        Assert.Equal(0, Run(Bucket(true), "--delete-local", "--apply"));
        Assert.Null(disk.Stat(1, "a.jpg"));
        Assert.True(File.Exists(Path.Combine(root, "1", "b.jpg.tmp")));
    }

    [Fact]
    public void PullRestoresWhatIsMissingLocallyAndNothingElse()
    {
        Remote(memory, 1, "p.jpg", "from the bucket");                       // missing here
        Local(1, "q.jpg", "qqqq"); Remote(memory, 1, "q.jpg", "qqqq");        // there on both sides
        Local(1, "r.jpg", "only local");
        Local(1, "s.jpg", "ssss"); Remote(memory, 1, "s.jpg", "SSSS");        // different: neither side changes
        Remote(memory, 7, "n.jpg", "new account");

        Assert.Equal(2, Run(Bucket(true), "--pull"));  // dry run: nothing written, the different one is a problem
        Assert.Null(disk.Stat(1, "p.jpg"));
        Assert.Contains("would pull: 2 files", output.ToString());

        Assert.Equal(2, Run(Bucket(true), "--pull", "--apply"));
        Assert.Equal("from the bucket", LocalText(1, "p.jpg"));
        Assert.Equal("new account", LocalText(7, "n.jpg"));
        Assert.Equal("only local", LocalText(1, "r.jpg"));
        Assert.Equal("ssss", LocalText(1, "s.jpg"));
        Assert.Equal("SSSS", Encoding.UTF8.GetString(memory.Read(1, "s.jpg")!));
        Assert.Equal(0, memory.Calls("Delete"));
        Assert.Null(memory.Stat(1, "r.jpg"));
        Assert.Contains("pulled: 2 files", output.ToString());
    }

    [Fact]
    public void AFileWrittenDuringARunIsCopiedByTheNextOne()
    {
        Local(1, "a.jpg", "aaaa");
        var bucket = Bucket(true);
        bucket.OnList = () => { if (disk.Stat(1, "late.jpg") is null) Local(1, "late.jpg", "made while the run listed"); };

        Assert.Equal(0, Run(bucket, "--apply"));
        Assert.Contains("copied: 1 files", output.ToString());
        Assert.Null(memory.Stat(1, "late.jpg"));

        output.GetStringBuilder().Clear();
        Assert.Equal(0, Run(bucket, "--apply"));
        Assert.Contains("copied: 1 files", output.ToString());
        Assert.NotNull(memory.Stat(1, "late.jpg"));
    }

    [Fact]
    public void AFileThatDisappearsDuringTheRunIsSkippedAndCounted()
    {
        Local(1, "a.jpg", "aaaa"); Local(1, "b.jpg", "bbbb");
        var bucket = Bucket(true);
        bucket.OnList = () => disk.Delete(1, "b.jpg");

        Assert.Equal(0, Run(bucket, "--apply"));
        Assert.Contains("copied: 1 files 4 bytes", output.ToString());
        Assert.Contains("taken away meanwhile: 1", output.ToString());
        Assert.Null(memory.Stat(1, "b.jpg"));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("other")]
    public void AnObjectThatAppearsBetweenTheListingAndTheWriteIsNeverOverwritten(string what)
    {
        Local(1, "a.jpg", "aaaa");
        var racing = Bucket(true);
        racing.OnList = () => { if (memory.Stat(1, "a.jpg") is null) Remote(memory, 1, "a.jpg", what == "same" ? "aaaa" : "AAAA"); };  // made after the listing, before the write

        var code = Run(racing, "--apply");
        Assert.Equal(what == "same" ? 0 : 2, code);
        Assert.Equal(what == "same" ? "aaaa" : "AAAA", Encoding.UTF8.GetString(memory.Read(1, "a.jpg")!));
        Assert.Contains(what == "same" ? "already there: 1" : "different: 1/a.jpg: local 4 bytes", output.ToString());
    }

    [Fact]
    public void AnObjectRemovedBetweenTheListingAndTheDownloadKeepsTheLocalFile()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        var bucket = Bucket(false);  // no MD5 in the listing: the object is downloaded
        bucket.OnList = () => memory.Delete(1, "a.jpg");  // after the listing, before the download

        Assert.Equal(2, Run(bucket, "--delete-local", "--apply"));
        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
        Assert.Contains("deleted: 0 files", output.ToString());
        Assert.Contains("missing in the bucket: 1/a.jpg", output.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASupersededObjectIsNoProblemAndItsLocalFileMayBeDeleted(bool etag)
    {
        Local(1, "size.jpg", "old", Older); Remote(memory, 1, "size.jpg", "the bucket has a longer, newer picture");
        Local(1, "bytes.jpg", "aaaa", Older); Remote(memory, 1, "bytes.jpg", "AAAA");
        Local(1, "same.jpg", "ssss", Older); Remote(memory, 1, "same.jpg", "ssss");

        Assert.Equal(0, Run(Bucket(etag)));
        var text = output.ToString();
        Assert.Contains("superseded in the bucket 2, missing 0, different 0", text);
        Assert.Matches(@"superseded: 1/size\.jpg: local 3 bytes modified \d{4}-\d\d-\d\dT[\d:]{8}Z, bucket 38 bytes modified \d{4}-\d\d-\d\dT[\d:]{8}Z: the bucket's object is newer", text);
        Assert.Matches(@"superseded: 1/bytes\.jpg: local 4 bytes modified \S+, bucket 4 bytes modified \S+ \(same size, other bytes\)", text);
        Assert.DoesNotContain("problems:", text);

        output.GetStringBuilder().Clear();
        Assert.Equal(0, Run(Bucket(etag), "--verify"));
        Assert.Contains("verify: ok 1, superseded 2, missing 0, different 0", output.ToString());

        output.GetStringBuilder().Clear();
        Assert.Equal(0, Run(Bucket(etag), "--delete-local"));
        Assert.Contains("would delete: 3 files", output.ToString());
        Assert.Equal(3, disk.List(1).Count);

        output.GetStringBuilder().Clear();
        Assert.Equal(0, Run(Bucket(etag), "--delete-local", "--apply"));
        Assert.Contains("deleted: 3 files 11 bytes (of them superseded: 2)", output.ToString());
        Assert.Empty(disk.List(1));
        Assert.Equal(0, memory.Calls("Delete"));
        Assert.Equal("AAAA", Encoding.UTF8.GetString(memory.Read(1, "bytes.jpg")!));  // the bucket's objects are what stays
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALocalFileNewerThanTheBucketsOtherObjectIsDifferentAndNeverTouched(bool etag)
    {
        Local(1, "a.jpg", "aaaa", DateTime.UtcNow.AddHours(2)); Remote(memory, 1, "a.jpg", "AAAA");
        Local(1, "b.jpg", "bbbbbb", DateTime.UtcNow.AddHours(2)); Remote(memory, 1, "b.jpg", "bb");

        Assert.Equal(2, Run(Bucket(etag), "--delete-local", "--apply"));
        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
        Assert.Equal("bbbbbb", LocalText(1, "b.jpg"));
        Assert.Contains("different: 1/a.jpg: local 4 bytes modified", output.ToString());
        Assert.Contains("deleted: 0 files", output.ToString());

        output.GetStringBuilder().Clear();
        Assert.Equal(2, Run(Bucket(etag), "--verify"));
        Assert.Contains("superseded 0, missing 0, different 2", output.ToString());
        Assert.Equal("AAAA", Encoding.UTF8.GetString(memory.Read(1, "a.jpg")!));
    }

    [Fact]
    public void ASupersededObjectThatIsGoneByTheTimeItIsDownloadedKeepsTheFile()
    {
        Local(1, "a.jpg", "aaaa", Older); Remote(memory, 1, "a.jpg", "AAAA");  // same size: only the bytes tell, so the object is downloaded
        var bucket = Bucket(false);
        bucket.OnList = () => memory.Delete(1, "a.jpg");

        Assert.Equal(2, Run(bucket, "--delete-local", "--apply"));
        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
    }

    [Fact]
    public void ANameTheStoreRefusesIsNeverCopiedOrDeleted()
    {
        Local(1, "ok.jpg", "okok");
        File.WriteAllText(Path.Combine(root, "1", "a%b.jpg"), "refused");

        Assert.Equal(0, Run(Bucket(true), "--apply"));
        Assert.Contains("local names the store refuses (not touched): 1", output.ToString());
        Assert.Equal(["ok.jpg"], memory.List(1).Select(p => p.Name));

        Assert.Equal(0, Run(Bucket(true), "--delete-local", "--apply"));
        Assert.Null(disk.Stat(1, "ok.jpg"));
        Assert.Equal("refused", File.ReadAllText(Path.Combine(root, "1", "a%b.jpg")));
        Assert.Equal(0, memory.Calls("Delete"));
    }

    [Fact]
    public void TheDeletedProgressLineComesOncePerThousandFiles()
    {
        for (var i = 0; i < 1000; i++) Local(1, $"p{i:0000}.jpg", "x");
        Local(1, "zzz.jpg", "x");
        for (var i = 0; i < 1001; i++) Remote(memory, 1, i < 1000 ? $"p{i:0000}.jpg" : "zzz.jpg", "x");
        var bucket = Bucket(false);  // the objects are downloaded, one at a time
        var reads = 0;
        bucket.OnRead = () => { if (++reads == 1001) disk.Delete(1, "zzz.jpg"); };  // the last file goes after it was compared: the delete loop skips it

        Assert.Equal(0, Run(bucket, 1, "--delete-local", "--apply"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(output.ToString(), "progress: deleted"));
        Assert.Contains("deleted: 1000 files", output.ToString());
        Assert.Contains("changed or gone meanwhile: 1", output.ToString());
    }

    [Theory]
    [InlineData("other")]
    [InlineData("short")]
    public void PullKeepsNothingThatDisagreesWithTheListing(string what)
    {
        Remote(memory, 1, "p.jpg", "from the bucket");
        var bucket = Bucket(true);
        bucket.ReadAs = b => what == "other" ? [.. b.Select(x => (byte)(x ^ 1))] : b[..4];

        Assert.Equal(2, Run(bucket, "--pull", "--apply"));
        Assert.Null(disk.Stat(1, "p.jpg"));
        Assert.Contains("not pulled: 1/p.jpg", output.ToString());
        Assert.Contains("pulled: 0 files", output.ToString());
    }

    [Fact]
    public void PullNeverOverwritesALocalFileThatAppearedMeanwhile()
    {
        Remote(memory, 1, "p.jpg", "from the bucket");
        var bucket = Bucket(true);
        bucket.OnRead = () => Local(1, "p.jpg", "made here meanwhile");  // after the listing, before the local write

        Assert.Equal(0, Run(bucket, "--pull", "--apply"));
        Assert.Equal("made here meanwhile", LocalText(1, "p.jpg"));
        Assert.Contains("pulled: 0 files", output.ToString());
    }

    [Fact]
    public void AnObjectThatAppearsAndVanishesIsNotReportedAsAnotherObject()
    {
        Local(1, "a.jpg", "aaaa");
        var bucket = Bucket(true);
        bucket.OnList = () => { if (memory.Stat(1, "a.jpg") is null) Remote(memory, 1, "a.jpg", "aaaa"); };  // the write meets it
        bucket.OnStat = () => memory.Delete(1, "a.jpg");  // and it is gone when it is looked at

        Assert.Equal(2, Run(bucket, "--apply"));
        var text = output.ToString();
        Assert.Contains("not copied: 1/a.jpg", text);
        Assert.DoesNotContain("different:", text);
        Assert.DoesNotContain("another object", text);
    }

    [Fact]
    public void ANewerObjectMetAfterTheWriteWasRefusedIsSupersededNotAProblem()
    {
        Local(1, "a.jpg", "aaaa", Older);
        var bucket = Bucket(true);
        bucket.OnList = () => { if (memory.Stat(1, "a.jpg") is null) Remote(memory, 1, "a.jpg", "a newer version"); };  // made after the listing: the write is refused

        Assert.Equal(0, Run(bucket, "--apply"));
        var text = output.ToString();
        Assert.Contains("superseded when the run reached them: 1", text);
        Assert.Matches(@"superseded: 1/a\.jpg: local 4 bytes modified \S+, bucket 15 bytes modified \S+: the bucket's object is newer", text);
        Assert.DoesNotContain("problems:", text);
        Assert.DoesNotContain("not copied", text);
        Assert.Contains("copied: 0 files", text);
        Assert.Equal("a newer version", Encoding.UTF8.GetString(memory.Read(1, "a.jpg")!));  // not overwritten
        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
    }

    [Fact]
    public void AFileWhoseTimeChangedAfterItWasComparedIsKeptEvenWithTheSameSize()
    {
        Local(1, "a.jpg", "aaaa"); Remote(memory, 1, "a.jpg", "aaaa");
        var bucket = Bucket(false);  // the bytes are downloaded: a window between the compare and the delete
        bucket.OnRead = () => File.SetLastWriteTimeUtc(Path.Combine(root, "1", "a.jpg"), DateTime.UtcNow.AddHours(3));  // same bytes and size, other time

        Assert.Equal(0, Run(bucket, "--delete-local", "--apply"));
        Assert.Equal("aaaa", LocalText(1, "a.jpg"));
        Assert.Contains("deleted: 0 files", output.ToString());
        Assert.Contains("changed or gone meanwhile: 1", output.ToString());
    }

    [Fact]
    public void ALocalFileThatVanishesAfterTheWriteWasRefusedIsSkipped()
    {
        Local(1, "a.jpg", "aaaa");
        var bucket = Bucket(true);
        bucket.OnList = () => { if (memory.Stat(1, "a.jpg") is null) Remote(memory, 1, "a.jpg", "aaaa"); };
        bucket.OnStat = () => disk.Delete(1, "a.jpg");

        Assert.Equal(0, Run(bucket, "--apply"));
        Assert.Contains("taken away meanwhile: 1", output.ToString());
        Assert.DoesNotContain("different:", output.ToString());
    }

    [Fact]
    public void AnAccountLimitTouchesOnlyThatAccount()
    {
        Local(1, "a.jpg", "aaaa"); Local(2, "b.jpg", "bbbb");

        Assert.Equal(0, Run(Bucket(true), "--apply", "--account", "2"));
        Assert.Null(memory.Stat(1, "a.jpg"));
        Assert.NotNull(memory.Stat(2, "b.jpg"));
        Assert.Equal(0, memory.Calls("Accounts"));
        Assert.Contains("account 2:", output.ToString());
        Assert.DoesNotContain("account 1:", output.ToString());
    }

    [Fact]
    public void OnlyTheListedUsagesAreAccepted()
    {
        Assert.NotNull(PhotoMove.Parse([]));
        Assert.Equal(new PhotoMoveOptions(true, false, true, false, 12), PhotoMove.Parse(["--delete-local", "--apply", "--account", "12"]));
        Assert.Null(PhotoMove.Parse(["--verify", "--apply"]));  // a verify writes nothing
        Assert.Null(PhotoMove.Parse(["--verify", "--pull"]));
        Assert.Null(PhotoMove.Parse(["--delete-local", "--pull"]));
        Assert.Null(PhotoMove.Parse(["--account"]));
        Assert.Null(PhotoMove.Parse(["--account", "-1"]));
        Assert.Null(PhotoMove.Parse(["--account", "x"]));
        Assert.Null(PhotoMove.Parse(["--aply"]));
        Assert.Null(PhotoMove.Parse(["now"]));
    }
}

[Collection("ProcessState")]  // the entry point swaps the console and the exit hook
public sealed class PhotoMoveCommandTests : IDisposable
{
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    [Fact]
    public void WithoutAPhotoStoreBlockItSaysSoAndExits1()
    {
        var (code, text, err) = host.Run(["admin", "photos-move"]);
        Assert.Equal(1, code);
        Assert.Contains("no photo_store block", err);
        Assert.Equal("", text);
    }

    [Fact]
    public void ABadUsageIsExit1WithTheUsage()
    {
        var (code, _, err) = host.Run(["admin", "photos-move", "--verify", "--apply"]);
        Assert.Equal(1, code);
        Assert.Contains("admin photos-move", err);
    }
}
