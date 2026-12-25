using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Resurgence.Server.Tests;

/// <summary>The streaming of <see cref="R2BackupStore"/>: a file goes up and comes down in small pieces, a try is made again from the file, and nothing is sent for a file the bucket cannot take. No network:
/// the handler reads the request body in pieces and counts them, or answers with a stream. These tests lower <see cref="BackupStores.MaxSinglePut"/> for a moment, so they share one class (tests of a class run one after the other)
/// and the lowered value stays above every file the other tests of the suite upload.</summary>
[Collection("BackupLimits")]  // BackupOffsiteTests lowers the limits too
public class R2BackupStoreTests : IDisposable
{
    const string Key = "backups/state-20261215-031500.db";
    const int MiB = 1 << 20;

    readonly string tmp = Directory.CreateTempSubdirectory("r2-backup").FullName;

    public void Dispose() => Fixtures.DeleteDir(tmp);

    /// <summary>A request's body goes through this: it keeps nothing but the largest piece, the total and the hash.</summary>
    sealed class Sink : Stream
    {
        readonly IncrementalHash md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        public int Largest, Writes;
        public long Total;
        string? done;
        public string Md5 => done ??= Convert.ToHexStringLower(md5.GetHashAndReset());

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Largest = Math.Max(Largest, buffer.Length);
            Writes++;
            Total += buffer.Length;
            md5.AppendData(buffer);
        }
    }

    sealed record Seen(string Method, string Url, Dictionary<string, string> Headers, long? ContentLength, Sink? Body);

    /// <summary>Answers from `answer` (the number of the request, from 1) and records every request with its body read in pieces.</summary>
    sealed class Handler(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sink? sink = null;
            if (request.Content is { } content)
            {
                sink = new Sink();
                content.CopyTo(sink, null, cancellationToken);
            }
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>()).ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            Requests.Add(new(request.Method.Method, request.RequestUri!.ToString(), headers, request.Content?.Headers.ContentLength, sink));
            return answer(Requests.Count);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(Send(request, cancellationToken));
    }

    /// <summary>A stream of `length` bytes that is made up as it is read (the same bytes every time); it fails with an IOException once `breakAt` bytes are read.</summary>
    sealed class Pattern(long length, long breakAt = -1) : Stream
    {
        long at;

        public static void Fill(long start, Span<byte> into)
        {
            for (var i = 0; i < into.Length; i++) into[i] = (byte)((start + i) * 31 + ((start + i) >> 8));
        }

        public static string Md5Of(long length)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buffer = new byte[1 << 16];
            for (long done = 0; done < length;)
            {
                var n = (int)Math.Min(buffer.Length, length - done);
                Fill(done, buffer.AsSpan(0, n));
                hash.AppendData(buffer, 0, n);
                done += n;
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (breakAt >= 0 && at >= breakAt) throw new IOException("the connection broke");
            var n = (int)Math.Min(buffer.Length, (breakAt >= 0 ? Math.Min(length, breakAt) : length) - at);
            Fill(at, buffer[..n]);
            at += n;
            return n;
        }
    }

    /// <summary>Sends `sent` bytes and then stalls until the read is cancelled.</summary>
    sealed class Stalling(int sent) : Stream
    {
        int at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("the copy must read with a token");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (at >= sent)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            var n = Math.Min(buffer.Length, sent - at);
            buffer.Span[..n].Clear();
            at += n;
            return n;
        }
    }

    static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Headers = { ETag = new EntityTagHeaderValue("\"0123456789abcdef0123456789abcdef\"") } };

    static HttpResponseMessage Download(long length, long breakAt = -1) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new Pattern(length, breakAt)) { Headers = { ContentLength = length } } };

    static R2BackupStore Store(Handler handler) => new(FakeR2.Config, new HttpClient(handler)) { Backoff = TimeSpan.Zero };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWeakETagIsNoMd5(bool weak)
    {
        var md5 = new string('a', 32);
        var store = Store(new Handler(_ =>
        {
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]), Headers = { ETag = new EntityTagHeaderValue($"\"{md5}\"", weak) } };
            reply.Content.Headers.ContentLength = 3;
            reply.Content.Headers.LastModified = DateTimeOffset.UnixEpoch;
            return reply;
        }));
        Assert.Equal(weak ? null : md5, store.Stat(Key)!.Md5);
    }

    string PatternFile(long length)
    {
        var path = Path.Combine(tmp, $"src{length}");
        using var file = File.Create(path);
        var buffer = new byte[1 << 16];
        for (long done = 0; done < length;)
        {
            var n = (int)Math.Min(buffer.Length, length - done);
            Pattern.Fill(done, buffer.AsSpan(0, n));
            file.Write(buffer, 0, n);
            done += n;
        }
        return path;
    }

    string To(string name = "out") => Path.Combine(tmp, name);

    [Fact]
    public void A64MiBFileGoesUpInPiecesOfAtMost1MiBAndIsNeverOneArray()
    {
        var file = PatternFile(64L * MiB);
        var handler = new Handler(_ => Ok());
        var store = Store(handler);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(store.Put(Key, file, Pattern.Md5Of(64L * MiB)));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var sent = Assert.Single(handler.Requests);
        Assert.Equal(64L * MiB, sent.Body!.Total);
        Assert.InRange(sent.Body.Largest, 1, MiB);
        Assert.True(sent.Body.Writes > 64);
        Assert.Equal(Pattern.Md5Of(64L * MiB), sent.Body.Md5);
        Assert.Equal(64L * MiB, sent.ContentLength);
        Assert.InRange(allocated, 0, 8 * MiB);  // memory does not depend on the size of the file
    }

    [Fact]
    public void A5xxOnTheFirstTryOpensTheFileAgainAndTheSecondSendsTheSameBytes()
    {
        var file = PatternFile(3L * MiB);
        var handler = new Handler(n => n == 1 ? FakeR2.Error(HttpStatusCode.InternalServerError, "InternalError") : Ok());
        Assert.True(Store(handler).Put(Key, file, Pattern.Md5Of(3L * MiB)));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(Pattern.Md5Of(3L * MiB), handler.Requests[0].Body!.Md5);
        Assert.Equal(handler.Requests[0].Body!.Md5, handler.Requests[1].Body!.Md5);
        Assert.Equal(3L * MiB, handler.Requests[1].Body!.Total);
    }

    [Fact]
    public void ARequestThatFailsToConnectIsTriedThreeTimesAndThenThrowsWithoutTheKey()
    {
        var file = PatternFile(1000);
        var handler = new Handler(_ => throw new HttpRequestException("connection refused"));
        var error = Assert.Throws<R2Exception>(() => Store(handler).Put(Key, file, Pattern.Md5Of(1000)));
        Assert.Equal("R2 PutObject: no answer (HttpRequestException)", error.Message);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public void TheRequestCarriesTheFilesMd5AnUnsignedPayloadAndTheWriteOnceHeaderAllSigned()
    {
        var file = PatternFile(1000);
        var handler = new Handler(_ => Ok());
        Store(handler).Put(Key, file, Pattern.Md5Of(1000).ToUpperInvariant());
        var h = Assert.Single(handler.Requests).Headers;
        Assert.Equal(Convert.ToBase64String(Convert.FromHexString(Pattern.Md5Of(1000))), h["content-md5"]);
        Assert.Equal("UNSIGNED-PAYLOAD", h["x-amz-content-sha256"]);
        Assert.Equal("*", h["if-none-match"]);
        Assert.Equal("application/octet-stream", h["content-type"]);
        Assert.Contains("SignedHeaders=content-md5;content-type;host;if-none-match;x-amz-content-sha256;x-amz-date,", h["authorization"]);
        Assert.StartsWith($"https://{FakeR2.Host}/{FakeR2.Bucket}/backups/state-20261215-031500.db", handler.Requests[0].Url);
    }

    [Fact]
    public void TheBucketAcceptsTheStreamedRequestSoItsSignatureIsRight()
    {
        var bucket = new FakeR2();
        var file = PatternFile(5000);
        Assert.True(FakeR2.BackupStore(bucket).Put(Key, file, Pattern.Md5Of(5000)));
        Assert.Equal(5000, bucket.Objects[Key].Bytes.Length);
    }

    [Fact]
    public void AFileOverTheSinglePutLimitSendsNoRequestAndTheLimitItselfIsSent()
    {
        var big = PatternFile(2L * MiB);
        var handler = new Handler(_ => Ok());
        var store = Store(handler);
        var limit = BackupStores.MaxSinglePut;
        try
        {
            BackupStores.MaxSinglePut = MiB;
            var error = Assert.Throws<R2Exception>(() => store.Put(Key, big, Pattern.Md5Of(2L * MiB)));
            Assert.Contains("single-PUT limit", error.Message);
            Assert.DoesNotContain("backups/", error.Message);
            Assert.Empty(handler.Requests);
            BackupStores.MaxSinglePut = 2L * MiB;
            Assert.True(store.Put(Key, big, Pattern.Md5Of(2L * MiB)));
            Assert.Single(handler.Requests);
        }
        finally
        {
            BackupStores.MaxSinglePut = limit;
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed, "PreconditionFailed")]
    [InlineData(HttpStatusCode.Conflict, "ObjectLockedByBucketPolicy")]  // a bucket lock rule is checked before If-None-Match
    public void AnExistingKeyIsFalseWithoutARetry(HttpStatusCode status, string code)
    {
        var file = PatternFile(100);
        var handler = new Handler(_ => FakeR2.Error(status, code));
        Assert.False(Store(handler).Put(Key, file, Pattern.Md5Of(100)));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void AnotherConflictIsAFailure()
    {
        var handler = new Handler(_ => FakeR2.Error(HttpStatusCode.Conflict, "OperationAborted"));
        Assert.Equal("R2 PutObject: HTTP 409 OperationAborted", Assert.Throws<R2Exception>(() => Store(handler).Put(Key, PatternFile(100), Pattern.Md5Of(100))).Message);
    }

    [Fact]
    public void AMd5OfAnotherLengthIsRefusedWithoutARequest()
    {
        var handler = new Handler(_ => Ok());
        Assert.Throws<ArgumentException>(() => Store(handler).Put(Key, PatternFile(100), "abc"));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "AccessDenied")]
    [InlineData(HttpStatusCode.BadRequest, "BadDigest")]
    public void A4xxIsAnExceptionWithTheStatusAndCodeAndNoRetryAndNeverTheKeyOrTheSecret(HttpStatusCode status, string code)
    {
        var handler = new Handler(_ => FakeR2.Error(status, code));
        var store = Store(handler);
        var error = Assert.Throws<R2Exception>(() => store.Put(Key, PatternFile(100), Pattern.Md5Of(100)));
        Assert.Equal($"R2 PutObject: HTTP {(int)status} {code}", error.Message);
        Assert.Single(handler.Requests);
        foreach (var text in new[] { error.ToString(), Assert.Throws<R2Exception>(() => store.Get(Key, To("denied"))).ToString() })
        {
            Assert.DoesNotContain("state-20261215", text);
            Assert.DoesNotContain(FakeR2.Secret, text);
            Assert.DoesNotContain(FakeR2.AccessKey, text);
        }
        Assert.False(File.Exists(To("denied")));
    }

    [Fact]
    public void AnErrorCodeThatIsTheAccessKeyOrASignatureIsNotEchoedAndOnlyKnownCodesAre()
    {
        var signature = new string('a', 64);
        foreach (var code in new[] { FakeR2.AccessKey, signature, "SomethingElse" })
        {
            var handler = new Handler(_ => FakeR2.Error(HttpStatusCode.Forbidden, code));
            var store = Store(handler);
            var texts = new[]
            {
                Assert.Throws<R2Exception>(() => store.Put(Key, PatternFile(100), Pattern.Md5Of(100))).ToString(),
                Assert.Throws<R2Exception>(() => store.Stat(Key)).ToString(),
                Assert.Throws<R2Exception>(() => store.Get(Key, To("known"))).ToString(),
                Assert.Throws<R2Exception>(() => store.List()).ToString(),
            };
            foreach (var text in texts)
            {
                Assert.DoesNotContain(code, text);
                Assert.DoesNotContain(FakeR2.Secret, text);
            }
            Assert.Contains("R2 PutObject: HTTP 403", texts[0]);
        }
    }

    [Fact]
    public void ATransportExceptionIsKeptAsItsTypeNameOnly()
    {
        var handler = new Handler(_ => throw new HttpRequestException($"failed: Authorization: Credential={FakeR2.AccessKey} secret {FakeR2.Secret}", new InvalidOperationException(FakeR2.Secret)));
        var error = Assert.Throws<R2Exception>(() => Store(handler).Put(Key, PatternFile(100), Pattern.Md5Of(100)));
        Assert.Equal("R2 PutObject: no answer (HttpRequestException)", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(FakeR2.Secret, error.ToString());
        Assert.DoesNotContain(FakeR2.AccessKey, error.ToString());
    }

    [Fact]
    public void AnEndpointThatIsNotHttpsIsRefusedAtConstructionAndNothingIsSent()
    {
        var handler = new Handler(_ => Ok());
        var plain = FakeR2.Config with { Endpoint = new Uri("http://bucket.test") };
        Assert.Throws<ArgumentException>(() => new R2BackupStore(plain, new HttpClient(handler)));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void AFileThatReplacesTheTargetBetweenTriesSurvivesASuccessfulGet()
    {
        Directory.CreateDirectory(To("d"));
        var target = Path.Combine(To("d"), "out");
        var handler = new Handler(n =>
        {
            if (n == 2) File.WriteAllText(target, "someone else's");
            return n == 1 ? Download(3L * MiB, breakAt: MiB) : Download(3L * MiB);
        });
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => Store(handler).Get(Key, target)));
        Assert.Equal("someone else's", File.ReadAllText(target));
        Assert.Equal(["out"], Directory.EnumerateFileSystemEntries(To("d")).Select(Path.GetFileName));  // no temporary file is left
    }

    [Fact]
    public void AFileThatReplacesTheTargetBetweenTriesSurvivesAFailedGet()
    {
        Directory.CreateDirectory(To("d"));
        var target = Path.Combine(To("d"), "out");
        var handler = new Handler(n =>
        {
            if (n == 2) File.WriteAllText(target, "someone else's");
            return Download(3L * MiB, breakAt: MiB);
        });
        Assert.IsType<R2Exception>(Record.Exception(() => Store(handler).Get(Key, target)));
        Assert.Equal("someone else's", File.ReadAllText(target));
        Assert.Equal(["out"], Directory.EnumerateFileSystemEntries(To("d")).Select(Path.GetFileName));
    }

    [Fact]
    public void A64MiBGetWritesTheFileWithoutAWholeBodyArray()
    {
        var handler = new Handler(_ => Download(64L * MiB));
        var store = Store(handler);
        var before = GC.GetAllocatedBytesForCurrentThread();
        store.Get(Key, To());
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(64L * MiB, new FileInfo(To()).Length);
        using (var written = File.OpenRead(To())) Assert.Equal(Pattern.Md5Of(64L * MiB), Convert.ToHexStringLower(MD5.HashData(written)));
        Assert.InRange(allocated, 0, 8 * MiB);
        Assert.Equal("GET", Assert.Single(handler.Requests).Method);
    }

    [Fact]
    public void AGetThatBreaksOffStartsTheFileAgain()
    {
        var handler = new Handler(n => n == 1 ? Download(3L * MiB, breakAt: MiB) : Download(3L * MiB));
        Store(handler).Get(Key, To());
        Assert.Equal(2, handler.Requests.Count);
        using var written = File.OpenRead(To());
        Assert.Equal(Pattern.Md5Of(3L * MiB), Convert.ToHexStringLower(MD5.HashData(written)));
    }

    [Fact]
    public void AGetWhoseBodyStallsIsEndedByTheLimitTriedAgainAndThenThrowsWithNoFileLeft()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Stalling(MiB)) { Headers = { ContentLength = 3L * MiB } } });
        var store = new R2BackupStore(FakeR2.Config, new HttpClient(handler)) { Backoff = TimeSpan.Zero, BodyLimit = TimeSpan.FromMilliseconds(300) };
        var started = DateTime.UtcNow;
        var error = Assert.Throws<R2Exception>(() => store.Get(Key, To()));
        Assert.StartsWith("R2 GetObject: the answer did not arrive in time (", error.Message);
        Assert.Equal(3, handler.Requests.Count);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(30));
        Assert.False(File.Exists(To()));
    }

    [Fact]
    public void AGetWhoseBodyStallsOnceIsTriedAgainAndCompletes()
    {
        var handler = new Handler(n => n == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Stalling(MiB)) { Headers = { ContentLength = 3L * MiB } } }
            : Download(3L * MiB));
        var store = new R2BackupStore(FakeR2.Config, new HttpClient(handler)) { Backoff = TimeSpan.Zero, BodyLimit = TimeSpan.FromMilliseconds(300) };
        store.Get(Key, To());
        Assert.Equal(2, handler.Requests.Count);
        using var written = File.OpenRead(To());
        Assert.Equal(Pattern.Md5Of(3L * MiB), Convert.ToHexStringLower(MD5.HashData(written)));
    }

    [Fact]
    public void AGetThatNeverCompletesThrowsAndLeavesNoPartialFile()
    {
        var handler = new Handler(_ => Download(3L * MiB, breakAt: MiB));
        var error = Assert.Throws<R2Exception>(() => Store(handler).Get(Key, To()));
        Assert.Equal("R2 GetObject: no answer (HttpRequestException)", error.Message);
        Assert.Equal(3, handler.Requests.Count);
        Assert.False(File.Exists(To()));
    }

    [Fact]
    public void AGetAnswered5xxAfterAPartialFileRemovesTheFile()
    {
        var handler = new Handler(n => n == 1 ? Download(3L * MiB, breakAt: MiB) : FakeR2.Error(HttpStatusCode.ServiceUnavailable, "SlowDown"));
        var error = Assert.Throws<R2Exception>(() => Store(handler).Get(Key, To()));
        Assert.Equal("R2 GetObject: HTTP 503 SlowDown", error.Message);
        Assert.False(File.Exists(To()));
    }

    [Fact]
    public void AGetOfAMissingKeyIs404WithoutAFileAndAnExistingFileIsRefusedWithoutARequest()
    {
        var handler = new Handler(_ => FakeR2.Error(HttpStatusCode.NotFound, "NoSuchKey"));
        var store = Store(handler);
        Assert.Equal("R2 GetObject: HTTP 404 NoSuchKey", Assert.Throws<R2Exception>(() => store.Get(Key, To())).Message);
        Assert.False(File.Exists(To()));
        File.WriteAllText(To("there"), "mine");
        handler.Requests.Clear();
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => store.Get(Key, To("there"))));
        Assert.Empty(handler.Requests);
        Assert.Equal("mine", File.ReadAllText(To("there")));
    }

    [Fact]
    public void ListReadsEveryPageAndTheKeysAreTheBackupsOnly()
    {
        var bucket = new FakeR2 { PageSize = 2 };
        for (var i = 0; i < 5; i++) bucket.Seed($"backups/state-2026121{i}-000000.db", [1, 2, 3]);
        bucket.Seed("photos/7/a.jpg", [1]);
        var all = FakeR2.BackupStore(bucket).List();
        Assert.Equal(5, all.Count);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => $"backups/state-2026121{i}-000000.db"), all.Select(o => o.Key));
        Assert.Equal(3, bucket.Requests.Count);
        Assert.Contains("continuation-token", bucket.Requests[2]);
    }

    [Fact]
    public void StatTakesTheEtagAsTheMd5OnlyWhenItIsOneAndAMissingKeyChecksTheBucketOnce()
    {
        var bucket = new FakeR2();
        bucket.Seed("backups/plain.db", [1, 2, 3]);
        bucket.Seed("backups/multipart.db", [1, 2, 3], "0123456789abcdef0123456789abcdef-3");
        var store = FakeR2.BackupStore(bucket);
        Assert.Equal(Convert.ToHexStringLower(MD5.HashData([1, 2, 3])), store.Stat("backups/plain.db")!.Md5);
        Assert.Null(store.Stat("backups/multipart.db")!.Md5);
        bucket.Requests.Clear();
        Assert.Null(store.Stat("backups/no.db"));
        Assert.Null(store.Stat("backups/no2.db"));
        Assert.Equal(["HEAD backups/no.db", "GET ?list-type=2&max-keys=1&prefix=backups%2F", "HEAD backups/no2.db"], bucket.Requests);
    }

    [Fact]
    public void DeleteIsFalseForA4xxButAnExceptionForA404ASlowDownAndA5xx()
    {
        var bucket = new FakeR2();
        var store = FakeR2.BackupStore(bucket);
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.MethodNotAllowed })
        {
            bucket.Fault = _ => FakeR2.Error(status, "AccessDenied");
            Assert.False(store.Delete(Key));
        }
        bucket.Requests.Clear();
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
        {
            bucket.Fault = _ => FakeR2.Error(status, "NoSuchBucket");
            Assert.Contains($"HTTP {(int)status}", Assert.Throws<R2Exception>(() => store.Delete(Key)).Message);
        }
        Assert.Equal(1 + 3 + 3, bucket.Requests.Count);  // a 404 is final; the others were tried three times
    }
}
