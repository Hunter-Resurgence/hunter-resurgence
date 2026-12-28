using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The organ pictures of the hunt page's kill cards (#1472): the website's own host answers the game's kill screen pictures, from the archive or the mirror, to anyone.</summary>
public class OrganPictureTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    Loopback server = null!;

    /// <summary>What an archived picture begins with (a PNG header), then the text.</summary>
    static byte[] Pic(string text) => [0x89, 0x50, 0x4E, 0x47, .. Encoding.ASCII.GetBytes(text)];

    public async ValueTask InitializeAsync()
    {
        var archives = Path.Combine(tmp, "game", "archives");
        Directory.CreateDirectory(archives);
        (uint Hash, byte[] Data, uint Flags)[] records =
        [
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\img\animal_organs\24\5.png")), Pic("organ"), 0),
            (ArcList.NameHash("5.png"), [], 1),  // the name is in several folders: only the species' own one is the overlay
            (ArcList.NameHash("0.png"), Pic("other 0"), 0),  // an unrelated archived 0.png
        ];
        var arc = new MemoryStream();
        using (var tab = new BinaryWriter(File.Create(Path.Combine(archives, "pc0.tab"))))
        {
            tab.Write(0x800u);
            foreach (var (hash, data, flags) in records)
            {
                tab.Write(hash);
                tab.Write((uint)arc.Length);
                tab.Write((uint)data.Length);
                tab.Write(flags);
                arc.Write(data);
            }
        }
        File.WriteAllBytes(Path.Combine(archives, "pc0.arc"), arc.ToArray());
        var outline = Path.Combine(tmp, "static.test", "static", "img", "animal_organs", "26", "female.png");
        Directory.CreateDirectory(Path.GetDirectoryName(outline)!);
        File.WriteAllBytes(outline, Pic("outline"));  // an outline only the mirror has
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    [Fact]
    public async Task TestTheWebsiteServesAnOrganOverlayFromTheArchiveAndAnOutlineFromTheMirrorToAnyone()
    {
        var overlay = await server.SendAsync("GET", "web.test", "/hunters/_organs/24/5.png");
        Assert.Equal((200, Convert.ToHexString(Pic("organ")), "image/png"), (overlay.Status, Convert.ToHexString(overlay.Body), overlay.Headers.Single(h => h.Name == "Content-Type").Value));
        var outline = await server.SendAsync("GET", "web.test", "/hunters/_organs/26/female.png");
        Assert.Equal((200, Convert.ToHexString(Pic("outline"))), (outline.Status, Convert.ToHexString(outline.Body)));
    }

    [Theory]
    [InlineData("/hunters/_organs/25/5.png")]  // another species' overlay of that name
    [InlineData("/hunters/_organs/24/0.png")]  // an unrelated archived 0.png
    [InlineData("/hunters/_organs/24/male.png")]  // no such outline
    [InlineData("/hunters/_organs/24/5.jpg")]
    [InlineData("/hunters/_organs/24/5.png.x")]
    public async Task TestAPictureTheArchiveAndTheMirrorLackIsA404(string path)
    {
        var reply = await server.SendAsync("GET", "web.test", path);
        Assert.Equal((404, 0), (reply.Status, reply.Body.Length));
    }
}
