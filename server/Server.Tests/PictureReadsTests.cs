using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A picture bucket whose requests a test counts and can hold: a held one waits for <see cref="Release"/>, or ends at its try's limit.</summary>
sealed class HeldBucket(FakeR2 bucket) : DelegatingHandler(bucket)
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);  // for what must happen: never reached when it does
    int asked;

    public int Asked => Volatile.Read(ref asked);
    public Func<HttpRequestMessage, bool> Holds { get; set; } = _ => false;
    public SemaphoreSlim Held { get; } = new(0);
    public ManualResetEventSlim Release { get; } = new();

    /// <summary>Answer with the headers and one byte of a body that then says nothing more.</summary>
    public bool Stalls { get; set; }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref asked);
        if (Holds(request))
        {
            Held.Release();
            Release.Wait(cancellationToken);
        }
        if (!Stalls) return base.Send(request, cancellationToken);
        var half = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledBody()) };
        half.Content.Headers.ContentLength = 100;
        return half;
    }

    sealed class StalledBody : MemoryStream
    {
        bool sent;

        public StalledBody() : base([1]) { }

        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent) await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            sent = true;
            buffer.Span[0] = 1;
            return 1;
        }
    }

    public async Task WaitForAsync(int requests)
    {
        for (var i = 0; i < requests; i++)
            Assert.True(await Held.WaitAsync(Patience), "the store was not asked");
    }

    /// <summary>Returns once <paramref name="count"/> of the tasks are over. Each is counted as it ends: a loop that counts them and then waits for any of the rest hangs when the last ones end between the two.</summary>
    public static async Task Over(IEnumerable<Task> tasks, int count)
    {
        await foreach (var _ in Task.WhenEach(tasks).WithCancellation(TestContext.Current.CancellationToken))
            if (--count == 0) return;
    }
}

/// <summary>The limits of the picture reads a player waits for (#2107, docs/server.md#picture-read-limits): the breaker, the cap, the shorter wait, and what they leave alone.</summary>
public class PictureReadLimitsTests
{
    const long Account = 8;
    static readonly PhotoReadLimits Limits = PhotoReadLimits.Default with { BreakerFailures = 3, SlotWait = TimeSpan.Zero };
    readonly FakeR2 bucket = new();
    readonly HeldBucket held;
    readonly List<string> log = [];
    long now;
    bool down;

    public PictureReadLimitsTests()
    {
        bucket.Seed($"photos/{Account}/1.jpg", [1, 2, 3]);
        bucket.Fault = _ => down ? FakeR2.Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable") : null;
        held = new HeldBucket(bucket);
    }

    R2PhotoStore Store(PhotoReadLimits? limits = null) => new(FakeR2.Config, new HttpClient(held), limits ?? Limits, () => Volatile.Read(ref now), log.Add) { Backoff = TimeSpan.Zero };

    /// <summary>A read a player waits for.</summary>
    static T Waited<T>(Func<T> read)
    {
        PictureReads.PlayerWaits.Value = true;
        try { return read(); }
        finally { PictureReads.PlayerWaits.Value = false; }
    }

    static byte[]? Picture(R2PhotoStore store) => Waited(() => store.Read(Account, "1.jpg"));

    int Asks(Action action)
    {
        var before = held.Asked;
        action();
        return held.Asked - before;
    }

    [Fact]
    public void AfterTheFailuresInARowReadsFailUnaskedUntilAProbeSucceeds()
    {
        var store = Store();
        void Fails() => Assert.ThrowsAny<R2Exception>(() => Picture(store));

        down = true;
        Assert.Equal(6, Asks(() => { Fails(); Fails(); Fails(); }));  // two tries each
        Assert.Equal(0, Asks(Fails));
        now = 29_999;
        Assert.Equal(0, Asks(Fails));
        now = 30_000;
        Assert.Equal(2, Asks(Fails));  // the probe fails: another pause
        now = 59_999;
        Assert.Equal(0, Asks(Fails));
        down = false;
        now = 60_000;
        Assert.Equal(1, Asks(() => Assert.Equal([1, 2, 3], Picture(store)!)));
        Assert.Equal(2, Asks(() => { Picture(store); Picture(store); }));
        Assert.Equal(2, log.Count);  // one line when it opened, one when it closed
    }

