using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>`backup &lt;folder&gt; [keep] --offsite` (#1871): the daily copies go to the backup bucket, are checked and get a marker; a failure is logged and alerted and leaves every local file alone.
/// Then only the copies beyond keep_local that the bucket is proven to hold are deleted (#1872).
/// A test lowers <see cref="BackupStores.MaxSinglePut"/>, so the class shares R2BackupStoreTests' collection (it lowers the limit too).</summary>
[Collection("BackupLimits")]
public class BackupOffsiteTests : IDisposable
{
    readonly string tmp = Directory.CreateTempSubdirectory("offsite").FullName;
    readonly string data, bak;
    readonly MemoryBackupStore bucket = new();
    readonly Capture hook = new();
    readonly StringWriter output = new(), error = new();
    readonly JsonObject cfg = new()
    {
        ["backup_store"] = new JsonObject { ["endpoint"] = $"https://{FakeR2.Host}", ["bucket"] = FakeR2.Bucket, ["access_key_id"] = FakeR2.AccessKey, ["secret_access_key"] = FakeR2.Secret },
        ["review_webhook"] = "https://hook.test/alerts",
    };

    public BackupOffsiteTests()
    {
        (data, bak) = (Path.Combine(tmp, "data"), Path.Combine(tmp, "bak"));
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(bak);
        new Store(Path.Combine(data, "state.db")).CreateAccount(1, "one", new JsonObject { ["user_id"] = 1, ["handle"] = "one" });
    }

    public void Dispose() => Fixtures.DeleteDir(tmp);

    sealed class Capture : HttpMessageHandler
    {
        public readonly List<string> Texts = [];
        public Action? OnPost;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            OnPost?.Invoke();
            Texts.Add((string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["content"]!);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    /// <summary>The bucket behind it, whose Stat answers something else.</summary>
    sealed class Lying(IBackupStore inner, Func<BackupObject, BackupObject> answer) : IBackupStore
    {
        public BackupObject? Stat(string key) => inner.Stat(key) is { } o ? answer(o) : null;
        public bool Put(string key, string file, string md5Hex) => inner.Put(key, file, md5Hex);
        public IReadOnlyList<BackupObject> List(string prefix = "backups/") => inner.List(prefix);
        public void Get(string key, string toFile) => inner.Get(key, toFile);
        public bool Delete(string key) => inner.Delete(key);
    }

    static string Today => DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    int Offsite(params string[] args) => DbBackup.Command(args, data, cfg, output, error, _ => bucket, new HttpClient(hook));

    int Upload(IBackupStore store) => DbBackup.Upload(store, bak, cfg, output, error, new HttpClient(hook));

    // a daily copy written at <hour>:15:00 UTC, so its key ends in <hour>1500
    string Daily(string day, string text, int hour = 3)
    {
        var file = Path.Combine(bak, $"state-{day}.db");
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, hour, 15, 0, DateTimeKind.Utc));
        return file;
    }

    static string KeyOf(string copy) => $"backups/{Path.GetFileNameWithoutExtension(copy)}-{File.GetLastWriteTimeUtc(copy).ToString("HHmmss", CultureInfo.InvariantCulture)}.db";

    static string Md5(string file) => Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(file)));

    static string[] Lines(StringWriter w) => w.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    string[] Files() => [.. Directory.GetFiles(bak).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    [Fact]
    public void ARunPutsTheDaysCopyUnderItsKeyWithItsSizeAndMd5AndWritesItsMarker()
    {
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        var copy = Path.Combine(bak, $"state-{Today}.db");
        var key = KeyOf(copy);
        Assert.Matches($@"^backups/state-{Today}-\d{{6}}\.db$", key);
        var bytes = File.ReadAllBytes(copy);
        Assert.Equal(key, Assert.Single(bucket.Objects).Key);
        Assert.Equal(bytes, bucket.Objects[key]);
        var marker = JsonNode.Parse(File.ReadAllText(copy + ".offsite"))!;
        Assert.Equal(key, (string)marker["key"]!);
        Assert.Equal(bytes.Length, (long)marker["length"]!);
        Assert.Equal(Md5(copy), (string)marker["md5"]!);
        Assert.Equal(File.GetLastWriteTimeUtc(copy), (DateTime)marker["mtime_utc"]!);
        Assert.InRange((DateTime)marker["uploaded_utc"]!, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        Assert.True(OffsiteMarker.Verified(bucket, copy));
        Assert.Equal([$"backup: {copy}", $"backup upload: {key} {bytes.Length} bytes md5 ok"], Lines(output));
        Assert.Empty(Lines(error));
        Assert.Empty(hook.Texts);
    }

    public static TheoryData<string> Faults => ["throws", "times out", "wrong size", "wrong md5"];

    [Theory, MemberData(nameof(Faults))]
    public void AFailedUploadLeavesEveryLocalCopyAloneAlertsOnceExits2AndTheNextRunUploads(string fault)
    {
        var old = Daily("20200101", "an older copy");
        var (oldMd5, oldTime) = (Md5(old), File.GetLastWriteTimeUtc(old));
        IBackupStore store = fault switch
        {
            "throws" => Failing(new R2Exception("R2 PutObject: HTTP 403 AccessDenied")),
            "times out" => Failing(new TimeoutException()),
            "wrong size" => new Lying(bucket, o => o with { Length = o.Length + 1 }),
            _ => new Lying(bucket, o => o with { Md5 = new string('0', 32) }),
        };
        Assert.Equal(2, DbBackup.Run(data, bak, 7, store, cfg, output, error, new HttpClient(hook)));
        var today = Path.Combine(bak, $"state-{Today}.db");
        Assert.Equal(["state-20200101.db", $"state-{Today}.db"], Files());  // no marker
        Assert.Equal((oldMd5, oldTime), (Md5(old), File.GetLastWriteTimeUtc(old)));
        Assert.Equal(2, Lines(error).Count(l => l.StartsWith("backup upload failed: ", StringComparison.Ordinal)));
        var alert = Assert.Single(hook.Texts);
        Assert.StartsWith("\U0001F4BE **Backup upload failed**\nfile: ", alert);
        Assert.Contains("\nfile: state-20200101.db\nwhy: ", alert);
        Assert.Contains($"\nfile: state-{Today}.db\nwhy: ", alert);
        Assert.Contains("\nrun: `docker compose logs --tail 50 server-backup`", alert);

        bucket.Fault = null;
        Assert.Equal(0, Upload(bucket));
        Assert.True(OffsiteMarker.Verified(bucket, old));
        Assert.True(OffsiteMarker.Verified(bucket, today));
        Assert.Equal(File.ReadAllBytes(old), bucket.Objects[KeyOf(old)]);
    }

    MemoryBackupStore Failing(Exception e)
    {
        bucket.Fault = (method, _) => method == "Put" ? e : null;
        return bucket;
    }

    [Fact]
    public void OnlyCopiesNotVerifiedGoUpNewestFirstAndASecondRunOnlyLooks()
    {
        var first = Daily("20200101", "one");
        Assert.Equal(0, Upload(bucket));
        string[] later = [Daily("20200103", "three"), Daily("20200102", "two")];
        bucket.Calls.Clear();
        Assert.Equal(0, Upload(bucket));
        Assert.Equal([.. later.Select(f => $"Put {KeyOf(f)}")], bucket.Calls.Where(c => c.StartsWith("Put ", StringComparison.Ordinal)));
        Assert.Equal(3, bucket.Objects.Count);
        bucket.Calls.Clear();
        Assert.Equal(0, Upload(bucket));
        Assert.Equal([.. later.Append(first).Select(f => $"Stat {KeyOf(f)}")], bucket.Calls);
    }

    [Fact]
    public void ACopyReplacedTheSameDayGoesUpAgainUnderANewKey()
    {
        var copy = Daily("20200101", "morning");
        Assert.Equal(0, Upload(bucket));
        var morning = KeyOf(copy);
        Daily("20200101", "evening", hour: 18);
        Assert.Equal(0, Upload(bucket));
        Assert.NotEqual(morning, KeyOf(copy));
        Assert.Equal("evening"u8.ToArray(), bucket.Objects[KeyOf(copy)]);
        Assert.Equal(KeyOf(copy), OffsiteMarker.Read(copy)!.Key);
    }

    [Fact]
    public void AKeyTheBucketHoldsWithOtherBytesIsAFailureAndWithTheSameBytesIsVerified()
    {
        var ours = Daily("20200101", "ours");
        bucket.Seed(KeyOf(ours), "theirs"u8.ToArray());
        var same = Daily("20200102", "same");
        bucket.Seed(KeyOf(same), "same"u8.ToArray());
        Assert.Equal(2, Upload(bucket));
        Assert.Equal("theirs"u8.ToArray(), bucket.Objects[KeyOf(ours)]);
        Assert.False(File.Exists(ours + ".offsite"));
        Assert.True(OffsiteMarker.Verified(bucket, same));
        Assert.Equal(["backup upload failed: state-20200101.db: the key exists with other bytes"], Lines(error));
        Assert.Single(hook.Texts);
    }

    [Fact]
    public void ACopyNearTheLimitGoesUpWithAWarningAndOneOverItIsNotSent()
    {
        var (limit, warn) = (BackupStores.MaxSinglePut, BackupStores.WarnSize);
        try
        {
            (BackupStores.MaxSinglePut, BackupStores.WarnSize) = (100, 50);
            var near = Daily("20200102", new string('n', 60));
            Assert.Equal(0, Upload(bucket));
            Assert.True(OffsiteMarker.Verified(bucket, near));
            Assert.Equal("\U0001F4BE **Backup near the upload limit**\nfile: state-20200102.db\nsize: 60\nlimit: 100\nrun: `docker compose logs --tail 50 server-backup`", Assert.Single(hook.Texts));

            hook.Texts.Clear();
            bucket.Calls.Clear();
            Daily("20200101", new string('b', 101));
            Assert.Equal(2, Upload(bucket));
            Assert.Equal([$"Stat {KeyOf(near)}"], bucket.Calls);  // nothing asked for the big one
            Assert.Equal(["backup upload skipped: state-20200101.db: 101 bytes is over the single-PUT limit (100 bytes)"], Lines(error));
            Assert.Equal("\U0001F4BE **Backup too big for one upload**\nfile: state-20200101.db\nsize: 101\nlimit: 100\nrun: `docker compose logs --tail 50 server-backup`", Assert.Single(hook.Texts));
        }
        finally
        {
            (BackupStores.MaxSinglePut, BackupStores.WarnSize) = (limit, warn);
        }
    }

    [Theory]
    [InlineData(false, true, "", 2)]  // the daily loop without --offsite
    [InlineData(true, false, "", 2)]  // --offsite without the block
    [InlineData(false, true, "pre-x", 1)]  // the pre-deploy copy: backup /backups/pre-<tag> 1
    public void WithoutTheFlagOrTheBlockTheBucketIsNeverAskedAndTheRotationIsAsBefore(bool flag, bool block, string sub, int keep)
    {
        var folder = Path.Combine(bak, sub);
        Directory.CreateDirectory(folder);
        foreach (var day in new[] { "20200101", "20200102", "20200103" })
            File.WriteAllText(Path.Combine(folder, $"state-{day}.db"), "old");
        if (!block) cfg.Remove("backup_store");
        bucket.Fault = (_, _) => new InvalidOperationException("no call expected");
        var opened = false;
        string[] args = flag ? [folder, $"{keep}", "--offsite"] : [folder, $"{keep}"];
        Assert.Equal(0, DbBackup.Command(args, data, cfg, output, error, _ => { opened = true; return bucket; }, new HttpClient(hook)));
        Assert.False(opened);
        Assert.Empty(bucket.Calls);
        Assert.Equal(new[] { $"state-{Today}.db", "state-20200103.db" }.Take(keep).Order(StringComparer.Ordinal), Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ARotationThatDeletesACopyDeletesItsMarkerAndMarkersCountForNothing()
    {
        foreach (var day in new[] { "20200101", "20200102", "20200103" }) Daily(day, day);
        Assert.Equal(0, Upload(bucket));
        DbBackup.Run(data, bak, 2);
        Assert.Equal(["state-20200103.db", "state-20200103.db.offsite", $"state-{Today}.db"], Files());
    }

    [Fact]
    public void TheUploadRunsUnderTheBackupLock()
    {
        Exception? second = null;
        bucket.Fault = (method, _) =>
        {
            if (method == "Put") second ??= Record.Exception(() => DbBackup.Run(data, bak, 7));
            return null;
        };
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        Assert.IsAssignableFrom<IOException>(second);
    }

    [Fact]
    public void NoLineOrAlertHoldsTheKeyIdTheSecretOrASignature()
    {
        Daily("20200101", "one");
        Daily("20200102", "two");
        Daily("20200103", "three");
        var fake = new FakeR2
        {
            Fault = request => !request.StartsWith("PUT ", StringComparison.Ordinal) ? null
                : request.Contains("20200103", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.Forbidden, "SignatureDoesNotMatch")
                : throw (request.Contains("20200102", StringComparison.Ordinal) ? (Exception)new HttpRequestException($"refused: {FakeR2.AccessKey} {FakeR2.Secret} Signature=abc") : new TaskCanceledException($"timed out: {FakeR2.Secret}")),
        };
        Assert.Equal(2, Upload(FakeR2.BackupStore(fake)));
        var all = string.Join("\n", [output.ToString(), error.ToString(), .. hook.Texts]);
        Assert.Equal(3, Lines(error).Count(l => l.StartsWith("backup upload failed: ", StringComparison.Ordinal)));
        foreach (var secret in new[] { FakeR2.AccessKey, FakeR2.Secret, "Signature=", "Credential=" })
            Assert.DoesNotContain(secret, all);

        fake.Fault = null;
        Assert.Equal(0, Upload(FakeR2.BackupStore(fake)));  // the real store: the ETag is the MD5
        Assert.Equal(3, fake.Objects.Count);
    }

    [Fact]
    public void AMarkerThatCannotBeWrittenIsAFailureAndLeavesTheCopyAndNoMarkerFile()
    {
        var copy = Daily("20200101", "one");
        var (md5, time) = (Md5(copy), File.GetLastWriteTimeUtc(copy));
        Directory.CreateDirectory(copy + ".offsite.tmp");  // the marker's write fails, after a good upload, as a disk error would
        Assert.Equal(2, Upload(bucket));
        Assert.Equal((md5, time), (Md5(copy), File.GetLastWriteTimeUtc(copy)));
        Assert.False(File.Exists(copy + ".offsite"));
        Assert.False(File.Exists(copy + ".offsite.tmp"));
        Assert.StartsWith("backup upload failed: state-20200101.db: ", Assert.Single(Lines(error)));
        Assert.StartsWith("\U0001F4BE **Backup upload failed**\nfile: state-20200101.db\n", Assert.Single(hook.Texts));

        Assert.Equal(File.ReadAllBytes(copy), bucket.Objects[KeyOf(copy)]);
        Directory.Delete(copy + ".offsite.tmp");
        Assert.Equal(0, Upload(bucket));  // the object is there: the next run only writes the marker
        Assert.True(OffsiteMarker.Verified(bucket, copy));
    }

    [Fact]
    public void AReplacedCopyNeverKeepsTheOldMarkerEvenWithTheSameMtime()
    {
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        var copy = Path.Combine(bak, $"state-{Today}.db");
        var proof = OffsiteMarker.Read(copy)!;
        new Store(Path.Combine(data, "state.db")).CreateAccount(2, "two", new JsonObject { ["user_id"] = 2, ["handle"] = "two" });
        DbBackup.Run(data, bak, 7);  // a local-only run replaces the day's copy
        Assert.False(File.Exists(copy + ".offsite"));
        File.SetLastWriteTimeUtc(copy, proof.MtimeUtc);  // the same filesystem time, so the same key
        Assert.Equal(proof.Key, KeyOf(copy));
        Assert.NotEqual(proof.Md5, Md5(copy));
        bucket.Locked = true;
        Assert.Equal(2, Upload(bucket));
        Assert.Equal([$"backup upload failed: state-{Today}.db: the key exists with other bytes"], Lines(error));
        Assert.False(OffsiteMarker.Verified(bucket, copy));
    }

    [Fact]
    public void ACopyThatVanishesDuringTheRunIsItsOwnFailureAndTheOthersStillGoUp()
    {
        var newest = Daily("20200103", "three");
        var gone = Daily("20200102", "two");
        var oldest = Daily("20200101", "one");
        var first = KeyOf(newest);
        bucket.Fault = (method, key) =>
        {
            if (method == "Put" && key == first) File.Delete(gone);
            return null;
        };
        Assert.Equal(2, Upload(bucket));
        Assert.True(OffsiteMarker.Verified(bucket, newest));
        Assert.True(OffsiteMarker.Verified(bucket, oldest));
        Assert.StartsWith("backup upload failed: state-20200102.db: FileNotFoundException", Assert.Single(Lines(error)));
        Assert.Contains("\nfile: state-20200102.db\n", Assert.Single(hook.Texts));
    }

    [Fact]
    public void AMarkedCopyIsNotVerifiedWhenTheStatFails()
    {
        var copy = Daily("20200101", "one");
        Assert.Equal(0, Upload(bucket));
        bucket.Fault = (method, _) => method == "Stat" ? new R2Exception("R2 HeadObject: HTTP 503") : null;
        Assert.False(OffsiteMarker.Verified(bucket, copy));
    }

    [Fact]
    public void UnderABucketLockAPutWhoseReplyWasLostIsVerifiedByTheRetry()
    {
        var copy = Daily("20200101", "one");
        var fake = new FakeR2 { Locked = true };
        var puts = 0;
        fake.Fault = request =>
        {
            if (!request.StartsWith("PUT ", StringComparison.Ordinal) || puts++ > 0) return null;
            fake.Seed(KeyOf(copy), File.ReadAllBytes(copy));  // the first try landed
            throw new HttpRequestException("the answer broke off");
        };
        Assert.Equal(0, Upload(FakeR2.BackupStore(fake)));
        Assert.Equal([$"PUT {KeyOf(copy)}", $"PUT {KeyOf(copy)}", $"HEAD {KeyOf(copy)}"], fake.Requests);  // the retry is the lock's 409
        Assert.True(OffsiteMarker.Verified(FakeR2.BackupStore(fake), copy));
        Assert.Empty(Lines(error));
        Assert.Empty(hook.Texts);
    }

    [Fact]
    public void UnderABucketLockACopyUploadedBeforeACrashGetsItsMarkerAndOtherBytesAreAFailure()
    {
        var landed = Daily("20200101", "landed");
        var other = Daily("20200102", "ours");
        var fake = new FakeR2 { Locked = true };
        fake.Seed(KeyOf(landed), File.ReadAllBytes(landed));  // the run that put it stopped before the marker
        fake.Seed(KeyOf(other), "theirs"u8.ToArray());
        Assert.Equal(2, Upload(FakeR2.BackupStore(fake)));
        Assert.True(OffsiteMarker.Verified(FakeR2.BackupStore(fake), landed));
        Assert.Contains($"backup upload: {KeyOf(landed)} 6 bytes md5 ok", Lines(output));
        Assert.False(File.Exists(other + ".offsite"));
        Assert.Equal(["backup upload failed: state-20200102.db: the key exists with other bytes"], Lines(error));
        Assert.Equal("theirs"u8.ToArray(), fake.Objects[KeyOf(other)].Bytes);
    }

    [Fact]
    public void WithoutAWebhookTheFailureIsAStderrLineAndManyFailuresFitOneMessage()
    {
        for (var day = 1; day <= 9; day++) Daily($"2020010{day}", $"copy {day}");
        bucket.Fault = (_, _) => new R2Exception("R2 PutObject: " + new string('x', 300));
        Assert.Equal(2, Upload(bucket));
        Assert.All(Lines(error), l => Assert.EndsWith(": R2Exception: R2 PutObject: " + new string('x', 200 - "R2Exception: R2 PutObject: ".Length), l));  // why: at most 200 characters
        var alert = Assert.Single(hook.Texts);
        Assert.InRange(alert.Length, 1, 2000);
        Assert.EndsWith(" more in the log", alert);

        cfg.Remove("review_webhook");
        error.GetStringBuilder().Clear();
        Assert.Equal(2, Upload(bucket));
        Assert.Single(hook.Texts);
        Assert.Equal("backup alert not sent: review_webhook: not set", Lines(error)[^1]);
    }

    void KeepLocal(int n) => ((JsonObject)cfg["backup_store"]!)["keep_local"] = n;

    string[] Olds(int n) => [.. Enumerable.Range(1, n).Select(day => Daily($"202001{day:00}", $"copy {day}"))];

    string[] Pruned(string verb) => [.. Lines(output).Where(l => l.StartsWith($"backup prune: {verb} ", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    [Fact]
    public void FiveDailiesAllUploadedKeepTheNewestTwoAndTheOthersGoWithTheirMarkers()
    {
        Olds(4);
        KeepLocal(2);
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        Assert.Equal(["state-20200104.db", "state-20200104.db.offsite", $"state-{Today}.db", $"state-{Today}.db.offsite"], Files());
        Assert.Equal(["backup prune: removed state-20200101.db", "backup prune: removed state-20200102.db", "backup prune: removed state-20200103.db"], Pruned("removed"));
        Assert.Empty(Pruned("kept"));
        Assert.Equal(5, bucket.Objects.Count);
    }

    public static TheoryData<string> NotVerified => ["no marker", "stale marker", "object missing", "other md5"];

    [Theory, MemberData(nameof(NotVerified))]
    public void AnOlderCopyTheBucketIsNotProvenToHoldStaysAndTheOthersArePruned(string why)
    {
        var olds = Olds(5);
        var bad = olds[1];  // state-20200102.db
        var key = KeyOf(bad);
        if (why != "no marker") Assert.Equal(0, Upload(bucket));
        switch (why)
        {
            case "no marker": bucket.Fault = (method, k) => method == "Put" && k == key ? new R2Exception("R2 PutObject: HTTP 503") : null; break;
            case "stale marker": Daily("20200102", "copy 2, again"); break;  // other bytes, same time: the same key, which holds the old ones
            case "object missing":
                bucket.Delete(key);
                bucket.Fault = (method, k) => method == "Put" && k == key ? new R2Exception("R2 PutObject: HTTP 503") : null;
                break;
            default: bucket.Seed(key, "copy 9"u8.ToArray()); break;  // the same length
        }
        KeepLocal(2);
        Assert.Equal(2, Offsite(bak, "7", "--offsite"));
        Assert.True(File.Exists(bad));
        Assert.Equal(["backup prune: kept state-20200102.db: not verified in the bucket"], Pruned("kept"));
        Assert.Equal(["backup prune: removed state-20200101.db", "backup prune: removed state-20200103.db", "backup prune: removed state-20200104.db"], Pruned("removed"));
        Assert.Equal(["state-20200102.db", "state-20200105.db", $"state-{Today}.db"], Files().Where(f => f.EndsWith(".db", StringComparison.Ordinal)));
    }

    [Fact]
    public void AStoreWhoseStatThrowsDeletesNothing()
    {
        Olds(5);
        Assert.Equal(0, Upload(bucket));
        var before = Files();
        bucket.Fault = (method, _) => method == "Stat" ? new R2Exception("R2 HeadObject: HTTP 503") : null;
        KeepLocal(1);
        Assert.Equal(2, Offsite(bak, "7", "--offsite"));
        Assert.Equal([.. before.Append($"state-{Today}.db").Order(StringComparer.Ordinal)], Files());
        Assert.Equal(5, Pruned("kept").Length);
        Assert.Empty(Pruned("removed"));
    }

    [Fact]
    public void DuringAnOutageNoCopyIsDeletedNotEvenBeyondTheOldKeep()
    {
        Olds(9);
        bucket.Fault = (_, _) => new R2Exception("R2: no connection");
        Assert.Equal(2, Offsite(bak, "7", "--offsite"));  // the old rotation would leave 7
        Assert.Equal(10, Files().Length);
        Assert.Equal(8, Pruned("kept").Length);
        Assert.Empty(Pruned("removed"));
    }

    [Fact]
    public void WithKeepLocal1AndEverythingVerifiedTheDaysCopyStays()
    {
        Olds(3);
        KeepLocal(1);
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        Assert.Equal([$"state-{Today}.db", $"state-{Today}.db.offsite"], Files());
        Assert.True(OffsiteMarker.Verified(bucket, Path.Combine(bak, $"state-{Today}.db")));
    }

    [Fact]
    public void AMarkerCopiedBesideAnotherDailyProvesNothingForIt()
    {
        var one = Daily("20200101", "one");
        Assert.Equal(0, Upload(bucket));
        var two = Daily("20200102", "two");  // the same length and time
        File.Copy(one + ".offsite", two + ".offsite");
        Assert.False(OffsiteMarker.Verified(bucket, two));
        bucket.Fault = (method, key) => method == "Put" && key == KeyOf(two) ? new R2Exception("R2 PutObject: HTTP 503") : null;
        KeepLocal(1);
        Assert.Equal(2, Offsite(bak, "7", "--offsite"));
        Assert.Equal("two", File.ReadAllText(two));
        Assert.Equal(["backup prune: kept state-20200102.db: not verified in the bucket"], Pruned("kept"));
        Assert.Equal(["backup prune: removed state-20200101.db"], Pruned("removed"));
    }

    [Fact]
    public void ACopyWhoseBytesContradictItsMarkerLosesTheMarkerAndIsNeverPruned()
    {
        var copy = Daily("20200101", "one");
        Assert.Equal(0, Upload(bucket));
        Daily("20200101", "two");  // other bytes, the same length and time, the marker left
        var (key, stats) = (KeyOf(copy), 0);
        bucket.Fault = (method, k) => method == "Stat" && k == key && ++stats == 1 ? new R2Exception("R2 HeadObject: HTTP 503") : null;
        KeepLocal(1);
        Assert.Equal(2, Offsite(bak, "7", "--offsite"));
        Assert.Equal(["backup upload failed: state-20200101.db: the key exists with other bytes"], Lines(error).Where(l => l.StartsWith("backup upload failed: ", StringComparison.Ordinal)));
        Assert.Equal("two", File.ReadAllText(copy));
        Assert.False(File.Exists(copy + ".offsite"));
        Assert.Equal(["backup prune: kept state-20200101.db: not verified in the bucket"], Pruned("kept"));

        bucket.Fault = null;
        output.GetStringBuilder().Clear();
        error.GetStringBuilder().Clear();
        Assert.Equal(2, Offsite(bak, "7", "--offsite"));  // the next run: the conflict again, and still no proof
        Assert.Equal(["backup upload failed: state-20200101.db: the key exists with other bytes"], Lines(error).Where(l => l.StartsWith("backup upload failed: ", StringComparison.Ordinal)));
        Assert.Equal("two", File.ReadAllText(copy));
        Assert.False(File.Exists(copy + ".offsite"));
        Assert.Equal(["backup prune: kept state-20200101.db: not verified in the bucket"], Pruned("kept"));
    }

    // the old marker of `one` beside `two` (other bytes, the same length and time), held open so it cannot be read by the upload; readable again after the uploads (the alert), before the prune
    string HeldStaleMarker(FileShare share)
    {
        var copy = Daily("20200101", "one");
        Assert.Equal(0, Upload(bucket));
        Daily("20200101", "two");
        var held = new FileStream(copy + ".offsite", FileMode.Open, FileAccess.Read, share);
        hook.OnPost = held.Dispose;
        KeepLocal(1);
        try { Assert.Equal(2, Offsite(bak, "7", "--offsite")); }
        finally { held.Dispose(); }
        hook.OnPost = null;
        Assert.Equal("two", File.ReadAllText(copy));
        Assert.Equal(["backup prune: kept state-20200101.db: not verified in the bucket"], Pruned("kept"));
        return copy;
    }

    [Fact]
    public void AMarkerThatCannotBeReadNorDeletedKeepsItsCopyInTheRun()
    {
        HeldStaleMarker(FileShare.None);  // Windows refuses the delete (the copy's failure, so not pruned); Linux deletes it
        Assert.StartsWith("backup upload failed: state-20200101.db: ", Assert.Single(Lines(error)));
    }

    [Fact]
    public void AMarkerThatCannotBeReadIsDeletedBeforeTheUploadAndItsCopyIsNeverPruned()
    {
        var copy = HeldStaleMarker(OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);  // unreadable, deletable: what FileShare.None is on Linux, where the server runs
        Assert.Equal(["backup upload failed: state-20200101.db: the key exists with other bytes"], Lines(error));
        Assert.False(File.Exists(copy + ".offsite"));

        output.GetStringBuilder().Clear();
        error.GetStringBuilder().Clear();
        Assert.Equal(2, Offsite(bak, "7", "--offsite"));
        Assert.Equal(["backup upload failed: state-20200101.db: the key exists with other bytes"], Lines(error));
        Assert.Equal("two", File.ReadAllText(copy));
        Assert.False(File.Exists(copy + ".offsite"));
        Assert.Equal(["backup prune: kept state-20200101.db: not verified in the bucket"], Pruned("kept"));
    }

    [Fact]
    public void ALaterDatedCopyNeverPushesOutTheDaysCopy()
    {
        Daily("29991231", "from a clock that ran ahead");
        KeepLocal(1);
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        Assert.Equal([$"state-{Today}.db", $"state-{Today}.db.offsite", "state-29991231.db", "state-29991231.db.offsite"], Files());
        Assert.DoesNotContain("backup prune", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ForeignFilesPreDeployCopiesAndTheirMarkersAreNeverTouchedAndAnOrphanMarkerGoes()
    {
        Olds(2);
        string[] foreign = ["notes.txt", "state-1.db", "state-1.db.offsite", "state-before-x.db", "state-2020010.db", "state-20200101.db.bak", Path.Combine("pre-abc", "state-20200101.db")];
        Directory.CreateDirectory(Path.Combine(bak, "pre-abc"));
        foreach (var f in foreign) File.WriteAllText(Path.Combine(bak, f), f);
        File.WriteAllText(Path.Combine(bak, "state-20191231.db.offsite"), "{}");  // its copy was deleted by hand
        File.WriteAllText(Path.Combine(bak, "state-20191230.db.offsite.tmp"), "");
        KeepLocal(1);
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        foreach (var f in foreign) Assert.Equal(f, File.ReadAllText(Path.Combine(bak, f)));
        Assert.Equal([.. foreign.Where(f => !f.Contains("pre-")).Concat([$"state-{Today}.db", $"state-{Today}.db.offsite"]).Order(StringComparer.Ordinal)], Files());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void WithoutTheFlagOrTheBlockTheDefaultRotationKeeps7(bool flag, bool block)
    {
        Olds(9);
        if (!block) cfg.Remove("backup_store");
        Assert.Equal(0, DbBackup.Command(flag ? [bak, "--offsite"] : [bak], data, cfg, output, error, _ => throw new InvalidOperationException("no store expected"), new HttpClient(hook)));
        Assert.Equal([.. Enumerable.Range(4, 6).Select(day => $"state-202001{day:00}.db").Append($"state-{Today}.db")], Files());
        Assert.DoesNotContain("backup prune", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("mtime")]
    public void ACopyThatChangesWhileTheBucketIsAskedStays(string change)
    {
        var old = Olds(2)[0];
        Assert.Equal(0, Upload(bucket));
        var (key, time, stats) = (KeyOf(old), File.GetLastWriteTimeUtc(old), 0);
        bucket.Fault = (method, k) =>
        {
            if (method == "Stat" && k == key && ++stats == 2)  // the prune's look, after the upload's
            {
                if (change == "length") File.AppendAllText(old, "x");
                File.SetLastWriteTimeUtc(old, change == "length" ? time : time.AddSeconds(1));
            }
            return null;
        };
        KeepLocal(1);
        Assert.Equal(0, Offsite(bak, "7", "--offsite"));
        Assert.Equal(2, stats);
        Assert.True(File.Exists(old));
        Assert.Equal(["backup prune: kept state-20200101.db: not verified in the bucket"], Pruned("kept"));
        Assert.Equal(["backup prune: removed state-20200102.db"], Pruned("removed"));
    }
}
