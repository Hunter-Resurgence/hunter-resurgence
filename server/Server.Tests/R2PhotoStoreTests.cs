using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Resurgence.Server.Tests;

/// <summary>The shared contract over a fake bucket that checks every request's signature.</summary>
public sealed class R2PhotoStoreContract : PhotoStoreContract
{
    protected override IPhotoStore Create() => FakeR2.Store(new FakeR2());
}

public class R2PhotoStoreTests
{
    readonly FakeR2 bucket = new();
    readonly R2PhotoStore store;
    static readonly byte[] A = [1, 2, 3], B = [4, 5, 6, 7];

    public R2PhotoStoreTests() => store = FakeR2.Store(bucket);

    [Fact]
    public void ObjectsLiveAtPhotosAccountName()
    {
        store.Write(7, "a b-é.jpg", A);
        Assert.Equal(["photos/7/a b-é.jpg"], bucket.Objects.Keys);
        Assert.Equal(A, store.Read(7, "a b-é.jpg"));
        Assert.Equal(["PUT photos/7/a b-é.jpg", "GET photos/7/a b-é.jpg"], bucket.Requests);
    }

    [Theory]
    [InlineData("a.jpg", "image/jpeg")]
    [InlineData("a.JPEG", "image/jpeg")]
    [InlineData("a.png", "image/png")]
    [InlineData("a.webp", "image/webp")]
    [InlineData("kills_3.html", "application/octet-stream")]  // a saved score page is never text/html in the bucket
    [InlineData("avatar", "application/octet-stream")]
    public void ContentTypeFollowsTheExtension(string name, string type)
    {
        store.Write(7, name, A);
        Assert.Equal(type, bucket.Objects[$"photos/7/{name}"].ContentType);
    }

    [Fact]
    public void EveryPutCarriesItsMd5AndOnlyAWriteOnceOneIfNoneMatch()
    {
        store.Write(7, "a.jpg", A);
        store.Write(7, "b.jpg", A, overwrite: false);
        Assert.All(bucket.Sent, h => Assert.StartsWith($"AWS4-HMAC-SHA256 Credential={FakeR2.AccessKey}/", h["authorization"]));
        Assert.All(bucket.Sent, h => Assert.Contains("/auto/s3/aws4_request, SignedHeaders=", h["authorization"]));
        Assert.Equal(Convert.ToBase64String(MD5.HashData(A)), bucket.Sent[0]["content-md5"]);
        Assert.False(bucket.Sent[0].ContainsKey("if-none-match"));
        Assert.Equal("*", bucket.Sent[1]["if-none-match"]);
        Assert.Contains("content-md5;content-type;host;if-none-match;x-amz-content-sha256;x-amz-date", bucket.Sent[1]["authorization"]);
    }

    [Fact]
    public void AnExistingNameWithoutOverwriteIs412AndFalseWithoutARetry()
    {
        store.Write(7, "a.jpg", A);
        bucket.Requests.Clear();
        Assert.False(store.Write(7, "a.jpg", B, overwrite: false));
        Assert.Equal(["PUT photos/7/a.jpg"], bucket.Requests);
        Assert.Equal(A, store.Read(7, "a.jpg"));
    }

