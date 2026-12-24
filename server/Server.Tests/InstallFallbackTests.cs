using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;

namespace Resurgence.Server.Tests;

/// <summary>What the mirror lacks is answered from the install's archives (invented ones here), and a locale script from there gets the labels it lacks.</summary>
public class InstallFallbackTests : IAsyncLifetime
{
    static readonly byte[] Script = "hunterSetLocale({\n\"filter\": \"Filtern\",\n\"done\": \"Fertig\"\n});"u8.ToArray();

    readonly string tmp = Directory.CreateTempSubdirectory("installfallback").FullName;
    string Mirror => Path.Combine(tmp, "mirror");
    string Arc => Path.Combine(tmp, "game", "archives", "pc0.arc");
    Game game = null!;
    Loopback server = null!;

    static byte[] Pic(string text) => [0x89, 0x50, 0x4E, 0x47, .. Encoding.ASCII.GetBytes(text)];

    public async ValueTask InitializeAsync()
    {
        static uint Name(string name) => ArcList.NameHash(name);
        static uint Full(string path) => ArcList.HashLittle(Encoding.ASCII.GetBytes(path));
        (uint Hash, byte[] Data, uint Flags)[] records =
        [
            (Name("rifle.png"), Pic("item"), 0),
            (Name("boot.png"), [], 1), (Full(@"webgui\static\img\items\256\boot.png"), Pic("item in its folder"), 0),
            (Name("view.jpg"), Pic("loading"), 0),
            (Name("0.png"), [], 1), (Full(@"webgui\static\img\loadouts\0.png"), Pic("loadout"), 0),
            (Name("zz.png"), Pic("flag"), 0),
            (Name("nose_1.png"), Pic("dog skill"), 0),
            (Name("hare.png"), Pic("statistics"), 0),
            (Name("first.png"), Pic("achievement"), 0),
            (Name("0.jpg"), [], 1), (Full(@"webgui\static\map\v7\tiles\1\0\0.jpg"), Pic("tile"), 0),
            (Name("symbols.ttf"), "a font"u8.ToArray(), 0),
            (Name("de_de.js"), Script, 0),
            (Name("cs_cz.js"), "hunterSetLocale({\n\"filter\": \"Filtr\",``\n\"done\": \"Hotovo\", x\"\n\"ok\": \"OK\", \"go\": \"Go\",\n\"up\": \"Up\", \"in\": \"In\",;\n\"at\": \"At\"\n});"u8.ToArray(), 0),  // stray text after an entry's comma (no JavaScript), and lines of two entries
            (Name("a_animal.png"), Pic("a lodge's animal"), 0),
            (Name("a_skull.png"), Pic("a lodge's skull"), 0),
            (Name("a_weapon.png"), Pic("a lodge's weapon"), 0),
            (Name("a_slot.png"), Pic("a lodge's slot"), 0),
            (Name("a_style.png"), Pic("a lodge's style"), 0),
            (Name("a_layout.png"), Pic("a lodge's layout"), 0),
            (Name("a_lodge.png"), Pic("a lodge's lodge"), 0),
            (Name("male.png"), Pic("another species' organs"), 0),
            (Name("table.png"), "{}"u8.ToArray(), 0),  // a data file under a picture's name
        ];
        Directory.CreateDirectory(Path.GetDirectoryName(Arc)!);
        var arc = new MemoryStream();
        using (var tab = new BinaryWriter(File.Create(Path.ChangeExtension(Arc, ".tab"))))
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
        File.WriteAllBytes(Arc, arc.ToArray());
        var cfg = new JsonObject(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["install_dir"] = tmp };
        game = new Game(cfg, null, Mirror);
        server = await Loopback.StartAsync(game);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        Fixtures.DeleteDir(tmp);
    }

    Task<Reply> Get(string path, string host = "game_web.test") => server.SendAsync("GET", host, path);

