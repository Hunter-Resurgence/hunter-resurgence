using System.Net;
using System.Text.Json.Nodes;

namespace Resurgence.Server.Tests;

/// <summary>`admin backups-check`: the steps against a fake bucket (the lock rule is a refused DELETE) and the command through the real entry point.</summary>
[Collection("ProcessState")]  // the entry point swaps the console and the exit hook
public class BackupCheckTests : IDisposable
{
    readonly FakeR2 bucket = new();
    readonly StringWriter output = new(), error = new();
    readonly ProgramHost host = new();
    static readonly BackupStoreConfig Config = new(FakeR2.Config, 2);

    public void Dispose() => host.Dispose();

    int Run(IBackupStore? store = null) => BackupCheck.Run(Config, output, error, store ?? FakeR2.BackupStore(bucket));

    void Lock() => bucket.Fault = request => request.StartsWith("DELETE", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.Forbidden, "AccessDenied") : null;

    void AssertNoSecretNoKey()
    {
        foreach (var text in new[] { output.ToString(), error.ToString() })
        {
            Assert.DoesNotContain(FakeR2.Secret, text);
            Assert.DoesNotContain(FakeR2.AccessKey, text);
            Assert.DoesNotContain("backups/check-", text);
            Assert.DoesNotContain("Signature=", text);
        }
    }

    [Fact]
    public void EveryStepPassesAndTheRefusedDeleteIsTheWantedAnswer()
    {
        Lock();
        Assert.Equal(0, Run());
        var text = output.ToString();
        Assert.StartsWith($"backups-check: {FakeR2.Host}, bucket {FakeR2.Bucket}", text);
        foreach (var step in new[] { "put", "head", "get", "list" })
            Assert.Matches($@"(?m)^{step}: ok, \d+ ms", text);
        Assert.Contains("md5 equal", text);
        Assert.Matches(@"(?m)^delete: refused \(the bucket lock is active\)", text);
        Assert.Contains("lifecycle rule", text);
        Assert.Equal("", error.ToString());
        Assert.Single(bucket.Objects);  // the probe stays
        Assert.Matches(@"^PUT backups/check-\d{8}-\d{6}-[0-9a-f]{8}\.txt$", bucket.Requests[0]);
        AssertNoSecretNoKey();
    }

    [Fact]
    public void AnAcceptedDeleteIsAWarningAndExit2()
    {
        Assert.Equal(2, Run());
        Assert.Contains("WARNING: delete accepted: the bucket has no lock rule, a key can delete backups", error.ToString());
        Assert.DoesNotContain("delete: refused", output.ToString());
        Assert.DoesNotContain("backups-check: ok", output.ToString());
        AssertNoSecretNoKey();
    }

    [Fact]
    public void AnAcceptedDeleteIsAlsoExit2WithTheMemoryStore() => Assert.Equal(2, Run(new MemoryBackupStore()));

    [Fact]
    public void TheMemoryStoreWithItsLockIsExit0()
    {
        var store = new MemoryBackupStore { Locked = true };
        Assert.Equal(0, Run(store));
        Assert.Equal(["Put", "Stat", "Get", "List", "Delete"], store.Calls.Select(c => c.Split(' ')[0]));
    }

    [Fact]
    public void APutThatIsRefusedStopsAtPutWithTheStatusAndCode()
    {
        bucket.Fault = request => request.StartsWith("PUT", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.Forbidden, "AccessDenied") : null;
        Assert.Equal(2, Run());
        Assert.Contains("put: FAILED: R2 PutObject: HTTP 403 AccessDenied", error.ToString());
        Assert.DoesNotContain("head:", output.ToString());
        AssertNoSecretNoKey();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnErrorCodeThatIsNoKnownS3CodeIsNeverPrinted(bool accessKey)
    {
        var code = accessKey ? FakeR2.AccessKey : new string('a', 64);  // an access key id, or as long as a signature
        bucket.Fault = request => request.StartsWith("PUT", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.Forbidden, code) : null;
        Assert.Equal(2, Run());
        Assert.Contains("put: FAILED: R2 PutObject: HTTP 403", error.ToString());
        Assert.DoesNotContain(code, error.ToString() + output);
        AssertNoSecretNoKey();
    }

    [Fact]
    public void ALocalFileErrorInAStepIsFailedByItsTypeAndExit2AndNeverOk()
    {
        var store = new MemoryBackupStore { Locked = true, Fault = (method, _) => method == "Get" ? new IOException("disk full at C:\\private\\path " + FakeR2.Secret) : null };
        Assert.Equal(2, Run(store));
        Assert.Contains("get: FAILED: IOException", error.ToString());
        Assert.DoesNotContain("private", error.ToString());
        Assert.DoesNotContain(FakeR2.Secret, error.ToString());
        Assert.DoesNotContain("backups-check: ok", output.ToString());
        Assert.DoesNotContain("Delete", string.Join(' ', store.Calls));
    }

    [Fact]
    public void AnOverwrittenProbeKeyFailsAtPut()
    {
        bucket.Fault = request => request.StartsWith("PUT", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed") : null;
        Assert.Equal(2, Run());
        Assert.Contains("put: FAILED: the probe key exists already", error.ToString());
    }

    [Theory]
    [InlineData(256, "0123456789abcdef0123456789abcdef")]  // the right size and another MD5
    [InlineData(255, null)]  // another size and no MD5 (a multipart ETag)
    public void AHeadWithAnotherSizeOrMd5FailsAtHead(int length, string? etag)
    {
        bucket.Fault = request =>
        {
            if (!request.StartsWith("HEAD", StringComparison.Ordinal)) return null;
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) { Headers = { ContentLength = length, LastModified = DateTimeOffset.UtcNow } } };
            if (etag is not null) reply.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue($"\"{etag}\"");
            return reply;
        };
        Assert.Equal(2, Run());
        Assert.Contains($"head: FAILED: {length} bytes, md5 different", error.ToString());
        Assert.DoesNotContain("get: ok", output.ToString());
    }

