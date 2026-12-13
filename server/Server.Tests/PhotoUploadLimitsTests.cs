using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What the game's photo upload (heartbeat event 4, then <see cref="State.UPLOAD_PATH"/>) stores: a JPEG of a game window's size at most, each part once, within the account's daily caps and the
/// data volume's free space, a body over the route's cap refused unread; and how many photos a heartbeat and a hunt may ask for.</summary>
public class PhotoUploadLimitsTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    readonly List<(long Account, string Limit)> alerts = [];
    string token = "";
    double later;  // seconds the test lets pass
    long free = long.MaxValue;  // the free bytes of the data volume
    Func<long>? probe;  // when set, the free bytes instead
    const long Other = 12;  // a second account
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false)
        {
            Clock = () => Py.Now() + later, ShotFreeBytes = () => probe?.Invoke() ?? free, PhotoDayCaps = (4, 100, 30),
        };
        token = state.Store.CreateToken(ME);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        state.ReadAlert = (account, limit) => alerts.Add((account, limit));  // after the start, which hooks the review channel's
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>The game asks for a trophy shot: its update 11.</summary>
    JsonNode Ask(long hash = 1) => Hb(O($$"""{"event": 4, "hash": {{hash}}, "photo_type": 2, "individual": 97}""")).Single(u => (int)u!["update"]! == 11)!;

    static string Query(JsonNode u11, string part = "url") => new Uri((string)u11[part]!).Query.TrimStart('?');

    int Upload(JsonNode u11, byte[] body, string part = "url") => state.UploadReply(ME, Query(u11, part), body).Status;

    string[] Stored() => Directory.Exists(Path.Combine(tmp, "photos")) ? Directory.GetFiles(Path.Combine(tmp, "photos"), "*", SearchOption.AllDirectories) : [];

    long PhotoRows()
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT COUNT(*) FROM photos WHERE account_id = $a")!;
    }

    static int Asked(JsonArray updates) => updates.Count(u => (int)u!["update"]! == 11);

    int GalleryTotal() => (int)JsonNode.Parse(state.GalleryListReply(ME, []))!["total"]!;

    /// <summary>`n` photo requests of `who` as a heartbeat stores them, dated `ts`.</summary>
    void Requests(int n, double ts, long who = ME)
    {
        using var con = state.Store.Open(who);
        con.Begin();
        for (var i = 0; i < n; i++)
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 4, '{\"event\": 4}', ?)", ts);
        con.Commit();
    }

    [Fact]
    public void APictureOrThumbnailLargerThanAGameWindowIsRefusedAndTheLargestWindowIsStored()
    {
        var u11 = Ask();
        foreach (var (width, height) in new[] { (16384, 16384), (7681, 1080), (1920, 4321), (0, 480) })
        {
            Assert.Equal(404, Upload(u11, PhotoJpeg(width, height)));
            Assert.Equal(404, Upload(u11, PhotoJpeg(width, height), "thumb_url"));
        }
        Assert.Empty(Stored());
        Assert.Equal(200, Upload(u11, PhotoJpeg(7680, 4320)));
        Assert.Equal(200, Upload(u11, PhotoJpeg(160, 90), "thumb_url"));
        Assert.Equal(2, Stored().Length);
    }

    [Fact]
    public void ABodyThatIsNotAJpegIsRefusedAndNotCounted()
    {
        var u11 = Ask();
        byte[][] bodies =
        [
            [], "<html><script>alert(1)</script></html>"u8.ToArray(), [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10], [0xFF, 0xD8, 0xFF, 0xD9],
            PhotoJpeg()[..12],  // the frame's length passes the end
            [0xFF, 0xD8, 0xFF, 0xDA, 0, 2, .. PhotoJpeg()[2..]],  // a scan before the frame
            // a fill byte or a marker without a segment, read as a segment's length by a walk out of step: a decoder finds the large frame after an empty comment, the walk the small one
            Hidden([0xFF, 0xD8, 0xFF, 0xFF, 0xFE, 0, 2], 2 + 2 + 0xFE00),
            Hidden([0xFF, 0xD8, 0xFF, 0xD0, 0xFF, 0xFE, 0, 2], 2 + 2 + 0xFFFE),
        ];
        foreach (var body in bodies)
            Assert.Equal(404, Upload(u11, body));
        Assert.Empty(Stored());
        Assert.Empty(alerts);
        Assert.Equal(200, Upload(u11, PhotoJpeg()));
    }

    /// <summary>`start`, a 20000 x 20000 frame, and a 640 x 480 JPEG at `fake`.</summary>
    static byte[] Hidden(byte[] start, int fake)
    {
        var b = new byte[fake + PhotoJpeg().Length - 2];
        start.CopyTo(b, 0);
        PhotoJpeg(20000, 20000)[2..^2].CopyTo(b, start.Length);
        PhotoJpeg()[2..].CopyTo(b, fake);
        return b;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AStoredPhotoIsServedAsItWasSent()
    {
        var picture = PhotoJpeg(1920, 1080, 7);
        var upload = await server.SendAsync("POST", "gameserver.test", State.UPLOAD_PATH + "?" + Query(Ask()), [("X-Hun-Session", token)], picture);
        Assert.Equal(200, upload.Status);
        var photo = await server.SendAsync("GET", "gameserver.test", new Uri((string)JsonNode.Parse(upload.Body)!["mediaLink"]!).AbsolutePath);
        Assert.Equal(200, photo.Status);
        Assert.Equal(picture, photo.Body);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ABodyOverTheRoutesCapIsRefusedBeforeItIsReadOrItsTokenChecked()
    {
        var path = State.UPLOAD_PATH + "?" + Query(Ask());
        var big = new byte[State.PhotoMaxBytes + 1];
        PhotoJpeg().CopyTo(big, 0);
        var unsigned = await server.SendAsync("POST", "gameserver.test", path, [], big);
        Assert.Equal((413, "state"), (unsigned.Status, unsigned.Source));  // not the reply of a missing token: the body and the token were never read
        Assert.Equal(413, (await server.SendAsync("POST", "gameserver.test", path, [("X-Hun-Session", token)], big)).Status);

        using (var request = new HttpRequestMessage(HttpMethod.Post, "http://gameserver.test" + path) { Content = new ByteArrayContent(big) })
        {
            request.Headers.TransferEncodingChunked = true;  // no length to check: cut while read
            request.Headers.Add("X-Hun-Session", token);
            using var response = await server.Http.SendAsync(request);
            Assert.Equal(413, (int)response.StatusCode);
        }
        Assert.Empty(Stored());
        Assert.Equal(200, (await server.SendAsync("POST", "gameserver.test", path, [("X-Hun-Session", token)], PhotoJpeg())).Status);  // the upload is still open
    }

    [Fact]
    public void TheDailyUploadsOfAnAccountAreCappedAndAlertedOnce()
    {
        for (var hash = 1; hash <= 4; hash++)
            Assert.Equal(200, Upload(Ask(hash), PhotoJpeg()));
        var fifth = Ask(5);
        var box = new System.Runtime.CompilerServices.StrongBox<bool>();
        State.ReadRefusal.Value = box;
        try
        {
            Assert.Equal(404, Upload(fifth, PhotoJpeg()));
            Assert.Equal(404, Upload(fifth, PhotoJpeg(160, 90), "thumb_url"));
        }
        finally { State.ReadRefusal.Value = null; }
        Assert.False(box.Value);  // not a refused read for rule A of the session guard
        Assert.Equal(4, Stored().Length);
        Assert.StartsWith("4 photo uploads", Assert.Single(alerts).Limit);
        later = 86400;  // a day later
        Assert.Equal(200, Upload(fifth, PhotoJpeg()));
    }

    [Fact]
    public void TheDailyBytesOfAnAccountAreCappedAndARefusedUploadIsNotCounted()
    {
        Assert.Equal(200, Upload(Ask(1), PhotoJpeg()));
        var second = Ask(2);
        Assert.Equal(404, Upload(second, [.. PhotoJpeg(), .. new byte[80]]));  // 24 + 104 bytes: past the 100 of a day
        Assert.Equal((ME, 1), (Assert.Single(alerts).Account, Stored().Length));
        Assert.Equal(200, Upload(second, PhotoJpeg()));
    }

    [Fact]
    public void NoPhotoIsStoredWhileTheDataVolumeWouldKeepLessThanItsFreeSpace()
    {
        var u11 = Ask();
        free = State.ShotMinFreeBytes + 10;  // less than the picture
        Assert.Equal(404, Upload(u11, PhotoJpeg()));
        Assert.Empty(Stored());
        free = State.ShotMinFreeBytes + PhotoJpeg().Length;
        Assert.Equal(200, Upload(u11, PhotoJpeg()));
    }

    [Fact]
    public void AnIdenticalRetryNeedsNoRoomWhileANewPartStillDoesAtTheFloor()
    {
        var picture = PhotoJpeg();
        var u11 = Ask();
        free = State.ShotMinFreeBytes + picture.Length;  // room for this one
        Assert.Equal(200, Upload(u11, picture));
        free = State.ShotMinFreeBytes;  // the volume is at its floor now
        Assert.Equal(200, Upload(u11, picture));  // the game's retry of a reply it lost: nothing to write
        Assert.Equal(404, Upload(u11, PhotoJpeg(160, 90, 2), "thumb_url"));  // a new part would go below the floor
        Assert.Single(Stored());
    }

    [Fact]
    public async Task TwoUploadsThatEachFitTheFreeSpaceButNotBothAreNotBothStored()
    {
        state.CreateAccount(Other, "other");
        var mine = Ask();
        var theirs = Reply(state.HeartbeatReply(Other, Events(O("""{"event": 4, "hash": 1, "photo_type": 2, "individual": 97}"""))))["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;
        var picture = PhotoJpeg();
        // room for one picture, measured as the volume would: what is stored is taken from it; the slow check lets a writer that is not held back see the room before the other has written
        probe = () =>
        {
            Thread.Sleep(100);
            return State.ShotMinFreeBytes + picture.Length - Stored().Sum(f => new FileInfo(f).Length);
        };
        var statuses = await Task.WhenAll(Task.Run(() => Upload(mine, picture)), Task.Run(() => state.UploadReply(Other, Query(theirs), picture).Status));
        Assert.Equal([200, 404], statuses.Order().ToArray());
        Assert.Single(Stored());
    }

    [Fact]
    public void ARetryCompletesAPictureStoredButNeverLinkedSoTheGalleryShowsIt()
    {
        var picture = PhotoJpeg(fill: 1);
        var u11 = Ask();
        Assert.Equal(200, Upload(u11, picture));
        Assert.Equal(1, GalleryTotal());
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            con.Exec("UPDATE photos SET file = NULL WHERE account_id = $a");  // the process stopped after the file was moved and before the row was committed
            con.Commit();
        }
        Assert.Equal(0, GalleryTotal());
        Assert.Equal(200, Upload(u11, picture));
        Assert.Equal(1, GalleryTotal());
        Assert.Single(Stored());
    }

    [Fact]
    public void AThumbnailNeverTakesTheLastUploadOrTheBytesOfItsPictureButAPictureMayTakeThePlaceOfItsThumbnail()
    {
        // one upload of 4 left: thumbnail first, then the picture
        for (var hash = 1; hash <= 3; hash++)
            Assert.Equal(200, Upload(Ask(hash), PhotoJpeg()));
        var last = Ask(4);
        Assert.Equal(404, Upload(last, PhotoJpeg(160, 90, 2), "thumb_url"));
        Assert.Equal(200, Upload(last, PhotoJpeg()));
        Assert.Equal(4, GalleryTotal());
        Assert.Equal(404, Upload(last, PhotoJpeg(160, 90, 2), "thumb_url"));  // the picture shows with its fallback thumbnail
        // 48 of 100 bytes used: a thumbnail of 24 and the 30 a picture can need make 102
        later += 86400;
        for (var hash = 5; hash <= 6; hash++)
            Assert.Equal(200, Upload(Ask(hash), PhotoJpeg()));
        var next = Ask(7);
        Assert.Equal(404, Upload(next, PhotoJpeg(160, 90, 2), "thumb_url"));
        Assert.Equal(200, Upload(next, PhotoJpeg()));
        Assert.Equal(200, Upload(next, PhotoJpeg(160, 90, 2), "thumb_url"));  // its picture is stored: nothing to keep for it
        Assert.Equal(7, GalleryTotal());
    }

    [Fact]
    public void ThumbnailsThatCameFirstNeverDisplacePicturesHoweverTheyInterleave()
    {
        // 4 uploads and 100 bytes a day (a picture can be 30 here): the thumbnail of A reserves A's picture; the thumbnail of B does not fit with its own reservation
        var (a, b, c, d) = (Ask(1), Ask(2), Ask(3), Ask(4));
        Assert.Equal(200, Upload(a, PhotoJpeg(160, 90, 1), "thumb_url"));
        Assert.Equal(404, Upload(b, PhotoJpeg(160, 90, 2), "thumb_url"));
        Assert.Equal(200, Upload(c, PhotoJpeg(fill: 3)));
        // the picture of another photo may not use what A's reservation holds either (bytes: 48 used, 30 held, 24 more is 102)
        Assert.Equal(404, Upload(d, PhotoJpeg(fill: 4)));
        Assert.Equal(200, Upload(a, PhotoJpeg(fill: 1)));  // A's picture takes its reservation
        Assert.Equal(200, Upload(b, PhotoJpeg(fill: 2)));  // B's picture needs no thumbnail first
        Assert.Equal(3, GalleryTotal());
        Assert.Equal(404, Upload(d, PhotoJpeg(fill: 4)));  // 4 of 4 uploads used
    }

    [Fact]
    public void AThumbnailNeedsRoomOnTheVolumeForItsPictureToo()
    {
        var (thumb, picture) = (PhotoJpeg(160, 90, 2), PhotoJpeg());
        var u11 = Ask();
        free = State.ShotMinFreeBytes + thumb.Length + 29;  // 29 of the 30 a picture can be (the test's cap) beyond the thumbnail
        Assert.Equal(404, Upload(u11, thumb, "thumb_url"));
        free = State.ShotMinFreeBytes + thumb.Length + 30;
        Assert.Equal(200, Upload(u11, thumb, "thumb_url"));
        free = State.ShotMinFreeBytes + picture.Length;  // what is left of it: room for the picture only
        Assert.Equal(200, Upload(u11, picture));
        Assert.Equal(1, GalleryTotal());
        // room for a picture and no more: the thumbnail first is refused and the picture is stored
        later += 86400;  // a new day: only the volume refuses
        var other = Ask(2);
        free = State.ShotMinFreeBytes + picture.Length;
        Assert.Equal(404, Upload(other, thumb, "thumb_url"));
        Assert.Equal(200, Upload(other, picture));
    }

    [Fact]
    public void AWriteThatFailsAndCannotCleanUpItsTemporaryFileStillGivesBackItsUpload()
    {
        for (var hash = 1; hash <= 3; hash++)
            Assert.Equal(200, Upload(Ask(hash), PhotoJpeg()));
        var broken = Ask(4);
        var id = long.Parse(Query(broken).Split("upload_id=")[1].Split('&')[0]);
        var name = state.PhotoName(ME, id, "2");
        Directory.CreateDirectory(Path.Combine(tmp, "photos", ME.ToString(), name + ".tmp"));  // neither written nor deleted as a file
        Assert.ThrowsAny<Exception>(() => Upload(broken, PhotoJpeg()));
        Assert.Equal(200, Upload(Ask(5), PhotoJpeg()));  // the fourth and last upload of the day
        Assert.Equal(4, GalleryTotal());
    }

    [Fact]
    public void APartAlreadyStoredIsNeverReplacedByItsOwner()
    {
        var u11 = Ask();
        var (picture, thumb) = (PhotoJpeg(fill: 1), PhotoJpeg(160, 90, 2));
        var (status, body) = state.UploadReply(ME, Query(u11), picture);
        Assert.Equal(200, status);
        Assert.Equal(404, Upload(u11, PhotoJpeg(fill: 3)));
        Assert.Equal(200, Upload(u11, thumb, "thumb_url"));
        Assert.Equal(404, Upload(u11, PhotoJpeg(160, 90, 4), "thumb_url"));
        var media = new Uri((string)Reply(body)["mediaLink"]!).AbsolutePath;
        Assert.Equal(picture, File.ReadAllBytes(state.PhotoFile(media)!));
        Assert.Equal(thumb, File.ReadAllBytes(state.PhotoFile(media[..^".jpg".Length] + "-thumb.jpg")!));
    }

    [Fact]
    public void TheSameBytesAgainAnswerAsTheFirstUploadWithoutCounting()
    {
        var u11 = Ask();
        var picture = PhotoJpeg(fill: 1);
        var first = state.UploadReply(ME, Query(u11), picture);
        Assert.Equal(200, first.Status);
        for (var n = 0; n < 5; n++)  // past the 4 uploads a day if counted
        {
            var again = state.UploadReply(ME, Query(u11), picture);
            Assert.Equal(200, again.Status);
            Assert.Equal(Reply(first.Body)["mediaLink"]!.ToString(), Reply(again.Body)["mediaLink"]!.ToString());
        }
        Assert.Equal(404, Upload(u11, PhotoJpeg(fill: 2)));
        Assert.Empty(alerts);
        for (var hash = 2; hash <= 4; hash++)
            Assert.Equal(200, Upload(Ask(hash), PhotoJpeg()));
        Assert.Equal(picture, File.ReadAllBytes(Assert.Single(Stored(), f => f.EndsWith(Reply(first.Body)["name"]!.ToString(), StringComparison.Ordinal))));
    }

    [Fact]
    public void OnlyBaselineExtendedAndProgressiveFramesAreRead()
    {
        foreach (byte sof in new byte[] { 192, 193, 194 })
        {
            var jpeg = PhotoJpeg();
            jpeg[3] = sof;
            Assert.Equal((640, 480), ShotJpeg.Size(jpeg)!.Value);
        }
        foreach (byte sof in new byte[] { 195, 197, 201, 207 })  // lossless, hierarchical, arithmetic
        {
            var jpeg = PhotoJpeg();
            jpeg[3] = sof;
            Assert.Null(ShotJpeg.Size(jpeg));
        }
    }

    [Fact]
    public void AHeartbeatMayAskForManyPhotosAndEveryOneGetsItsLink()
    {
        JsonNode[] many = [.. Enumerable.Range(1, 100).Select(n => O($$"""{"event": 4, "hash": {{n}}, "photo_type": 1}"""))];
        Assert.Equal(100, Asked(Hb(many)));
        Assert.Equal(100, PhotoRows());
        Assert.Empty(alerts);
    }

    [Fact]
    public void AHuntAsksForAtMostItsPhotoRequestsWhateverBecameOfThePhotosAndThePastOnesAreDiscardedWithOneAlert()
    {
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        Requests(State.PhotosPerHunt - 1, Py.Now());
        Assert.Equal(1, Asked(Hb(O("""{"event": 4, "hash": 1, "photo_type": 1}"""))));  // the hunt's last one
        var refused = Hb(O("""{"event": 4, "hash": 2, "photo_type": 1}"""), O("""{"event": 4, "hash": 3, "photo_type": 1}"""));
        Assert.Equal(0, Asked(refused));
        // the game keeps a photo request pending until it gets a link or a discard: each refused one gets its discard
        Assert.Equal([2, 3], refused.Where(u => (int)u!["update"]! == 12).Select(u => (int)u!["hash"]!).ToArray());
        Assert.Equal(1, PhotoRows());  // only the taken request has a row
        Assert.Equal([(ME, $"{State.PhotosPerHunt} photos a hunt")], alerts);
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            con.Exec("DELETE FROM photos WHERE account_id = $a");  // a deleted photo does not give its request back
            con.Commit();
        }
        Assert.Equal(0, Asked(Hb(O("""{"event": 4, "hash": 4, "photo_type": 1}"""))));
        Requests(1, Py.Now() + 3600);  // the old hunt's last request is dated after the next hunt starts: its place is the event's, not its time
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        Assert.Equal(1, Asked(Hb(O("""{"event": 4, "hash": 3, "photo_type": 1}"""))));
    }
}