    [Fact]
    public void AMissingPictureOrARefusedRequestIsAnAnswerAndEndsTheRunOfFailures()
    {
        var store = Store(Limits with { BreakerFailures = 2 });
        for (var i = 0; i < 2; i++)
        {
            down = true;
            Assert.ThrowsAny<R2Exception>(() => Picture(store));
            down = false;
            Assert.Null(Waited(() => store.Read(Account, "none.jpg")));
            down = true;
            Assert.ThrowsAny<R2Exception>(() => Picture(store));
            down = false;
            Assert.Null(Waited(() => store.Stat(Account, "none.jpg")));
        }
        bucket.Fault = _ => FakeR2.Error(HttpStatusCode.Forbidden, "AccessDenied");
        for (var i = 0; i < 3; i++)
            Assert.Equal(1, Asks(() => Assert.ThrowsAny<R2Exception>(() => Picture(store))));
        Assert.Empty(log);
    }

    [Fact]
    public async Task AfterThePauseOneReadAloneAsksTheStore()
    {
        var store = Store(Limits with { BreakerFailures = 1 });
        down = true;
        Assert.ThrowsAny<R2Exception>(() => Picture(store));
        down = false;
        now = 30_000;
        held.Holds = _ => throw new InvalidOperationException("broken");  // a probe that ends in no answer about the store leaves the next read to probe
        Assert.Throws<InvalidOperationException>(() => Picture(store));
        held.Holds = _ => true;
        var probe = Task.Run(() => Picture(store), TestContext.Current.CancellationToken);
        await held.WaitForAsync(1);

        Assert.Equal(0, Asks(() => Assert.ThrowsAny<R2Exception>(() => Picture(store))));
        held.Release.Set();
        Assert.NotNull(await probe);
        Assert.NotNull(Picture(store));
    }

    [Fact]
    public async Task AReadPastTheCapFailsUnaskedAndEveryReadGivesItsTurnBack()
    {
        var store = Store(Limits with { AtOnce = 1, BreakerFailures = 100 });
        held.Holds = _ => true;
        var first = Task.Run(() => Picture(store), TestContext.Current.CancellationToken);
        await held.WaitForAsync(1);
        Assert.Equal(0, Asks(() => Assert.ThrowsAny<R2Exception>(() => Waited(() => store.Read(Account, "none.jpg")))));
        held.Release.Set();
        Assert.NotNull(await first);
        held.Holds = _ => false;

        // the cap being one, a turn that any of these kept would fail the next
        down = true;
        Assert.ThrowsAny<R2Exception>(() => Picture(store));
        down = false;
        Assert.Null(Waited(() => store.Read(Account, "none.jpg")));
        Assert.Single(Waited(() => store.List(Account)));
        Assert.Throws<ArgumentException>(() => Waited(() => store.Read(Account, "a/b")));
        held.Holds = _ => throw new InvalidOperationException("broken");
        Assert.Throws<InvalidOperationException>(() => Picture(store));
        held.Holds = _ => false;
        Assert.NotNull(Picture(store));
    }

    [Fact]
    public void ABodyThatStopsArrivingFailsItsReadAndNeverOpensTheBreaker()
    {
        var store = Store(Limits with { BreakerFailures = 5, Timeout = TimeSpan.FromMilliseconds(100) });
        held.Stalls = true;
        for (var i = 0; i < 6; i++)
            Assert.Equal(2, Asks(() => Assert.Contains("the answer did not arrive in time", Assert.ThrowsAny<R2Exception>(() => Picture(store)).Message)));
        held.Stalls = false;
        Assert.NotNull(Picture(store));
        Assert.Empty(log);
    }

    [Fact]
    public void FiveReadsThatGetNoHeadersOpenTheBreaker()
    {
        var store = Store(Limits with { BreakerFailures = 5, Timeout = TimeSpan.FromMilliseconds(100) });
        held.Holds = _ => true;
        for (var i = 0; i < 5; i++)
            Assert.Equal(2, Asks(() => Assert.ThrowsAny<R2Exception>(() => Picture(store))));
        Assert.Equal(0, Asks(() => Assert.ThrowsAny<R2Exception>(() => Picture(store))));
        Assert.Single(log);
    }

