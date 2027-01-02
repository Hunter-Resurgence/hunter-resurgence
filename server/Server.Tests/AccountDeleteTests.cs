using System.IO.Compression;
using System.Text.Json.Nodes;
using Resurgence.Restore;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

static class AccountDeleteRuns
{
    /// <summary>The server's worker takes the orders `POST /account/delete` left to their end, as it does <see cref="AccountDeletes.Settle"/> seconds later.</summary>
    public static async Task FinishDeletes(this Loopback server, State state)
    {
        var clock = state.Clock;
        state.Clock = () => clock() + AccountDeletes.Settle;
        try { await server.Service<AccountDeletes>().RunDueAsync(); }
        finally { state.Clock = clock; }
    }
}

/// <summary>`POST /account/delete` and the worker that does it (#2502): the account is closed at once, the rest follows and is tried again.</summary>
public class AccountDeleteTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const string Steam = "76561190000000071";
    Loopback? server;  // started only by the tests of the route: its own worker runs beside them
    readonly PhotoStoreRestoreTests.Hooked store = new(new MemoryPhotoStore());
    readonly List<string> alerts = [], logs = [];
    double now = 1_800_000_000;
    long player;
    string cookie = null!;

    public ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        state.Clock = () => now;
        player = state.Store.NextServerId();
        state.CreateAccount(player, "leaving", Steam);
        store.Write(player, "1-2.jpg", [1]);
        cookie = state.Store.CreateWebSession(player, TimeSpan.FromDays(1));
        return default;
    }

    protected override async ValueTask StopServersAsync()
    {
        if (server is not null) await server.DisposeAsync();
        server = null;
    }

    async Task<Loopback> Server() => server ??= await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);

    /// <summary>A worker as a server has it after a start, its alerts and lines collected.</summary>
    AccountDeletes Worker() => new(state, new Uploads(state, tmp) { Alert = alerts.Add, Log = logs.Add }, null);

    void Order() => Assert.True(state.Store.OrderDelete(player, (long)now));  // what the route does

    async Task<Reply> Delete(string session) => await (await Server()).SendAsync("POST", "web.test", "/account/delete",
        [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + session)], "confirm=delete"u8.ToArray());

    long Orders()
    {
        using var con = state.Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM account_deletions")!;
    }

    // the server's stop waits for this task: ended with a step still under way, the step would be cut off in the database
    [Fact]
    public async Task TheLoopEndsOnlyAfterTheStepsUnderWay()
    {
        Order();
        now += 86400;  // due
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        store.BeforeDeleteAccount = (_, _) =>
        {
            reached.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(90));
        };
        using var stop = new CancellationTokenSource();
        var loop = Worker().RunAsync(stop.Token);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            stop.Cancel();
            Assert.NotSame(loop, await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)));
        }
        finally
        {
            stop.Cancel();
            release.Set();
        }
        await loop;
        Assert.Equal(0, Orders());
    }

    [Fact]
    public async Task TheAnswerClosesTheAccountAndCallsNoPictureStore()
    {
        var token = state.Store.CreateToken(player, TimeSpan.FromHours(1));
        state.ConnectReply(player);  // a hunt runs
        store.BeforeList = _ => Assert.Fail("the request reads the picture store");
        store.BeforeDeleteAccount = (_, _) => Assert.Fail("the request deletes from the picture store");
        var reply = await Delete(cookie);
        Assert.Equal(200, reply.Status);
        Assert.Equal("deleted", (string)JsonNode.Parse(reply.Body)!["status"]!);
        Assert.Contains(("Set-Cookie", "hr_session=; Path=/; Max-Age=0; HttpOnly; Secure; SameSite=Lax"), reply.Headers);
        Assert.True(state.Store.AccountExists(player));
        Assert.NotNull(store.Stat(player, "1-2.jpg"));
        Assert.Null(state.Store.ResolveWebSession(cookie));
        Assert.Null(state.Store.ResolveToken(token));
        Assert.True(state.Store.Hidden(player));
        Assert.Equal(401, (await Delete(cookie)).Status);
        var later = state.Store.CreateWebSession(player, TimeSpan.FromHours(1));
        Assert.Null(state.Store.ResolveWebSession(later));
        Assert.Equal(1, Orders());
    }

    [Fact]
    public async Task TheRowsAndPicturesGoOnlyAfterTheSettleTimeAlsoWithTheHuntStillSending()
    {
        state.ConnectReply(player);
        Order();
        var worker = Worker();
        state.HeartbeatReply(player, Events(O("""{"event": 4, "hash": 5, "photo_type": 2}""")));  // a request that was under way
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        now += AccountDeletes.Settle - 1;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.True(state.Store.AccountExists(player));
        now += 1;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        Assert.Null(store.Stat(player, "1-2.jpg"));
        Assert.Equal(0, Orders());
        Assert.Empty(alerts);
    }

    [Fact]
    public async Task AnOrderSurvivesARestart()
    {
        Assert.Equal(200, (await Delete(cookie)).Status);
        await StopServersAsync();
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        state.Clock = () => now;
        Assert.True(state.Store.DeletePending(player));
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        Assert.Equal(0, Orders());
    }

    [Fact]
    public async Task AStopBetweenTheRowsAndTheLastPicturesIsFinishedByTheNextRun()
    {
        Order();
        store.BeforeDeleteAccount = (n, _) => { if (n == 2) throw new IOException("down"); };  // the pass after the rows
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        Assert.Equal(1, Orders());
        Assert.Empty(alerts);  // no line asks to remove anything by hand: it is tried again
        store.Write(player, "9-2.jpg", [1]);  // what the pass would have removed
        now += 60;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Null(store.Stat(player, "9-2.jpg"));
        Assert.Equal(0, Orders());
    }

    [Fact]
    public async Task AStoreThatIsDownIsTriedAgainWithGrowingPausesAndReportedOnce()
    {
        Order();
        var down = true;
        var tried = 0;
        store.BeforeDeleteAccount = (_, _) => { if (down) { tried++; throw new IOException("down"); } };
        var worker = Worker();
        now += AccountDeletes.Settle;
        for (var i = 0; i < 8; i++)
        {
            await worker.RunDueAsync(TestContext.Current.CancellationToken);
            Assert.Equal(i + 1, tried);
            var pause = Math.Min(60 << i, 3600);
            now += pause - 1;
            await worker.RunDueAsync(TestContext.Current.CancellationToken);
            Assert.Equal(i + 1, tried);  // not before its time
            now += 1;
        }
        Assert.True(state.Store.AccountExists(player));
        Assert.Single(alerts, a => a.Contains("keeps failing"));
        Assert.Single(alerts);
        down = false;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        Assert.Equal(0, Orders());
    }

    string[] Archives() => Directory.GetFiles(Path.Combine(tmp, "evidence"), "*.zip");

    static string[] Entries(string archive)
    {
        using var zip = ZipFile.OpenRead(archive);
        return [.. zip.Entries.Select(e => e.FullName)];
    }

    [Fact]
    public async Task RetriesKeepOneArchiveThatLosesNothing()
    {
        state.Store.HoldAccount(Steam, null);
        store.Write(player, "3-2.jpg", [2]);
        var down = true;
        store.BeforeDeleteAccount = (_, _) => { if (down) { store.Delete(player, "1-2.jpg"); throw new IOException("down"); } };  // part of a pass
        Order();
        var worker = Worker();
        now += AccountDeletes.Settle;
        for (var i = 0; i < 4; i++)
        {
            await worker.RunDueAsync(TestContext.Current.CancellationToken);
            now += 3600;
        }
        var first = Assert.Single(Archives());
        var written = File.GetLastWriteTimeUtc(first);
        store.Write(player, "5-2.jpg", [3]);  // something new since the archive
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);  // after a restart
        Assert.Equal(first, Assert.Single(Archives()));
        Assert.Superset(new HashSet<string> { "db.json", "db-first.json", "photos/1-2.jpg", "photos/3-2.jpg", "photos/5-2.jpg" }, Entries(first).ToHashSet());
        down = false;
        now += 3600;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        Assert.Contains("photos/5-2.jpg", Entries(Assert.Single(Archives())));
    }

    [Fact]
    public async Task APictureThatCameAfterTheArchiveIsInItAlsoAfterARestart()
    {
        state.Store.HoldAccount(Steam, null);
        Order();
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        store.Write(player, "7-2.jpg", [4]);
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Contains("photos/7-2.jpg", Entries(Assert.Single(Archives())));
        Assert.Null(store.Stat(player, "7-2.jpg"));
    }

    // an older server deletes the account and leaves the order; then the id is another account's
    [Fact]
    public async Task AnOrderForAnIdThatIsAnotherAccountsByNowIsDroppedAtTheStartAndChangesNothing()
    {
        Order();
        state.Store.DeleteAccount(player, (long)now);
        state.CreateAccount(player, "newcomer", Steam);
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET created_ts = ? WHERE id = ?", (long)now + 100, player);
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        state.Clock = () => now;
        Assert.Equal(0, Orders());
        Assert.False(state.Store.Hidden(player));
        Assert.NotNull(state.Store.ResolveWebSession(state.Store.CreateWebSession(player, TimeSpan.FromHours(1))));
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.True(state.Store.AccountExists(player));
    }

    [Fact]
    public async Task APictureChangedInsideTheOldArchiveIsTakenFromTheStore()
    {
        state.Store.HoldAccount(Steam, null);
        var picture = new byte[4096];
        new Random(1).NextBytes(picture);
        store.Write(player, "1-2.jpg", picture);
        Order();
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        var archive = Assert.Single(Archives());
        var bytes = File.ReadAllBytes(archive);
        var name = bytes.AsSpan().IndexOf("photos/1-2.jpg"u8);  // in the entry's local header, whose extra field's length is just before
        var data = name + "photos/1-2.jpg".Length + BitConverter.ToUInt16(bytes, name - 2);
        for (var i = 1000; i < 1004; i++) bytes[data + i] ^= 0x5A;
        File.WriteAllBytes(archive, bytes);
        store.Write(player, "8-2.jpg", [8]);  // so the archive is written again
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        using var zip = ZipFile.OpenRead(Assert.Single(Archives()));
        using var kept = new MemoryStream();
        using (var from = zip.GetEntry("photos/1-2.jpg")!.Open()) from.CopyTo(kept);
        Assert.Equal(picture, kept.ToArray());
    }

    [Fact]
    public async Task AnEmptyFileAmongThePicturesDoesNotStopARewrittenArchive()
    {
        state.Store.HoldAccount(Steam, null);
        store.Write(player, "avatar-reset", []);
        Order();
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        store.Write(player, "8-2.jpg", [8]);
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        var entries = Entries(Assert.Single(Archives()));
        Assert.Superset(new HashSet<string> { "photos/avatar-reset", "photos/8-2.jpg" }, entries.ToHashSet());
    }

    // an older server moved a closed account to another id (an approved backup): the order is for an id that is no account's, or another's
    [Fact]
    public void AnAccountClosedWithNoOrderOfItsOwnStaysClosedUntilTheOperatorOpensIt()
    {
        Order();
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET created_ts = created_ts + 100 WHERE id = ?", player);
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        state.Clock = () => now;
        Assert.Equal(0, Orders());
        Assert.True(state.Store.Hidden(player));
        Worker().ReportClosed();
        Assert.Contains($"admin unlock-account {player}", Assert.Single(alerts));
        Assert.Single(logs, l => l.Contains("no delete order"));
        Assert.Equal(200, Locks.UnlockAccount(state, player.ToString()).Status);
        Assert.False(state.Store.Hidden(player));
    }

    [Fact]
    public async Task WhatComesDuringTheWaitIsArchivedThenAndAChangedFileKeepsItsFirstVersion()
    {
        state.Store.HoldAccount(Steam, null);
        var evidence = Path.Combine(tmp, "evidence");
        File.WriteAllText(evidence, "a file where the folder goes");
        using (var con = state.Store.Open(player))
            con.Exec("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000) INSERT INTO photos (account_id, id, file) SELECT $a, $a * 100000 + i, i || '-9.jpg' FROM n");
        Order();  // a wait of 500 s
        var worker = Worker();
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        File.Delete(evidence);
        now += 60;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);  // the first try failed: again within the wait
        Assert.Single(Archives());
        store.Write(player, "1-2.jpg", [1, 1]);
        store.Write(player, "8-2.jpg", [8]);
        now += 60;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.True(state.Store.AccountExists(player));
        var entries = Entries(Assert.Single(Archives()));
        Assert.Superset(new HashSet<string> { "photos/1-2.jpg", "first/photos/1-2.jpg", "photos/8-2.jpg" }, entries.ToHashSet());
    }

    [Fact]
    public async Task AnOrderWhoseStoreCallHangsDoesNotHoldUpTheOthers()
    {
        var other = state.Store.NextServerId();
        state.CreateAccount(other, "second", "76561190000000072");
        using var release = new ManualResetEventSlim();
        store.BeforeDeleteAccount = (_, account) => { if (account == player) release.Wait(TimeSpan.FromSeconds(30)); };
        Order();
        Assert.True(state.Store.OrderDelete(other, (long)now));
        now += AccountDeletes.Settle;
        var all = Worker().RunDueAsync(TestContext.Current.CancellationToken);
        var until = DateTime.UtcNow.AddSeconds(20);
        while (state.Store.AccountExists(other) && DateTime.UtcNow < until) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(other));
        Assert.True(state.Store.AccountExists(player));
        release.Set();
        await all;
        Assert.False(state.Store.AccountExists(player));
    }

    [Theory]
    [InlineData(1, 120)]
    [InlineData(241, 121)]
    [InlineData(1000, 500)]
    [InlineData(20_000, 7200)]
    public void TheWaitGrowsWithTheNumberOfPictures(int pictures, int wait)
    {
        using (var con = state.Store.Open(player))
            con.Exec($"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {pictures}) INSERT INTO photos (account_id, id, file) SELECT $a, $a * 100000 + i, i || '-2.jpg' FROM n");
        Order();
        Assert.Equal(wait, Assert.Single(state.Store.DueDeletes((long)now)).Wait);
    }

    [Fact]
    public async Task TwoDeletesOfOneAccountAtOnceMakeOneOrder()
    {
        var other = state.Store.CreateWebSession(player, TimeSpan.FromHours(1));
        await Server();  // before the two: each would start one of its own
        var replies = await Task.WhenAll(Task.Run(() => Delete(cookie)), Task.Run(() => Delete(other)));
        Assert.Contains(replies, r => r.Status == 200);
        Assert.All(replies, r => Assert.Contains(r.Status, (int[])[200, 401, 429]));
        Assert.Equal(1, Orders());
    }

    [Fact]
    public async Task AHeldAccountWhoseArchiveCannotBeWrittenStaysClosedUntilItIs()
    {
        state.Store.HoldAccount(Steam, null);
        var evidence = Path.Combine(tmp, "evidence");
        File.WriteAllText(evidence, "a file where the folder goes");
        Order();
        var worker = Worker();
        await worker.RunDueAsync(TestContext.Current.CancellationToken);  // before the settle time: not counted
        now += AccountDeletes.Settle;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        now += 60;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.True(state.Store.AccountExists(player));
        Assert.NotNull(store.Stat(player, "1-2.jpg"));
        Assert.Single(alerts);
        Assert.Contains("Evidence archive not written", alerts[0]);
        File.Delete(evidence);
        now += 120;
        await worker.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        Assert.Single(Directory.GetFiles(evidence, "*.zip"));
    }

    [Fact]
    public async Task TheArchiveIsWrittenAtOnceAndOnceAcrossARestart()
    {
        state.Store.HoldAccount(Steam, null);
        Order();
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        var evidence = Path.Combine(tmp, "evidence");
        Assert.Single(Directory.GetFiles(evidence, "*.zip"));
        Assert.True(state.Store.AccountExists(player));
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Single(Directory.GetFiles(evidence, "*.zip"));
        Assert.False(state.Store.AccountExists(player));
    }

    [Fact]
    public async Task ALockedAccountsOrderWaitsForTheUnlock()
    {
        Order();
        Assert.Equal(200, Locks.LockAccount(state, "leaving", "dispute").Status);
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.True(state.Store.AccountExists(player));
        Assert.Equal(200, Locks.UnlockAccount(state, "leaving").Status);
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
    }

    [Fact]
    public void AnUnbanDoesNotOpenAnAccountThatIsBeingDeleted()
    {
        Order();
        state.Store.Ban(Steam, "r", (long)now);
        state.Store.Unban(Steam, (long)now);
        Assert.Null(state.Store.ResolveWebSession(state.Store.CreateWebSession(player, TimeSpan.FromHours(1))));
    }

    [Fact]
    public async Task ARevokeWithDeleteFinishesAnOrderedDeleteAndNoRestoreGetsIn()
    {
        Assert.Equal(200, (await Delete(cookie)).Status);
        var uploads = server!.Service<Uploads>();
        Assert.Equal(409, server.Service<Claims>().Revoke(player, delete: false, force: true, apply: true, "r", uploads).Status);
        var zip = TestZip.Own().Write(tmp, "mine.zip");
        Assert.Throws<RestoreException>(() => Restorer.ImportPictures(state, zip, player, tmp));
        await StopServersAsync();
        uploads.Delete(player);  // what `admin revoke --delete` does for an account with a restore
        now += AccountDeletes.Settle;
        await Worker().RunDueAsync(TestContext.Current.CancellationToken);
        Assert.False(state.Store.AccountExists(player));
        Assert.Equal(0, Orders());
        Assert.Empty(alerts);
    }
}
