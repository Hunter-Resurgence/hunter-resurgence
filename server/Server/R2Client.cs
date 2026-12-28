// The request core both R2 stores share (#1843, #1869): SigV4 signing, the tries, the S3 error code, the XML listing. Path-style, signed by <see cref="SigV4"/>; no AWS package.
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace Resurgence.Server;

/// <summary>One answer: the status, the body (empty for a HEAD, a download or a refused one's file) and the headers the stores read.</summary>
sealed record R2Reply(int Status, byte[] Body, string? ETag, long? Length, DateTime? Modified);

/// <summary>A request is tried up to three times when it times out, fails to connect, or answers 5xx or 429; any 4xx is final. The calls with a small body use a client with a 30 s limit; a file PUT or GET has its own, long one
/// (60 minutes in all), and never holds the file in memory.</summary>
sealed class R2Client(R2Config config, HttpClient? http = null, bool knownCodesOnly = false)
{
    /// <summary>The S3 error codes the backup store repeats (`knownCodesOnly`): any other text in an error document, an access key or a signature among it, is not echoed, only the HTTP status.</summary>
    static readonly HashSet<string> KnownCodes = new(StringComparer.Ordinal)
    {
        "AccessDenied", "BadDigest", "EntityTooLarge", "EntityTooSmall", "ExpiredToken", "IncompleteBody", "InternalError", "InvalidAccessKeyId", "InvalidArgument", "InvalidBucketName", "InvalidDigest",
        "InvalidRequest", "InvalidToken", "MalformedXML", "MethodNotAllowed", "MissingContentLength", "NoSuchBucket", "NoSuchKey", "NotImplemented", "ObjectLockedByBucketPolicy", "OperationAborted", "PreconditionFailed",
        "RequestTimeTooSkewed", "RequestTimeout", "ServiceUnavailable", "SignatureDoesNotMatch", "SlowDown", "Unauthorized", "XAmzContentSHA256Mismatch",
    };

    const string Region = "auto", Service = "s3", Unsigned = "UNSIGNED-PAYLOAD";
    const int Attempts = 3;
    static readonly HttpClient Shared = Make(TimeSpan.FromSeconds(30)), SharedBody = Make(TimeSpan.FromMinutes(60));  // the connections are renewed so a changed DNS answer is picked up; a redirect is an error, never followed with the signed request

