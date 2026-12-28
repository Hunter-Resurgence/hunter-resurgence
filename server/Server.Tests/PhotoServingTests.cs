using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Every picture the server serves or lists is read through `State.Photos` (#1848): the same replies and headers as from the disk, the same visibility, one listing per gallery page, a failing store is a 500 and
/// never a 404. The players and pictures are invented.</summary>
public class PhotoServingTests : StateTestBase, IAsyncLifetime
{
    const long Owner = 8, Other = 9;
    static readonly byte[] Jpeg = [255, 216, 255, 224, 1, 2, 3];
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    readonly CountingStore store = new();
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        state.CreateAccount(Owner, "second");
        state.CreateAccount(Other, "third");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override async ValueTask StopServersAsync() => await server.DisposeAsync();

    /// <summary>A photo row of `account` with its picture (and its thumbnail) in the store; the stored name.</summary>
    string Photo(long account, int type = 2, bool thumb = false, byte[]? bytes = null, long ts = 1)
    {
        using var con = state.Store.Open(account);
        var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, ts) VALUES ($a, 1, ?, ?)", type, ts);
        var file = state.PhotoName(account, id, type.ToString());
        con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", file, id);
        store.Inner.Write(account, file, bytes ?? Jpeg);
        if (thumb) store.Inner.Write(account, file[..^".jpg".Length] + "-thumb.jpg", [1, 2]);
        return file;
    }

    string Cookie(long account) => $"{SignIn.SessionCookie}={state.Store.CreateWebSession(account, TimeSpan.FromHours(1))}";

    Task<Reply> Web(string path, long? viewer = null) => server.SendAsync("GET", "web.test", path, viewer is { } v ? [("Cookie", Cookie(v))] : []);

    string DisplayName(long account, string file) =>
        "display-" + Convert.ToHexStringLower(HMACSHA256.HashData(state.Store.JwtKey, Encoding.UTF8.GetBytes($"photo-display:{account}/{file}")))[..32] + ".jpg";

    static string[] Names(Reply r) => [.. r.Headers.Select(h => $"{h.Name}: {h.Value}")];

    [Fact]
    public async Task TheGameHostAnswersGetAndHeadWithTheHeadersItAlwaysSent()
    {
        var file = Photo(Owner);
        string[] headers = ["Content-Type: image/jpeg", "X-Content-Type-Options: nosniff", "Content-Security-Policy: sandbox"];
        foreach (var method in new[] { "GET", "HEAD" })
        {
            var reply = await server.SendAsync(method, "gameserver.test", $"/photos/{Owner}/{file}");
            Assert.Equal(200, reply.Status);
            Assert.Equal(headers, Names(reply));
            Assert.Equal(Jpeg, reply.Body);  // the loopback keeps a HEAD's body; the wire drops it
        }
        Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/{file[..^4]}-x.jpg")).Source);  // no such picture: the fallback's empty miss
    }

    [Fact]
    public async Task TheWebsiteAnswersADisplayLinkPublicAndAStoredNameForItsSessionOnly()
    {
        var file = Photo(Owner);
        var link = $"/photos/{Owner}/{DisplayName(Owner, file)}";
        var open = await Web(link);
        Assert.Equal(200, open.Status);
        Assert.Equal(Jpeg, open.Body);
        Assert.Equal(["Content-Type: image/jpeg", "Cache-Control: public, max-age=14400", "X-Content-Type-Options: nosniff", "Content-Security-Policy: sandbox", "Access-Control-Allow-Origin: *"], Names(open));  // readable by the viewer's canvas (#1961)
        Assert.Equal(401, (await Web($"/photos/{Owner}/{file}")).Status);
        var own = await Web($"/photos/{Owner}/{file}", Owner);
        Assert.Equal(["Content-Type: image/jpeg", "Cache-Control: no-store", "X-Content-Type-Options: nosniff", "Content-Security-Policy: sandbox"], Names(own));
        Assert.Equal(Jpeg, (await Web($"/photos/{Owner}/{file}", Other)).Body);  // another signed-in player's stored name
        Assert.Equal(404, (await Web($"/photos/{Owner}/{file[..^4]}-x.jpg", Other)).Status);  // not stored
        store.Inner.Write(Owner, "avatar.jpg", Jpeg);
        var avatar = await Web($"/photos/{Owner}/avatar.jpg");  // the imported avatar is everyone's
        Assert.Equal(200, avatar.Status);
        Assert.Contains("Cache-Control: public, max-age=14400", Names(avatar));
    }

    [Fact]
    public async Task ABannedOwnersPicturesAreNotServedByEitherHost()
    {
        var file = Photo(Owner);
        var link = $"/photos/{Owner}/{DisplayName(Owner, file)}";
        Assert.Equal(200, (await Web(link)).Status);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", Owner);
        Assert.Equal(404, (await Web(link)).Status);
        Assert.Equal(404, (await Web($"/photos/{Owner}/{file}", Other)).Status);
        Assert.Equal("miss", (await server.SendAsync("GET", "gameserver.test", $"/photos/{Owner}/{file}")).Source);
        Assert.Null(state.PhotoBytes($"/photos/{Owner}/{file}", Owner));
    }

    [Fact]
    public void AnotherPlayersStoredNameCountsInTheReadLimitAndTheOwnersDoesNot()
    {
        var file = Photo(Owner);
        var name = $"{Owner}/{file}";
        for (var i = 0; i < ReadLimitPictures; i++)
            Assert.Equal(200, state.WebPhoto(name, Other).Status);
        Assert.Equal(429, state.WebPhoto(name, Other).Status);
        Assert.Equal(429, state.WebPhoto($"{Owner}/{file[..^4]}-x.jpg", Other).Status);  // a missing one counts too
        Assert.Equal(200, state.WebPhoto(name, Owner).Status);  // the owner's own reads are not counted
        Assert.Equal(200, state.WebPhoto($"{Owner}/{DisplayName(Owner, file)}", Other).Status);  // a display link is not counted
    }

    const int ReadLimitPictures = State.PicturesPerMinute;

    [Fact]
    public void AnInGameAvatarPictureThatIsNotTheAvatarIsItsOwnersOnly()
    {
        var name = "avatar-game-5.jpg";
        store.Inner.Write(Owner, name, Jpeg);
        Assert.Null(state.PhotoBytes($"/photos/{Owner}/{name}"));
        Assert.Equal(401, state.WebPhoto($"{Owner}/{name}", null).Status);
        Assert.Equal(404, state.WebPhoto($"{Owner}/{name}", Other).Status);
        var (status, _, kept) = state.WebPhoto($"{Owner}/{name}", Owner);
        Assert.Equal((200, false), (status, kept));
        Assert.Equal(Jpeg, state.PhotoBytes($"/photos/{Owner}/{name}", Owner));
    }

    [Theory]
    [InlineData("/photos/8/../9/x.jpg")]
    [InlineData("/photos/8/..")]
    [InlineData("/photos/8/.")]
    [InlineData("/photos/8/a\\b.jpg")]
    [InlineData("/photos/8/C:x.jpg")]
    [InlineData("/photos/8/x.tmp")]
    [InlineData("/photos/8/")]
    [InlineData("/photos/8//9/x.jpg")]
    public void ABadNameIs404AndNeverReachesTheStore(string path)
    {
        Assert.Null(state.PhotoBytes(path));
        var name = path["/photos/".Length..];
        Assert.Equal(404, state.WebPhoto(name, Other).Status);
        Assert.Equal(401, state.WebPhoto(name, null).Status);
        Assert.Empty(store.Calls);
    }

    [Fact]
    public void GalleryListListsTheAccountOnceAndTheGalleryTabNeverAsksTheStore()
    {
        for (var i = 0; i < 25; i++)  // more than a page: the folder is listed, not asked row by row
            Photo(Owner, type: 1 + i % 2, thumb: i % 3 == 0);
        store.Calls.Clear();
        var list = JsonNode.Parse(state.GalleryListReply(Owner, ""u8.ToArray())!)!["photos"]!.AsArray();
        Assert.Equal(25, list.Count);
        Assert.Equal(9, list.Count(p => ((string)p!["thumbnail"]!).EndsWith("-thumb.jpg")));  // the thumbnails the store lists, the rest show the picture itself
        Assert.Equal([$"List {Owner} "], store.Calls);
        store.Calls.Clear();
        var page = state.PublicGallery(Owner, 1, "https://web.test", Owner);
        Assert.Equal(24, page["rows"]!.AsArray().Count);
        Assert.Empty(store.Calls);  // its tiles are the display links: no thumbnail to find (#1877)
    }

    [Fact]
    public void AGalleryWithoutAPictureAsksTheStoreNothing()
    {
        Assert.Empty(state.PublicGallery(Owner, 1, "https://web.test", Owner)["rows"]!.AsArray());
        Assert.Empty(store.Calls);
    }

    [Fact]
    public void AGalleryPictureOpensByItsDisplayNameWithOneReadAndNoListing()
    {
        var file = Photo(Owner);
        store.Calls.Clear();
        var (status, body, open) = state.WebPhoto($"{Owner}/{DisplayName(Owner, file)}", null);
        Assert.Equal((200, true), (status, open));
        Assert.Equal(Jpeg, body);
        Assert.Equal([$"Read {Owner} {file}"], store.Calls);
    }

    [Fact]
    public void ARestoredKillPictureOpensByItsDisplayNameWithOnePrefixedListingAndOneRead()
    {
        Photo(Owner);
        store.Inner.Write(Owner, "kills_pic.jpg", [9, 9]);
        store.Inner.Write(Owner, "kills_page.html", [1]);  // a saved score page is no picture
        store.Calls.Clear();
        Assert.Equal([9, 9], state.WebPhoto($"{Owner}/{DisplayName(Owner, "kills_pic.jpg")}", null).Body);
        Assert.Equal([$"List {Owner} kills_", $"Read {Owner} kills_pic.jpg"], store.Calls);
        store.Calls.Clear();
        Assert.Equal(404, state.WebPhoto($"{Owner}/{DisplayName(Owner, "kills_page.html")}", null).Status);
        Assert.Equal(404, state.WebPhoto($"{Owner}/{DisplayName(Owner, "kills_gone.jpg")}", null).Status);
        Assert.DoesNotContain(store.Calls, c => c.StartsWith("Read"));
    }

    [Fact]
    public void TheGalleryZipHoldsEveryStoredPictureByItsName()
    {
        var (a, b) = (Photo(Owner, bytes: [1], ts: 1_700_000_000), Photo(Owner, type: 1, bytes: [2, 2]));
        var missing = Photo(Owner);
        store.Inner.Delete(Owner, missing);  // a row whose picture never arrived
        using var zip = new ZipArchive(new MemoryStream(state.GalleryZip(Owner)));
        Assert.Equal(new[] { a, b }.Order(StringComparer.Ordinal), zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        byte[] Bytes(string name)
        {
            using var s = zip.GetEntry(name)!.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        Assert.Equal(1_700_000_000, zip.GetEntry(a)!.LastWriteTime.ToUnixTimeSeconds());  // the picture's own time, not the download's
        Assert.True(zip.GetEntry(b)!.LastWriteTime.Year >= 1980);  // a picture dated before a zip can hold keeps the download's time
        Assert.Equal([1], Bytes(a));
        Assert.Equal([2, 2], Bytes(b));
    }

    [Fact]
    public async Task AStoreThatFailsIsAServerErrorOnEveryRouteAndNeverA404()
    {
        var file = Photo(Owner);
        var link = $"/photos/{Owner}/{DisplayName(Owner, file)}";
        store.Fail = true;
        async Task<int> Status(string host, string path, string? cookie = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}{path}");
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            using var response = await server.Http.SendAsync(request);
            if ((int)response.StatusCode >= 500) Assert.True(response.Headers.CacheControl?.NoStore);  // never kept past the store's return
            return (int)response.StatusCode;
        }
        Assert.Equal(500, await Status("gameserver.test", $"/photos/{Owner}/{file}"));
        Assert.Equal(500, await Status("web.test", link));
        Assert.Equal(500, await Status("web.test", $"/photos/{Owner}/{file}", Cookie(Other)));
        Assert.Equal(500, await Status("web.test", $"/photos/{Owner}/avatar.jpg"));
        store.Fail = false;
        Assert.Equal(200, (await Web(link)).Status);  // the same picture, once the store is back
    }

    /// <summary>A <see cref="MemoryPhotoStore"/> that records its calls (`Read 8 name`, `List 8 prefix`, `Stat 8 name`) and can fail every read and listing.</summary>
    internal sealed class CountingStore : IPhotoStore
    {
        public MemoryPhotoStore Inner { get; } = new();
        public List<string> Calls { get; } = [];
        public bool Fail { get; set; }

        T Note<T>(string call, Func<T> run)
        {
            Calls.Add(call);
            return Fail ? throw new IOException("bucket unreachable") : run();
        }

        public PhotoInfo? Stat(long account, string name) => Note($"Stat {account} {name}", () => Inner.Stat(account, name));

        public byte[]? Read(long account, string name) => Note($"Read {account} {name}", () => Inner.Read(account, name));

        public bool Write(long account, string name, byte[] bytes, bool overwrite = true) => Inner.Write(account, name, bytes, overwrite);

        public bool Delete(long account, string name) => Inner.Delete(account, name);

        public IReadOnlyList<PhotoInfo> List(long account, string prefix = "") => Note($"List {account} {prefix}", () => Inner.List(account, prefix));

        public int DeleteAccount(long account) => Inner.DeleteAccount(account);

        public IEnumerable<long> Accounts() => Inner.Accounts();
    }
}

/// <summary>On the real disk store: a name no file can have is the answer of a picture that is not there, on both hosts, never a server error.</summary>
public class PhotoNameRouteTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(8, "second");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override async ValueTask StopServersAsync() => await server.DisposeAsync();

    [Theory]
    [InlineData(300)]
    [InlineData(256)]
    public async Task ATooLongNameAnswersAsAMissingPictureDoes(int length)
    {
        var missing = await server.SendAsync("GET", "gameserver.test", "/photos/8/missing.jpg");
        var game = await server.SendAsync("GET", "gameserver.test", "/photos/8/" + new string('a', length) + ".jpg");
        Assert.Equal((missing.Status, "miss"), (game.Status, game.Source));
        Assert.Equal(missing.Body, game.Body);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(8, TimeSpan.FromHours(1))}");
        Assert.Equal(404, (await server.SendAsync("GET", "web.test", "/photos/8/" + new string('a', length) + ".jpg", [cookie])).Status);
        Assert.Equal(404, (await server.SendAsync("GET", "web.test", "/photos/8/missing.jpg", [cookie])).Status);
    }

    [Theory]
    [InlineData("%2E%2E")]
    [InlineData("%2E%2E%2F9%2Fx.jpg")]
    [InlineData("a%2Fb.jpg")]
    public async Task APercentEncodedNameIsNotDecodedIntoAnotherFile(string name)
    {
        var game = await server.SendAsync("GET", "gameserver.test", "/photos/8/" + name);
        Assert.Equal("miss", game.Source);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(8, TimeSpan.FromHours(1))}");
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://web.test/photos/8/" + name);
        request.Headers.Add(cookie.Item1, cookie.Item2);
        using var response = await server.Http.SendAsync(request);
        Assert.Contains((int)response.StatusCode, new[] { 400, 404 });  // Kestrel refuses an encoded dot-segment or slash itself; the rest is the 404 of any missing picture
    }
}
