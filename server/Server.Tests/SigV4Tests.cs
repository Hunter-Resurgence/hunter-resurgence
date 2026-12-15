namespace Resurgence.Server.Tests;

/// <summary>The signer against signatures AWS published, so none of them is computed by the code under test.
/// Sources: AWS's "Signature Version 4 test suite" (aws4_testsuite, `get-vanilla`, `get-vanilla-query-order-key-case`, `post-vanilla-query`, `get-utf8`; its `.authz` files, as copied in botocore's tests/unit/auth/aws4_testsuite)
/// and the examples of "Signature Calculations for the Authorization Header: Transferring Payload in a Single Chunk" of the S3 API reference (bucket `examplebucket`, 2013-05-24).</summary>
public class SigV4Tests
{
    // the suite's example credentials (AWS documentation's, not real ones)
    const string SuiteKey = "AKIDEXAMPLE", SuiteSecret = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";
    const string S3Key = "AKIAIOSFODNN7EXAMPLE", S3Secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    const string EmptySha = "e3b0c44298fc1c149afbf4c8996fb924" + "27ae41e4649b934ca495991b7852b855";
    static readonly DateTime SuiteTime = new(2015, 8, 30, 12, 36, 0, DateTimeKind.Utc), S3Time = new(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc);

    static string Suite(string method, string path, (string, string)[] query) =>
        SigV4.Authorization(SuiteKey, SuiteSecret, "us-east-1", "service", method, path, query, [("Host", "example.amazonaws.com"), ("X-Amz-Date", "20150830T123600Z")], EmptySha, SuiteTime);

    static string Expected(string signature) =>
        $"AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/service/aws4_request, SignedHeaders=host;x-amz-date, Signature={signature}";

    [Fact]
    public void GetVanilla() =>
        Assert.Equal(Expected("5fa00fa31553b73ebf1942676e86291e" + "8372ff2a2260956d9b8aae1d763fbf31"), Suite("GET", "/", []));

    [Fact]
    public void GetVanillaQueryOrderKeyCase() =>  // GET /?Param2=value2&Param1=value1: the query is sorted
        Assert.Equal(Expected("b97d918cfa904a5beff61c982a1b6f45" + "8b799221646efd99d3219ec94cdf2500"), Suite("GET", "/", [("Param2", "value2"), ("Param1", "value1")]));

    [Fact]
    public void PostVanillaQuery() =>
        Assert.Equal(Expected("28038455d6de14eafc1f9222cf5aa6f1" + "a96197d7deb8263271d420d138af7f11"), Suite("POST", "/", [("Param1", "value1")]));

    [Fact]
    public void GetUtf8() =>  // GET /ሴ: the path is percent-encoded as its UTF-8 bytes (/%E1%88%B4)
        Assert.Equal(Expected("8318018e0b0f223aa2bbf98705b62bb7" + "87dc9c0e678f255a891fd03141be5d85"), Suite("GET", "/ሴ", []));

    [Fact]
    public void S3GetObjectWithARange()
    {
        var auth = SigV4.Authorization(S3Key, S3Secret, "us-east-1", "s3", "GET", "/test.txt", [],
            [("host", "examplebucket.s3.amazonaws.com"), ("range", "bytes=0-9"), ("x-amz-content-sha256", EmptySha), ("x-amz-date", "20130524T000000Z")], EmptySha, S3Time);
        Assert.Equal("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, Signature=f0e8bdb87c964420e857bd35b5d6ed31" + "0bd44f0170aba48dd91039c6036bdb41", auth);
    }

    [Fact]
    public void S3PutObjectWithASpecialCharacterInTheKeyAndABody()
    {
        var body = "Welcome to Amazon S3."u8.ToArray();  // the key is test$file.text: `$` is sent as %24
        var auth = SigV4.Authorization(S3Key, S3Secret, "us-east-1", "s3", "PUT", "/test$file.text", [],
            [("Host", "examplebucket.s3.amazonaws.com"), ("Date", "Fri, 24 May 2013 00:00:00 GMT"), ("x-amz-date", "20130524T000000Z"), ("x-amz-storage-class", "REDUCED_REDUNDANCY"), ("x-amz-content-sha256", SigV4.Sha256Hex(body))],
            SigV4.Sha256Hex(body), S3Time);
        Assert.EndsWith("Signature=98ad721746da40c64f1a55b78f14c238" + "d841ea1380cd77a1b5971af0ece108bd", auth);
        Assert.Contains("SignedHeaders=date;host;x-amz-content-sha256;x-amz-date;x-amz-storage-class,", auth);
    }

    [Fact]
    public void S3ListObjectsWithTwoQueryParameters() =>  // GET /?max-keys=2&prefix=J
        Assert.EndsWith("Signature=34b48302e7b5fa45bde8084f4b7868a8" + "6f0a534bc59db6670ed5711ef69dc6f7", SigV4.Authorization(S3Key, S3Secret, "us-east-1", "s3", "GET", "/",
            [("prefix", "J"), ("max-keys", "2")], [("host", "examplebucket.s3.amazonaws.com"), ("x-amz-content-sha256", EmptySha), ("x-amz-date", "20130524T000000Z")], EmptySha, S3Time));

    [Fact]
    public void S3GetBucketLifecycleWithAValuelessQueryParameter() =>  // GET /?lifecycle: `lifecycle=`
        Assert.EndsWith("Signature=fea454ca298b7da1c68078a5d1bdbfbb" + "e0d65c699e0f91ac7a200a0136783543", SigV4.Authorization(S3Key, S3Secret, "us-east-1", "s3", "GET", "/",
            [("lifecycle", "")], [("host", "examplebucket.s3.amazonaws.com"), ("x-amz-content-sha256", EmptySha), ("x-amz-date", "20130524T000000Z")], EmptySha, S3Time));

    [Theory]
    [InlineData("photos/7/100%.jpg", "photos/7/100%25.jpg")]  // a literal % is %25, so a name is never decoded twice
    [InlineData("photos/7/a%41.jpg", "photos/7/a%2541.jpg")]
    [InlineData("photos/7/a b.jpg", "photos/7/a%20b.jpg")]  // a space is %20, never +
    [InlineData("photos/7/é-ሴ.jpg", "photos/7/%C3%A9-%E1%88%B4.jpg")]
    [InlineData("A-z_0.9~", "A-z_0.9~")]  // the unreserved characters stay
    [InlineData("a+b=c&d!*'()", "a%2Bb%3Dc%26d%21%2A%27%28%29")]
    public void KeysAreEncodedPerRfc3986AndTheSlashStays(string raw, string encoded) => Assert.Equal(encoded, SigV4.Encode(raw, keepSlash: true));

    [Fact]
    public void ASlashInAQueryValueIsEncodedAndTheQueryIsSortedByEncodedName() =>
        Assert.Equal("delimiter=%2F&list-type=2&prefix=photos%2F", SigV4.Query([("prefix", "photos/"), ("list-type", "2"), ("delimiter", "/")]));
}
