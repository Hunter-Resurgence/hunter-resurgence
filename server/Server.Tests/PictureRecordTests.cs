using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using SkiaSharp;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Which pictures their owner can delete, and what is recorded of an upload. The players and pictures are invented.</summary>
public class PictureRecordTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long Other = 8;
    Loopback? server;  // only the tests that need the routes or the server's own loop: without it nothing checks a picture but the test
    long hashes;

    public ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(Other, "second");
        return default;
    }

    protected override ValueTask StopServersAsync() => server?.DisposeAsync() ?? default;

    async Task<Loopback> Server() => server ??= await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);

    /// <summary>A grey 640 x 480 JPEG; with `spot`, a white patch on it.</summary>
    static byte[] Jpeg(byte grey, bool spot = false)
    {
        using var bitmap = new SKBitmap(640, 480);
        bitmap.Erase(new SKColor(grey, grey, grey));
        if (spot)
            bitmap.Erase(SKColors.White, SKRectI.Create(300, 200, 24, 24));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, 50).ToArray();
    }

    /// <summary>A black 640 x 480 JPEG with a faint pixel in every other block: black when decoded at an eighth of its size, not at full size.</summary>
    static byte[] FaintDots()
    {
        using var bitmap = new SKBitmap(640, 480);
        bitmap.Erase(SKColors.Black);
        for (var y = 4; y < 480; y += 16)
            for (var x = 4; x < 640; x += 16)
                bitmap.SetPixel(x, y, new SKColor(20, 20, 20));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }

    /// <summary>The largest red, green or blue value of the picture decoded at `scale` of its size.</summary>
    static int Brightest(byte[] jpeg, float scale)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(jpeg));
        var size = codec.GetScaledDimensions(scale);
        using var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(bitmap.Info, bitmap.GetPixels()));
        return bitmap.Pixels.Max(p => Math.Max(p.Red, Math.Max(p.Green, p.Blue)));
    }

    /// <summary>The game asks for a picture of `type`: its photo id and `hash`.</summary>
    (long Id, long Hash) Ask(int type)
    {
        var hash = ++hashes;
        var u11 = Hb(O($$"""{"event": 4, "hash": {{hash}}, "photo_type": {{type}}, "individual": 97}""")).Single(u => (int)u!["update"]! == 11)!;
        return (long.Parse(Py.ParseQs(new Uri((string)u11["url"]!).Query.TrimStart('?'))["upload_id"][0]), hash);
    }

    void Upload(long id, byte[] body) => Assert.Equal(200, state.UploadReply(ME, $"uploadType=resumable&upload_id={id}", body).Status);

    long Uploaded(int type, byte fill = 90)
    {
        var (id, _) = Ask(type);
        Upload(id, Jpeg(fill));
        return id;
    }

    void Done(long hash, int type) => Hb(O($$"""{"event": 32, "hash": {{hash}}, "photo_type": {{type}}}"""));

    object[]? Row(long id, string columns, long who = ME)
    {
        using var con = state.Store.Open(who);
        return con.Rows($"SELECT {columns} FROM photos WHERE account_id = $a AND id = ?", id).FirstOrDefault();
    }

    bool Kept(long id) => Row(id, "file") is [string file] && state.Photos.Read(ME, file) is not null;

    async Task<Reply> GameDelete(long id) => await (await Server()).SendAsync("POST", "api.test", Replay.GALLERY_DELETE,
        [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes($"photo_id={id}&oauth_access_token={state.Store.CreateToken(ME)}"));

    async Task<Reply> SiteDelete(long id) => await (await Server()).SendAsync("POST", "web.test", "/account/gallery/delete",
        [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + state.Store.CreateWebSession(ME, TimeSpan.FromHours(1)))],
        Encoding.ASCII.GetBytes($"id={id}"));

    [Fact]
    [Trait("Category", "Integration")]
    public async Task APictureThatIsNoGalleryOrLookAtSelfPictureIsRefusedLikeAnUnknownIdAndStays()
    {
        long[] ids = [Uploaded(14), Uploaded(3)];
        var (unknownGame, unknownSite) = (await GameDelete(999_999), await SiteDelete(999_999));
        Assert.Equal((200, "false"), (unknownGame.Status, Encoding.ASCII.GetString(unknownGame.Body)));
        Assert.Equal(404, unknownSite.Status);
        foreach (var id in ids)
        {
            var (game, site) = (await GameDelete(id), await SiteDelete(id));
            Assert.Equal((unknownGame.Status, Encoding.ASCII.GetString(unknownGame.Body)), (game.Status, Encoding.ASCII.GetString(game.Body)));
            Assert.Equal((unknownSite.Status, Encoding.ASCII.GetString(unknownSite.Body)), (site.Status, Encoding.ASCII.GetString(site.Body)));
            Assert.True(Kept(id));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CameraPhotosTrophyShotsLookAtSelfAndRestoredPicturesAreDeletedByBothRoutes()
    {
        var restored = Uploaded(14);  // a restored picture is listed whatever its type
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE photos SET saved = '{}' WHERE account_id = $a AND id = ?", restored);
        foreach (var id in (long[])[Uploaded(1), Uploaded(2), Uploaded(9), restored])
        {
            Assert.Equal("true", Encoding.ASCII.GetString((await GameDelete(id)).Body));
            Assert.Null(Row(id, "id"));
        }
        foreach (var type in (int[])[1, 2, 9])
        {
            var id = Uploaded(type);
            Assert.Equal(200, (await SiteDelete(id)).Status);
            Assert.Null(Row(id, "id"));
        }
    }

    [Fact]
    public async Task TheAccountsDeletionRemovesEveryPicture()
    {
        long[] ids = [Uploaded(14), Uploaded(3), Uploaded(2)];
        var files = ids.Select(id => (string)Row(id, "file")![0]).ToList();
        Assert.True(state.Store.OrderDelete(ME, (long)Py.Now()));
        state.Clock = () => Py.Now() + 86400;  // due
        await new AccountDeletes(state, new Uploads(state, tmp), null).RunDueAsync(TestContext.Current.CancellationToken);
        Assert.All(files, file => Assert.Null(state.Photos.Read(ME, file)));
        Assert.All(ids, id => Assert.Null(Row(id, "id")));
    }

    [Fact]
    public void ABlackAndARepeatedPictureAreMarkedAndANormalOneIsNot()
    {
        const string Columns = "size, sha256, black, repeat_of";
        var (normal, dark) = (Jpeg(90), Jpeg(0, spot: true));
        var first = Ask(14).Id;
        Upload(first, normal);
        Upload(first, normal);  // the same upload sent again is not a repeat of itself
        var again = Ask(14).Id;
        Upload(again, normal);
        var black = Ask(2).Id;
        Upload(black, Jpeg(0));
        var spotted = Ask(14).Id;
        Upload(spotted, dark);
        var back = Ask(14).Id;
        Upload(back, normal);  // the same as an earlier one, not as the one before
        state.CheckArrivedPictures();
        Assert.Equal([(long)normal.Length, Convert.ToHexStringLower(SHA256.HashData(normal)), 0L, DBNull.Value], Row(first, Columns));
        Assert.Equal([0L, first], Row(again, "black, repeat_of"));
        Assert.Equal([1L, DBNull.Value], Row(black, "black, repeat_of"));
        Assert.Equal([0L, DBNull.Value], Row(spotted, "black, repeat_of"));
        Assert.Equal([0L, DBNull.Value], Row(back, "black, repeat_of"));
        Assert.All([first, again, black, spotted, back], id => Assert.True(Kept(id)));
    }

    [Fact]
    public void APictureWithOnlyFaintPixelsIsNotMarkedBlack()
    {
        var picture = FaintDots();
        Assert.Equal(0, Brightest(picture, 0.125f));
        Assert.True(Brightest(picture, 1) > 0);
        var id = Ask(14).Id;
        Upload(id, picture);
        state.CheckArrivedPictures();
        Assert.Equal([0L], Row(id, "black"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ARunningServerRecordsAnUploadedPicture()
    {
        await Server();
        var id = Uploaded(14);
        for (var tries = 0; Row(id, "size") is [DBNull] && tries < 600; tries++)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal([(long)Jpeg(90).Length], Row(id, "size"));
    }

    [Fact]
    public void AnUploadDoneWithoutAFileIsRecordedAndALateFileClearsIt()
    {
        var stored = Ask(14);
        Upload(stored.Id, Jpeg(90));
        Done(stored.Hash, 14);
        Assert.Equal([DBNull.Value], Row(stored.Id, "upload_failed"));
        var lost = Ask(14);
        Done(lost.Hash, 14);
        Assert.Equal([1L], Row(lost.Id, "upload_failed"));
        Upload(lost.Id, Jpeg(91));
        Assert.Equal([DBNull.Value], Row(lost.Id, "upload_failed"));
    }

    [Fact]
    public void ATrophyShotTakenOfAnotherMembersKillIsRecordedOnThatMembersRow()
    {
        using (var con = state.Store.Open(Other))
            con.Exec("INSERT INTO photos (id, account_id, hash, photo_type, taker) VALUES (500, $a, 77, 2, ?)", ME);
        Done(77, 2);
        Assert.Equal([1L], Row(500, "upload_failed", Other));
    }
}