    [Fact]
    public async Task AListingThatProbesClosesTheBreakerAtItsFirstPage()
    {
        bucket.Seed($"photos/{Account}/2.jpg", [4]);
        bucket.PageSize = 1;
        var store = Store(Limits with { BreakerFailures = 1 });
        down = true;
        Assert.ThrowsAny<R2Exception>(() => Picture(store));
        down = false;
        now = 30_000;
        held.Holds = r => r.RequestUri!.Query.Contains("continuation-token");
        var listing = Task.Run(() => Waited(() => store.List(Account)), TestContext.Current.CancellationToken);
        await held.WaitForAsync(1);

        Assert.NotNull(Picture(store));  // while the listing's second page is still to come
        held.Release.Set();
        Assert.Equal(2, (await listing).Count);
    }

    [Fact]
    public void TheRestOfABurstOfRefusalsIsLoggedWhenItsWindowEnds()
    {
        var refusals = new RefusalLog(log.Add, TimeSpan.FromHours(1));
        refusals.Add("why");
        refusals.Add("why");
        refusals.Add("why");
        Assert.Single(log);
        refusals.End();
        refusals.End();  // a window with no refusal writes nothing
        Assert.Equal(["picture store: 1 requests refused since the last such line (why)", "picture store: 2 requests refused since the last such line (why)"], log);
        refusals.Add("later");
        Assert.Equal(3, log.Count);
    }

    [Fact]
    public async Task ReadsBeyondTheWaitingOnesAreRefusedAtOnceAndOpenNothing()
    {
        var store = Store(Limits with { AtOnce = 2, BreakerFailures = 1, SlotWait = 2 * HeldBucket.Patience });
        held.Holds = _ => true;
        Task<byte[]?> Start(TimeSpan? turnWait = null) => Task.Factory.StartNew(() =>
        {
            PictureReads.TurnWait.Value = turnWait;
            return Picture(store);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var reads = Enumerable.Range(0, 10).Select(_ => Start()).ToList();
        await held.WaitForAsync(2);
        await HeldBucket.Over(reads, 4).WaitAsync(HeldBucket.Patience, TestContext.Current.CancellationToken);  // two run, four wait, four are refused long before a wait could end
        var zip = Start(2 * HeldBucket.Patience);
        Assert.NotSame(zip, await Task.WhenAny(zip, Task.Delay(200, TestContext.Current.CancellationToken)));  // it waits, however many others do
        Assert.Equal(4, reads.Count(r => r.Exception is not null));  // read, so none is an unobserved failure of the process
        held.Release.Set();

        Assert.NotNull(await zip);
        foreach (var read in reads.Where(r => !r.IsFaulted))
            Assert.NotNull(await read);
        Assert.Equal(6, reads.Count(r => r.IsCompletedSuccessfully));
        Assert.Empty(log);
    }

    [Fact]
    public void AnOpenBreakerStopsNoJobWriteOrDelete()
    {
        var store = Store(Limits with { BreakerFailures = 1 });
        down = true;
        Assert.ThrowsAny<R2Exception>(() => Picture(store));
        down = false;

        Assert.NotNull(store.Read(Account, "1.jpg"));  // no player waits: a job, an upload
        Assert.NotNull(store.Stat(Account, "1.jpg"));
        Assert.Single(store.List(Account));
        Assert.True(Waited(() => store.Write(Account, "2.jpg", [4])));
        Assert.True(Waited(() => store.Delete(Account, "2.jpg")));
        Assert.Equal(1, Waited(() => store.DeleteAccount(Account)));
        Assert.Equal(0, Asks(() => Assert.ThrowsAny<R2Exception>(() => Picture(store))));  // still open for a player's read
    }

    [Fact]
    public void AStoreThatNeverAnswersIsGivenUpAfterTwoTriesAndAJobsReadStillTriesThree()
    {
        var store = Store(Limits with { Timeout = TimeSpan.FromMilliseconds(50) });
        held.Holds = _ => true;
        Assert.Equal(2, Asks(() => Assert.ThrowsAny<R2Exception>(() => Picture(store))));
        held.Holds = _ => false;
        down = true;
        Assert.Equal(3, Asks(() => Assert.ThrowsAny<R2Exception>(() => store.Read(Account, "1.jpg"))));
    }

    [Fact]
    public void ARefusedListingIsNeverKeptAsNoPictures()
    {
        var names = new KnownNamesPhotoStore(Store(Limits with { BreakerFailures = 1 }));
        bool Has() => Waited(() => names.Has(Account, "1.jpg"));
        down = true;
        Assert.ThrowsAny<R2Exception>(() => Has());
        down = false;

        Assert.Equal(0, Asks(() => Assert.ThrowsAny<R2Exception>(() => Has())));  // refused, not "no"
        Assert.True(names.Has(Account, "1.jpg"));  // a job lists for itself
        Assert.True(Has());
    }

    [Fact]
    public async Task AJobThatWaitedForAPlayersListingDoesNotGetItsFailure()
    {
        var names = new KnownNamesPhotoStore(Store());
        var failures = 2;  // both tries of the player's listing
        bucket.Fault = _ => Interlocked.Decrement(ref failures) >= 0 ? FakeR2.Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable") : null;
        held.Holds = _ => true;
        var player = Task.Run(() => Waited(() => names.Has(Account, "1.jpg")), TestContext.Current.CancellationToken);
        await held.WaitForAsync(1);
        var job = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            try { job.SetResult(names.Has(Account, "1.jpg")); }
            catch (Exception e) { job.SetException(e); }
        });
        thread.Start();
        SpinWait.SpinUntil(() => (thread.ThreadState & (System.Threading.ThreadState.WaitSleepJoin | System.Threading.ThreadState.Stopped)) != 0, HeldBucket.Patience);  // it waits for the player's listing
        held.Holds = _ => false;
        held.Release.Set();

        await Assert.ThrowsAsync<R2Exception>(() => player);
        Assert.True(await job.Task);
    }