    [Fact]
    public void StatTakesTheEtagAsTheMd5OnlyWhenItIsOne()
    {
        bucket.Seed("photos/7/plain.jpg", A);
        bucket.Seed("photos/7/multipart.jpg", A, "0123456789abcdef0123456789abcdef-3");
        bucket.Seed("photos/7/upper.jpg", A, "0123456789ABCDEF0123456789ABCDEF");
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(A)), store.Stat(7, "plain.jpg")!.Md5);
        Assert.Null(store.Stat(7, "multipart.jpg")!.Md5);
        Assert.Equal("0123456789abcdef0123456789abcdef", store.Stat(7, "upper.jpg")!.Md5);
        Assert.Null(store.List(7, "multipart").Single().Md5);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(A)), store.List(7, "plain").Single().Md5);
    }

    [Fact]
    public void AListOf2500KeysIsReadInThreePages()
    {
        for (var i = 0; i < 2500; i++) bucket.Seed($"photos/7/{i:D5}.jpg", A);
        bucket.Seed("photos/8/other.jpg", A);
        bucket.Seed("photos/70/other.jpg", A);  // another account whose id starts like this one
        bucket.Requests.Clear();
        var all = store.List(7);
        Assert.Equal(2500, all.Count);
        Assert.Equal(Enumerable.Range(0, 2500).Select(i => $"{i:D5}.jpg"), all.Select(p => p.Name));
        Assert.Equal(3, bucket.Requests.Count);
        Assert.All(bucket.Requests, r => Assert.StartsWith("GET ?", r));
        Assert.DoesNotContain("continuation-token", bucket.Requests[0]);
        Assert.Contains("continuation-token", bucket.Requests[2]);
    }

    [Fact]
    public void AccountsAreReadFromThePrefixListingAcrossPages()
    {
        bucket.PageSize = 1000;
        for (var i = 1; i <= 2500; i++) bucket.Seed($"photos/{i}/a.jpg", A);
        bucket.Seed("photos/notes/a.jpg", A);
        bucket.Seed("photos/stray.jpg", A);
        Assert.Equal(Enumerable.Range(1, 2500).Select(i => (long)i).Order(), store.Accounts().Order());
    }

    [Fact]
    public void AKeyThatIsNoPictureIsNotListedButGoesWithTheAccount()
    {
        bucket.Seed("photos/7/a.jpg", A);
        bucket.Seed("photos/7/b.tmp", A);
        bucket.Seed("photos/7/sub/c.jpg", A);
        Assert.Equal(["a.jpg"], store.List(7).Select(p => p.Name));
        Assert.Equal(3, store.DeleteAccount(7));
        Assert.Empty(bucket.Objects);
    }

    [Fact]
    public void DeleteAccountDeletesInBatchesOf1000()
    {
        for (var i = 0; i < 2500; i++) bucket.Seed($"photos/7/{i:D5}.jpg", A);
        bucket.Seed("photos/8/keep.jpg", A);
        bucket.Requests.Clear();
        Assert.Equal(2500, store.DeleteAccount(7));
        Assert.Equal(["photos/8/keep.jpg"], bucket.Objects.Keys);
        Assert.Equal(3, bucket.Requests.Count(r => r.StartsWith("POST ?delete", StringComparison.Ordinal)));
    }

    [Fact]
    public void AFailedDeleteBatchThrowsAndTheRestIsLeft()
    {
        for (var i = 0; i < 2500; i++) bucket.Seed($"photos/7/{i:D5}.jpg", A);
        var batches = 0;
        bucket.Fault = request => request.StartsWith("POST", StringComparison.Ordinal) && ++batches >= 2 ? FakeR2.Error(HttpStatusCode.InternalServerError, "InternalError") : null;  // the second batch, and its retries
        var error = Assert.Throws<R2Exception>(() => store.DeleteAccount(7));
        Assert.Contains("DeleteObjects", error.Message);
        Assert.Contains("500", error.Message);
        Assert.Equal(1500, bucket.Objects.Count);  // the first batch went, the second never did, the third was not tried
    }

    [Fact]
    public void AKeyTheBatchReportsAsNotDeletedThrows()
    {
        bucket.Seed("photos/7/a.jpg", A);
        bucket.Fault = request => request.StartsWith("POST", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<DeleteResult><Error><Key>photos/7/a.jpg</Key><Code>AccessDenied</Code><Message>no</Message></Error></DeleteResult>") } : null;
        var error = Assert.Throws<R2Exception>(() => store.DeleteAccount(7));
        Assert.Contains("1 of 1 not deleted", error.Message);
        Assert.Contains("AccessDenied", error.Message);
        Assert.DoesNotContain("a.jpg", error.Message);
    }

    [Theory]
    [InlineData("<Error><Code>AccessDenied</Code></Error>")]  // a 200 that is an error document
    [InlineData("<DeleteResult/>")]  // a 200 that confirms nothing
    [InlineData("<DeleteResult><Deleted><Key>photos/7/other.jpg</Key></Deleted></DeleteResult>")]  // a key that was not sent
    public void ABatchAnswerThatDoesNotConfirmEveryKeyThrows(string answer)
    {
        bucket.Seed("photos/7/a.jpg", A);
        bucket.Fault = request => request.StartsWith("POST", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) } : null;
        var error = Assert.Throws<R2Exception>(() => store.DeleteAccount(7));
        Assert.Contains("R2 DeleteObjects:", error.Message);
        Assert.DoesNotContain("a.jpg", error.Message);
    }

    [Fact]
    public void AMissingBucketIsAnExceptionForEveryOperationAndTheBucketIsListedOnceWhenItIsThere()
    {
        var wrong = new R2PhotoStore(FakeR2.Config with { Bucket = "other" }, new HttpClient(bucket)) { Backoff = TimeSpan.Zero };
        Assert.Contains("NoSuchBucket", Assert.Throws<R2Exception>(() => wrong.Read(7, "a.jpg")).Message);
        Assert.Contains("ListObjectsV2: HTTP 404 NoSuchBucket", Assert.Throws<R2Exception>(() => wrong.Stat(7, "a.jpg")).Message);  // a HEAD answer has no body to name the error: the bucket is listed
        // a HEAD 404 has no body: the bucket is asked once, and a bucket that is not there throws
        bucket.Fault = request => request.StartsWith("HEAD", StringComparison.Ordinal) || request.StartsWith("GET ?", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.NotFound) : null;
        Assert.Contains("ListObjectsV2: HTTP 404", Assert.Throws<R2Exception>(() => store.Stat(7, "a.jpg")).Message);
        bucket.Fault = null;
        bucket.Requests.Clear();
        Assert.Null(store.Stat(7, "a.jpg"));
        Assert.Null(store.Stat(7, "b.jpg"));
        Assert.Single(bucket.Requests, "GET ?list-type=2&max-keys=1&prefix=photos%2F");
    }

    [Theory]
    [InlineData("<Error><Code>AccessDenied</Code></Error>")]  // a 200 that is an error document
    [InlineData("<ListBucketResult/>")]  // no IsTruncated: not a listing
    [InlineData("<ListBucketResult><IsTruncated>maybe</IsTruncated></ListBucketResult>")]
    public void AListingAnswerThatIsNoListingThrowsInsteadOfReadingAsEmpty(string answer)
    {
        bucket.Seed("photos/7/a.jpg", A);
        bucket.Fault = request => request.StartsWith("GET ?", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) } : null;
        Assert.Contains("not a listing", Assert.Throws<R2Exception>(() => store.List(7)).Message);
        Assert.Contains("not a listing", Assert.Throws<R2Exception>(() => store.Accounts().ToList()).Message);
        Assert.Contains("not a listing", Assert.Throws<R2Exception>(() => store.DeleteAccount(7)).Message);
        Assert.Single(bucket.Objects);
    }

    [Fact]
    public void ARedirectIsAnErrorAndTheSignedRequestIsNotSentAgain()
    {
        bucket.Fault = request => request.StartsWith("PUT", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri("https://elsewhere.test/x") } } : null;
        Assert.Contains("HTTP 307", Assert.Throws<R2Exception>(() => store.Write(7, "a.jpg", A)).Message);
        Assert.Single(bucket.Requests);
    }

    [Fact]
    public void AGetThatIs404WithAnyCodeButNoSuchKeyThrows()
    {
        bucket.Fault = request => request.StartsWith("GET", StringComparison.Ordinal) ? FakeR2.Error(HttpStatusCode.NotFound, "SomethingElse") : null;
        Assert.Contains("SomethingElse", Assert.Throws<R2Exception>(() => store.Read(7, "a.jpg")).Message);
    }

    [Fact]
    public void AHeadAnswerWithoutLastModifiedThrowsInsteadOfBecomingTimeZero()
    {
        bucket.Fault = request => request.StartsWith("HEAD", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) { Headers = { ContentLength = 3 } } } : null;
        Assert.Contains("no Content-Length or Last-Modified", Assert.Throws<R2Exception>(() => store.Stat(7, "a.jpg")).Message);
    }

    [Fact]
    public void ADoctypeInAnAnswerIsRefusedAndNeverExpanded()
    {
        bucket.Fault = request => request.StartsWith("GET ?", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<!DOCTYPE r [<!ENTITY e \"boom\">]><ListBucketResult><IsTruncated>false</IsTruncated></ListBucketResult>") } : null;
        Assert.Contains("not XML", Assert.Throws<R2Exception>(() => store.List(7)).Message);
    }

    [Fact]
    public void DeletingAMissingNameIsFalseAndSendsNoDelete()
    {
        Assert.False(store.Delete(7, "no.jpg"));
        Assert.Equal(["HEAD photos/7/no.jpg", "GET ?list-type=2&max-keys=1&prefix=photos%2F"], bucket.Requests);  // R2 answers 204 to a DELETE of a missing key: the HEAD says it was not there, a one-key listing that the bucket is
    }

    [Fact]
    public void A500ThenA200IsOneSuccessfulRead()
    {
        bucket.Seed("photos/7/a.jpg", A);
        var calls = 0;
        bucket.Fault = request => request.StartsWith("GET", StringComparison.Ordinal) && ++calls == 1 ? FakeR2.Error(HttpStatusCode.InternalServerError, "InternalError") : null;
        Assert.Equal(A, store.Read(7, "a.jpg"));
        Assert.Equal(2, bucket.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void A429Or5xxIsRetriedTwiceAndThenThrowsWithTheStatus(HttpStatusCode status)
    {
        bucket.Seed("photos/7/a.jpg", A);
        bucket.Fault = _ => FakeR2.Error(status, "SlowDown");
        var error = Assert.Throws<R2Exception>(() => store.Read(7, "a.jpg"));
        Assert.Contains($"HTTP {(int)status} SlowDown", error.Message);
        Assert.Equal(3, bucket.Requests.Count);
    }

    [Theory]
    [InlineData(typeof(TaskCanceledException))]  // the HttpClient's timeout
    [InlineData(typeof(HttpRequestException))]
    public void ATimeoutOrAConnectionErrorIsRetried(Type failure)
    {
        bucket.Seed("photos/7/a.jpg", A);
        var calls = 0;
        bucket.Fault = _ => ++calls == 1 ? throw (Exception)Activator.CreateInstance(failure)! : null;
        Assert.Equal(A, store.Read(7, "a.jpg"));
        Assert.Equal(2, bucket.Requests.Count);
    }

    [Fact]
    public void NoAnswerThreeTimesThrowsWithoutALeakOfTheRequest()
    {
        bucket.Fault = _ => throw new HttpRequestException("connection refused");
        var error = Assert.Throws<R2Exception>(() => store.Read(7, "a.jpg"));
        Assert.Equal("R2 GetObject: no answer (HttpRequestException)", error.Message);
        Assert.Equal(3, bucket.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "AccessDenied")]
    [InlineData(HttpStatusCode.BadRequest, "InvalidRequest")]
    [InlineData(HttpStatusCode.Unauthorized, "Unauthorized")]
    public void A4xxIsAnExceptionWithTheStatusAndCodeAndNoRetry(HttpStatusCode status, string code)
    {
        bucket.Fault = _ => FakeR2.Error(status, code);
        var error = Assert.Throws<R2Exception>(() => store.Write(7, "secret-name.jpg", A));
        Assert.Equal($"R2 PutObject: HTTP {(int)status} {code}", error.Message);
        Assert.Single(bucket.Requests);
        // never the key, the name, the access key or the secret
        Assert.DoesNotContain("secret-name", error.ToString());
        Assert.DoesNotContain(FakeR2.Secret, error.ToString());
        Assert.DoesNotContain(FakeR2.AccessKey, error.ToString());
    }

    [Fact]
    public void A404IsNothingAndIsNotRetried()
    {
        Assert.Null(store.Read(7, "no.jpg"));
        Assert.Null(store.Stat(7, "no.jpg"));
        Assert.Equal(["GET photos/7/no.jpg", "HEAD photos/7/no.jpg", "GET ?list-type=2&max-keys=1&prefix=photos%2F"], bucket.Requests);  // the HEAD 404 has no body: one listing says the bucket is there
    }

    [Fact]
    public void AWrongBucketNameOnAReadIsAnExceptionNotAMissingPicture()
    {
        bucket.Fault = _ => FakeR2.Error(HttpStatusCode.NotFound, "NoSuchBucket");
        Assert.Equal("R2 GetObject: HTTP 404 NoSuchBucket", Assert.Throws<R2Exception>(() => store.Read(7, "a.jpg")).Message);
        Assert.Single(bucket.Requests);
    }

    [Fact]
    public void ABadSignatureFromTheBucketIsAnExceptionNotAMissingPicture()
    {
        var wrong = new R2PhotoStore(R2Config.Parse(System.Text.Json.Nodes.JsonNode.Parse($$"""{"endpoint": "https://{{FakeR2.Host}}", "bucket": "{{FakeR2.Bucket}}", "access_key_id": "k", "secret_access_key": "other"}"""))!, new HttpClient(bucket)) { Backoff = TimeSpan.Zero };
        var error = Assert.Throws<R2Exception>(() => wrong.Read(7, "a.jpg"));
        Assert.Equal("R2 GetObject: HTTP 403 SignatureDoesNotMatch", error.Message);
        Assert.Single(bucket.Requests);
    }

    [Fact]
    public void ARefusedNameSendsNoRequest()
    {
        Assert.Throws<ArgumentException>(() => store.Read(7, "../a.jpg"));
        Assert.Throws<ArgumentException>(() => store.Write(7, "a/b.jpg", A));
        Assert.Empty(bucket.Requests);
    }

    [Fact]
    public void TheClockSignsEachRequestAndTheBucketRefusesAStaleOne()
    {
        bucket.Seed("photos/7/a.jpg", A);
        var times = new Queue<DateTime>([DateTime.UtcNow.AddMinutes(-30), DateTime.UtcNow]);  // the first attempt's clock is too old for the bucket (15 minutes)
        var skewed = new R2PhotoStore(FakeR2.Config, new HttpClient(bucket)) { Backoff = TimeSpan.Zero, Clock = () => times.Count > 1 ? times.Dequeue() : times.Peek() };
        Assert.Equal("R2 GetObject: HTTP 403 RequestTimeTooSkewed", Assert.Throws<R2Exception>(() => skewed.Read(7, "a.jpg")).Message);
        Assert.Equal(A, skewed.Read(7, "a.jpg"));
    }

    [Fact]
    public void ABodyIsSentWithTheRealSha256AndInOneRequest()
    {
        var picture = RandomNumberGenerator.GetBytes(3 << 20);
        Assert.True(store.Write(7, "big.jpg", picture));
        Assert.Equal(SigV4.Sha256Hex(picture), bucket.Sent[0]["x-amz-content-sha256"]);
        Assert.Equal(picture, store.Read(7, "big.jpg"));
        Assert.Equal(["PUT photos/7/big.jpg", "GET photos/7/big.jpg"], bucket.Requests);
    }

    [Fact]
    public void ConfigNeverWritesTheKeys()
    {
        Assert.Equal($"{FakeR2.Host}/{FakeR2.Bucket}", FakeR2.Config.ToString());
        Assert.DoesNotContain(FakeR2.Secret, FakeR2.Config.ToString());
        Assert.DoesNotContain(FakeR2.Secret, Encoding.UTF8.GetString(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(FakeR2.Config)));
    }
}