    // no drain: a try that is given up closes its connection at once, instead of up to 2 s later, past its limit
    static HttpClient Make(TimeSpan timeout) => new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false, MaxResponseDrainSize = 0 }) { Timeout = timeout };

    readonly HttpClient small = http ?? Shared, big = http ?? SharedBody;
    volatile bool bucketKnown;

    /// <summary>Tests set the clock and a zero backoff.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    public TimeSpan Backoff { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How often a request is tried.</summary>
    public int Tries { get; init; } = Attempts;

    /// <summary>How long one try of <see cref="Call"/> may take, its whole answer included; null: the HttpClient's own limit.</summary>
    public TimeSpan? TryLimit { get; init; }

    /// <summary>How long one try of a file download may take in all, headers and body: the HttpClient's own limit ends at the headers when the body is streamed, so a stalled body would wait for ever.</summary>
    public TimeSpan BodyLimit { get; set; } = TimeSpan.FromMinutes(60);

    public string BucketPath => $"/{config.Bucket}";

    public string ObjectPath(string key) => $"/{config.Bucket}/{key}";

    /// <summary>A 404 means "no such object" only when the bucket is there: a GET names the error (`NoSuchKey`; any other code, `NoSuchBucket` above all, throws); a HEAD has no body, so the first HEAD 404 is followed by a one-key listing
    /// under <paramref name="probePrefix"/>, and a bucket that is not there throws instead of reading as an empty store.</summary>
    public bool Missing(R2Reply reply, string operation, string probePrefix)
    {
        if (reply.Status != 404) return false;
        if (reply.Body.Length > 0) return ErrorCode(reply) == "NoSuchKey" ? true : throw new R2Exception($"R2 {operation}: HTTP 404 {ErrorCode(reply)}".TrimEnd(), status: 404);
        if (!bucketKnown)
        {
            // a one-key listing, not HeadBucket: listing is a permission the store needs anyway, a token scoped to object read and write may lack HeadBucket
            Expect(Call("ListObjectsV2", HttpMethod.Get, BucketPath, [("list-type", "2"), ("max-keys", "1"), ("prefix", probePrefix)]), "ListObjectsV2");
            bucketKnown = true;
        }
        return true;
    }

    /// <summary>Every object under the prefix, across all pages, in key order.</summary>
    public IEnumerable<(string Key, long Length, DateTime ModifiedUtc, string? Md5)> Objects(string prefix)
    {
        foreach (var page in Pages(prefix, null))
            foreach (var item in page.Elements().Where(e => e.Name.LocalName == "Contents"))
            {
                string? Field(string name) => item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
                if (Field("Key") is not { } key || !long.TryParse(Field("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                    || !DateTimeOffset.TryParse(Field("LastModified"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var modified))
                    throw new R2Exception("R2 ListObjectsV2: an entry could not be read");
                yield return (key, size, modified.UtcDateTime, Md5Of(Field("ETag")));
            }
    }

    /// <summary>The listing's pages, each the root of a `ListBucketResult`; a truncated page is followed by its continuation token.</summary>
    public IEnumerable<XElement> Pages(string prefix, string? delimiter)
    {
        string? token = null;
        do
        {
            List<(string, string)> query = [("list-type", "2"), ("prefix", prefix)];
            if (delimiter is not null) query.Add(("delimiter", delimiter));
            if (token is not null) query.Add(("continuation-token", token));
            var reply = Call("ListObjectsV2", HttpMethod.Get, BucketPath, [.. query]);
            Expect(reply, "ListObjectsV2");
            var page = Listing(reply);
            yield return page;
            token = Next(page);
        } while (token is not null);
    }

    /// <summary>The root of a listing answer: anything but a `ListBucketResult` that says whether it is truncated is no listing (an error document in a 200 must not read as an empty bucket).</summary>
    static XElement Listing(R2Reply reply)
    {
        var root = Parse(reply, "ListObjectsV2").Root!;
        if (root.Name.LocalName != "ListBucketResult" || root.Elements().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value is not ("true" or "false"))
            throw new R2Exception("R2 ListObjectsV2: the answer is not a listing");
        return root;
    }

    static string? Next(XElement page) =>
        page.Elements().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value == "true"
            ? page.Elements().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value is { Length: > 0 } token ? token : throw new R2Exception("R2 ListObjectsV2: a truncated page without a continuation token")
            : null;

    static readonly XmlReaderSettings NoDtd = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    static XDocument Load(byte[] body)
    {
        using var reader = XmlReader.Create(new MemoryStream(body), NoDtd);
        return XDocument.Load(reader);
    }

    public static XDocument Parse(R2Reply reply, string operation)
    {
        try { return Load(reply.Body); }
        catch (XmlException) { throw new R2Exception($"R2 {operation}: the answer is not XML"); }
    }

    public static string? Md5Of(string? etag) => etag?.Trim('"') is { Length: 32 } hex && hex.All(char.IsAsciiHexDigit) ? hex.ToLowerInvariant() : null;

    /// <summary>The S3 error code of an error answer, as plain letters and digits; anything else is not repeated.</summary>
    public string Code(string? code) => code is { Length: > 0 and <= 64 } && code.All(char.IsAsciiLetterOrDigit) && (!knownCodesOnly || KnownCodes.Contains(code)) ? code : "";

    public string? ErrorCode(R2Reply reply)
    {
        try { return Code(Load(reply.Body).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value); }
        catch (XmlException) { return null; }  // a HEAD answer or a proxy's page has no S3 error
    }

    public void Expect(R2Reply reply, string operation)
    {
        if (reply.Status is >= 200 and < 300) return;
        throw new R2Exception($"R2 {operation}: HTTP {reply.Status} {ErrorCode(reply)}".TrimEnd(), status: reply.Status);
    }

    /// <summary>The body into one array of the announced length (a HEAD answer has none: its Content-Length is the object's).</summary>
    static byte[] ReadBody(HttpMethod method, HttpResponseMessage response, CancellationToken token = default)
    {
        if (method == HttpMethod.Head) return [];
        using var stream = response.Content.ReadAsStream();
        try
        {
            if (response.Content.Headers.ContentLength is { } length and <= int.MaxValue)
            {
                var bytes = new byte[length];
                stream.ReadExactlyAsync(bytes, token).AsTask().GetAwaiter().GetResult();
                return bytes;
            }
            using var buffer = new MemoryStream();
            stream.CopyToAsync(buffer, token).GetAwaiter().GetResult();
            return buffer.ToArray();
        }
        catch (IOException e) when (e is not EndOfStreamException) { throw new HttpRequestException("the answer broke off", e); }  // a try that is made again
    }

    static R2Reply Reply(HttpResponseMessage response, byte[] body) =>
        new((int)response.StatusCode, body, response.Headers.ETag is { IsWeak: false } etag ? etag.Tag : null, response.Content.Headers.ContentLength, response.Content.Headers.LastModified?.UtcDateTime);  // a weak ETag is no digest of the bytes

    /// <summary>What a request sends: the content is made again for each try (a file is opened again), `Sha256` is the value of `x-amz-content-sha256`.</summary>
    sealed record Payload(string Sha256, string ContentType, byte[]? Md5, Func<HttpContent> Open);

    /// <summary>One signed request with a body in memory (or none), tried up to <see cref="Tries"/> times; the last answer is returned either way, a connection error throws.</summary>
    public R2Reply Call(string operation, HttpMethod method, string path, (string Name, string Value)[] query, byte[]? body = null, string? contentType = null, bool md5 = false, bool ifNoneMatch = false) =>
        Exchange(small, TryLimit is null ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, operation, method, path, query,  // a limited try reads the body itself, to know whether the headers came
            body is null ? null : new Payload(SigV4.Sha256Hex(body), contentType!, md5 ? MD5.HashData(body) : null, () => new ByteArrayContent(body)),
            ifNoneMatch, (response, token) => Reply(response, ReadBody(method, response, token)), TryLimit);

    /// <summary>A PUT whose body is the file, opened again for each try and sent as it is read (Content-Length, Content-MD5 from <paramref name="md5Hex"/>, an unsigned payload: https only, which the endpoint always is). Memory use does not depend on the file's size.</summary>
    public R2Reply PutFile(string operation, string path, string file, string md5Hex, string contentType, bool ifNoneMatch) =>
        Exchange(big, HttpCompletionOption.ResponseContentRead, operation, HttpMethod.Put, path, [],
            new Payload(Unsigned, contentType, Convert.FromHexString(md5Hex), () => new StreamContent(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan), 1 << 16)),
            ifNoneMatch, (response, _) => Reply(response, ReadBody(HttpMethod.Put, response)));

    /// <summary>A GET whose answer is copied as it arrives to a private temporary file beside <paramref name="toFile"/> (which must not exist), and moved onto it, without overwriting, when whole. A try that breaks halfway or takes longer than
    /// <see cref="BodyLimit"/> starts the temporary file again; only that file is ever truncated or deleted, never one that appeared at <paramref name="toFile"/> meanwhile (the move then throws IOException).
    /// The reply carries the status and, when it is no 2xx, the error document.</summary>
    public R2Reply GetFile(string operation, string path, string toFile)
    {
        if (File.Exists(toFile)) throw new IOException("the file to write exists");
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(toFile))!, $".{Path.GetFileName(toFile)}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}.part");
        var published = false;
        try
        {
            var reply = Exchange(big, HttpCompletionOption.ResponseHeadersRead, operation, HttpMethod.Get, path, [], null, false, (response, token) =>
            {
                if (!response.IsSuccessStatusCode) return Reply(response, response.Content.ReadAsByteArrayAsync(token).GetAwaiter().GetResult());
                using var source = response.Content.ReadAsStream();
                using var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.SequentialScan);
                var buffer = new byte[1 << 16];
                while (true)
                {
                    int read;
                    try { read = source.ReadAsync(buffer, token).AsTask().GetAwaiter().GetResult(); }
                    catch (IOException e) { throw new HttpRequestException("the answer broke off", e); }  // a try that is made again; a write to the file that fails is not
                    if (read == 0) break;
                    target.Write(buffer, 0, read);
                }
                return Reply(response, []);
            }, BodyLimit);
            if (reply.Status is >= 200 and < 300)
            {
                File.Move(temp, toFile, overwrite: false);
                published = true;
            }
            return reply;
        }
        finally
        {
            if (!published) File.Delete(temp);
        }
    }

    R2Reply Exchange(HttpClient client, HttpCompletionOption completion, string operation, HttpMethod method, string path, (string Name, string Value)[] query, Payload? payload, bool ifNoneMatch, Func<HttpResponseMessage, CancellationToken, R2Reply> receive, TimeSpan? limit = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var status = 0;  // of this try's answer, once its headers are here
            try
            {
                using var timeout = limit is { } span ? new CancellationTokenSource(span) : null;
                var token = timeout?.Token ?? CancellationToken.None;
                var now = Clock();
                var sha = payload?.Sha256 ?? SigV4.Sha256Hex([]);
                var stamp = SigV4.Stamp(now);
                var url = config.Endpoint.GetLeftPart(UriPartial.Authority) + SigV4.Encode(path, keepSlash: true) + (query.Length > 0 ? "?" + SigV4.Query(query) : "");
                using var request = new HttpRequestMessage(method, url);
                List<(string, string)> signed = [("host", config.Endpoint.Authority), ("x-amz-content-sha256", sha), ("x-amz-date", stamp)];
                if (payload is not null)
                {
                    request.Content = payload.Open();
                    request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(payload.ContentType);
                    signed.Add(("content-type", payload.ContentType));
                    if (payload.Md5 is { } hash)
                    {
                        request.Content.Headers.ContentMD5 = hash;
                        signed.Add(("content-md5", Convert.ToBase64String(hash)));
                    }
                }
                if (ifNoneMatch)
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", "*");
                    signed.Add(("if-none-match", "*"));
                }
                request.Headers.TryAddWithoutValidation("x-amz-content-sha256", sha);
                request.Headers.TryAddWithoutValidation("x-amz-date", stamp);
                request.Headers.TryAddWithoutValidation("Authorization", SigV4.Authorization(config.AccessKeyId, config.SecretAccessKey, Region, Service, method.Method, path, query, signed, sha, now));
                using var response = client.Send(request, completion, token);
                status = (int)response.StatusCode;
                var reply = receive(response, token);
                if (attempt < Tries && (reply.Status >= 500 || reply.Status == 429))
                {
                    Thread.Sleep(Backoff * attempt);
                    continue;
                }
                return reply;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or TimeoutException or EndOfStreamException)
            {
                if (attempt == Tries)  // the transport exception is not kept: its text and inner exceptions can hold the request
                {
                    var stalled = e is OperationCanceledException or TimeoutException && status is > 0 and < 500 and not 408 and not 429;
                    throw new R2Exception($"R2 {operation}: {(stalled ? "the answer did not arrive in time" : "no answer")} ({e.GetType().Name})") { Stalled = stalled };
                }
                Thread.Sleep(Backoff * attempt);
            }
        }
    }
}