    [Fact]
    public void TheLimitsAreReadFromSettingsAndAWrongKeyIsNamed()
    {
        Assert.Equal(PhotoReadLimits.Default, PhotoReadLimits.Parse(null));
        Assert.Equal(PhotoReadLimits.Default with { Tries = 1, AtOnce = 4 }, PhotoReadLimits.Parse(JsonNode.Parse("""{"tries": 1, "at_once": 4}""")));
        foreach (var (block, key) in new[] { ("""{"timeout_seconds": 31}""", "photo_reads.timeout_seconds"), ("""{"tries": 0}""", "photo_reads.tries"), ("""{"at_once": "many"}""", "photo_reads.at_once"),
                     ("""{"retries": 1}""", "photo_reads.retries"), ("5", "photo_reads") })
            Assert.StartsWith(key + ":", Assert.Throws<InvalidDataException>(() => PhotoReadLimits.Parse(JsonNode.Parse(block))).Message);
    }
}

/// <summary>The same limits through the server's own routes: which requests they apply to, and that the others are answered while a bucket answers none.</summary>
public class PictureReadLimitsServerTests : StateTestBase, IAsyncLifetime
{
    const long Owner = 8;
    static readonly byte[] Jpeg = [255, 216, 255, 224, 1, 2, 3];
    static readonly JsonObject Cfg = new([.. Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))),
        KeyValuePair.Create("photo_store", (JsonNode?)JsonValue.Create(FakeR2.Config))]);
    readonly FakeR2 bucket = new();
    readonly HeldBucket held;
    Loopback? server;
    string token = "";

    public PictureReadLimitsServerTests() => held = new HeldBucket(bucket);

    public ValueTask InitializeAsync() => default;

    protected override async ValueTask StopServersAsync()
    {
        held.Release.Set();
        if (server is not null) await server.DisposeAsync();
    }

    async Task Start(PhotoReadLimits limits)
    {
        var r2 = new R2PhotoStore(FakeR2.Config, new HttpClient(held), limits, log: _ => { }) { Backoff = TimeSpan.Zero };
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false)
        {
            Photos = new KnownNamesPhotoStore(new FallbackPhotoStore(r2, new DiskPhotoStore(Path.Combine(tmp, "photos")))),
        };
        state.CreateAccount(Owner, "second");
        token = state.Store.CreateToken(Owner);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        ThreadPool.GetMinThreads(out var workers, out _);
        Assert.True(workers >= 4 * limits.AtOnce, $"the thread pool's minimum is {workers}");
    }

    /// <summary>A photo row of the owner's with its picture in the bucket; its link on the game's host.</summary>
    string Photo()
    {
        using var con = state.Store.Open(Owner);
        var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, ts) VALUES ($a, 1, 2, 1)");
        var file = state.PhotoName(Owner, id, "2");
        con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", file, id);
        bucket.Seed($"photos/{Owner}/{file}", Jpeg);
        return $"http://gameserver.test/photos/{Owner}/{file}";
    }

    async Task<HttpStatusCode> Get(string url)
    {
        using var reply = await server!.Http.GetAsync(url, TestContext.Current.CancellationToken).WaitAsync(HeldBucket.Patience, TestContext.Current.CancellationToken);
        return reply.StatusCode;
    }

    async Task<(HttpStatusCode Status, byte[] Body)> Post(string path, byte[] body, string host = "gameserver.test")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{host}{path}") { Content = new ByteArrayContent(body) };
        request.Headers.Add("Authorization", "Bearer " + token);
        using var reply = await server!.Http.SendAsync(request, TestContext.Current.CancellationToken).WaitAsync(HeldBucket.Patience, TestContext.Current.CancellationToken);
        return (reply.StatusCode, await reply.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ABucketThatNeverAnswersHoldsUpNoOtherRequest()
    {
        await Start(PhotoReadLimits.Default with { Timeout = TimeSpan.FromMinutes(2) });
        var link = Photo();
        held.Holds = _ => true;
        var pictures = Enumerable.Range(0, 100).Select(_ => Get(link)).ToList();
        await held.WaitForAsync(32);

        Assert.Equal(HttpStatusCode.OK, (await Post(Replay.HEARTBEAT, """{"events": []}"""u8.ToArray())).Status);
        Assert.Equal(HttpStatusCode.OK, await Get("http://web.test/stats/online"));
        Assert.Equal(HttpStatusCode.OK, await Get("http://web.test/news"));
        await HeldBucket.Over(pictures, 68);  // the ones past the cap give up on their own
        Assert.Equal(32, held.Asked);
        held.Release.Set();

        var statuses = await Task.WhenAll(pictures);
        Assert.Equal((32, 68), (statuses.Count(s => s == HttpStatusCode.OK), statuses.Count(s => s == HttpStatusCode.InternalServerError)));
    }

    [Fact]
    public async Task AnUploadStillAsksTheBucketWhileTheBreakerKeepsPicturesFromBeingShown()
    {
        await Start(PhotoReadLimits.Default with { BreakerFailures = 2 });
        var link = Photo();
        var down = true;
        bucket.Fault = _ => down ? FakeR2.Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable") : null;
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.InternalServerError, await Get(link));
        down = false;
        var asked = held.Asked;
        Assert.Equal(HttpStatusCode.InternalServerError, await Get(link));  // not asked, and a failing store's answer, never "no such picture"
        Assert.Equal(asked, held.Asked);

        var beat = await Post(Replay.HEARTBEAT, """{"events": [{"event": 4, "hash": 5, "photo_type": 2, "individual": 97}]}"""u8.ToArray());
        var ask = JsonNode.Parse(beat.Body)!["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;
        var upload = await Post(State.UPLOAD_PATH + new Uri((string)ask["url"]!).Query, PhotoJpeg());

        Assert.Equal(HttpStatusCode.OK, upload.Status);
        Assert.Contains(bucket.Requests, r => r.StartsWith($"PUT photos/{Owner}/", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.InternalServerError, await Get(link));
    }

    [Fact]
    public async Task RequestsWaitingForOneListingAreRefusedInsteadOfHoldingThreads()
    {
        await Start(PhotoReadLimits.Default with { Timeout = TimeSpan.FromMinutes(2) });
        held.Holds = _ => true;
        // a signed-out visitor's unknown picture name asks for the account's list
        var link = $"http://web.test/photos/{Owner}/display-{new string('0', 32)}.jpg";
        var pictures = Enumerable.Range(0, 100).Select(_ => Get(link)).ToList();
        await held.WaitForAsync(1);

        await HeldBucket.Over(pictures, 99);
        Assert.Equal(HttpStatusCode.OK, await Get("http://web.test/stats/online"));
        Assert.Equal(1, held.Asked);
        held.Release.Set();

        var statuses = await Task.WhenAll(pictures);
        Assert.Equal((1, 99), (statuses.Count(s => s == HttpStatusCode.NotFound), statuses.Count(s => s == HttpStatusCode.InternalServerError)));
    }

    [Theory]
    [InlineData(Replay.GALLERY_LIST, "")]
    [InlineData(Replay.PUBLIC_EXPEDITION, "expedition_id=9100")]
    public async Task TheGamesPostsThatOnlyReadAreRefusedByAnOpenBreaker(string path, string form)
    {
        await Start(PhotoReadLimits.Default with { BreakerFailures = 1 });
        var link = Photo();
        using (var con = state.Store.Open(Owner))
            con.Exec("INSERT INTO extras (account_id, path, body) VALUES ($a, 'Public_user_expedition__user_id=8__expedition_id=9100.json', ?)",
                """{"expedition":{"id":9100},"kills":[{"id":1,"kill":{"photo":"https://pictures.test/a.jpg"}}]}""");
        bucket.Fault = _ => FakeR2.Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable");
        Assert.Equal(HttpStatusCode.InternalServerError, await Get(link));
        var asked = held.Asked;

        Assert.Equal(HttpStatusCode.InternalServerError, (await Post(path, Encoding.ASCII.GetBytes(form), "api.test")).Status);
        Assert.Equal(asked, held.Asked);
    }

    [Fact]
    public async Task TheGalleryZipWaitsForATurnThatAPageWouldNotWaitFor()
    {
        await Start(PhotoReadLimits.Default with { AtOnce = 1, SlotWait = TimeSpan.Zero, Timeout = TimeSpan.FromMinutes(2) });
        var link = Photo();
        held.Holds = _ => true;
        var first = Get(link);
        await held.WaitForAsync(1);
        held.Holds = _ => false;
        Assert.Equal(HttpStatusCode.InternalServerError, await Get(link));

        var zip = Task.Factory.StartNew(() =>
        {
            PictureReads.PlayerWaits.Value = true;
            return state.GalleryZip(Owner);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.NotSame(zip, await Task.WhenAny(zip, Task.Delay(200, TestContext.Current.CancellationToken)));
        held.Release.Set();

        using var archive = new ZipArchive(new MemoryStream(await zip));
        Assert.Single(archive.Entries);
        Assert.Equal(HttpStatusCode.OK, await first);
    }

    /// <summary>The website's download of the gallery, signed in as `account`.</summary>
    async Task<HttpResponseMessage> Zip(long account, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://web.test/account/gallery/zip");
        request.Headers.Add("Cookie", "hr_session=" + state.Store.CreateWebSession(account, TimeSpan.FromDays(1)));
        return await server!.Http.SendAsync(request, cancel).WaitAsync(HeldBucket.Patience, cancel);
    }

    /// <summary>Waits for the server to be done with the account's last zip.</summary>
    async Task ZipPlaceFree(long account)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        patience.CancelAfter(HeldBucket.Patience);
        while (!state.EnterZip(account))
            await Task.Delay(10, patience.Token);
        state.LeaveZip(account);
    }

    [Fact]
    public async Task AZipsAccountPlaceIsHeldUntilTheFileIsSentOrTheClientLeaves()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows takes a whole send into its buffers, so a reply nobody reads is sent all the same");
        var ct = TestContext.Current.CancellationToken;
        await Start(PhotoReadLimits.Default with { Timeout = TimeSpan.FromMinutes(2) });
        var file = Photo().Split('/')[^1];
        bucket.Seed($"photos/{Owner}/{file}", new byte[32 << 20]);  // more than the sockets' buffers take while nobody reads
        state.CreateAccount(9, "third");

        using var request = new HttpRequestMessage(HttpMethod.Get, "http://web.test/account/gallery/zip");
        request.Headers.Add("Cookie", "hr_session=" + state.Store.CreateWebSession(Owner, TimeSpan.FromDays(1)));
        var unread = await server!.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).WaitAsync(HeldBucket.Patience, ct);
        using (var second = await Zip(Owner, ct))
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        using (var another = await Zip(9, ct))
            Assert.Equal(HttpStatusCode.OK, another.StatusCode);
        unread.Dispose();

        await ZipPlaceFree(Owner);
    }

    [Fact]
    public async Task APlaceAmongTheEightIsFreeOnceItsFileIsMadeAndTheAccountsOwnOnlyOnceItIsSent()
    {
        var ct = TestContext.Current.CancellationToken;
        await Start(PhotoReadLimits.Default with { Timeout = TimeSpan.FromMinutes(2) });
        var file = Photo().Split('/')[^1];
        bucket.Seed($"photos/{Owner}/{file}", new byte[32 << 20]);  // more than the sockets' buffers take while nobody reads
        state.CreateAccount(9, "third");
        for (var other = 1; other < State.ZipsAtOnce; other++)
            Assert.True(state.EnterZip(1000 + other));  // one place left

        using var request = new HttpRequestMessage(HttpMethod.Get, "http://web.test/account/gallery/zip");
        request.Headers.Add("Cookie", "hr_session=" + state.Store.CreateWebSession(Owner, TimeSpan.FromDays(1)));
        var unread = await server!.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).WaitAsync(HeldBucket.Patience, ct);
        using (var another = await Zip(9, ct))  // answered, so made: its place is another's
            Assert.Equal(HttpStatusCode.OK, another.StatusCode);
        if (!OperatingSystem.IsWindows())  // Windows takes a whole send into its buffers: there the file counts as sent
        {
            using var second = await Zip(Owner, ct);
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        }
        unread.Dispose();

        await ZipPlaceFree(Owner);
    }

    [Fact]
    public async Task AGivenUpZipReadsNoMorePictures()
    {
        var ct = TestContext.Current.CancellationToken;
        await Start(PhotoReadLimits.Default);
        for (var i = 0; i < State.ZipReadsAhead + 2; i++) Photo();
        held.Holds = _ => true;
        using var gone = new CancellationTokenSource();
        var zip = Task.Factory.StartNew(() => state.WriteGalleryZip(Owner, Stream.Null, gone.Token).GetAwaiter().GetResult(), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await held.WaitForAsync(State.ZipReadsAhead);
        await gone.CancelAsync();
        held.Release.Set();
        Assert.False(await zip.WaitAsync(HeldBucket.Patience, ct));  // given up, and nothing thrown to report

        Assert.Equal(State.ZipReadsAhead, held.Asked);  // what was already asked for, and nothing after
    }

    [Fact]
    public async Task APictureThatCannotBeReadMidwayClosesTheConnectionInsteadOfEndingAShorterZip()
    {
        var ct = TestContext.Current.CancellationToken;
        await Start(PhotoReadLimits.Default);
        for (var i = 0; i < State.ZipReadsAhead + 2; i++) Photo();
        held.Holds = _ => held.Asked > State.ZipReadsAhead;

        using var response = await ZipUnderWay(ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);  // the first pictures are on their way
        bucket.Fault = _ => FakeR2.Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable");
        held.Release.Set();  // only now does the store fail: a connection cut sooner could beat the headers

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => response.Content.LoadIntoBufferAsync(ct).WaitAsync(HeldBucket.Patience, ct));
        await ZipPlaceFree(Owner);
    }

    [Fact]
    public async Task AServerStopCutsAZipBeingSentAndReadsNoMorePictures()
    {
        var ct = TestContext.Current.CancellationToken;
        await Start(PhotoReadLimits.Default);
        var pictures = 3 * State.ZipReadsAhead;
        for (var i = 0; i < pictures; i++) Photo();
        held.Holds = _ => held.Asked > State.ZipReadsAhead;

        using var response = await ZipUnderWay(ct);
        server!.Service<IHostApplicationLifetime>().StopApplication();
        held.Release.Set();

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => response.Content.LoadIntoBufferAsync(ct).WaitAsync(HeldBucket.Patience, ct));
        await ZipPlaceFree(Owner);
        Assert.True(held.Asked < pictures, $"{held.Asked} pictures were asked for");
    }

    [Fact]
    public async Task AClientUnderTheFloorOverTheWholeZipIsCutOffThoughEachPictureAloneWasInTime()
    {
        var ct = TestContext.Current.CancellationToken;
        // a second of grace and 1 MiB/s: a picture of 64 KiB every 0.3 s is a fifth of that, and every one alone is well inside the grace
        await Start(PhotoReadLimits.Default);
        state.ZipPace = (TimeSpan.FromSeconds(1), 1 << 20);
        for (var i = 0; i < 8; i++) bucket.Seed($"photos/{Owner}/{Photo().Split('/')[^1]}", new byte[64 << 10]);

        var slow = new SlowClient(TimeSpan.FromMilliseconds(300));
        Assert.False(await state.WriteGalleryZip(Owner, slow, ct).WaitAsync(HeldBucket.Patience, ct));
        Assert.InRange(slow.Taken, 2, 6);  // cut after a few pictures, not at the first

        Assert.True(await state.WriteGalleryZip(Owner, new SlowClient(TimeSpan.Zero), ct).WaitAsync(HeldBucket.Patience, ct));
    }

    /// <summary>A client that needs `each` to take one write in.</summary>
    sealed class SlowClient(TimeSpan each) : MemoryStream
    {
        public int Taken { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(each, cancellationToken);
            Taken++;
        }
    }

    /// <summary>The owner's zip, returned with its headers: the rest of the file is still to come.</summary>
    async Task<HttpResponseMessage> ZipUnderWay(CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://web.test/account/gallery/zip");
        request.Headers.Add("Cookie", "hr_session=" + state.Store.CreateWebSession(Owner, TimeSpan.FromDays(1)));
        return await server!.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).WaitAsync(HeldBucket.Patience, cancel);
    }

    [Fact]
    public async Task ASecondZipOfAnAccountAndAFifthOfAllAreRefusedAndAFailedOrGivenUpOneGivesItsPlaceBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await Start(PhotoReadLimits.Default with { Timeout = TimeSpan.FromMinutes(2) });
        Photo();
        held.Holds = _ => true;
        using var givenUp = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = Zip(Owner, givenUp.Token);
        await held.WaitForAsync(1);
        using (var second = await Zip(Owner, ct))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
            Assert.Contains("Try again in a minute.", await second.Content.ReadAsStringAsync(ct));
        }
        await givenUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        held.Holds = _ => false;
        held.Release.Set();
        await ZipPlaceFree(Owner);

        bucket.Fault = _ => FakeR2.Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable");
        using (var failed = await Zip(Owner, ct))
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        bucket.Fault = null;
        await ZipPlaceFree(Owner);  // a reply can reach the client a moment before the server is done with it
        using (var after = await Zip(Owner, ct))
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);

        await ZipPlaceFree(Owner);
        for (var other = 1; other <= State.ZipsAtOnce; other++)
            Assert.True(state.EnterZip(1000 + other));
        using (var fifth = await Zip(Owner, ct))
            Assert.Equal(HttpStatusCode.TooManyRequests, fifth.StatusCode);
        state.LeaveZip(1001);
        using var room = await Zip(Owner, ct);
        Assert.Equal(HttpStatusCode.OK, room.StatusCode);
    }

    [Fact]
    public async Task ARequestThePlayerGivesUpIsNoFailureOfTheStore()
    {
        await Start(PhotoReadLimits.Default with { BreakerFailures = 1, AtOnce = 1, SlotWait = HeldBucket.Patience });
        var link = Photo();
        held.Holds = _ => true;
        using var gone = new CancellationTokenSource();
        var first = server!.Http.GetAsync(link, gone.Token);
        await held.WaitForAsync(1);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        held.Holds = _ => false;
        held.Release.Set();

        // it takes the first read's turn: had that read counted as a failure, the breaker (at one) would refuse it
        Assert.Equal(HttpStatusCode.OK, await Get(link));
    }
}
