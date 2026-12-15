using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Everything a hunt or an account writes or deletes in the pictures goes through <see cref="State.Photos"/> (#1849), here a <see cref="MemoryPhotoStore"/>: the game's uploads without the database's write lock held around the store call,
/// the in-game avatar, the photo delete and the start-up rename.</summary>
public class PhotoStoreWritesTests : StateTestBase
{
    const long Other = 12;
    readonly MemoryPhotoStore memory = new();
    readonly Flaky store;
    int roomAsked;  // how often the data volume's free space was read

    /// <summary>The memory store that can refuse writes and say its pictures are older than they are.</summary>
    sealed class Flaky(MemoryPhotoStore inner) : IPhotoStore
    {
        public bool BreakWrites;
        public TimeSpan Older;
        public ManualResetEventSlim Entered = new(false), Release = new(false);
        int armed;

        /// <summary>The next `Read`, whoever makes it, waits in the store until <see cref="Release"/> is set (<see cref="Entered"/> says it is there).</summary>
        public void HoldNextRead()
        {
            (Entered, Release) = (new(false), new(false));
            armed = 1;
        }

        PhotoInfo? Aged(PhotoInfo? p) => p is null ? null : p with { ModifiedUtc = p.ModifiedUtc - Older };

        public PhotoInfo? Stat(long account, string name) => Aged(inner.Stat(account, name));
        public byte[]? Read(long account, string name)
        {
            if (Interlocked.CompareExchange(ref armed, 0, 1) == 1)
            {
                Entered.Set();
                Release.Wait();
            }
            return inner.Read(account, name);
        }
        public bool Write(long account, string name, byte[] bytes, bool overwrite = true) =>
            BreakWrites ? throw new IOException("the store is down") : inner.Write(account, name, bytes, overwrite);
        public bool Delete(long account, string name) => inner.Delete(account, name);
        public IReadOnlyList<PhotoInfo> List(long account, string prefix = "") => [.. inner.List(account, prefix).Select(p => Aged(p)!)];
        public int DeleteAccount(long account) => inner.DeleteAccount(account);
        public IEnumerable<long> Accounts() => inner.Accounts();
    }

    public PhotoStoreWritesTests()
    {
        store = new Flaky(memory);
        state = Make(Db, 50);
        state.CreateAccount(Other, "other");
    }

    /// <summary>A State on the store with `uploads` game uploads a day.</summary>
    State Make(string db, int uploads) => new(db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false,
        avatars: (JsonArray)JsonNode.Parse("""[{"id": 1000000, "url": "https://avatar.test/256/1000000.png", "gender": "m"}]""")!)
    {
        Photos = store, ShotFreeBytes = () => { Interlocked.Increment(ref roomAsked); return long.MaxValue; }, PhotoDayCaps = (uploads, 1_000_000, 1000),
    };

    /// <summary>The game asks for a photo of this type: its update 11.</summary>
    JsonNode Ask(long account, long hash, long type = 2) =>
        Reply(state.HeartbeatReply(account, Events(O($$"""{"event": 4, "hash": {{hash}}, "photo_type": {{type}}, "individual": 97}"""))))["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;

    static string Query(JsonNode u11, string part = "url") => new Uri((string)u11[part]!).Query.TrimStart('?');

    static long IdOf(JsonNode u11) => long.Parse(Query(u11).Split("upload_id=")[1].Split('&')[0]);

    (int Status, byte[] Body) Upload(long account, JsonNode u11, byte[] body, string part = "url") => state.UploadReply(account, Query(u11, part), body);

    string?[] Files(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT file FROM photos WHERE account_id = $a ORDER BY id").Select(r => r[0] as string)];
    }

    string[] Names(long account, string prefix = "") => [.. memory.List(account, prefix).Select(p => p.Name)];

    [Fact]
    public void APictureAndItsThumbnailAreObjectsOfTheStoreInEitherOrderUnderTheNamesOfTheDisk()
    {
        var (first, second) = (Ask(ME, 1), Ask(ME, 2));
        var (picture, thumb) = (PhotoJpeg(fill: 1), PhotoJpeg(160, 90, 2));
        var (status, body) = Upload(ME, first, picture);  // the picture, then the thumbnail
        Assert.Equal(200, status);
        Assert.Equal(200, Upload(ME, first, thumb, "thumb_url").Status);
        Assert.Equal(200, Upload(ME, second, thumb, "thumb_url").Status);  // the thumbnail, then the picture
        Assert.Equal(200, Upload(ME, second, picture).Status);

        string Name(JsonNode u, string part = "") => state.PhotoName(ME, IdOf(u), "2", part);
        Assert.Equal(new[] { Name(first), Name(first, "thumb"), Name(second), Name(second, "thumb") }.Order(StringComparer.Ordinal), Names(ME));
        Assert.Equal(picture, memory.Read(ME, Name(first)));
        Assert.Equal(thumb, memory.Read(ME, Name(first, "thumb")));
        Assert.Equal([Name(first), Name(second)], Files(ME));  // both pictures are linked
        var reply = Reply(body);
        Assert.Equal((Name(first), $"{State.PHOTO_PREFIX}{ME}/{Name(first)}", picture.Length.ToString()), ((string)reply["name"]!, new Uri((string)reply["mediaLink"]!).AbsolutePath, (string)reply["size"]!));
    }

    [Fact]
    public void TheSameBytesAgainAreOneObjectAndAnswerAsTheFirstUploadDidOtherBytesOnAStoredPartAreRefused()
    {
        var u11 = Ask(ME, 1);
        var picture = PhotoJpeg(fill: 1);
        var first = Upload(ME, u11, picture);
        Assert.Equal(200, first.Status);
        var writes = memory.Calls("Write");
        var again = Upload(ME, u11, picture);
        Assert.Equal(200, again.Status);
        Assert.Equal(Reply(first.Body)["mediaLink"]!.ToString(), Reply(again.Body)["mediaLink"]!.ToString());
        Assert.Equal(writes, memory.Calls("Write"));  // nothing written again
        Assert.Equal(404, Upload(ME, u11, PhotoJpeg(fill: 2)).Status);
        Assert.Equal(picture, memory.Read(ME, Assert.Single(Names(ME))));
        Assert.Equal(200, Upload(ME, u11, PhotoJpeg(160, 90, 3), "thumb_url").Status);
        Assert.Equal(404, Upload(ME, u11, PhotoJpeg(160, 90, 4), "thumb_url").Status);  // the thumbnail is stored once too
        Assert.Equal(2, Names(ME).Length);
    }

    [Fact]
    public void AnObjectWrittenAndNeverLinkedIsLinkedByTheGamesRetry()
    {
        var u11 = Ask(ME, 1);
        var picture = PhotoJpeg(fill: 1);
        memory.Write(ME, state.PhotoName(ME, IdOf(u11), "2"), picture);  // the process stopped after the write and before the link
        Assert.Equal(new string?[] { null }, Files(ME));
        Assert.Equal(200, Upload(ME, u11, picture).Status);
        Assert.Equal([state.PhotoName(ME, IdOf(u11), "2")], Files(ME));
        Assert.Equal(1, memory.Calls("Write"));  // the test's own: the retry only linked
    }

    [Fact]
    public async Task WhileOneUploadsStoreCallIsInFlightAnotherAccountsHeartbeatIsNotBlocked()
    {
        var u11 = Ask(ME, 1);
        var gate = memory.Hold("Write");
        var upload = Task.Run(() => Upload(ME, u11, PhotoJpeg(fill: 1)).Status);
        SpinWait.SpinUntil(() => memory.Calls("Write") == 1, TimeSpan.FromSeconds(30));
        Assert.Equal(1, memory.Calls("Write"));  // the upload is inside the store's write
        var heartbeat = Task.Run(() => state.HeartbeatReply(Other, Events(O("""{"event": 4, "hash": 5, "photo_type": 2, "individual": 97}"""))));
        Assert.True(heartbeat.Wait(TimeSpan.FromSeconds(30)), "the heartbeat waited for the database's write lock held by the upload");
        Assert.False(upload.IsCompleted);
        gate.Set();
        Assert.Equal(200, await upload);
        Assert.Equal([state.PhotoName(ME, IdOf(u11), "2")], Files(ME));
    }

    [Fact]
    public async Task TwoUploadsOfOnePartAtTheSameTimeWriteOnceAndBothAnswerOk()
    {
        var u11 = Ask(ME, 1);
        var picture = PhotoJpeg(fill: 1);
        var gate = memory.Hold("Write");
        var uploads = Enumerable.Range(0, 2).Select(_ => Task.Run(() => Upload(ME, u11, picture).Status)).ToArray();
        SpinWait.SpinUntil(() => memory.Calls("Write") == 2, TimeSpan.FromSeconds(30));
        gate.Set();
        Assert.Equal(new[] { 200, 200 }, await Task.WhenAll(uploads));
        Assert.Single(Names(ME));
        Assert.Equal([state.PhotoName(ME, IdOf(u11), "2")], Files(ME));
    }

    [Fact]
    public void AStoreThatFailsLeavesNothingLinkedThrowsAServerErrorAndTheUploadIsNotCounted()
    {
        state = Make(Path.Combine(tmp, "capped.db"), 3);  // 3 uploads a day
        for (var hash = 1; hash <= 2; hash++)
            Assert.Equal(200, Upload(ME, Ask(ME, hash), PhotoJpeg(fill: 1)).Status);
        var broken = Ask(ME, 3);
        store.BreakWrites = true;
        Assert.Throws<IOException>(() => Upload(ME, broken, PhotoJpeg(fill: 1)));
        Assert.Throws<IOException>(() => Upload(ME, broken, PhotoJpeg(fill: 1)));  // a failure is not counted: it can be asked again and again
        Assert.Null(Files(ME)[2]);
        Assert.Equal(2, Names(ME).Length);
        store.BreakWrites = false;
        Assert.Equal(200, Upload(ME, broken, PhotoJpeg(fill: 1)).Status);  // the third and last of the day: the charge of the failures went back
        Assert.NotNull(Files(ME)[2]);
        Assert.Equal(404, Upload(ME, Ask(ME, 4), PhotoJpeg(fill: 1)).Status);
    }

    [Fact]
    public async Task AThumbnailThatReadTheRowUnlinkedHoldsNothingForAPictureLinkedBeforeItWasAdmitted()
    {
        state = Make(Path.Combine(tmp, "cap4.db"), 4);  // 4 uploads a day
        var (p1, p2) = (Ask(ME, 1), Ask(ME, 2));
        store.HoldNextRead();
        var thumb = Task.Run(() => Upload(ME, p1, PhotoJpeg(160, 90, 2), "thumb_url").Status);  // it has read the row (unlinked) and waits in its first store call
        Assert.True(store.Entered.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(200, Upload(ME, p1, PhotoJpeg(fill: 1)).Status);  // the picture is stored and linked meanwhile
        store.Release.Set();
        Assert.Equal(200, await thumb);
        Assert.Equal(200, Upload(ME, p2, PhotoJpeg(fill: 3)).Status);
        Assert.Equal(200, Upload(ME, p2, PhotoJpeg(160, 90, 4), "thumb_url").Status);  // the fourth and last of the day: no reservation is left for the first photo
    }

    [Fact]
    public async Task TwoThumbnailsOfOnePhotoAtTheSameTimeLeaveItsPictureItsReservation()
    {
        state = Make(Path.Combine(tmp, "cap3.db"), 3);  // 3 uploads a day
        var (p1, p2) = (Ask(ME, 1), Ask(ME, 2));
        var gate = memory.Hold("Write");
        var thumb = PhotoJpeg(160, 90, 2);
        var both = Enumerable.Range(0, 2).Select(_ => Task.Run(() => Upload(ME, p1, thumb, "thumb_url").Status)).ToArray();
        SpinWait.SpinUntil(() => memory.Calls("Write") == 2, TimeSpan.FromSeconds(30));
        gate.Set();
        Assert.Equal(new[] { 200, 200 }, await Task.WhenAll(both));  // one object, one count, one reservation
        Assert.Equal(200, Upload(ME, p2, PhotoJpeg(fill: 3)).Status);
        Assert.Equal(404, Upload(ME, p2, PhotoJpeg(160, 90, 4), "thumb_url").Status);  // 2 used and the picture of the first photo's thumbnail is held for
        Assert.Equal(200, Upload(ME, p1, PhotoJpeg(fill: 1)).Status);  // a thumbnail never displaces a picture
    }

    [Fact]
    public async Task AnUploadInFlightWhileItsAccountIsDeletedLeavesNoObjectAndIsNotFound()
    {
        var u11 = Ask(Other, 1);
        var gate = memory.Hold("Write");
        var upload = Task.Run(() => Upload(Other, u11, PhotoJpeg(fill: 1)).Status);
        SpinWait.SpinUntil(() => memory.Calls("Write") == 1, TimeSpan.FromSeconds(30));
        state.Store.DeleteAccount(Other);  // the account is deleted while the object is being written
        gate.Set();
        Assert.Equal(404, await upload);
        Assert.Empty(memory.List(Other));
    }

    [Fact]
    public void AtStartNoStoreCallIsMadeForAccountsWhoseAvatarIsNotAnOriginalSiteLink()
    {
        state.Store.SetAvatar(ME, $"{BASE}/photos/{ME}/avatar.jpg", null);  // this server's own picture: no original-site address to look for
        state.Store.SetAvatar(Other, $"{BASE}/photos/{Other}/avatar-game-5.jpg", null);
        state.MigrateAvatars();
        state.MigrateListedAvatarUrls();
        foreach (var method in new[] { "Stat", "Read", "Write", "Delete", "List" })
            Assert.Equal(0, memory.Calls(method));
        state.Store.SetAvatar(Other, "https://original.test/uploads/avatar/1.jpg", null);
        state.MigrateAvatars();
        Assert.Equal(1, memory.Calls("List"));  // only the original-site address is looked for
    }

    [Fact]
    public void ThePagesAskTheStoreOnceForAnOwnAvatarHoweverManyRowsDrawItAndAGoneOneShowsNone()
    {
        state.Store.SetAvatar(ME, $"{BASE}/photos/{ME}/avatar.jpg", null);
        Assert.Null(state.AvatarUrl(ME, "https://site.test"));  // not stored: none
        memory.Write(ME, State.ImportedAvatar, new byte[] { 1 });
        for (var row = 0; row < 20; row++)
            Assert.Equal($"https://site.test/photos/{ME}/avatar.jpg", state.AvatarUrl(ME, "https://site.test"));
        Assert.Equal(2, memory.Calls("Stat"));  // the miss, then the one that found it
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AFailedStoreWriteIsAServerErrorOnTheRouteNotANotFound()
    {
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
        await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);
        var u11 = Ask(ME, 1);
        var token = state.Store.CreateToken(ME);
        store.BreakWrites = true;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => server.SendAsync("POST", "gameserver.test", State.UPLOAD_PATH + "?" + Query(u11), [("X-Hun-Session", token)], PhotoJpeg()));
        Assert.Contains("HTTP 500", failure.Message);  // the helper's words for a server error, which is no game reply
        Assert.Equal(new string?[] { null }, Files(ME));
    }

    [Fact]
    public void TheVolumesFreeSpaceIsNotAskedForPicturesInAStoreThatIsNotTheDiskAndIsAskedOnTheDisk()
    {
        Assert.Equal(200, Upload(ME, Ask(ME, 1), PhotoJpeg()).Status);
        Assert.Equal(0, roomAsked);
        var disk = new State(Path.Combine(tmp, "disk.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { ShotFreeBytes = () => { Interlocked.Increment(ref roomAsked); return long.MaxValue; } };
        var update = Reply(disk.HeartbeatReply(ME, Events(O("""{"event": 4, "hash": 1, "photo_type": 2, "individual": 97}"""))))["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;
        Assert.Equal(200, disk.UploadReply(ME, Query(update), PhotoJpeg()).Status);
        Assert.Equal(1, roomAsked);
    }

    [Fact]
    public void TheDisksFreeSpaceStillRefusesAPictureThatDoesNotFitAndTheStoreHoldsNone()
    {
        var disk = new State(Path.Combine(tmp, "disk.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { ShotFreeBytes = () => State.ShotMinFreeBytes + 5 };
        var update = Reply(disk.HeartbeatReply(ME, Events(O("""{"event": 4, "hash": 1, "photo_type": 2, "individual": 97}"""))))["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;
        Assert.Equal(404, disk.UploadReply(ME, Query(update), PhotoJpeg()).Status);
        Assert.False(Directory.Exists(Path.Combine(tmp, "photos")));
    }

    // ---- avatars

    long Take(long account, long hash, long type = 9, int size = 242)
    {
        var update = Ask(account, hash, type);
        Assert.Equal(200, Upload(account, update, PhotoJpeg(256, 341, (byte)hash)).Status);
        Assert.Equal(200, Upload(account, update, PhotoJpeg(size, size, (byte)hash), "thumb_url").Status);
        return IdOf(update);
    }

    string[] GameAvatars() => Names(ME, "avatar-game-");

    [Fact]
    public void TheInGamePictureReplacesTheOlderOneAfterFiveMinutesAndNotBefore()
    {
        var first = Take(ME, 1);
        Assert.Equal([$"avatar-game-{first}.jpg"], GameAvatars());
        Assert.Equal(PhotoJpeg(242, 242, 1), memory.Read(ME, $"avatar-game-{first}.jpg"));
        Take(ME, 2);  // within 5 minutes of the first: stored as any other picture, no avatar
        Assert.Equal([$"avatar-game-{first}.jpg"], GameAvatars());
        store.Older = State.GameAvatarEvery + TimeSpan.FromMinutes(1);
        var third = Take(ME, 3);
        Assert.Equal([$"avatar-game-{third}.jpg"], GameAvatars());  // the older object is deleted
        Assert.Equal($"{BASE}/photos/{ME}/avatar-game-{third}.jpg", (string)state.Store.AccountJson(ME)["avatar_url"]!);
        Assert.NotNull(state.AvatarChoices(ME, "https://site.test")["ingame"]);
    }

    [Fact]
    public void TheResetRemovesBothOwnPicturesAndTheLookAtSelfPhotosAndWritesTheMarkerAsAnObject()
    {
        var photo = Take(ME, 1);
        memory.Write(ME, State.ImportedAvatar, new byte[] { 1, 2, 3 });
        Assert.StartsWith($"{ME} ", state.ResetAvatar(ME));
        Assert.Empty(GameAvatars());
        Assert.Null(memory.Read(ME, State.ImportedAvatar));
        Assert.Empty(Names(ME, $"{photo}-9-"));  // the photo and its thumbnail
        Assert.Empty(memory.Read(ME, "avatar-reset")!);
        Assert.Equal(["avatar-reset"], Names(ME));
    }

    // ---- delete, migrate

    [Fact]
    public void DeletingAPhotoRemovesItsPictureAndThumbnailAndForARowWithoutAFileFindsThemByIdAndType()
    {
        var (a, b) = (Ask(ME, 1), Ask(ME, 2));
        foreach (var u in new[] { a, b })
        {
            Assert.Equal(200, Upload(ME, u, PhotoJpeg()).Status);
            Assert.Equal(200, Upload(ME, u, PhotoJpeg(160, 90, 2), "thumb_url").Status);
        }
        memory.Write(Other, "other.jpg", new byte[] { 1 });
        Assert.True(state.DeletePhoto(ME, IdOf(a)));
        Assert.Empty(Names(ME, $"{IdOf(a)}-2-"));
        Assert.Equal(2, Names(ME).Length);

        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE photos SET file = NULL WHERE account_id = $a AND id = ?", IdOf(b));
        var lists = memory.Calls("List");
        Assert.True(state.DeletePhoto(ME, IdOf(b)));
        Assert.Equal(lists + 1, memory.Calls("List"));  // one listing finds both
        Assert.False(state.DeletePhoto(ME, IdOf(b)));  // nothing left, nothing asked of the store
        Assert.Equal(lists + 1, memory.Calls("List"));
        Assert.Empty(Names(ME));
        Assert.Equal(["other.jpg"], Names(Other));
    }

    [Fact]
    public void TheStartUpRenameMovesOldNamesThroughTheStoreAndAsksItNothingWhenNoRowHasAnOldName()
    {
        using (var con = state.Store.Open(ME))
            foreach (var (id, type) in new[] { (5, 2), (7, 1) })  // 7 is a photo whose file is gone
                con.Exec("INSERT INTO photos (id, account_id, photo_type, file) VALUES (?, $a, ?, ?)", id, type, $"{id}-{type}.jpg");
        memory.Write(ME, "5-2.jpg", new byte[] { 1 });
        memory.Write(ME, "5-2-thumb.jpg", new byte[] { 2 });
        state.MigratePhotoNames();
        var names = new[] { state.PhotoName(ME, 5, "2"), state.PhotoName(ME, 7, "1") };
        Assert.Equal(names, Files(ME));
        var thumb = names[0][..^".jpg".Length] + "-thumb.jpg";
        Assert.Equal(new[] { names[0], thumb }.Order(StringComparer.Ordinal), Names(ME));
        Assert.Equal(new byte[] { 1 }, memory.Read(ME, names[0]));
        Assert.Equal(new byte[] { 2 }, memory.Read(ME, thumb));

        var calls = new[] { "Stat", "Read", "Write", "Delete", "List" }.Select(memory.Calls).ToArray();
        state.MigratePhotoNames();  // the second start: no row has an old name
        Assert.Equal(calls, new[] { "Stat", "Read", "Write", "Delete", "List" }.Select(memory.Calls));
    }
}
