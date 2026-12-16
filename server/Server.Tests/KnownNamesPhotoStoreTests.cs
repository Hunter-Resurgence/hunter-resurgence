using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The name list of an account that lets a public route refuse a name nobody stored without a store call (#1876): one listing, kept current by every change through the same object, dropped when it could be wrong.</summary>
public class KnownNamesPhotoStoreTests
{
    static readonly byte[] Bytes = [1];
    readonly MemoryPhotoStore memory = new();
    long clock;
    KnownNamesPhotoStore Known() => new(memory, () => clock);

    [Fact]
    public void OneListingAnswersEveryNameOfTheAccount()
    {
        memory.Write(1, "a.jpg", Bytes);
        var known = Known();
        for (var i = 0; i < 100; i++)
            Assert.False(known.Has(1, $"wrong-{i}.jpg"));
        Assert.True(known.Has(1, "a.jpg"));
        Assert.Equal(1, memory.Calls("List"));
        Assert.Equal(0, memory.Calls("Read") + memory.Calls("Stat"));
        Assert.False(known.Has(2, "a.jpg"));  // another account: its own listing
        Assert.Equal(2, memory.Calls("List"));
    }

    [Fact]
    public void APictureWrittenOrDeletedAfterTheListingIsSeenAtOnce()
    {
        var known = Known();
        Assert.False(known.Has(1, "a.jpg"));
        known.Write(1, "a.jpg", Bytes);
        known.Write(1, "kills_b.jpg", Bytes);
        Assert.True(known.Has(1, "a.jpg"));
        Assert.Equal(["kills_b.jpg"], known.Names(1, "kills_"));
        Assert.True(known.Delete(1, "a.jpg"));
        Assert.False(known.Has(1, "a.jpg"));
        Assert.Equal(1, known.DeleteAccount(1));
        Assert.Empty(known.Names(1, ""));
        Assert.Equal(3, memory.Calls("List"));  // the first, and one after each delete, which drops the list instead of editing it
    }

    [Fact]
    public void AWriteThatThrowsDropsTheListBecauseItMayHaveLanded()
    {
        var known = Known();
        Assert.False(known.Has(1, "a.jpg"));
        memory.Fail("Write", new IOException("lost answer"), times: 1);
        Assert.Throws<IOException>(() => known.Write(1, "a.jpg", Bytes));
        Assert.False(known.Has(1, "a.jpg"));
        Assert.Equal(2, memory.Calls("List"));  // listed again, not trusted
    }

    [Fact]
    public void TheListIsMadeAgainAfterAnHourSoAnotherProcessesWritesShow()
    {
        var known = Known();
        Assert.False(known.Has(1, "a.jpg"));
        memory.Write(1, "a.jpg", Bytes);  // behind the object's back, as an admin command does
        clock = 3_599_999;
        Assert.False(known.Has(1, "a.jpg"));
        clock = 3_600_000;
        Assert.True(known.Has(1, "a.jpg"));
        Assert.Equal(2, memory.Calls("List"));
    }

    [Fact]
    public async Task AWriteThatEndsDuringTheListingIsInTheAnswer()
    {
        var slow = new SlowList(memory);
        var known = new KnownNamesPhotoStore(slow, () => clock);
        var asked = Task.Run(() => known.Has(1, "a.jpg"));
        slow.Listed.Wait();  // the listing is taken (without a.jpg) and held
        known.Write(1, "a.jpg", Bytes);
        slow.Release.Set();
        Assert.True(await asked);
        Assert.True(known.Has(1, "a.jpg"));
    }

    [Fact]
    public async Task OverlappingMissesShareOneListing()
    {
        var slow = new SlowList(memory);
        var known = new KnownNamesPhotoStore(slow, () => clock);
        var asks = Enumerable.Range(0, 20).Select(i => Task.Run(() => i % 2 == 0 ? known.Has(1, $"x{i}.jpg") : known.Names(1, "x").Count > 0)).ToArray();
        slow.Listed.Wait();
        await Task.Delay(200);  // the others wait for the listing in progress
        slow.Release.Set();
        Assert.All(await Task.WhenAll(asks), Assert.False);
        Assert.Equal(1, memory.Calls("List"));
        Assert.Equal(0, memory.Calls("Read") + memory.Calls("Stat"));
    }

    [Fact]
    public async Task AListingThatFailsFailsTheRequestsWaitingForItWithoutListingAgain()
    {
        var slow = new SlowList(memory) { Fail = true };
        var known = new KnownNamesPhotoStore(slow, () => clock);
        var started = 0;
        var asks = Enumerable.Range(0, 10).Select(i => Task.Factory.StartNew(() =>
        {
            Interlocked.Increment(ref started);
            return known.Has(1, $"x{i}.jpg");
        }, TaskCreationOptions.LongRunning)).ToArray();  // own threads: a busy pool must not make one arrive after the failure
        slow.Listed.Wait();
        while (Volatile.Read(ref started) < 10) await Task.Delay(10);
        await Task.Delay(300);
        slow.Release.Set();
        foreach (var ask in asks)
            await Assert.ThrowsAsync<IOException>(() => ask);
        Assert.Equal(1, memory.Calls("List"));  // not one timeout per request in turn
        slow.Fail = false;
        Assert.False(known.Has(1, "x.jpg"));  // a later request tries again
        Assert.Equal(2, memory.Calls("List"));
    }

    [Fact]
    public void ANameOnTheListThatReadsBackEmptyDropsTheList()
    {
        memory.Write(1, "a.jpg", Bytes);
        var known = Known();
        Assert.True(known.Has(1, "a.jpg"));
        memory.Delete(1, "a.jpg");  // behind the object's back
        Assert.Null(known.Read(1, "a.jpg"));
        memory.Write(1, "b.jpg", Bytes);
        Assert.True(known.Has(1, "b.jpg"));
        Assert.Equal(2, memory.Calls("List"));
    }

    /// <summary>The first listing is returned late: what it saw is old by then.</summary>
    sealed class SlowList(MemoryPhotoStore inner) : IPhotoStore
    {
        public readonly ManualResetEventSlim Listed = new(false), Release = new(false);
        public volatile bool Fail;

        public IReadOnlyList<PhotoInfo> List(long account, string prefix = "")
        {
            var seen = inner.List(account, prefix);
            Listed.Set();
            Release.Wait();
            return Fail ? throw new IOException("bucket unreachable") : seen;
        }

        public PhotoInfo? Stat(long account, string name) => inner.Stat(account, name);
        public byte[]? Read(long account, string name) => inner.Read(account, name);
        public bool Write(long account, string name, byte[] bytes, bool overwrite = true) => inner.Write(account, name, bytes, overwrite);
        public bool Delete(long account, string name) => inner.Delete(account, name);
        public int DeleteAccount(long account) => inner.DeleteAccount(account);
        public IEnumerable<long> Accounts() => inner.Accounts();
    }
}

/// <summary>An unknown picture name costs the bucket nothing on either host once the account's names are listed (#1876). The players and pictures are invented.</summary>
public class UnknownPictureNamesTests : StateTestBase, IAsyncLifetime
{
    const long Owner = 8, Nobody = 99;
    static readonly byte[] Jpeg = [255, 216, 255, 224, 1, 2, 3];
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    readonly MemoryPhotoStore memory = new();
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = new KnownNamesPhotoStore(memory) };
        state.CreateAccount(Owner, "second");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override async ValueTask StopServersAsync() => await server.DisposeAsync();

    string DisplayName(long account, string file) =>
        "display-" + Convert.ToHexStringLower(HMACSHA256.HashData(state.Store.JwtKey, Encoding.UTF8.GetBytes($"photo-display:{account}/{file}")))[..32] + ".jpg";

    static string Wrong(int i) => $"display-{i:x32}.jpg";

    [Fact]
    public void AWalkOfWrongDisplayNamesListsOnceAndReadsNothingAndARestoredPictureStillOpens()
    {
        state.Photos.Write(Owner, "kills_pic.jpg", Jpeg);
        Assert.Equal(200, state.WebPhoto($"{Owner}/{DisplayName(Owner, "kills_pic.jpg")}", null).Status);
        for (var i = 0; i < 100; i++)
            Assert.Equal(404, state.WebPhoto($"{Owner}/{Wrong(i)}", null).Status);
        Assert.Equal((1, 1), (memory.Calls("List"), memory.Calls("Read")));  // the one listing, the one picture read

        state.Photos.Write(Owner, "kills_new.jpg", Jpeg);  // a restore in this process
        Assert.Equal(200, state.WebPhoto($"{Owner}/{DisplayName(Owner, "kills_new.jpg")}", null).Status);
        state.Photos.Delete(Owner, "kills_new.jpg");
        Assert.Equal(404, state.WebPhoto($"{Owner}/{DisplayName(Owner, "kills_new.jpg")}", null).Status);
        Assert.Equal((2, 2), (memory.Calls("List"), memory.Calls("Read")));  // a delete does not move the list's counter: the next miss lists once more
    }

    [Fact]
    public async Task TheGameHostAnswersANameTheAccountHasNoneOfWithoutAStoreCall()
    {
        state.Photos.Write(Owner, "1-2-" + new string('a', 32) + ".jpg", Jpeg);
        var known = $"/photos/{Owner}/1-2-{new string('a', 32)}.jpg";
        Assert.Equal("state", (await server.SendAsync("GET", "gameserver.test", known, [])).Source);
        Assert.Equal((1, 1), (memory.Calls("List"), memory.Calls("Read")));
        foreach (var method in new[] { "GET", "HEAD" })
            for (var i = 0; i < 50; i++)
                Assert.Equal("miss", (await server.SendAsync(method, "gameserver.test", $"/photos/{Owner}/1-2-{i:x32}.jpg", [])).Source);
        Assert.Equal((1, 1), (memory.Calls("List"), memory.Calls("Read")));

        state.Photos.Write(Owner, "7-2-" + new string('b', 32) + ".jpg", Jpeg);  // after the list was made
        Assert.Equal("state", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/7-2-{new string('b', 32)}.jpg", [])).Source);
        state.Photos.Delete(Owner, "7-2-" + new string('b', 32) + ".jpg");
        Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/7-2-{new string('b', 32)}.jpg", [])).Source);
        Assert.Equal((2, 2), (memory.Calls("List"), memory.Calls("Read")));  // a delete does not move the list's counter: the next miss lists once more
    }

    [Fact]
    public async Task AGameNameOfAPhotosRowIsReadWithNoListing()
    {
        string file;
        using (var con = state.Store.Open(Owner))
        {
            var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, ts) VALUES ($a, 1, 2, 1)");
            file = state.PhotoName(Owner, id, "2");
            con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", file, id);
        }
        state.Photos.Write(Owner, file, Jpeg);
        state.Photos.Write(Owner, file[..^".jpg".Length] + "-thumb.jpg", Jpeg);
        foreach (var name in new[] { file, file[..^".jpg".Length] + "-thumb.jpg" })
            Assert.Equal("state", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/{name}", [])).Source);
        Assert.Equal((0, 2), (memory.Calls("List"), memory.Calls("Read")));
    }

    [Fact]
    public async Task APictureAnotherProcessWritesIsServedAtOnce()
    {
        var other = new KnownNamesPhotoStore(memory);  // the admin command's store: its own list, the server's database
        other.Bind(state.Store);
        var file = "kills_other.jpg";
        Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/{file}", [])).Source);  // the server's list is made
        Assert.Equal(404, state.WebPhoto($"{Owner}/{DisplayName(Owner, file)}", null).Status);
        Assert.Equal(1, memory.Calls("List"));  // one list for both routes
        other.Write(Owner, file, Jpeg);  // not through state.Photos
        Assert.Equal("state", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/{file}", [])).Source);
        Assert.Equal(200, state.WebPhoto($"{Owner}/{DisplayName(Owner, file)}", null).Status);
        Assert.Equal(2, memory.Calls("List"));  // listed again on the miss that the counter explained, once for both routes
        other.Delete(Owner, file);
        Assert.Equal(404, state.WebPhoto($"{Owner}/{DisplayName(Owner, file)}", null).Status);
        Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/{file}", [])).Source);
        Assert.Equal(3, memory.Calls("List"));
    }

    [Fact]
    public async Task AnAccountOfAnotherProcessIsNotListedAgainWhileNothingChanged()
    {
        var other = new KnownNamesPhotoStore(memory);
        other.Bind(state.Store);
        other.Write(8, "kills_a.jpg", Jpeg);
        other.Write(9, "kills_b.jpg", Jpeg);  // another account's counter moves, not this one's
        state.CreateAccount(9, "third");
        for (var i = 0; i < 20; i++)
            Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/1-2-{i:x32}.jpg", [])).Source);
        Assert.Equal(1, memory.Calls("List"));
    }

    [Fact]
    public async Task ADelayedDeleteDoesNotHideAPictureAnotherProcessPutBack()
    {
        memory.Write(Owner, "kills_x.jpg", Jpeg);
        var slow = new SlowDelete(memory);
        var running = new KnownNamesPhotoStore(slow);
        running.Bind(state.Store);
        var other = new KnownNamesPhotoStore(memory);  // an admin command
        other.Bind(state.Store);
        Assert.False(running.Has(Owner, "nope"));  // the list holds kills_x.jpg
        var delete = Task.Run(() => running.Delete(Owner, "kills_x.jpg"));
        slow.Done.Wait();  // gone from the bucket, not counted yet
        other.Write(Owner, "kills_x.jpg", Jpeg);  // put back, counted first
        Assert.False(running.Has(Owner, "nope too"));  // lists again and sees it
        slow.Release.Set();
        await delete;  // counted second, and takes the name off the list it finds
        Assert.True(running.Has(Owner, "kills_x.jpg"));
        Assert.Equal(["kills_x.jpg"], running.Names(Owner, "kills_"));
    }

    /// <summary>A delete that has run in the store but has not answered yet.</summary>
    sealed class SlowDelete(MemoryPhotoStore inner) : IPhotoStore
    {
        public readonly ManualResetEventSlim Done = new(false), Release = new(false);

        public bool Delete(long account, string name)
        {
            var removed = inner.Delete(account, name);
            Done.Set();
            Release.Wait();
            return removed;
        }

        public PhotoInfo? Stat(long account, string name) => inner.Stat(account, name);
        public byte[]? Read(long account, string name) => inner.Read(account, name);
        public bool Write(long account, string name, byte[] bytes, bool overwrite = true) => inner.Write(account, name, bytes, overwrite);
        public IReadOnlyList<PhotoInfo> List(long account, string prefix = "") => inner.List(account, prefix);
        public int DeleteAccount(long account) => inner.DeleteAccount(account);
        public IEnumerable<long> Accounts() => inner.Accounts();
    }

    [Fact]
    public async Task AnAccountThatDoesNotExistCostsNoListing()
    {
        for (var i = 0; i < 20; i++)
            Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Nobody + i}/1-2-{i:x32}.jpg", [])).Source);
        Assert.Equal(0, memory.Calls("List") + memory.Calls("Read"));
    }
}