    void Put(string host, string path, byte[] body)
    {
        var file = Path.Combine(Mirror, host, path.TrimStart('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, body);
    }

    public static TheoryData<string, string> Pictures => new()
    {
        { "/content/items/256/rifle.png", "item" },
        { "/content/items/256/boot.png", "item in its folder" },
        { "/content/loading/view.jpg", "loading" },
        { "/content/loadouts/0.png", "loadout" },
        { "/content/flags/24/zz.png", "flag" },
        { "/content/dogskills/nose_1.png", "dog skill" },
        { "/content/statistics/animals/hare/hare.png", "statistics" },
        { "/content/achievements/0/first.png", "achievement" },
        { "/content/map/v7/tiles/1/0/0.jpg", "tile" },
        { "/content/lodge/animals/a_animal.png", "a lodge's animal" },
        { "/content/lodge/skulls/a_skull.png", "a lodge's skull" },
        { "/content/lodge/weapons/a_weapon.png", "a lodge's weapon" },
        { "/content/lodge/slots/a_slot.png", "a lodge's slot" },
        { "/content/lodge/styles/a_style.png", "a lodge's style" },
        { "/content/lodge/layouts/a_layout.png", "a lodge's layout" },
        { "/content/lodge/lodges/a_lodge.png", "a lodge's lodge" },
    };

    [Theory, MemberData(nameof(Pictures))]
    public async Task APictureTheMirrorLacksComesFromTheInstallAndTheMirrorsCopyWins(string path, string archived)
    {
        var reply = await Get(path);
        Assert.Equal((200, "archive"), (reply.Status, reply.Source));
        Assert.Equal(Pic(archived), reply.Body);
        Assert.Equal("miss", (await Get(path, "static.test")).Source);  // an address of the game web host only
        byte[] own = path.EndsWith(".jpg", StringComparison.Ordinal) ? [0xFF, 0xD8, 0xFF, .. "mirror"u8] : Pic("mirror");  // a picture by its first bytes (#1498)
        Put("game_web.test", path, own);
        reply = await Get(path);
        Assert.Equal("mirror", reply.Source);
        Assert.Equal(own, reply.Body);
    }

    [Theory]
    [InlineData("/content/items/256/rifle.png")]
    [InlineData("/content/map/v7/tiles/1/0/0.jpg")]
    public async Task APageInThePicturesPlaceLeavesTheInstallsCopy(string path)
    {
        Put("game_web.test", path, "<!DOCTYPE html><html></html>"u8.ToArray());  // #1498
        Assert.Equal("archive", (await Get(path)).Source);
    }

    [Fact]
    public async Task AFontTheMirrorLacksComesFromTheInstall()
    {
        var reply = await Get("/static/font/Symbols.ttf");
        Assert.Equal(("archive", "a font"), (reply.Source, Encoding.ASCII.GetString(reply.Body)));
        Put("game_web.test", "/static/font/Symbols.ttf", "mirror"u8.ToArray());
        Assert.Equal("mirror", (await Get("/static/font/Symbols.ttf")).Source);
    }

    [Fact]
    public async Task ANameInNeitherPlaceIsAMissThatReadsNoArchive()
    {
        Assert.Equal("miss", (await Get("/content/items/256/table.png")).Source);  // not a picture
        Assert.Equal("archive", (await Get("/content/items/256/rifle.png")).Source);  // the index is read
        File.Delete(Arc);  // from here on, reading an entry would fail
        foreach (var path in new[]
        {
            "/content/items/256/none.png", "/content/loading/0.png", "/content/map/v7/tiles/1/1/0.jpg", "/content/map/v7/tiles/2/3/3.jpg",
            "/static/font/none.woff", "/static/app/9.9.9/locale/fr_fr.js",
            "/content/lodge/slots/none.png", "/content/animal_organs/1/male.png",  // organs are a species' own: never one of the name alone
        })
        {
            var reply = await Get(path);
            Assert.Equal((path, 404, "miss"), (path, reply.Status, reply.Source));
        }
    }

    [Fact]
    public async Task ALocaleScriptOfTheInstallThatIsNoJavaScriptIsRepaired()
    {
        var texts = PageTexts.ReadScript(Encoding.Latin1.GetString((await Get("/static/app/9.9.9/locale/cs_cz.js")).Body));

        Assert.Equal(["Filtr", "Hotovo", "OK", "Go", "Up", "In", "At"], new[] { "filter", "done", "ok", "go", "up", "in", "at" }.Select(k => texts.GetValueOrDefault(k)));
        Assert.All(Facts.Default.Ranks, r => Assert.NotEmpty(texts[$"rank-{r.Id}-title"]));
    }

    [Fact]
    public async Task ALocaleScriptFromTheInstallGetsTheLabelsItLacks()
    {
        var folder = Directory.CreateDirectory(Path.Combine(tmp, "page-texts")).FullName;
        File.WriteAllText(Path.Combine(folder, "en.json"), "{\"rank-1-title\": \"One\", \"rank-2-title\": \"Two from en.json\"}");
        File.WriteAllText(Path.Combine(folder, "de.mt.json"), "{\"rank-1-title\": \"J\u00e4ger eins\", \"rank-2-title\": \"\", \"rank-category-2-title\": \"Unsere Waffen\", \"rank-3-title\": \"\"}");
        game.PageTexts = PageTexts.Load(folder);

        var texts = PageTexts.ReadScript(Encoding.Latin1.GetString((await Get("/static/app/9.9.9/locale/de_de.js")).Body));

        Assert.Equal(("Filtern", "Fertig"), (texts["filter"], texts["done"]));
        Assert.Equal("J\u00e4ger eins", texts["rank-1-title"]);  // our text of the language
        Assert.Equal("Two from en.json", texts["rank-2-title"]);  // else (our text is empty) the English of the page texts
        Assert.Equal(Facts.Default.Ranks.Single(r => r.Id == 3).Title, texts["rank-3-title"]);  // else the server's own, never an empty one
        Assert.Equal("Unsere Waffen", texts["rank-category-2-title"]);
        Assert.All(Facts.Default.Ranks, r => Assert.NotEmpty(texts[$"rank-{r.Id}-title"]));
        foreach (var key in new[] { "rank-category-1-title", "rank-category-3-title", "auth_required_feed_message", "hun_web_gui_hide", "hr_players_lodges", "hr_loading" })
            Assert.NotEmpty(texts[key]);

        Put("game_web.test", "/static/app/9.9.9/locale/de_de.js", "hunterSetLocale({\n\"filter\": \"Spiegel\"\n});"u8.ToArray());
        var mirrored = PageTexts.ReadScript(Encoding.Latin1.GetString((await Get("/static/app/9.9.9/locale/de_de.js")).Body));
        Assert.Equal("Spiegel", mirrored["filter"]);
        Assert.False(mirrored.ContainsKey("rank-2-title"));  // the mirror's script is the current page's and has them all
    }
}
