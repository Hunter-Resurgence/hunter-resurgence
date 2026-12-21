using System.Net;
using System.Text.Json.Nodes;

namespace Resurgence.Server.Tests;

/// <summary>`admin photos-check`: the steps against a fake bucket, and the command through the real entry point.</summary>
[Collection("ProcessState")]  // the entry point swaps the console and the exit hook
public class PhotoCheckTests : IDisposable
{
    readonly FakeR2 bucket = new();
    readonly StringWriter output = new(), error = new();
    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    int Run() => PhotoCheck.Run(FakeR2.Config, output, error, FakeR2.Store(bucket));

    [Fact]
    public void EveryStepPassesAndTheProbeIsGone()
    {
        Assert.Equal(0, Run());
        var text = output.ToString();
        Assert.StartsWith($"photos-check: {FakeR2.Host}, bucket {FakeR2.Bucket}", text);
        foreach (var step in new[] { "put", "stat", "read", "list", "accounts", "write-once", "delete", "delete-many" })
            Assert.Matches($@"(?m)^{step}: ok, \d+ ms", text);
        Assert.Contains("etag is the MD5: yes", text);
        Assert.EndsWith("photos-check: ok" + Environment.NewLine, text);
        Assert.Equal("", error.ToString());
        Assert.Empty(bucket.Objects);
        Assert.Matches(@"^PUT photos/0/check-[0-9a-f]{32}\.jpg$", bucket.Requests[0]);
    }

    [Theory]
    [InlineData("GET", "read")]
    [InlineData("PUT", "put")]
    [InlineData("HEAD", "stat")]
    public void AFailedStepIsExit1NamingTheStatusAndCodeAndTheProbeIsStillRemoved(string method, string step)
    {
        // the first request of the method fails with a 403; the cleanup's own HEAD and DELETE go through (a HEAD fails at the stat step, then the cleanup's HEAD is the second)
        var seen = 0;
        bucket.Fault = request => request.StartsWith(method, StringComparison.Ordinal) && ++seen == 1 ? FakeR2.Error(HttpStatusCode.Forbidden, "AccessDenied") : null;
        Assert.Equal(1, Run());
        Assert.Contains($"{step} failed: R2 ", error.ToString());
        Assert.Contains(method == "HEAD" ? "HTTP 403" : "HTTP 403 AccessDenied", error.ToString());  // a HEAD answer has no body, so no code
        Assert.DoesNotContain("photos-check: ok", output.ToString());
        Assert.Empty(bucket.Objects);
    }

    [Fact]
    public void ARemovalThatFailsIsReportedWithTheObjectToRemove()
    {
        bucket.Fault = request => request.StartsWith("GET", StringComparison.Ordinal) || request.StartsWith("DELETE", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.Forbidden, "AccessDenied") : null;
        Assert.Equal(1, Run());
        Assert.Matches(@"the probe object could not be removed \(R2 DeleteObject: HTTP 403 AccessDenied\): remove photos/0/check-[0-9a-f]{32}\.jpg by hand", error.ToString());
        Assert.Single(bucket.Objects);
    }

    [Fact]
    public void AnExceptionOfAnotherKindStillRemovesTheProbes()
    {
        var failed = false;
        bucket.Fault = request => request.StartsWith("GET photos/0/check-", StringComparison.Ordinal) && !failed && (failed = true) ? throw new InvalidOperationException("boom") : null;
        Assert.Throws<InvalidOperationException>(() => Run());
        Assert.Empty(bucket.Objects);
    }

    [Fact]
    public void ABatchDeleteThatFailsIsReportedAndItsProbeIsRemovedOneByOne()
    {
        bucket.Fault = request => request.StartsWith("POST", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.Forbidden, "AccessDenied") : null;
        Assert.Equal(1, Run());
        Assert.Contains("delete-many failed: R2 DeleteObjects: HTTP 403 AccessDenied", error.ToString());
        Assert.Empty(bucket.Objects);
    }

    [Fact]
    public void ABucketThatOverwritesAWriteOnceNameFails()
    {
        var puts = 0;
        bucket.Fault = request => request.StartsWith("PUT", StringComparison.Ordinal) && ++puts == 2 ? new HttpResponseMessage(HttpStatusCode.OK) : null;  // the second PUT ignores If-None-Match
        Assert.Equal(1, Run());
        Assert.Contains("write-once failed: overwrote an existing object", error.ToString());
        Assert.Empty(bucket.Objects);
    }

    [Fact]
    public void WithoutABlockItSaysSoAndExits0()
    {
        Assert.Equal(0, PhotoCheck.Run(null, output, error));
        Assert.Contains("no photo_store block", output.ToString());
        var (code, text, err) = host.Run(["admin", "photos-check"]);
        Assert.Equal((0, ""), (code, err));
        Assert.Contains("no photo_store block", text);
    }

    [Fact]
    public void TheCommandWithABlockIsExit1WhenTheBucketAnswersNothingAndNeverPrintsTheSecret()
    {
        host.Config["photo_store"] = new JsonObject { ["endpoint"] = "https://127.0.0.1:1", ["bucket"] = FakeR2.Bucket, ["access_key_id"] = FakeR2.AccessKey, ["secret_access_key"] = FakeR2.Secret };  // a closed local port: no network
        var (code, text, err) = host.Run(["admin", "photos-check"]);
        Assert.Equal(1, code);
        Assert.Contains("photos-check: 127.0.0.1, bucket bkt", text);
        Assert.Contains("put failed: R2 PutObject: no answer", err);
        foreach (var all in new[] { text, err })
        {
            Assert.DoesNotContain(FakeR2.Secret, all);
            Assert.DoesNotContain(FakeR2.AccessKey, all);
        }
    }

    [Fact]
    public void TheCommandTakesNoArguments()
    {
        var (code, _, err) = host.Run(["admin", "photos-check", "now"]);
        Assert.Equal(1, code);
        Assert.Contains("admin photos-check", err);
    }
}
