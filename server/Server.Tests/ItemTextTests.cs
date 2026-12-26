using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Item names, variants and descriptions in the player's language (docs/server.md, "Item texts"): the store, an item's page, the inventory and the game's catalogue show them, the prices and ids are
/// untouched, and a server without the folder answers byte for byte as before. Made-up items and texts, and invented files: the real texts are game text and are not in the repository.</summary>
public class ItemTextTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    // 9001 is a rifle that fires 9002; 9003 has no text in any language; the pack 9 holds 9001 and 9002
    const string Catalogue = """
        {"species": [], "reserves": [], "locations": [],
         "items": [
           {"id": 9001, "name": "Test Rifle", "variationname": "Walnut", "description": "A rifle.\n\nCharacteristics:\n* Range: 100", "cat": 1, "subcat": {"id": 0}, "price": 100, "silver_price": 1700, "notbuyable": 0, "hidden": 0, "ownMultiple": true,
            "inventory": {}, "fit": {"3": [{"id": 9002}]}},
           {"id": 9002, "name": "Test Bullet", "variationname": "Soft Point", "description": "Ammunition.", "cat": 3, "subcat": {"id": 5}, "price": 10, "silver_price": 170, "notbuyable": 0, "hidden": 0, "ownMultiple": true, "inventory": {}, "fit": {}},
           {"id": 9003, "name": "Test Scope", "variationname": null, "description": "A scope.", "cat": 2, "subcat": {"id": 5}, "price": 20, "silver_price": 340, "notbuyable": 0, "hidden": 0, "ownMultiple": true, "inventory": {}, "fit": {}}],
         "categories": [{"id": "all", "title": "All Items", "subcategories": [{"id": "all", "title": "All Items"}], "default": "all"},
                        {"id": 1, "title": "Weapons", "subcategories": [{"id": 0, "title": "Rifles"}], "default": 0},
                        {"id": 3, "title": "Ammunition", "subcategories": [{"id": 5, "title": "Bullets"}], "default": 5}],
         "bundles": [{"id": 9, "name": "Test Pack", "description": "Two things.", "price": 110.0, "items": [9001, 9002]}]}
        """;

    // German: the original's name and description of the rifle, ours for its variant, the bullet and the pack (ours never beats the original's: the rifle's name is in both)
    static readonly ItemTexts German = new(new(
        new() { ["de"] = new() { ["i9001.name"] = "Testbüchse", ["i9001.desc"] = "Ein Gewehr.\n\nEigenschaften:\n* Reichweite: 100", ["b9.name"] = "Testpaket" } },
        new()
        {
            ["de"] = new() { ["i9001.name"] = "Unsere Büchse", ["i9001.variant"] = "Nussbaum", ["i9002.name"] = "Testgeschoss", ["i9002.variant"] = "Teilmantel", ["i9002.desc"] = "Munition.", ["b9.desc"] = "Zwei Dinge." },
            ["pt-BR"] = new() { ["i9003.name"] = "Luneta de Teste" },
        }));

    async Task<Loopback> Start(ItemTexts texts)
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { ItemTexts = texts };
        return await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    static string Cookie(State s) => $"{SignIn.SessionCookie}={s.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}";

    /// <summary>The problems of the German files, the texts still to translate left out.</summary>
    static List<string> Check(string dir) => [.. Everything(dir).Where(p => !p.EndsWith(": no translation", StringComparison.Ordinal))];

    /// <summary>The problems of the German files, the texts still to translate included.</summary>
    static List<string> Everything(string dir) => [.. ItemTextsTool.Check(dir).Where(p => p.StartsWith("de ", StringComparison.Ordinal))];

    static JsonNode Item(JsonObject store, int id) => store["items"]!.AsArray().Single(i => (long)i!["id"]! == id)!;

    [Fact]
    public async Task TestTheStoreShowsEachTextInTheOriginalsThenOursThenEnglishAndKeepsThePrices()
    {
        await using var server = await Start(German);
        var reply = await server.SendAsync("GET", "web.test", "/catalog/store?lang=de", [("Cookie", Cookie(state))]);
        Assert.Equal(200, reply.Status);
        var store = (JsonObject)JsonNode.Parse(reply.Body)!;
        var rifle = Item(store, 9001);
        Assert.Equal(("Testbüchse", "Nussbaum", "Ein Gewehr.\n\nEigenschaften:\n* Reichweite: 100"), ((string)rifle["name"]!, (string)rifle["variant"]!, (string)rifle["description"]!));  // the original's, ours, the original's
        var bullet = Item(store, 9002);
        Assert.Equal(("Testgeschoss", "Teilmantel", "Munition."), ((string)bullet["name"]!, (string)bullet["variant"]!, (string)bullet["description"]!));  // all ours
        var scope = Item(store, 9003);
        Assert.Equal(("Test Scope", "", "A scope."), ((string)scope["name"]!, (string)scope["variant"]!, (string)scope["description"]!));  // no text: English
        Assert.Equal((100L, 1700L, true), ((long)rifle["ems"]!, (long)rifle["gms"]!, (bool)rifle["buyable"]!));
        var pack = store["bundles"]!.AsArray().Single()!;
        Assert.Equal(("Testpaket", "Zwei Dinge."), ((string)pack["name"]!, (string)pack["description"]!));
        Assert.Equal(["Testbüchse", "Testgeschoss"], pack["items"]!.AsArray().Select(i => (string)i!["name"]!));
        Assert.Equal("All Items", (string)store["categories"]![0]!["name"]!);  // not an item text
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fr")]  // a language without texts
    [InlineData("en_US")]
    [InlineData("klingon")]
    [InlineData("pt")]  // names no one of the two Portuguese
    public void TestAnotherLanguageOrNoneIsEnglishAndTheLanguageIsTheLaunchersOrTheGamesCode(string? lang)
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { ItemTexts = German };
        Assert.Equal(Item(state.StoreCatalogue(), 9001)["name"]!.ToJsonString(), Item(state.StoreCatalogue(lang), 9001)["name"]!.ToJsonString());
        Assert.Equal("Testbüchse", (string)Item(state.StoreCatalogue("de_DE"), 9001)["name"]!);
        Assert.Equal("Testbüchse", (string)Item(state.StoreCatalogue("DE-at"), 9001)["name"]!);
        Assert.Equal("Luneta de Teste", (string)Item(state.StoreCatalogue("pt_br"), 9003)["name"]!);
    }

    [Fact]
    public async Task TestAnItemsPageNamesWhatFitsItInTheLanguage()
    {
        await using var server = await Start(German);
        var reply = await server.SendAsync("GET", "web.test", "/catalog/item/9001?lang=de", [("Cookie", Cookie(state))]);
        var fit = JsonNode.Parse(reply.Body)!["fits"]![0]!;
        Assert.Equal("Ammunition", (string)fit["title"]!);  // the category is not an item text
        Assert.Equal(("Testgeschoss", "Teilmantel"), ((string)fit["items"]![0]!["name"]!, (string)fit["items"]![0]!["variant"]!));
        var english = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/catalog/item/9001", [("Cookie", Cookie(state))])).Body)!;
        Assert.Equal("Test Bullet", (string)english["fits"]![0]!["items"]![0]!["name"]!);
    }

    [Fact]
    public async Task TestTheInventoryShowsTheOwnedItemsInTheLanguageAndAnItemTheCatalogueLacksStaysBlank()
    {
        await using var server = await Start(German);
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.AddItem(con, 901, 9001, 0, null, []);
            PlayerRows.AddItem(con, 902, 9003, 0, null, []);
            PlayerRows.AddItem(con, 903, 9999, 0, null, []);
            con.Commit();
        }
        var reply = await server.SendAsync("GET", "web.test", "/account/inventory?lang=de", [("Cookie", Cookie(state))]);
        Assert.Equal(200, reply.Status);
        var rows = JsonNode.Parse(reply.Body)!["items"]!.AsArray().Where(i => (long)i!["guid"]! >= 901).ToDictionary(i => (long)i!["guid"]!, i => ((string)i!["name"]!, (string)i["variant"]!));
        Assert.Equal(("Testbüchse", "Nussbaum"), rows[901]);
        Assert.Equal(("Test Scope", ""), rows[902]);
        Assert.Equal(("", ""), rows[903]);
    }

    [Fact]
    public void TestTheGamesCatalogueCarriesTheItemsAndBundlesInTheLanguageAndNothingElseChanges()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { ItemTexts = German };
        var recorded = Encoding.UTF8.GetBytes(Catalogue);
        var german = JsonNode.Parse(state.Localized(recorded, "de_DE"))!;
        var items = german["items"]!.AsArray();
        Assert.Equal(("Testbüchse", "Nussbaum", "Ein Gewehr.\n\nEigenschaften:\n* Reichweite: 100"), ((string)items[0]!["name"]!, (string)items[0]!["variationname"]!, (string)items[0]!["description"]!));
        Assert.Equal(("Test Scope", (string?)null, "A scope."), ((string)items[2]!["name"]!, (string?)items[2]!["variationname"], (string)items[2]!["description"]!));
        Assert.Equal(("Testpaket", "Zwei Dinge."), ((string)german["bundles"]![0]!["name"]!, (string)german["bundles"]![0]!["description"]!));
        var untouched = JsonNode.Parse(recorded)!;
        foreach (var node in new[] { untouched, german })  // everything but the texts is the recording's
            foreach (var item in node["items"]!.AsArray().OfType<JsonObject>())
                foreach (var text in new[] { "name", "variationname", "description" })
                    item.Remove(text);
        Assert.Equal(untouched["items"]!.ToJsonString(), german["items"]!.ToJsonString());
        Assert.Same(recorded, state.Localized(recorded, "fr"));  // a language without texts: the reply itself
        Assert.Same(state.Localized(recorded, "de"), state.Localized(recorded, "de_DE"));  // kept for the next request
        var inGame = JsonNode.Parse(state.ClientApplicationReply("de"))!["items"]!.AsArray();
        Assert.Equal(("Testbüchse", 100L), ((string)inGame[0]!["name"]!, (long)inGame[0]!["price"]!));
    }

    int connects;

    JsonObject Connect(ItemTexts texts, string? gameLanguage)
    {
        var connect = CONNECT;
        connect["items_locale"] = JsonNode.Parse("""[{"define": "TEST_RIFLE", "item_id": 9001, "name": "Test Rifle", "variationName": "Walnut"}]""");
        state = new State(Path.Combine(tmp, $"connect{++connects}.db"), Py.DumpBytes(connect), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { ItemTexts = texts };
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.AddItem(con, 901, 9001, 0, null, []);
            con.Commit();
        }
        if (gameLanguage is not null)
            state.NoteLanguage(ME, gameLanguage);
        return (JsonObject)Reply(state.ConnectReply(ME));
    }

    // #2286: the map's icons read the places' names and descriptions from the connect reply; each account gets its own language's, and English the sample's
    [Fact]
    public void TestTheConnectReplyNamesThePlacesInEachAccountsLanguage()
    {
        var connect = CONNECT;
        connect["locations_descr"] = JsonNode.Parse("""[{"id": 101, "name": "Old Mill", "description": "A lodge."}, {"id": 2, "name": "Campsite", "description": null}]""");
        var texts = new ItemTexts(new(new() { ["de"] = new() { ["l101.name"] = "Alte Mühle", ["l101.desc"] = "Eine Hütte.", ["l2.desc"] = "nie" }, ["fr"] = new() { ["l101.desc"] = "Un gîte." } }, []));
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { ItemTexts = texts };
        const long Other = 5, English = 6;
        state.Store.CreateAccount(Other, "other", new JsonObject());
        state.Store.CreateAccount(English, "english", new JsonObject());
        state.NoteLanguage(ME, "de_DE");
        state.NoteLanguage(Other, "fr_FR");
        state.NoteLanguage(English, "en_US");
        string Places(long account) => Reply(state.ConnectReply(account))["locations_descr"]!.AsArray().ToJsonString();
        string Said(string name, string description) => new JsonArray(
            new JsonObject { ["id"] = 101, ["name"] = name, ["description"] = description },
            new JsonObject { ["id"] = 2, ["name"] = "Campsite", ["description"] = null }).ToJsonString();

        foreach (var (account, name, description) in new[] { (ME, "Alte Mühle", "Eine Hütte."), (Other, "Old Mill", "Un gîte."), (English, "Old Mill", "A lodge."), (ME, "Alte Mühle", "Eine Hütte.") })
            Assert.Equal(Said(name, description), Places(account));
    }

    [Fact]
    public void TestTheConnectReplyNamesTheItemsInTheLanguageTheGameStartedIn()
    {
        var reply = Connect(German, "de_DE");
        var names = reply["items_locale"]!.AsArray().ToDictionary(n => (long)n!["item_id"]!, n => ((string)n!["name"]!, (string?)n["variationName"]));
        Assert.Equal(("Testbüchse", "Nussbaum"), names[9001]);  // the sample's entry
        Assert.Equal(("Testgeschoss", "Teilmantel"), names[9002]);  // the one the server added for an item the sample lacks
        Assert.Equal(("Test Scope", (string?)null), names[9003]);  // no text: English
        var info = reply["inventory"]!["infos"]!.AsArray().Single(i => (long)i!["item_id"]! == 9001)!;
        Assert.Equal(("Testbüchse", "Nussbaum", "Ein Gewehr.\n\nEigenschaften:\n* Reichweite: 100"), ((string)info["name"]!, (string)info["variationName"]!, (string)info["description"]!));
        Assert.Equal("Test Rifle", (string)Connect(German, "fr_FR")["items_locale"]![0]!["name"]!);  // another language, English
        Assert.Equal("Test Rifle", (string)Connect(German, "en_US")["items_locale"]![0]!["name"]!);
    }

    [Fact]
    public async Task TestTheGamesCatalogueHasTheItemTextsOnEveryRoute()
    {
        // the catalogue file on the api host (the old build's Application/application) and the player state's own reply (the current build's client_application)
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { ItemTexts = German, CatalogueFile = Encoding.UTF8.GetBytes(Catalogue) };
        async Task<JsonNode> Ask(Loopback on, string method, string host, string path, string lang)
        {
            var reply = method == "GET"
                ? await on.SendAsync("GET", host, $"{path}?lang={lang}")
                : await on.SendAsync("POST", host, path, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes("oauth_consumer_key=k&lang=" + lang));
            Assert.Equal(200, reply.Status);
            return JsonNode.Parse(reply.Body)!;
        }
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        foreach (var method in new[] { "POST" })
            foreach (var path in new[] { Replay.APPLICATION })
            {
                var german = await Ask(server, method, "api.test", path, "de_DE");
                var english = await Ask(server, method, "api.test", path, "en_US");
                Assert.True(("Testbüchse", "Nussbaum", "Testpaket") == ((string)german["items"]![0]!["name"]!, (string)german["items"]![0]!["variationname"]!, (string)german["bundles"]![0]!["name"]!), $"{method} {path}: {german}");
                Assert.Equal(("Test Rifle", "Test Pack", 9001L, 100L), ((string)english["items"]![0]!["name"]!, (string)english["bundles"]![0]!["name"]!, (long)german["items"]![0]!["id"]!, (long)german["items"]![0]!["price"]!));
            }
        Assert.Equal("Testbüchse", (string)(await Ask(server, "POST", "game_web.test", "/v1/application/client_application", "de_DE"))["items"]![0]!["name"]!);  // the current build: the player state's own reply
    }

    // #1926, #2286: the species', reserves' and places' names and the places' descriptions of the catalogue, in the language; ids, every other field and the English reply stay
    [Fact]
    public void TestTheCatalogueNamesItsSpeciesReservesAndPlacesInTheLanguage()
    {
        const string Named = """
            {"species": [{"id": 1, "name": "Test Deer (Typical)", "define": "TEST_DEER"}, {"id": 2, "name": "Test Fox", "define": "TEST_FOX"}],
             "reserves": [{"id": 1, "name": "Test Valley"}], "locations": [{"id": 101, "name": "Old Mill", "reserve": 1, "description": "A lodge.<br/><b>Common Prey</b>"}], "items": []}
            """;
        var texts = new ItemTexts(new(MissionTexts.Languages.ToDictionary(l => l, l => new Dictionary<string, string>
        { ["s1.name"] = $"{l} Hirsch (Typical)", ["r1.name"] = $"{l} Tal", ["l101.name"] = $"{l} Mühle", ["l101.desc"] = $"{l} Hütte.<br/><b>Beute</b>" }), []));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { ItemTexts = texts };
        var recorded = Encoding.UTF8.GetBytes(Named);

        foreach (var lang in MissionTexts.Languages)
        {
            var said = JsonNode.Parse(state.Localized(recorded, GameTokens.GameLanguageOf(lang)))!;

            var expected = JsonNode.Parse(Named)!;
            expected["species"]![0]!["name"] = $"{lang} Hirsch (Typical)";  // the fox has no text: English
            expected["reserves"]![0]!["name"] = $"{lang} Tal";
            expected["locations"]![0]!["name"] = $"{lang} Mühle";
            expected["locations"]![0]!["description"] = $"{lang} Hütte.<br/><b>Beute</b>";
            Assert.True(JsonNode.DeepEquals(expected, said), said.ToJsonString());
        }
        Assert.Same(recorded, state.Localized(recorded, "en_US"));
        Assert.Same(recorded, state.Localized(recorded, "zz_ZZ"));  // not a language of the game
    }

    [Fact]
    public async Task TestTheGamesCatalogueNamesTheSpeciesInTheLanguageOnEveryRouteAndTheEnglishOnesStay()
    {
        var texts = new ItemTexts(new(new() { ["de"] = new() { ["s1.name"] = "Testhirsch" } }, []));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { ItemTexts = texts, CatalogueFile = Py.DumpBytes(APP) };
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        async Task<byte[]> Ask(string host, string path, string lang) =>
            (await server.SendAsync("POST", host, path, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes("oauth_consumer_key=k&lang=" + lang))).Body;
        foreach (var (host, path) in new[] { ("api.test", Replay.APPLICATION), ("game_web.test", "/v1/application/client_application") })
        {
            state.ItemTexts = ItemTexts.None;
            var before = await Ask(host, path, "en_US");  // the reply of a server without texts
            state.ItemTexts = texts;
            var german = JsonNode.Parse(await Ask(host, path, "de_DE"))!;
            Assert.Equal("Testhirsch", (string)german["species"]!.AsArray().Single(s => (long)s!["id"]! == 1)!["name"]!);
            Assert.Equal(before, await Ask(host, path, "en_US"));  // byte for byte: the texts, and the German reply, change nothing the English one (or a rule) reads
        }
    }

    [Fact]
    public void TestTheConnectReplyCarriesATranslatedNameAsUtf8BytesNotAsEscapes()
    {
        // the game reads a \\uXXXX escape in this reply as nothing (#1395): the letters must be the bytes of UTF-8
        var texts = new ItemTexts(new(new() { ["de"] = new() { ["i9001.name"] = "Testbüchse" }, ["ru"] = new() { ["i9001.name"] = "Тестовая винтовка" } }, []));
        var connect = CONNECT;
        connect["items_locale"] = JsonNode.Parse("""[{"define": "TEST_RIFLE", "item_id": 9001, "name": "Test Rifle", "variationName": null}]""");
        state = new State(Path.Combine(tmp, "bytes.db"), Py.DumpBytes(connect), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { ItemTexts = texts };
        foreach (var (game, name) in new[] { ("de_DE", "Testbüchse"), ("ru_RU", "Тестовая винтовка") })
        {
            state.NoteLanguage(ME, game);
            var bytes = state.ConnectReply(ME);
            var text = Encoding.UTF8.GetString(bytes);
            Assert.Contains($"\"name\": \"{name}\"", text);
            Assert.DoesNotContain("\\u", text);
            Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name)) >= 0);
        }
    }

    [Fact]
    public async Task TestWithoutTheFolderEveryAnswerIsTheOneItWasBefore()
    {
        await using var server = await Start(ItemTexts.None);
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.AddItem(con, 901, 9001, 0, null, []);
            con.Commit();
        }
        var recorded = Encoding.UTF8.GetBytes(Catalogue);
        var plain = Connect(ItemTexts.None, null);
        foreach (var game in new[] { "de_DE", "fr_FR", "pt_BR", "en_US" })
        {
            state.NoteLanguage(ME, game);
            var asked = (JsonObject)Reply(state.ConnectReply(ME));
            Assert.Equal((plain["items_locale"]!.ToJsonString(), plain["inventory"]!["infos"]!.ToJsonString()), (asked["items_locale"]!.ToJsonString(), asked["inventory"]!["infos"]!.ToJsonString()));
        }
        foreach (var lang in new string?[] { null, "de", "de_DE", "pt-BR", "fr", "en_US", "klingon" })
        {
            Assert.Equal(state.StoreCatalogue().ToJsonString(), state.StoreCatalogue(lang).ToJsonString());
            Assert.Equal(state.StoreItemPage(9001)!.ToJsonString(), state.StoreItemPage(9001, lang)!.ToJsonString());
            Assert.Equal(state.WebInventory(ME).ToJsonString(), state.WebInventory(ME, lang).ToJsonString());
            Assert.Equal(state.ClientApplicationReply(), state.ClientApplicationReply(lang));
            Assert.Same(recorded, state.Localized(recorded, lang));
            var asked = lang is null ? "" : $"?lang={lang}";
            Assert.Equal((await server.SendAsync("GET", "web.test", "/catalog/store", [("Cookie", Cookie(state))])).Body, (await server.SendAsync("GET", "web.test", "/catalog/store" + asked, [("Cookie", Cookie(state))])).Body);
        }
    }

    [Fact]
    public void TestAMissingFolderOrABrokenFileMeansEnglishAndTheLogNamesTheItemTexts()
    {
        var log = new StringWriter();
        Assert.False(ItemTexts.Load(Path.Combine(tmp, "nowhere"), log).Apply(JsonNode.Parse("""{"items": [{"id": 1, "name": "English"}]}""")!.AsObject(), "de"));
        var dir = Path.Combine(tmp, "texts");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "de.original.json"), """{"i1.name": "Titel"}""");
        File.WriteAllText(Path.Combine(dir, "fr.original.json"), "{ not json");
        var loaded = ItemTexts.Load(dir, log);
        var catalogue = JsonNode.Parse("""{"items": [{"id": 1, "name": "English"}]}""")!.AsObject();
        Assert.True(loaded.Apply(catalogue, "de"));
        Assert.Equal("Titel", (string)catalogue["items"]![0]!["name"]!);
        Assert.False(loaded.Apply(catalogue, "fr"));
        var lines = log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
        Assert.All(lines, l => Assert.StartsWith("item texts: ", l));
        Assert.Contains(lines, l => l.Contains("no folder") && l.EndsWith("the items stay English"));
        Assert.Contains(lines, l => l.Contains("fr.original.json is not read"));
    }

    // the operator's corrections of English texts (`en.fix.json`)
    static Dictionary<string, string> Fixes => new()
    {
        ["i9001.name"] = "Mended Rifle", ["i9001.variant"] = "Oak", ["i9001.desc"] = "A mended rifle.", ["i9002.name"] = "Mended Bullet", ["i9003.name"] = "Mended Scope",
        ["b9.name"] = "Mended Pack", ["b9.desc"] = "Both things.", ["l101.name"] = "Mended Mill", ["l101.desc"] = "A mended lodge.", ["s1.name"] = "Mended Deer",
    };

    static readonly ItemTexts Fixed = new(new(new() { ["de"] = new() { ["i9001.name"] = "Testbüchse" } }, []), Fixes);

    // the catalogue with a lodge, a species and a mission that names both a species and the rifle
    static string Mapped
    {
        get
        {
            var catalogue = JsonNode.Parse(Catalogue)!.AsObject();
            catalogue["species"] = JsonNode.Parse("""[{"id": 1, "name": "Test Deer"}]""");
            catalogue["reserves"] = JsonNode.Parse("""[{"id": 2, "name": "Test Valley"}]""");
            catalogue["locations"] = JsonNode.Parse("""[{"id": 101, "name": "Old Mill", "description": "A lodge.", "type": "LODGE", "reserve": 2, "pos": {"x": 0, "y": 0, "z": 0}}]""");
            catalogue["missions"] = JsonNode.Parse("""[{"id": 1, "title": "First", "objectives": [{"id": 1, "title": "Harvest a Test Deer with the Test Rifle"}]}]""");
            return catalogue.ToJsonString();
        }
    }

    State Corrected(ItemTexts texts)
    {
        var connect = CONNECT;
        connect["items_locale"] = JsonNode.Parse("""[{"define": "TEST_RIFLE", "item_id": 9001, "name": "Test Rifle", "variationName": "Walnut"}]""");
        connect["locations_descr"] = JsonNode.Parse("""[{"id": 101, "name": "Old Mill", "description": "A lodge."}]""");
        return new State(Path.Combine(tmp, $"fixed{++connects}.db"), Py.DumpBytes(connect), BASE, ICON, (JsonObject)JsonNode.Parse(Mapped)!, LOCALE, TEXTURES, offline: false) { ItemTexts = texts };
    }

    [Theory]
    [InlineData(null, "Mended Rifle")]
    [InlineData("en_US", "Mended Rifle")]
    [InlineData("fr", "Mended Rifle")]  // a language without texts
    [InlineData("de_DE", "Testbüchse")]  // its own text stays
    public void TestEveryPageShowsTheCorrectedEnglishWhereTheLanguageHasNoTextOfItsOwn(string? lang, string rifle)
    {
        state = Corrected(Fixed);
        var store = state.StoreCatalogue(lang);
        Assert.Equal((rifle, "Oak", "A mended rifle."), ((string)Item(store, 9001)["name"]!, (string)Item(store, 9001)["variant"]!, (string)Item(store, 9001)["description"]!));
        var pack = store["bundles"]!.AsArray().Single()!;
        Assert.Equal(("Mended Pack", "Both things.", rifle), ((string)pack["name"]!, (string)pack["description"]!, (string)pack["items"]![0]!["name"]!));
        Assert.Equal("Mended Bullet", (string)state.StoreItemPage(9001, lang)!["fits"]![0]!["items"]![0]!["name"]!);

        foreach (var bytes in new[] { state.Localized(Encoding.UTF8.GetBytes(Mapped), lang), state.ClientApplicationReply(lang) })
        {
            var catalogue = JsonNode.Parse(bytes)!;
            Assert.Equal(rifle, (string)catalogue["items"]!.AsArray().Single(i => (long)i!["id"]! == 9001)!["name"]!);
        }
        var recorded = JsonNode.Parse(state.Localized(Encoding.UTF8.GetBytes(Mapped), lang))!;
        Assert.Equal(("Mended Mill", "Mended Deer", "Mended Pack"), ((string)recorded["locations"]![0]!["name"]!, (string)recorded["species"]![0]!["name"]!, (string)recorded["bundles"]![0]!["name"]!));

        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.AddItem(con, 901, 9001, 0, null, []);
            con.Commit();
        }
        Assert.Equal(rifle, (string)state.WebInventory(ME, lang)["items"]!.AsArray().Single(i => (long)i!["guid"]! == 901)!["name"]!);
        if (lang is not null)
            state.NoteLanguage(ME, lang);
        var connected = (JsonObject)Reply(state.ConnectReply(ME));
        foreach (var list in new[] { connected["items_locale"]!.AsArray(), connected["inventory"]!["infos"]!.AsArray() })
            Assert.Equal((rifle, "Oak"), list.Where(i => (long)i!["item_id"]! == 9001).Select(i => ((string)i!["name"]!, (string)i["variationName"]!)).Single());
        Assert.Equal(("Mended Mill", "A mended lodge."), ((string)connected["locations_descr"]![0]!["name"]!, (string)connected["locations_descr"]![0]!["description"]!));

        var lodge = state.LaunchCatalogue()["reserves"]![0]!["starts"]![0]!;  // the website and the launcher: no language of the page's
        Assert.Equal(("Mended Mill", "A mended lodge."), ((string)lodge["name"]!, (string)lodge["description"]!));
        Assert.Equal("Mended Rifle", state.WeaponName(JsonValue.Create(9001)));
    }

    [Fact]
    public void TestAPurchaseReachesTheRunningGameWithTheCorrectedEnglish()
    {
        state = Corrected(Fixed);
        Assert.NotNull(state.WebBuy(ME, 9002, false, 1));
        var update = Reply(state.HeartbeatReply(ME, Events()))["updates"]!.AsArray().Single(u => (int?)u!["update"] == 10)!;
        Assert.Equal("Mended Bullet", (string)update["items"]!["infos"]![0]!["name"]!);
    }

    [Fact]
    public void TestACorrectionNeverReachesARuleAMissionAPurchaseOrAPrice()
    {
        var (plain, corrected) = (Corrected(ItemTexts.None), Corrected(Fixed));
        Assert.Equal(plain.MissionCoverage(rules: true), corrected.MissionCoverage(rules: true));  // the reading of the objective that names the rifle, and the coverage
        Assert.Equal(StartPasses.Stamp(plain, null, "s"), StartPasses.Stamp(corrected, null, "s"));
        foreach (var of in new[] { plain, corrected })
        {
            Assert.NotNull(of.WebBuy(ME, 9001, false, 1));
            using var con = of.Store.Open(ME);
            // what is stored keeps the catalogue's texts: the update queued for the running game, and the sale's wallet row
            Assert.Contains("\"name\": \"Test Rifle\"", (string)con.Scalar("SELECT body FROM pending WHERE account_id = $a AND json_extract(body, '$.update') = 10")!);
            Assert.Equal("", of.WebSell(ME, (long)con.Scalar("SELECT guid FROM items WHERE account_id = $a AND item_id = 9001")!).Why);
            Assert.Equal("Sold: Test Rifle", (string)con.Scalar("SELECT summary FROM wallet_log WHERE account_id = $a ORDER BY rowid DESC LIMIT 1")!);
        }
        Assert.Equal(Py.Dumps(plain.WebBuy(ME, 9002, false, 1)), Py.Dumps(corrected.WebBuy(ME, 9002, false, 1)));  // the same price taken
    }

    [Fact]
    public void TestAHuntsLodgeAndAHarvestCardFollowTextsLoadedAgain()
    {
        state = Corrected(ItemTexts.None);
        state.NoteLaunch(ME, "start=101&reserve=2"u8.ToArray());
        string Lodge() => (string)state.PublicHunts(ME, 1)["rows"]![0]!["lodge"]!;
        Assert.Equal("Old Mill", Lodge());
        state.ItemTexts = Fixed;
        Assert.Equal("Mended Mill", Lodge());
        state.ItemTexts = ItemTexts.None;
        Assert.Equal("Old Mill", Lodge());
        Assert.Equal("", ItemTexts.None.CorrectionsStamp);
        Assert.NotEqual("", Fixed.CorrectionsStamp);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ not json")]
    [InlineData("""{"i9001.name": "", "i9001.desc": ""}""")]
    [InlineData("""{"i1234.name": "Nobody"}""")]
    public void TestAMissingBrokenEmptyOrUnknownCorrectionLeavesTodaysTexts(string? file)
    {
        var dir = Path.Combine(tmp, "fix");
        Directory.CreateDirectory(dir);
        if (file is not null)
            File.WriteAllText(Path.Combine(dir, "en.fix.json"), file);
        var log = new StringWriter();
        state = Corrected(ItemTexts.Load(dir, log));
        var recorded = Encoding.UTF8.GetBytes(Mapped);
        Assert.Same(recorded, state.Localized(recorded, null));
        Assert.Equal(Corrected(ItemTexts.None).StoreCatalogue().ToJsonString(), state.StoreCatalogue().ToJsonString());
        Assert.Equal(file == "{ not json" ? 1 : 0, log.ToString().Split('\n').Count(l => l.Contains("en.fix.json is not read")));
    }

    [Fact]
    public void TestTheCorrectionsLoadFromTheFolderAndTheCheckReportsWhatNoEnglishTextHas()
    {
        var dir = Path.Combine(tmp, "fix");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "en.json"), """{"i9001.name": "Test Rifle", "i9001.desc": "A rifle."}""");
        File.WriteAllText(Path.Combine(dir, "en.fix.json"), """{"i9001.name": "Mended Rifle", "i9001.desc": " ", "i7.name": "Nobody"}""");
        Assert.Equal(["en.fix i9001.desc: empty", "en.fix i7.name: no such text"], ItemTextsTool.Check(dir).Where(p => p.StartsWith("en.fix", StringComparison.Ordinal)));
        state = Corrected(ItemTexts.Load(dir));
        Assert.Equal("Mended Rifle", (string)Item(state.StoreCatalogue(), 9001)["name"]!);
    }

    // the tool: an English catalogue, the original's German reply (it translates the rifle and the pack, leaves the bullet) and an English reply that says the scope's description differently
    const string English = """
        {"items": [{"id": 1, "cat": 1, "name": "Test Rifle", "variationname": "Walnut", "description": "A Test Deer rifle.\n\nCharacteristics:\n* Range: 100"},
                   {"id": 2, "cat": 3, "name": "Test Bullet", "variationname": null, "description": "<b>Ammunition</b>."},
                   {"id": 3, "cat": 2, "name": "Test Scope", "variationname": "", "description": "A scope for 3 shots."}],
         "bundles": [{"id": 9, "name": "Test Pack", "description": "Two things."}],
         "species": [{"id": 1, "name": "Test Deer"}, {"id": 2, "name": "Test Buck (Typical)"}, {"id": 3, "name": "Test Owl"}],
         "reserves": [{"id": 1, "name": "Test Valley"}], "locations": [{"id": 101, "name": "Old Mill"}]}
        """;

    const string FromGerman = """
        {"items": [{"id": 1, "name": "Testbüchse", "variationname": "Walnuss", "description": "Ein Testhirsch-Gewehr.\n\nEigenschaften:\n* Reichweite: 100"},
                   {"id": 2, "name": "Test Bullet", "variationname": null, "description": "<b>Munition</b>."},
                   {"id": 3, "name": "Test Scope", "variationname": "", "description": "Ein Zielfernrohr für 3 Schüsse."}],
         "bundles": [{"id": 9, "name": "Testpaket", "description": "Zwei Dinge."}],
         "species": [{"id": 1, "name": "Testhirsch"}, {"id": 2, "name": "Testbock (Typical)"}, {"id": 3, "name": "Test Owl"}],
         "reserves": [{"id": 1, "name": "Testtal"}], "locations": [{"id": 101, "name": "Old Mill"}]}
        """;

    string BuiltItems(string englishAgain)
    {
        var (dir, apps) = (Path.Combine(tmp, "item-texts"), Path.Combine(tmp, "apps"));
        Directory.CreateDirectory(apps);
        File.WriteAllText(Path.Combine(tmp, "en.json"), English);
        File.WriteAllText(Path.Combine(apps, "app-de_DE.json"), FromGerman);
        File.WriteAllText(Path.Combine(apps, "app-en_US.json"), englishAgain);
        var output = new StringWriter();
        Assert.Equal(0, ItemTextsTool.Run([dir, "build", Path.Combine(tmp, "en.json"), apps], output, output));
        return dir;
    }

    [Fact]
    public void TestTheToolBuildsTheFilesFromTheRepliesAndTheTodoIsWhatNeitherFileHas()
    {
        var dir = BuiltItems(English);
        Assert.Equal(["i1.name", "i1.variant", "i1.desc", "i2.name", "i2.desc", "i3.name", "i3.desc", "b9.name", "b9.desc", "s1.name", "s2.name", "s3.name", "r1.name", "l101.name"], MissionTexts.ReadFile(Path.Combine(dir, "en.json")).Keys);  // an empty or missing text is left out
        var german = MissionTexts.ReadFile(Path.Combine(dir, "de.original.json"));
        Assert.Equal(["i1.name", "i1.variant", "i1.desc", "i2.desc", "i3.desc", "b9.name", "b9.desc", "s1.name", "s2.name", "r1.name"], german.Keys);  // what differs from English: not the bullet's name or the scope's, the owl's or the mill's
        Assert.Equal("Testbock (Typical)", german["s2.name"]);  // the suffix as the original's reply has it
        Assert.Empty(MissionTexts.ReadFile(Path.Combine(dir, "de.mt.json")));
        Assert.Equal(["i2.name", "i3.name"], MissionTexts.ReadFile(Path.Combine(dir, "todo", "de.json")).Keys);
        Assert.Equal(9, MissionTexts.ReadFile(Path.Combine(dir, "todo", "fr.json")).Count);  // a language with no reply: everything
        Assert.Equal(new Dictionary<string, string> { ["Test Deer"] = "Testhirsch", ["Test Rifle"] = "Testbüchse", ["Test Bullet"] = "Test Bullet" }, MissionTexts.ReadFile(Path.Combine(dir, "names", "de.json")));  // the names the texts mention; an item's own name only for a weapon or ammunition (or where the reply translates it): the scope stays out
        Assert.False(File.Exists(Path.Combine(dir, "en_US.original.json")));
        Assert.Equal(["de i2.name: no translation", "de i3.name: no translation"], Everything(dir));  // what neither file has
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), """{"i3.name": "Zielfernrohr"}""");
        Assert.Equal(["de i2.name: no translation"], Everything(dir));
        var output = new StringWriter();
        Assert.Equal(0, ItemTextsTool.Run([dir, "todo"], output, output));
        Assert.Equal(["i2.name", "i3.name"], MissionTexts.ReadFile(Path.Combine(dir, "todo", "de.json")).Keys);  // the whole set to translate: it does not shrink as the file fills
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), """{"i2.name": "Test Bullet", "i3.name": "Zielfernrohr"}""");
        Assert.Empty(Everything(dir));
        Assert.Equal(1, ItemTextsTool.Run([dir], output, output));  // no command
    }

    [Fact]
    public void TestCheckRefusesASpeciesReserveOrPlaceNameOfOurs()
    {
        var dir = BuiltItems(English);
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), """{"s3.name": "Testeule", "r1.name": "Testtal", "l101.name": "Alte Mühle"}""");
        Assert.Equal(["de s3.name", "de r1.name", "de l101.name"], Check(dir).Select(p => p.Split(':')[0]));
    }

    [Fact]
    public void TestTheInstallsItemsTheCatalogueLacksGetTheSameKeysAfterTheCatalogues()
    {
        var definitions = (JsonArray)JsonNode.Parse("""
            [{"id": 1, "name": "Test Rifle", "description": "in the catalogue already"},
             {"id": 40, "define": "OLD_HAT", "name": "Old Hat", "variationname": "Red", "description": "A hat.\nWorn."},
             {"id": 41, "define": "OLD_COAT", "name": "Old Coat", "variationname": null, "description": ""}]
            """)!;
        var missing = ItemTextsTool.MissingTexts((JsonObject)JsonNode.Parse(English)!, definitions);
        Assert.Equal([("i40.name", "Old Hat"), ("i40.variant", "Red"), ("i40.desc", "A hat.\nWorn."), ("i41.name", "Old Coat")], missing.Select(m => (m.Key, m.Value)));
    }

    [Fact]
    public void TestAnOriginalTextCountsOnlyWhereItsEnglishReplySaysWhatTheCatalogueSays()
    {
        // the scope's description changed since the original's replies: its German text translates the old one, so it is to translate again
        var dir = BuiltItems(English.Replace("A scope for 3 shots.", "A scope for 5 shots."));
        Assert.DoesNotContain("i3.desc", MissionTexts.ReadFile(Path.Combine(dir, "de.original.json")).Keys);
        Assert.Contains("i3.desc", MissionTexts.ReadFile(Path.Combine(dir, "todo", "de.json")).Keys);
        Assert.Contains("i1.desc", MissionTexts.ReadFile(Path.Combine(dir, "de.original.json")).Keys);
    }

    [Fact]
    public void TestCheckKeepsTheLinesTheTagsAndTheNamesTheGameTranslatesAndLetsAnItemNameBeTranslated()
    {
        var dir = BuiltItems(English);
        void Write(string json) => File.WriteAllText(Path.Combine(dir, "de.mt.json"), json);
        Write("""{"i2.name": "Test Bullet", "i2.desc": "<b>Munition</b>.", "i3.name": "Zielfernrohr"}""");
        Assert.Empty(Check(dir));  // the scope is no weapon or ammunition and the game left it English: the translator names it; a tag and a line stay
        Write("""{"i2.name": "Testgeschoss"}""");
        Assert.Equal(["de i2.name: protected name lost: Test Bullet"], Check(dir));  // ammunition the game left English stays English
        Write("""{"i2.desc": "Munition.", "i1.desc": "Ein Gewehr.\nEigenschaften:\n* Reichweite: 100", "i3.name": "", "i9.name": "x"}""");
        Assert.Equal(["de i2.desc: lines or tags differ from the English text's", "de i1.desc: lines or tags differ from the English text's", "de i3.name: empty", "de i9.name: no such text"], Check(dir));
        Write("""{"i1.desc": "Ein Hirsch-Gewehr.\n\nEigenschaften:\n* Reichweite: 100"}""");
        Assert.Equal(["de i1.desc: protected name lost: Test Deer"], Check(dir));  // the description names the game's word for it
        Write("""{"i1.desc": "Ein Testhirsch-Gewehr.\n\nEigenschaften:\n* Reichweite: 100"}""");
        Assert.Empty(Check(dir));
    }

    [Fact]
    public void TestCheckComparesTheCalibreFiguresOfATranslationWithTheEnglishTextsAndAcceptsOtherSpellings()
    {
        var dir = Path.Combine(tmp, "calibres");
        Directory.CreateDirectory(Path.Combine(dir, "names"));
        File.WriteAllText(Path.Combine(dir, "en.json"), """{"i1.name": ".308 Test Rifle", "i2.desc": "Fits the 9.3x62 and the 2-6x32mm. Not a 12 GA."}""");
        File.WriteAllText(Path.Combine(dir, "names", "de.json"), "{}");
        void Write(string json) => File.WriteAllText(Path.Combine(dir, "de.mt.json"), json);
        Write("""{"i1.name": ".308 Testbüchse", "i2.desc": "Passt zu 9,3 x 62 und 2-6×32 mm. Kein 12/76."}""");
        Assert.Empty(Check(dir));  // a decimal comma, spaces, the multiplication sign and the unit are spellings
        Write("""{"i1.name": ".300 Testbüchse", "i2.desc": "Passt zu 9.3x62. Kein 12 GA."}""");
        Assert.Equal(["de i1.name: calibre figures differ from the English text's: .308 / .300", "de i2.desc: calibre figures differ from the English text's: 2-6x32 9.3x62 / 9.3x62"], Check(dir));
        Write("""{"i1.name": "308 Testbüchse"}""");
        Assert.Equal(["de i1.name: calibre figures differ from the English text's: .308 / "], Check(dir));  // the lost point
    }
}