    [Fact]
    public void AGetThatReturnsOtherBytesFailsAtGet()
    {
        bucket.Fault = request => request.StartsWith("GET backups/check-", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[256]) } : null;
        Assert.Equal(2, Run());
        Assert.Contains("get: FAILED", error.ToString());
        Assert.DoesNotContain("list:", output.ToString());
    }

    [Fact]
    public void AProbeThatTheListingDoesNotHoldFailsAtList()
    {
        bucket.Fault = request => request.StartsWith("GET ?", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<ListBucketResult><IsTruncated>false</IsTruncated></ListBucketResult>") } : null;
        Assert.Equal(2, Run());
        Assert.Contains("list: FAILED", error.ToString());
        Assert.DoesNotContain("delete", output.ToString());
        Assert.Empty(bucket.Requests.Where(r => r.StartsWith("DELETE", StringComparison.Ordinal)));
    }

    [Fact]
    public void ADeleteThatFailsWithA5xxIsAFailedStep()
    {
        bucket.Fault = request => request.StartsWith("DELETE", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.InternalServerError, "InternalError") : null;
        Assert.Equal(2, Run());
        Assert.Contains("delete: FAILED: R2 DeleteObject: HTTP 500 InternalError", error.ToString());
        AssertNoSecretNoKey();
    }

    [Fact]
    public void WithoutABlockItSaysSoAndExits1()
    {
        Assert.Equal(1, BackupCheck.Run(null, output, error));
        Assert.Contains("no backup_store block", output.ToString());
        var (code, text, err) = host.Run(["admin", "backups-check"]);
        Assert.Equal((1, ""), (code, err));
        Assert.Contains("no backup_store block", text);
    }

    [Fact]
    public void TheCommandWithABlockIsExit2WhenTheBucketAnswersNothingAndNeverPrintsTheSecret()
    {
        host.Config["backup_store"] = new JsonObject { ["endpoint"] = "https://127.0.0.1:1", ["bucket"] = FakeR2.Bucket, ["access_key_id"] = FakeR2.AccessKey, ["secret_access_key"] = FakeR2.Secret };  // a closed local port: no network
        var (code, text, err) = host.Run(["admin", "backups-check"]);
        Assert.Equal(2, code);
        Assert.Contains("backups-check: 127.0.0.1, bucket bkt", text);
        Assert.Contains("put: FAILED: R2 PutObject: no answer", err);
        foreach (var all in new[] { text, err })
        {
            Assert.DoesNotContain(FakeR2.Secret, all);
            Assert.DoesNotContain(FakeR2.AccessKey, all);
        }
    }

    [Fact]
    public void ABadBlockStopsTheCommandNamingTheKey()
    {
        host.Config["backup_store"] = new JsonObject { ["endpoint"] = "https://127.0.0.1:1", ["bucket"] = "ab", ["access_key_id"] = "k", ["secret_access_key"] = "s" };
        var (code, _, err) = host.Run(["admin", "backups-check"]);
        Assert.NotEqual(0, code);
        Assert.Contains("backup_store.bucket", err);
    }

    [Fact]
    public void TheCommandTakesNoArguments()
    {
        var (code, _, err) = host.Run(["admin", "backups-check", "now"]);
        Assert.Equal(1, code);
        Assert.Contains("admin backups-check", err);
    }
}
