using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A restore that runs for long inside the server (#1863): one at a time for its account, and nobody else waits for it.</summary>
public class RestoreLockTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };
    readonly MemoryPhotoStore pictures = new();
    PhotoStoreRestoreTests.Hooked store = null!;
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        store = new(pictures);
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    Uploads Uploads => server.Services.GetRequiredService<Uploads>();

    (long Id, string Cookie) SignedIn(string handle, string steam)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, steam);
        return (id, state.Store.CreateWebSession(id, TimeSpan.FromDays(1)));
    }

    async Task<long> Keep(long account, string cookie, string name)
    {
        (string, string)[] headers = [("Content-Type", "application/zip"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", "hr_session=" + cookie)];
        var reply = await server.SendAsync("POST", "web.test", "/account/restore", headers, File.ReadAllBytes(TestZip.Own().Write(tmp, name)));
        Assert.Equal("review", (string)JsonNode.Parse(reply.Body)!["status"]!);
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;
    }

    [Fact]
    public async Task TestOtherPlayersUploadAndDeleteWhileAnApprovalWaitsForTheStore()
    {
        var (player, cookie) = SignedIn("player", "76561190000000000");
        var (other, otherCookie) = SignedIn("other", "76561190000000005");
        var id = await Keep(player, cookie, "mine.zip");
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.BeforeList = account =>
        {
            if (account != player || reached.IsSet) return;
            reached.Set();
            release.Wait(TimeSpan.FromSeconds(60));
        };
        var approval = Task.Run(() => Uploads.Approve(id));
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));

        await Keep(other, otherCookie, "theirs.zip").WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Run(() => Uploads.Delete(other)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(Uploads.Busy(player));  // the player's own delete is told to wait
        (string, string)[] headers = [("Content-Type", "application/zip"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", "hr_session=" + cookie)];
        var upload = await server.SendAsync("POST", "web.test", "/account/restore", headers, File.ReadAllBytes(TestZip.Own().Reply("more.json", "/v1/More", "{}").Write(tmp, "more.zip")))
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(429, upload.Status);  // the player's own upload is told to wait too, at once
        var again = Task.Run(() => Uploads.Approve(id));
        await Task.Delay(300);
        Assert.False(again.IsCompleted);  // one approval of the zip at a time

        release.Set();
        Assert.Equal("restored", (await approval).Kind);
        Assert.Equal("unknown", (await again).Kind);
    }

    [Fact]
    public async Task TestARestoreThatTakesAFreeUserIdDoesNotInheritItsLeftoverPictures()
    {
        var (player, cookie) = SignedIn("player", "76561190000000000");
        pictures.Write(1001, "left.jpg", [1]);  // what an earlier account 1001 left behind
        var id = await Keep(player, cookie, "mine.zip");
        Assert.Equal("restored", Uploads.Approve(id).Kind);
        Assert.True(state.Store.AccountExists(1001));
        Assert.Null(pictures.Stat(1001, "left.jpg"));
    }

    [Fact]
    public async Task TestASecondZipApprovedDuringTheFirstReadsWhatTheFirstLeft()
    {
        var (player, cookie) = SignedIn("player", "76561190000000000");
        var first = await Keep(player, cookie, "mine.zip");
        (string, string)[] headers = [("Content-Type", "application/zip"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", "hr_session=" + cookie)];
        await server.SendAsync("POST", "web.test", "/account/restore", headers, File.ReadAllBytes(TestZip.Own().Reply("more.json", "/v1/More", "{}").Write(tmp, "more.zip")));
        long second;
        using (var con = state.Store.Open(player)) second = (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;
        Assert.NotEqual(first, second);
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.BeforeList = account =>
        {
            if (account != player || reached.IsSet) return;
            reached.Set();
            release.Wait(TimeSpan.FromSeconds(60));
        };
        var one = Task.Run(() => Uploads.Approve(first));
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));
        var two = Task.Run(() => Uploads.Approve(second));
        await Task.Delay(300);
        release.Set();
        Assert.Equal("restored", (await one).Kind);
        Assert.NotEqual("invalid", (await two).Kind);  // not "the kept zip cannot be read": its files moved with the account
    }

    [Fact]
    public async Task TestAPlayersDeleteDoesNotWaitForARestoreNorTakeAnAccountThatMoved()
    {
        var (player, cookie) = SignedIn("player", "76561190000000000");
        var id = await Keep(player, cookie, "mine.zip");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var restore = new Thread(() =>
        {
            using var one = state.RestoreLock(player).Enter();
            held.Set();
            release.Wait();
        });
        restore.Start();
        held.Wait();
        try
        {
            // the web delete refuses at once instead of waiting for the restore
            var refused = await server.SendAsync("POST", "web.test", "/account/delete",
                [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + cookie)], "confirm=delete"u8.ToArray()).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(429, refused.Status);
            Assert.False(state.Store.DeletePending(player));
        }
        finally
        {
            release.Set();
            restore.Join();
        }
        Assert.Equal("restored", Uploads.Approve(id).Kind);  // the account is 1001 now
        Assert.False(state.Store.OrderDelete(player, (long)state.Clock()));  // a delete that read the old id before the move orders nothing
        Assert.False(state.Store.DeletePending(1001));
    }

    [Fact]
    public async Task TestAGamesPhotoUploadGetsInBetweenThePicturesOfARestoreThatWritesLongerThanTheWait()
    {
        var (player, _) = SignedIn("player", "76561190000000000");
        var token = state.Store.CreateToken(player);
        var asked = state.HeartbeatReply(player, Events(O("""{"event": 4, "hash": 5, "photo_type": 2}""")));
        var query = new Uri((string)JsonNode.Parse(asked)!["updates"]![0]!["url"]!).Query;
        var zip = Path.Combine(tmp, "many.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
            for (var i = 0; i < 20; i++)
                using (var entry = z.CreateEntry($"{i}.jpg").Open())
                    entry.Write(PhotoJpeg());
        var files = Enumerable.Range(0, 20).Select(i => ($"kills_{i}.jpg", $"{i}.jpg", false)).ToList();
        using var writing = new ManualResetEventSlim();
        store.BeforeWrite = name =>
        {
            if (!name.StartsWith("kills_", StringComparison.Ordinal)) return;
            writing.Set();
            Thread.Sleep(300);  // a slow store
        };
        state.UploadWait = TimeSpan.FromSeconds(3);  // a third of what the restore takes
        var restore = Task.Run(() =>
        {
            using var one = state.RestoreLock(player).Enter();
            state.Unpack(player, zip, null, new(files, [], "", false));
        }, TestContext.Current.CancellationToken);
        Assert.True(writing.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        var upload = await server.SendAsync("POST", "gameserver.test", State.UPLOAD_PATH + query, [("X-Hun-Session", token)], PhotoJpeg());
        Assert.Equal(200, upload.Status);
        Assert.False(restore.IsCompleted);  // the pictures of the restore still go on: the upload did not wait for the last
        await restore;
    }

    [Fact]
    public async Task TestOnlyAFewPictureRequestsOfAnAccountWaitAndAnotherPlayerIsNotHeldUp()
    {
        var (player, cookie) = SignedIn("player", "76561190000000000");
        var (_, otherCookie) = SignedIn("other", "76561190000000001");  // this state lists no avatars: a change that gets past the picture lock is 404
        async Task<int> Change(string session)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://web.test/account/avatar") { Content = new FormUrlEncodedContent([new("id", "1000000")]) };
            request.Headers.Add("X-Requested-With", "x");
            request.Headers.Add("Cookie", "hr_session=" + session);
            using var response = await server.Http.SendAsync(request, TestContext.Current.CancellationToken);
            return (int)response.StatusCode;
        }
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = new Thread(() =>  // a slow writer of the account's pictures, no restore
        {
            lock (state.PhotoLock(player))
            {
                held.Set();
                release.Wait();
            }
        });
        writer.Start();
        held.Wait(TestContext.Current.CancellationToken);
        try
        {
            var burst = Enumerable.Range(0, 200).Select(_ => Change(cookie)).ToList();
            Assert.Equal(404, await Change(otherCookie).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
            var pending = burst.ToList();
            while (pending.Count > 2)
            {
                var done = await Task.WhenAny(pending).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                Assert.Equal(429, await done);
                pending.Remove(done);
            }
            release.Set();
            Assert.All(await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), s => Assert.Equal(404, s));
        }
        finally
        {
            release.Set();
            writer.Join();
        }
    }
}
