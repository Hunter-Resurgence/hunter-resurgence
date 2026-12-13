using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A deleted photo's id, and so its public link, is never given to another photo (#1573). The players and pictures are invented.</summary>
public class GalleryIdTests : StateTestBase
{
    public GalleryIdTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
    }

    /// <summary>The game's upload of a camera photo with this hash: the photo's id.</summary>
    long Upload(long hash)
    {
        var update = Reply(state.HeartbeatReply(ME, Events(O($$"""{"event": 4, "hash": {{hash}}, "photo_type": 1, "individual": 99}"""))))["updates"]!.AsArray().Single(u => (int)u!["update"]! == 11)!;
        state.UploadReply(ME, new Uri((string)update["url"]!).Query.TrimStart('?'), PhotoJpeg(fill: (byte)hash));
        return (long)Reply(state.GalleryListReply(ME, ""u8.ToArray())!)["photos"]!.AsArray().Select(p => (long)p!["id"]!).Max();
    }

    string Link() => ((string)state.PublicGallery(ME, 1, "https://web.test", ME)["rows"]![0]!["url"]!).Replace("https://web.test/photos/", "");

    [Fact]
    public void TheNextUploadNeverTakesTheIdOfADeletedNewestPhotoSoItsOldLinkStaysClosed()
    {
        var first = Upload(1);
        var old = Link();
        Assert.Equal(200, state.WebPhoto(old, null).Status);
        Assert.True(state.DeletePhoto(ME, first));
        Assert.Equal(404, state.WebPhoto(old, null).Status);
        var second = Upload(2);
        Assert.True(second > first);
        Assert.NotEqual(old, Link());
        Assert.Equal(404, state.WebPhoto(old, null).Status);  // the old link does not open the new picture
        Assert.Equal(200, state.WebPhoto(Link(), null).Status);
    }

    [Fact]
    public void ARestoreThatReplacesTheGalleryNeverGivesTheOldLinkToTheNewPictures()
    {
        state.CreateAccount(1001, "restored");
        var zip = TestZip.Own().Gallery("""[{"id":1,"type":2,"url":"https://photos.example/p/f.jpg","thumbnail":"","label":null,"animal":{"scoreType":0,"species_id":1,"score":"9","id":777,"species":"Test Deer"}}]""")
            .Media("photos/photos.example_p_f.jpg", TestZip.Jpeg("f"));
        var path = zip.Write(tmp, "backup.zip");
        string First() => ((string)state.PublicGallery(1001, 1, "https://web.test", 1001)["rows"]![0]!["url"]!).Replace("https://web.test/photos/", "");
        Restorer.Import(state, path, 1001, tmp);
        var old = First();
        Assert.Equal(200, state.WebPhoto(old, null).Status);
        Restorer.Import(state, path, 1001, tmp);  // the restore again: the gallery is replaced
        Assert.NotEqual(old, First());
        Assert.Equal(404, state.WebPhoto(old, null).Status);
        Assert.Equal(200, state.WebPhoto(First(), null).Status);
    }
}
