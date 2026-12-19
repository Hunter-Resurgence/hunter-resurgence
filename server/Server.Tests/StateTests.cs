using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using Microsoft.Data.Sqlite;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

public abstract class StateTestBase : IDisposable, IAsyncDisposable
{
    protected readonly string tmp = Directory.CreateTempSubdirectory("state").FullName;

    protected string Db => Path.Combine(tmp, "state.db");
    /// <summary>The test's State; one without <see cref="State.ShotFreeBytes"/> gets a data volume with room, never the real temp drive's.</summary>
    protected State state
    {
        get => current;
        set
        {
            current = value;
            current.ShotFreeBytes ??= () => long.MaxValue;
        }
    }
    State current = null!;

    public virtual void Dispose() => DeleteDir(tmp);

    /// <summary>xunit.v3 calls only this on a class that has it, never Dispose: stop the test's servers, then delete the folder.</summary>
    public async ValueTask DisposeAsync()
    {
        try { await StopServersAsync(); }
        finally { Dispose(); }
    }

    /// <summary>Stop what the test started (its test servers) before its folder goes.</summary>
    protected virtual ValueTask StopServersAsync() => default;

    protected static JsonNode Reply(byte[] body) => JsonNode.Parse(body)!;

    protected static byte[] Events(params JsonNode[] events) =>
        Encoding.ASCII.GetBytes("{\"events\": [" + string.Join(", ", events.Select(e => Py.Dumps(e))) + "]}");

    /// <summary>A heartbeat with these events; its updates.</summary>
    protected JsonArray Hb(params JsonNode[] events) => Reply(state.HeartbeatReply(ME, Events(events)))["updates"]!.AsArray();

    protected JsonArray HbOf(State s) => Reply(s.HeartbeatReply(ME, "{\"events\": []}"u8.ToArray()))["updates"]!.AsArray();

    /// <summary>{guid: item} of the connect reply's inventory.</summary>
    protected JsonObject Items(State? s = null)
    {
        var items = new JsonObject();
        foreach (var i in Reply((s ?? state).ConnectReply(ME))["inventory"]!["items"]!.AsArray())
            items[(string)i!["guid"]!] = i.DeepClone();
        return items;
    }

    protected static JsonNode[] Repeat(JsonNode e, int n) => Enumerable.Repeat(e, n).ToArray();
}

public class InventoryTests : StateTestBase
{
    public InventoryTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
    }

    [Fact]
    public void TestSeededFromConnect()
    {
        var expected = new JsonObject();
        foreach (var i in CONNECT["inventory"]!["items"]!.AsArray())
            expected[(string)i!["guid"]!] = i.DeepClone();
        Eq(expected, Items());
    }

    [Fact]
    public void TestConnectInfosAreTheOwnedItemsOnly()
    {
        var connect = CONNECT;
        connect["inventory"]!["items"]!.AsArray().RemoveAt(0);  // the recorded player's 512 is not this account's: its info must not go out
        var own = new State(Path.Combine(tmp, "own.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES);
        var inv = Reply(own.ConnectReply(ME))["inventory"]!;
        Eq("[10]", new JsonArray(inv["infos"]!.AsArray().Select(i => i!["item_id"]!.DeepClone()).ToArray()));  // the client crashes with more infos than items
    }

    [Fact]
    public void TestAnOwnedItemTheStoreCatalogueLacksGetsTheInstallsDefinition()
    {
        // a restored inventory keeps an item the store no longer lists (391 is in the item definitions only): without its info the client closes after connect
        var connect = CONNECT;
        connect["inventory"]!["items"]!.AsArray()[0]!["item_id"] = 391;
        var own = new State(Path.Combine(tmp, "own.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, itemDefs: ITEM_DEFS);
        var inv = Reply(own.ConnectReply(ME))["inventory"]!;
        Eq("[391, 10]", new JsonArray(inv["infos"]!.AsArray().Select(i => i!["item_id"]!.DeepClone()).ToArray()));
        Assert.DoesNotContain(own.StoreCatalogue()["items"]!.AsArray(), i => Py.Eq(i!["id"], 391));  // the store still shows the catalogue's items only
    }

    [Fact]
    public void TestConnectNamesEveryCatalogueItem()
    {
        // the game closes when it creates a placed item whose id `items_locale` lacks (the event tents): the catalogue's and the install's items are all listed, the sample's entries as they are
        var connect = CONNECT;
        connect["items_locale"] = JsonNode.Parse("""[{"define": "OLD", "item_id": 10, "name": "Old Bullet", "variationName": "Black"}]""");
        var own = new State(Path.Combine(tmp, "own.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, itemDefs: ITEM_DEFS);
        var names = Reply(own.ConnectReply(ME))["items_locale"]!.AsArray().ToDictionary(n => Py.L(n!["item_id"]), n => n!.AsObject());
        Eq("""{"define": "OLD", "item_id": 10, "name": "Old Bullet", "variationName": "Black"}""", names[10]);
        Eq("""{"define": "TEST_LURE", "item_id": 19, "name": "Test Lure", "variationName": null}""", names[19]);
        Eq("""{"define": "TEST_SHOTGUN", "item_id": 391, "name": null, "variationName": null}""", names[391]);  // an item of the install's definitions only
        Assert.Equal(APP["items"]!.AsArray().Select(i => Py.L(i!["id"])).Concat([391L, 706L]).ToHashSet().Count, names.Count);
    }

    [Fact]
    public void TestConnectCarriesItsLettersAsUtf8BecauseTheGameReadsAnEscapeAsNothing()  // #1395
    {
        var connect = CONNECT;
        connect["items_locale"] = JsonNode.Parse("""[{"define": "OLD", "item_id": 10, "name": ".308 Anschütz Rifle", "variationName": "Côte d'Ivoire"}]""");
        var own = new State(Path.Combine(tmp, "utf8.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, itemDefs: ITEM_DEFS);
        var bytes = own.ConnectReply(ME);
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"name\": \".308 Anschütz Rifle\"", text);
        Assert.Contains("Côte d'Ivoire", text);
        Assert.DoesNotContain("\\u", text);
        Eq("""{"define": "OLD", "item_id": 10, "name": ".308 Anschütz Rifle", "variationName": "Côte d'Ivoire"}""", Reply(bytes)["items_locale"]!.AsArray().Single(n => Py.L(n!["item_id"]) == 10));
    }

    [Fact]
    public void TestMovePersistsAcrossRestart()
    {
        Assert.Equal("null"u8.ToArray(), state.MoveMultiple2Reply(ME, Form(JsonNode.Parse("""[{"item_guid": 100, "slot_id": 12}]""")!)));
        var reopened = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);  // same db: no reseed
        Eq("12", Items(reopened)["100"]!["slot"]);
    }

    [Fact]
    public void TestConnectQueuesOneToast()
    {
        state.ConnectReply(ME);
        state.ConnectReply(ME);
        var updates = Hb();
        Assert.Single(updates);
        Eq("3", updates[0]!["update"]);
        Assert.Equal("Hunter Resurgence community server\nProgress is saved on the community server", (string)updates[0]!["text"]!);
        Assert.Empty(Hb());
    }

    [Fact]
    public void TestCloneGetsNewGuidAndSlot()
    {
        // a clone is an ammunition the account owns, with unlimited ammunition on
        var app = APP;
        app["items"]!.AsArray().Single(i => (long)i!["id"]! == 10)!["cat"] = 3;
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES) { UnlimitedAmmo = true };
        var reply = Reply(state.MoveMultiple2Reply(ME, Form(
            JsonNode.Parse("""[{"item_guid": "new_item_1", "slot_id": 13}, {"item_guid": 200, "slot_id": 0}]""")!,
            JsonNode.Parse("""[{"item_guid": "new_item_1", "item_id": 10}]"""))));
        var guid = Py.Str(reply["new_item_1"]);
        Assert.Equal("201", guid);
        Assert.True(reply["new_item_1"] is JsonValue v && v.TryGetValue<long>(out _));  // a number: the page keeps a text as a placeholder and copies it again
        var items = Items();
        Eq("[10, 13, 10]", T(items[guid]!["item_id"], items[guid]!["slot"], items[guid]!["units"]));
        Eq("0", items["200"]!["slot"]);
        Eq("{}", items[guid]!["metadata"]);  // the game is never shown which rows are copies
    }

    [Fact]
    public void TestUnknownGuidsIgnored()
    {
        state.MoveMultiple2Reply(ME, Form(JsonNode.Parse("""[{"item_guid": 999, "slot_id": 5}, {"item_guid": "new_item_x", "slot_id": 5}]""")!));
        Assert.Equal(["100", "200"], Items().Select(kv => kv.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TestHarvestScoreArrivesNextHeartbeatOnce()
    {
        JsonNode HbReply(params JsonNode[] events) => Reply(state.HeartbeatReply(ME, Events(events)));
        Eq("""{"updates": [], "err": 0}""", HbReply(O("""{"event": 3, "individual": 71, "extended_species": 1}""")));
        var score = Assert.Single(HbReply()["updates"]!.AsArray())!;
        Eq("""[6, 71, 1, "No score"]""", T(score["update"], score["individual"], score["kill_id"], score["score_text"]));
        Assert.Empty(HbReply()["updates"]!.AsArray());
        Assert.Equal("{\"updates\": [], \"err\": 0}"u8.ToArray(), state.HeartbeatReply(ME, "not json"u8.ToArray()));
    }

    [Fact]
    public void TestPhotoRequestUploadAndDownload()
    {
        var u11 = Assert.Single(Hb(O("""{"event": 4, "hash": 77, "photo_type": 2, "individual": 97}""")))!;
        Eq("[11, 77, 2]", T(u11["update"], u11["hash"], u11["photo_type"]));
        var url = new Uri((string)u11["url"]!);
        Assert.Equal(BASE, url.GetLeftPart(UriPartial.Authority));
        var (picture, thumb) = (PhotoJpeg(fill: 1), PhotoJpeg(160, 90, 2));
        var (status, receiptBody) = state.UploadReply(ME, url.Query.TrimStart('?'), picture);
        var receipt = Reply(receiptBody);
        Eq($"""[200, "storage#object", "{picture.Length}"]""", T(status, receipt["kind"], receipt["size"]));
        var media = new Uri((string)receipt["mediaLink"]!).AbsolutePath;
        Assert.Equal(picture, state.PhotoBytes(media)!);
        Assert.Equal(404, state.UploadReply(ME, "upload_id=999", PhotoJpeg()).Status);
        Assert.Null(state.PhotoBytes("/photos/../state.db"));
        state.UploadReply(ME, new Uri((string)u11["thumb_url"]!).Query.TrimStart('?'), thumb);
        Assert.Equal(thumb, state.PhotoBytes(media[..^".jpg".Length] + "-thumb.jpg")!);
        Assert.Equal(picture, state.PhotoBytes(media)!);
    }

    [Fact]
    public void TestAStoredPhotoNameHoldsATokenOfItsAccountThatItsThumbnailShares()
    {
        var u11 = Assert.Single(Hb(O("""{"event": 4, "hash": 77, "photo_type": 2, "individual": 97}""")))!;
        string Upload(string url) => new Uri((string)Reply(state.UploadReply(ME, new Uri((string)u11[url]!).Query.TrimStart('?'), PhotoJpeg()).Body)["mediaLink"]!).AbsolutePath;
        var thumb = Upload("thumb_url");  // the thumbnail may come first
        var picture = Upload("url");
        Assert.Matches(@"\A/photos/7/1-2-[0-9a-f]{32}\.jpg\z", picture);
        Assert.Equal(picture[..^".jpg".Length] + "-thumb.jpg", thumb);
        Assert.Equal("/photos/7/" + state.PhotoName(ME, 1, "2"), picture);
        Assert.NotEqual(state.PhotoName(7, 1, "2"), state.PhotoName(8, 1, "2"));  // the same photo id of another account
    }

    [Fact]
    public void TestAtStartPhotosUnderTheOldNamesGetTheirTokenNamesOnce()
    {
        var dir = Path.Combine(tmp, "photos", ME.ToString());
        Directory.CreateDirectory(dir);
        using (var con = state.Store.Open(ME))
            foreach (var (id, type) in new[] { (5, 2), (6, 14), (7, 1) })  // 7 is a photo whose file is gone
                con.Exec("INSERT INTO photos (id, account_id, photo_type, file) VALUES (?, $a, ?, ?)", id, type, $"{id}-{type}.jpg");
        File.WriteAllText(Path.Combine(dir, "5-2.jpg"), "picture");
        File.WriteAllText(Path.Combine(dir, "5-2-thumb.jpg"), "thumb");
        File.WriteAllText(Path.Combine(dir, "6-14.jpg"), "screenshot");
        string[] Stored() => [.. Directory.GetFiles(dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];
        string[] Rows()
        {
            using var con = state.Store.Open(ME);
            return [.. con.Rows("SELECT file FROM photos WHERE account_id = $a ORDER BY id").Select(r => (string)r[0])];
        }

        state.MigratePhotoNames();
        string[] names = [state.PhotoName(ME, 5, "2"), state.PhotoName(ME, 6, "14"), state.PhotoName(ME, 7, "1")];
        var thumb = names[0][..^".jpg".Length] + "-thumb.jpg";
        Assert.Equal(names, Rows());  // the row of the missing file is updated too
        Assert.Equal(new[] { names[0], thumb, names[1] }.Order(StringComparer.Ordinal), Stored());
        Assert.Equal("picture", File.ReadAllText(Path.Combine(dir, names[0])));
        Assert.Equal("thumb", File.ReadAllText(Path.Combine(dir, thumb)));
        Assert.Equal("screenshot", File.ReadAllText(Path.Combine(dir, names[1])));

        var (files, rows) = (Stored(), Rows());
        state.MigratePhotoNames();  // a second start finds no old name
        Assert.Equal(files, Stored());
        Assert.Equal(rows, Rows());
    }

    [Fact]
    public void TestPhotoNamesStayInThePhotosFolder()
    {
        // photo_type comes from the heartbeat: a string is never used as part of the file name
        var u11 = Assert.Single(Hb(O("""{"event": 4, "hash": 5, "photo_type": "..\\..\\escaped"}""")))!;
        Assert.Equal(404, state.UploadReply(ME, new Uri((string)u11["url"]!).Query.TrimStart('?'), PhotoJpeg()).Status);
        Assert.Empty(Directory.GetFiles(tmp, "*escaped*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(tmp)!, "*escaped*"));
    }

    [Fact]
    public void TestShotEvidenceHasNoThumbUrl()
    {
        var u11 = Assert.Single(Hb(O("""{"event": 4, "hash": 1, "photo_type": 14, "shot_id": 3}""")))!;
        Assert.False(u11.AsObject().ContainsKey("thumb_url"));
    }

    // #1952: the game reports the Dall sheep's two looks and the wild boar's tset4 look with wrong coat numbers; the harvest's base texture tells them apart
    [Theory]
    [InlineData(41, "dall_sheep_dif.dds", 1, 0)]
    [InlineData(41, "", 0, 1)]
    [InlineData(41, "dall_sheep_halloween_2024_dif.dds", 71, 71)]
    [InlineData(10, "wild_boar_tset4_dif.dds", 1, 3)]
    [InlineData(10, "wild_boar_tset2_dif.dds", 1, 1)]
    [InlineData(10, "wild_boar_tset3_dif.dds", 2, 2)]
    [InlineData(10, "", 0, 0)]
    [InlineData(1, "dall_sheep_dif.dds", 1, 1)]
    public void TestHarvestCoatRemap(int species, string baseTexture, int reported, int stored)
    {
        state.NoteLaunch(ME, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        Hb(O($$"""{"event": 7, "individual": 81, "species": {{species}}, "gender": 1, "weight_grams": 64350, "texture": {{reported}}}"""),
           O($$"""{"event": 3, "individual": 81, "extended_species": {{species}}, "base_texture": "{{baseTexture}}", "fur_texture": "", "scale": 1, "trophy_integrity": 91250}"""));
        Assert.Equal(stored, (int)Reply(state.HarvestReply(ME, 1)!)["texture_id"]!);
    }

    [Fact]
    public void TestOldHarvestKeepsItsCoat()
    {
        state.NoteLaunch(ME, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        Hb(O("""{"event": 7, "individual": 81, "species": 41, "gender": 1, "weight_grams": 64350, "texture": 1}"""),
           O("""{"event": 3, "individual": 81, "extended_species": 41, "base_texture": "dall_sheep_dif.dds", "fur_texture": "", "scale": 1, "trophy_integrity": 91250}"""));
        using (var con = state.Store.Open(ME)) con.Exec("UPDATE harvests SET body = json_set(body, '$.texture_id', 1) WHERE account_id = $a");  // as stored before the remap
        var reopened = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);  // same db: a start must not recount
        Assert.Equal(1, (int)Reply(reopened.HarvestReply(ME, 1)!)["texture_id"]!);
    }

    [Fact]
    public void TestHarvestPageFromSpawnAndKill()
    {
        state.NoteLaunch(ME, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        Hb(O("""{"event": 7, "individual": 81, "species": 1, "gender": 1, "weight_grams": 1, "texture": 5}"""),
           O("""{"event": 1, "individual": 81, "distance_cms": 1, "organ2": 1}"""));  // an earlier spawn of the same individual id does not leak into the later kill
        Hb(O("""{"event": 7, "individual": 81, "species": 1, "gender": 0, "weight_grams": 64350, "texture": 0}"""),
           O("""
             {"event": 1, "individual": 81, "distance_cms": 8250, "organ1": 17, "organ2": 8388610, "weapon_id": 5,
              "ammunition_id": 10, "scope_id": 2, "pose": 2, "animal_state": 3, "player_x": -7410, "player_z": 6125}
             """),
           O("""
             {"event": 3, "individual": 81, "extended_species": 1, "antlers_seed": 20817, "base_texture": "b.dds",
              "fur_texture": "", "scale": 0.9, "antlers_score_percentage": 0.25, "trophy_integrity": 91250,
              "harvest_value": 70250, "wound_time": 4500}
             """));
        var page = Reply(state.HarvestReply(ME, 1)!);
        Eq("""["MULE_DEER", 0, 64350, 0, 2, 20817, false]""", T(page["species_define"], page["gender"], page["weight"],
                                                                page["texture_id"], page["reserve_id"], page["antlers_seed"], page["taxidermized"]));
        Assert.Equal(200, state.Taxidermize(ME, 1, State.TAXIDERMY, "em").Status);
        var taxidermized = Reply(state.HarvestReply(ME, 1)!)["taxidermized"];
        Assert.True(Py.IsBool(taxidermized) && (bool)taxidermized!);
        Assert.Null(state.HarvestReply(ME, 2));
        Assert.Equal(404, state.Taxidermize(ME, 2, State.TAXIDERMY, "em").Status);

        var reply = Reply(state.ExpeditionReply(ME, "{\"replayed\": 1}"u8.ToArray()));
        var expedition = reply["expedition"]!;
        Eq("""{"id": 1, "reserve": 2, "location_id": 101, "end_ts": null}""", new JsonObject
        {
            ["id"] = C(expedition["id"]), ["reserve"] = C(expedition["reserve"]),
            ["location_id"] = C(expedition["location_id"]), ["end_ts"] = C(expedition["end_ts"]),
        });
        var kill = Assert.Single(reply["kills"]!.AsArray())!;
        Eq("""[1, 1, "Test Deer (Typical)", 64350, 0, 0]""", T(kill["id"], kill["expeditionId"], kill["speciesName"], kill["weight"],
                                                       kill["gender"], kill["texture"]));
        Eq("""[{"distance": 82500, "weapon_id": 5, "organ": 8388610, "ammo_id": 10}]""", kill["hits"]);
        Eq("[91.25, 70.25, 4.5]", T(kill["kill"]!["trophy_integrity"], kill["kill"]!["harvest_value"], kill["kill"]!["wound_time"]));

        var score = Encoding.UTF8.GetString(state.ScorePageReply(ME, 1)!);
        foreach (var cell in new[]
                 {
                     "<a href=\"/#store/item/5\">Test Rifle</a>", "<span title=\"Test Scope\">",
                     "82.500 m (270.7 ft)", "<td>Idle</td>", "<td>Neck (Right Lung, Shoulder Blade)</td>",
                     "<td>Prone</td>", "64.350 kg (141.9 lbs)", "Common (M)", "Test Reserve (-7410, 6125)",
                     "class=\"sponsor-image sponsor-testbrand_logo\"",
                 })
            Assert.Contains(cell, score);
        Assert.Null(state.ScorePageReply(ME, 2));
    }

    static JsonObject MuleAntler(int beam, int[] h, int[] g)  // event 22 antler: main beam (type 0) and points G-1..G-4, mm
    {
        var antler = new JsonObject
        {
            ["circumference_h1"] = h[0], ["circumference_h2"] = h[1], ["circumference_h3"] = h[2], ["circumference_h4"] = h[3],
        };
        antler["points"] = new JsonArray(new[] { new JsonObject { ["length"] = beam, ["type"] = 0 } }
            .Concat(g.Select((v, i) => new JsonObject { ["length"] = v, ["type"] = i + 1 })).ToArray<JsonNode?>());
        return antler;
    }

    [Fact]
    public void TestMuleDeerBuckScoresAndPaysGold()
    {
        // expected score 168.8186 (columns less the difference), css 66.4 = 1.1 x 100 x (168.8186 - 30) / 230
        var e22 = O("""{"event": 22, "individual": 460, "greatest_spread": 640, "tip_to_tip_spread": 600, "inside_spread_of_main_beams": 560}""");
        e22["right_antler"] = MuleAntler(750, [125, 125, 100, 100], [125, 500, 375, 250]);
        e22["left_antler"] = MuleAntler(800, [150, 125, 125, 100], [125, 450, 375, 250]);
        var updates = Hb(O("""{"event": 7, "individual": 460, "species": 1, "gender": 0, "weight_grams": 98120, "texture": 1}"""),
                         e22, O("""{"event": 3, "individual": 460, "extended_species": 1, "trophy_integrity": 100000}"""));
        Assert.Contains(updates, u => Py.Eq(u, O("""{"amount": 99.0, "type": "gm", "update": 15}""")));  // 33 + round(66.4)
        var score = Assert.Single(Hb(), u => Py.Eq(u!["update"], 6))!;
        Eq("""[168.8186, "Score: 168.8186", 66.4]""", T(score["score"], score["score_text"], score["css"]));
        Eq("168.8186", Reply(state.HarvestReply(ME, 1)!)["score"]);
        Eq("99.0", Reply(state.ConnectReply(ME))["wallet"]!["gm"]);
        var page = Encoding.UTF8.GetString(state.ScorePageReply(ME, 1)!);
        Assert.Contains("Trophy score: 168.8186", page);
        Assert.Contains("scoring/antlers_mule.png", page);  // the worked B&C sheet, not the "no data" block
        // and as data: the typical sheet with its five facts, the rows (the E row first, then F to H) with their total, six abnormal rows and the sums that end in the score
        var sheet = state.PublicSheet(ME, 1)!;
        Eq("""["score", "Test Deer (Typical)", 5, 11, "Total", 6, "Total", 168.8186, "Common (M)", 100]""", T(sheet["kind"], sheet["species"], sheet["facts"]![0]!["value"], sheet["rows"]!.AsArray().Count, sheet["rows"]![10]!["label"],
            sheet["abnormal"]!.AsArray().Count, sheet["sums"]![5]!["label"], sheet["sums"]![5]!["value"], sheet["type"], sheet["integrity"]));
        // every label has the key the website translates: the facts and the sums, the row labels (E, F, G-1..G-4, H-1..H-4 of the deer's sheet, then the total)
        Eq("""["score_deer_a", "score_deer_no_points_on_left_antler", "score_deer_b", "score_deer_c", "score_deer_d"]""", new JsonArray([.. sheet["facts"]!.AsArray().Select(f => f!["key"]!.DeepClone())]));
        Eq("""["score_deer_e", "score_deer_f", "score_deer_g1", "score_deer_g2", "score_deer_g3", "score_deer_g4", "score_deer_h1", "score_deer_h2", "score_deer_h3", "score_deer_h4", "score_total"]""", new JsonArray([.. sheet["rows"]!.AsArray().Select(r => r!["key"]!.DeepClone())]));
        Eq("""["score_column:1", "score_column:2", "score_column:3", "score_subtotal", "score_deer_subtract_column_4", "score_total"]""", new JsonArray([.. sheet["sums"]!.AsArray().Select(s => s!["key"]!.DeepClone())]));
    }

    static JsonObject Antler(int[] h, (int Type, int Length)[] points)  // event 22 antler: circumferences h1..h4, points
    {
        var antler = new JsonObject();
        for (var i = 0; i < h.Length; i++)
            antler[$"circumference_h{i + 1}"] = h[i];
        antler["points"] = new JsonArray(points.Select(p => (JsonNode?)new JsonObject { ["length"] = p.Length, ["type"] = p.Type }).ToArray());
        return antler;
    }

    [Fact]
    public void TestAxisDeerAndFeralGoatScore()
    {
        // the tines and horn-length families map the trophy event to their own feature sets
        var axisDeer = O("""{"event": 22, "individual": 540, "greatest_spread": 300, "inside_spread_of_main_beams": 254}""");
        axisDeer["left_antler"] = Antler([254, 127, 100, 100], [(0, 508), (1, 127), (2, 254)]);
        axisDeer["right_antler"] = Antler([127, 127, 100, 100], [(0, 635), (1, 127), (2, 254)]);
        var feralGoat = O("""{"event": 22, "individual": 541, "greatest_spread": 300, "inside_spread_of_main_beams": 0}""");
        feralGoat["left_antler"] = Antler([90, 90, 90, 90], [(0, 60000)]);
        feralGoat["right_antler"] = Antler([88, 88, 88, 88], [(0, 58000)]);
        Hb(O("""{"event": 7, "individual": 540, "species": 54, "gender": 0, "weight_grams": 64100}"""), axisDeer,
           O("""{"event": 3, "individual": 540, "extended_species": 54}"""),
           O("""{"event": 7, "individual": 541, "species": 40, "gender": 0, "weight_grams": 48800}"""), feralGoat,
           O("""{"event": 3, "individual": 541, "extended_species": 40}"""));
        var scores = new JsonArray(Hb().Where(u => Py.Eq(u!["update"], 6)).Select(u => (JsonNode?)T(u!["score"], u["css"])).ToArray());
        // tines: 10 in inside span + 50 per side (20 beam + 15 tines + 10 burr + 5 beam circumference) + 50 = 110, css 1.1 x 100 x 85 / 155;
        // horn: (60000 + 58000) / 2000 + (90 + 88 + 300) / 10 = 106.8, css 1.3 x 100 x 91.8 / 435
        Eq("[[110.0, 60.3], [106.8, 27.4]]", scores);
        Eq("120.0", Reply(state.ConnectReply(ME))["wallet"]!["gm"]);  // 33 + 60 + 27
        // worked sheets, not the "no data" block: the axis deer (kill 1) gets a tines sheet, the feral goat (kill 2) a CIC horn sheet
        var axisPage = Encoding.UTF8.GetString(state.ScorePageReply(ME, 1)!);
        Assert.Contains("Length of Typical Tines T-3", axisPage);
        Assert.Contains("Common (M)", axisPage);  // these spawns carry no texture
        Assert.Contains("Length of horn, left", Encoding.UTF8.GetString(state.ScorePageReply(ME, 2)!));
        // the same sheets as data: the tines sheet is the left, right and points rows (the last one the inside span), the horn sheet is no table
        var tines = state.PublicSheet(ME, 1)!;
        var rows = tines["rows"]!.AsArray();
        Eq("""["antler", 7, "1. Length of Main Beam", "5. Inside Span of Main Beams", null]""", T(tines["kind"], rows.Count, rows[0]!["label"], rows[^1]!["label"], rows[^1]!["a"]));
        // a tines row has its number apart from the key of its text; the tines are numbered: the key says which
        Eq("""[["1.", "score_length_of_main_beam"], ["2.1", "tine:1"], ["2.3", "tine:3"], ["3.", "burr"], ["4.", "beam_circumference"], ["5.", "inside_span"]]""",
           new JsonArray([.. new[] { 0, 1, 3, 4, 5, 6 }.Select(i => (JsonNode?)T(rows[i]!["no"], rows[i]!["key"]))]));
        Eq("""["antler", 0]""", T(state.PublicSheet(ME, 2)!["kind"], state.PublicSheet(ME, 2)!["rows"]!.AsArray().Count));
    }

    [Fact]
    public void TestRabbitPaysGoldFromWeight()
    {
        var updates = Hb(O("""{"event": 7, "individual": 412, "species": 17, "gender": 1, "weight_grams": 1431, "feature": 1431250, "texture": 0}"""),
                         O("""{"event": 3, "individual": 412, "extended_species": 17}"""));
        Assert.Contains(updates, u => Py.Eq(u, O("""{"amount": 95.0, "type": "gm", "update": 15}""")));  // 33 + round(62.3)
        var score = Assert.Single(Hb(), u => Py.Eq(u!["update"], 6))!;
        Eq("[1431.25, 62.3]", T(score["score"], score["css"]));  // weight_mg / 1000; css = 0.9 x 100 x (1431.25 - 600) / 1200
    }

    [Fact]
    public void TestEmptyFeaturesArrayScoresZero()
    {
        // a female fallow deer has `features: []`; scoring must not crash on it
        var (score, type) = Scoring.Score(55, new JsonArray(), null, null);
        Eq("0.0", score);
        Assert.Null(type);
    }

    [Fact]
    public void TestTusksEmptyFeaturesScoresWeight()
    {
        // a sow has no tusks (`features: []`) but still scores her weight
        var (score, type) = Scoring.Score(5, new JsonArray(), JsonValue.Create(100000), null);
        Eq("220.4623", score);
        Assert.Equal("W", type);
    }

    [Fact]
    public void TestWeightSkullAndElkFamiliesScore()
    {
        Eq("220.4623", Scoring.Score(4, new JsonArray(), 100000, null).Score);  // weight_lb
        Eq("50.0", Scoring.Score(21, new JsonArray(), 50000, null).Score);  // weight_kg
        Eq("1234", Scoring.Score(53, new JsonArray(), 1234, null).Score);  // weight_g: as is
        var skull = Scoring.Features(9, O("""{"feature": 9830650}"""), new JsonObject(), 1.0);
        Eq("""{"width": 1.5, "length": 2.5}""", skull);
        Eq("0.1575", Scoring.Score(9, skull, null, null).Score);
        Assert.Null(Scoring.Features(9, new JsonObject(), new JsonObject(), 1.0));
        var e22 = O("""{"event": 22, "individual": 1, "inside_spread_of_main_beams": 508}""");
        e22["left_antler"] = Antler([127, 127, 127, 127], [(0, 635)]);
        e22["right_antler"] = Antler([127, 127, 127, 127], [(0, 635)]);
        Eq("110.0", Scoring.Score(3, Scoring.Features(3, new JsonObject(), e22, 1.0), null, null).Score);
    }

    [Fact]
    public void TestBirdScoreTypeFollowsTheLastHitState()
    {
        string? Type(int hitState, bool hit)
        {
            var s = new State(Path.Combine(tmp, $"bird{hitState}{hit}.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
            JsonNode[] events = [O("""{"event": 7, "individual": 500, "species": 15, "gender": 0, "weight_grams": 1000, "feature": 1000000}""")];
            if (hit) events = [.. events, O($$"""{"event": 1, "individual": 500, "weapon_id": 5, "ammunition_id": 10, "animal_state": {{hitState}}}""")];
            HbOf2(s, [.. events, O("""{"event": 3, "individual": 500, "extended_species": 15}""")]);
            var score = Assert.Single(HbOf2(s), u => Py.Eq(u!["update"], 6))!;
            Eq("1000.0", score["score"]);
            return (string?)score["score_type"];
        }
        Assert.Equal("A", Type(6, true));
        Assert.Equal("G", Type(3, true));
        Assert.Equal("G", Type(0, false));
    }

    static JsonArray HbOf2(State s, params JsonNode[] events) => Reply(s.HeartbeatReply(ME, Events(events)))["updates"]!.AsArray();

    [Fact]
    public void TestEscapeNeutralisesMarkup()
    {
        Assert.Equal("&lt;a href=&quot;x&quot;&gt;&#x27;&amp;", ScorePage.Escape("<a href=\"x\">'&"));
        Assert.Equal("&lt;a href=\"x\"&gt;'&amp;", ScorePage.Escape("<a href=\"x\">'&", quote: false));
    }

    [Fact]
    public void TestMeasuredTrophiesScoreAsExpected()
    {
        // trophy event records and their expected scores: (species, scale_factor, event 7 weight_grams, expected score, event 22 without zero keys)
        (int Sp, double Scale, int Grams, double Expected, string E22)[] kills =
        [
            (10, 1.0, 156264, 774.1489, """{"left_antler":{"circumference_h1":106,"circumference_h2":100,"circumference_h3":92,"circumference_h4":98,"points":[{"length":104,"type":0}]},"right_antler":{"circumference_h1":107,"circumference_h2":104,"circumference_h3":92,"circumference_h4":90,"points":[{"length":110,"type":0}]}}"""),
            (8, 0.6, 528291, 121.181, """{"greatest_spread":1525,"left_antler":{"abnormals":[{}],"circumference_h1":225,"palm_length":678,"palm_width":442,"points":[{"type":0},{"type":0},{"type":0},{"type":0},{"type":0},{"type":0},{"type":0},{"type":0}]},"right_antler":{"circumference_h1":219,"palm_length":707,"palm_width":444,"points":[{"type":0},{"type":0},{"type":0},{"type":0},{"type":0},{"type":0},{"type":0},{"type":0}]}}"""),
            (18, 0.93, 121642, 362.9132, """{"greatest_spread":829,"inside_spread_of_main_beams":697,"left_antler":{"brow_palm_width":440,"circumference_h1":427,"circumference_h2":407,"circumference_h3":450,"circumference_h4":482,"nof_brow_points":4,"nof_points_excluding_brows":6,"points":[{"length":1447,"type":0},{"length":95,"type":1},{"length":475,"type":2},{"length":230,"type":3},{"length":198,"type":4},{"length":83,"type":5},{"length":100,"type":6},{"length":97,"type":7}],"top_palm_width":115},"right_antler":{"brow_palm_width":440,"circumference_h1":408,"circumference_h2":519,"circumference_h3":494,"circumference_h4":471,"nof_brow_points":4,"nof_points_excluding_brows":6,"points":[{"length":1397,"type":0},{"length":426,"type":1},{"length":89,"type":2},{"length":204,"type":3},{"length":344,"type":4},{"length":72,"type":5},{"length":74,"type":6},{"length":102,"type":7}],"top_palm_width":109},"tip_to_tip_spread":670}"""),
            (24, 1.0, 710884, 62.0102, """{"greatest_spread":894,"left_antler":{"circumference_h1":210,"circumference_h2":150,"circumference_h3":94,"circumference_h4":28,"points":[{"length":34223,"type":0}]},"right_antler":{"circumference_h1":192,"circumference_h2":136,"circumference_h3":92,"circumference_h4":32,"points":[{"length":33953,"type":0}]},"tip_to_tip_spread":811}"""),
            (39, 0.93, 83697, 144.3308, """{"greatest_spread":404,"inside_spread_of_main_beams":303,"left_antler":{"circumference_h1":345,"circumference_h2":334,"circumference_h3":300,"circumference_h4":285,"points":[{"length":733,"type":0}]},"right_antler":{"circumference_h1":319,"circumference_h2":333,"circumference_h3":320,"circumference_h4":297,"points":[{"length":739,"type":0}]},"tip_to_tip_spread":394}"""),
            (12, 0.7, 189997, 157.2475, """{"greatest_spread":1029,"inside_spread_of_main_beams":703,"left_antler":{"circumference_h1":286,"circumference_h2":198,"circumference_h3":191,"circumference_h4":174,"points":[{"length":1151,"type":0},{"length":394,"type":1},{"length":303,"type":2},{"length":345,"type":3},{"length":363,"type":4},{"length":252,"type":5},{"length":354,"type":6}]},"right_antler":{"circumference_h1":351,"circumference_h2":190,"circumference_h3":188,"circumference_h4":182,"points":[{"length":1190,"type":0},{"length":395,"type":1},{"length":301,"type":2},{"length":354,"type":3},{"length":382,"type":4},{"length":251,"type":5},{"length":363,"type":6}]},"tip_to_tip_spread":568,"weight":8971409}"""),
            (55, 0.51, 63849, 70.875, """{"greatest_spread":396,"inside_spread_of_main_beams":354,"left_antler":{"circumference_h1":173,"circumference_h2":119,"circumference_h3":151,"points":[{"length":435,"type":0},{"length":133,"type":1},{"length":106,"type":2},{"length":70,"type":4},{"length":39,"type":5},{"length":70,"type":6},{"length":54,"type":7},{"length":48,"type":8}],"top_palm_length":206,"top_palm_width":43},"right_antler":{"circumference_h1":155,"circumference_h2":140,"circumference_h3":132,"points":[{"length":453,"type":0},{"length":141,"type":1},{"length":111,"type":2},{"length":70,"type":4},{"length":39,"type":5},{"length":70,"type":6},{"length":54,"type":7},{"length":48,"type":8}],"top_palm_length":221,"top_palm_width":43},"tip_to_tip_spread":386,"weight":1335574}"""),
            (11, 0.8, 28550, 105.6499, """{"color":3,"coronets":2,"greatest_spread":127,"inside_spread_of_main_beams":107,"left_antler":{"circumference_h1":63,"circumference_h2":64,"circumference_h3":63,"circumference_h4":58,"points":[{"length":225,"type":0},{"length":65,"type":1},{"length":69,"type":2}]},"pearling":1,"right_antler":{"circumference_h1":64,"circumference_h2":64,"circumference_h3":64,"circumference_h4":62,"points":[{"length":237,"type":0},{"length":71,"type":1},{"length":79,"type":2}]},"tip_to_tip_spread":127,"volume":216062,"weight":432124}"""),
            (101, 0.8, 105656, 288.2676, """{"greatest_spread":840,"inside_spread_of_main_beams":626,"left_antler":{"abnormals":[{"length":225},{"length":92},{"length":301},{"length":324},{"length":48},{"length":101},{"length":83},{"length":315},{"length":157},{"length":48}],"circumference_h1":201,"circumference_h2":163,"circumference_h3":177,"circumference_h4":144,"points":[{"length":601,"type":0},{"length":137,"type":0},{"length":486,"type":1},{"length":276,"type":2},{"length":429,"type":3}]},"right_antler":{"abnormals":[{"length":238},{"length":92},{"length":290},{"length":345},{"length":48},{"length":103},{"length":83},{"length":310},{"length":156},{"length":48}],"circumference_h1":209,"circumference_h2":165,"circumference_h3":179,"circumference_h4":144,"points":[{"length":601,"type":0},{"length":137,"type":0},{"length":500,"type":1},{"length":270,"type":2},{"length":404,"type":3}]},"tip_to_tip_spread":626}"""),
        ];
        foreach (var k in kills)
        {
            var f = Scoring.Features(k.Sp, new JsonObject(), O(k.E22), k.Scale);
            var (score, _) = Scoring.Score(k.Sp, f, k.Grams, null);
            Assert.True(Math.Abs(Py.D(score) - k.Expected) < 0.00015, $"{k.Sp}: {score} vs expected {k.Expected}");  // server keeps sub-page precision
        }
        Assert.Null(Scoring.Features(55, new JsonObject(), new JsonObject(), 0.51));  // female fallow: no event 22, "No score"
    }

    [Fact]
    public void TestNonPermittedHitWarnsAndDisqualifies()
    {
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        // a permitted hit does not save a kill that also took a non-permitted one
        Hb(O("""{"event": 7, "individual": 413, "species": 17, "gender": 0, "weight_grams": 1100, "feature": 1100250}"""),
           O("""{"event": 1, "individual": 413, "ammunition_id": 14, "weapon_id": 391}"""),
           O("""{"event": 1, "individual": 413, "ammunition_id": 10, "weapon_id": 5}"""));
        var text = "Not permitted: Test Bullet may not be used on Test Rabbit. See your inbox.";
        Eq(new JsonArray(new JsonObject  // with the next heartbeat, once
        {
            ["text"] = text, ["colour"] = 4294967040, ["destination"] = $"{BASE}/media/avatar/doc_64.jpg", ["update"] = 3,
            ["timer"] = -1, ["type"] = 100,
        }), Hb());
        Assert.Empty(Hb(O("""{"event": 3, "individual": 413, "extended_species": 17}""")));  // no gold
        var score = Assert.Single(Hb())!;
        Eq("""{"trophy_shot": 0, "score_text": "Disqualified ", "score": -1, "css": 0.0}""", new JsonObject
        {
            ["trophy_shot"] = C(score["trophy_shot"]), ["score_text"] = C(score["score_text"]),
            ["score"] = C(score["score"]), ["css"] = C(score["css"]),
        });
        var kill = Assert.Single(Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["kills"]!.AsArray())!;
        Eq("[false, null]", T(kill["kill"]!["ethical"], kill["kill"]!["score"]));
        Assert.Equal(1, state.Unread(ME));
        var thread = Assert.Single(Reply(state.ConversationsReply(ME)).AsArray())!;
        Eq("[1024, 0]", T(thread["user_id"], thread["read"]));
        var message = Assert.Single(Reply(state.ConversationReply(ME, "user_id=1024"u8.ToArray()))["messages"]!.AsArray())!;
        Assert.Equal("Wrong ammunition for Test Rabbit. Permitted: Test Shot B, Test Shot A.", (string)message["content"]!);
        Assert.Equal(0, state.Unread(ME));
        Eq("1", Reply(state.ConversationsReply(ME))[0]!["read"]);
    }

    [Fact]
    public void TestScorePageLabels()
    {
        // neck bones are "Neck", no part is "-", the space stays without organs
        Assert.Equal("Head (Neck, Neck, Skull)", ScorePage.BodyPart(LOCALE, 3, 369098752));
        Assert.Equal("- (Right Lung, Shoulder Blade)", ScorePage.BodyPart(LOCALE, 1, 8388610));
        Assert.Equal(["- ", "Body "], new[] { 1L, 33 }.Select(b => ScorePage.BodyPart(LOCALE, b, 0)));
    }

    [Fact]
    public void TestExpeditionLifecycle()
    {
        var upstreamList = "{\"total\": 11, \"expeditions\": [{\"id\": 730218841}]}"u8.ToArray();
        Assert.Equal("{\"replayed\": 1}"u8.ToArray(), state.ExpeditionReply(ME, "{\"replayed\": 1}"u8.ToArray()));  // none yet: replay
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        var first = Reply(state.ConnectReply(ME))["expedition"]!["expedition_id"];
        Eq(first, Reply(state.ConnectReply(ME))["expedition"]!["expedition_id"]);  // 2nd connect
        Hb(O("""{"event": 7, "individual": 413, "species": 17, "gender": 0, "weight_grams": 1100, "feature": 1100250}"""),
           O("""{"event": 1, "individual": 413, "ammunition_id": 14, "weapon_id": 391}"""),
           O("""{"event": 3, "individual": 413, "extended_species": 17}"""));  // a kill in the first hunt
        state.Disconnect(ME, []);
        var second = Reply(state.ConnectReply(ME))["expedition"]!["expedition_id"];  // direct launch: opens one
        Assert.False(Py.Eq(second, first));
        var listed = Reply(state.ExpeditionListReply(ME, upstreamList, "user_id=1&limit=2&offset=0"u8.ToArray()));
        Assert.Equal("13", Py.Dumps(listed["total"]));  // stays an int
        Eq(T(second, first), new JsonArray(listed["expeditions"]!.AsArray().Select(e => C(e!["id"])).ToArray()));
        Assert.Equal([true, false], listed["expeditions"]!.AsArray().Select(e => e!["end_ts"] is null));
        Eq(second, Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["expedition"]!["id"]);
        Assert.True((bool)listed["has_more"]!);  // the recorded hunt is left
        var recordedPage = Reply(state.ExpeditionListReply(ME, upstreamList, "limit=10&offset=10"u8.ToArray()));  // past the server hunts: the recorded page
        Assert.Equal("[{\"id\":730218841}]", recordedPage["expeditions"]!.ToJsonString());
        Assert.Equal("13", Py.Dumps(recordedPage["total"]));
        // a community server: nothing recorded, the pages are the server hunts alone
        var none = "{\"total\": 0, \"expeditions\": []}"u8.ToArray();
        List<(string Ids, string Total, bool More)> Page(string form)
        {
            var p = Reply(state.ExpeditionListReply(ME, none, System.Text.Encoding.UTF8.GetBytes(form)));
            return [(Py.Dumps(new JsonArray(p["expeditions"]!.AsArray().Select(e => C(e!["id"])).ToArray())), Py.Dumps(p["total"]), (bool)p["has_more"]!)];
        }
        Assert.Equal([(Py.Dumps(T(second)), "2", true)], Page("limit=1&offset=0"));
        Assert.Equal([(Py.Dumps(T(first)), "2", false)], Page("limit=1&offset=1"));
        Assert.Equal([("[]", "2", false)], Page("limit=1&offset=2"));
        // an older hunt by id (with its kills), the latest without it; an unknown id is the recorded reply
        byte[] Hunt(string form) => state.ExpeditionReply(ME, "{\"replayed\": 1}"u8.ToArray(), System.Text.Encoding.UTF8.GetBytes(form));
        var older = Reply(Hunt("expedition_id=" + Py.Dumps(first)));
        Eq(first, older["expedition"]!["id"]);
        Assert.Single(older["kills"]!.AsArray());
        var latest = Reply(Hunt(""));
        Eq(second, latest["expedition"]!["id"]);
        Assert.Empty(latest["kills"]!.AsArray());
        Assert.Equal("{\"replayed\": 1}"u8.ToArray(), Hunt("expedition_id=99999999999"));
    }

    [Fact]
    public void TestBuyDeliversWithNextHeartbeat()
    {
        var s = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        s.LoadStoreSales(SALES(19, 95));
        var reply = s.BuyReply(ME, "item_id=19&oauth_access_token=x&amount=1&wallet=GOLD"u8.ToArray());
        Eq("""{"price": 9.0, "success": true}""", Reply(reply));  // 170 at 95 % off
        var updates = HbOf(s);
        Assert.Equal(2, updates.Count);
        var (items, balance) = (updates[0]!, updates[1]!);
        var row = Assert.Single(items["items"]!["items"]!.AsArray())!;
        Eq("[10, 19, 0, null]", T(items["update"], row["item_id"], row["slot"], row["units"]));
        var info = Assert.Single(items["items"]!["infos"]!.AsArray())!;
        Eq("[19, [0, 1, 11], 500, -2]", T(info["item_id"], info["allowedSlots"], info["weight"], info["units"]));  // built from the catalogue record
        Eq("""{"amount": 173.0, "type": "em", "update": 15}""", balance);
        Assert.Empty(HbOf(s));
        Eq("19", Items(s)[(string)row["guid"]!]!["item_id"]);
    }

    /// <summary>wallet=SILVER pays the silver price (1900) as the catalogue has it, not the 95 % em$ sale of the em$ price (170 to 9), takes gm$ only, and queues the gm$ balance.</summary>
    [Fact]
    public void TestBuyWithGmChargesTheSilverPriceAndNothingElse()
    {
        var s = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        s.LoadStoreSales(SALES(19, 95));
        using (var con = s.Store.Open(ME)) State.AddCurrency(con, "gm", 4000, "test");  // 33 + 4000
        Eq("""{"price": 3800.0, "success": true}""", Reply(s.BuyReply(ME, "item_id=19&amount=2&wallet=SILVER"u8.ToArray())));
        Eq("233.0", s.Wallet(ME)["gm"]);
        Eq("182.0", s.Wallet(ME)["em"]);
        var updates = HbOf(s);
        Assert.Equal(2, updates.Count);
        Eq("[10, 2]", T(updates[0]!["update"], updates[0]!["items"]!["items"]!.AsArray().Count));
        Eq("""{"amount": 233.0, "type": "gm", "update": 15}""", updates[1]!);
        Eq("""{"price": 9.0, "success": true}""", Reply(s.BuyReply(ME, "item_id=19&amount=1&wallet=GOLD"u8.ToArray())));  // the em$ price keeps its discount
        Eq("233.0", s.Wallet(ME)["gm"]);
    }

    [Fact]
    public void TestBuyWithoutFundsChangesNothing()
    {
        foreach (var form in new[] { "item_id=19&amount=2&wallet=GOLD", "item_id=19&amount=1&wallet=SILVER", "item_id=5&amount=1" })
            Eq("""{"success": false}""", Reply(state.BuyReply(ME, Encoding.ASCII.GetBytes(form))));
        Assert.Empty(HbOf(state));
        Eq("182.0", state.Wallet(ME)["em"]);
        Eq("33.0", state.Wallet(ME)["gm"]);  // 1900 gm$ for 33
        Assert.Equal(2, Items().Count);
    }

    [Fact]
    public void TestBuyAmountIsOneToAThousand()
    {
        var s = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        s.LoadStoreSales(SALES(19, 95));
        using (var con = s.Store.Open(ME)) State.AddCurrency(con, "em", 100000, "test");
        var wallet = s.Wallet(ME)["em"]!.DeepClone();
        var count = Items(s).Count;
        foreach (var amount in new[] { "0", "-1", "1e3", "", "1001", "72057594037927937", "99999999999999999999" })
            Eq("""{"success": false}""", Reply(s.BuyReply(ME, Encoding.ASCII.GetBytes($"item_id=19&amount={amount}&wallet=GOLD"))));
        Eq(wallet, s.Wallet(ME)["em"]);
        Assert.Equal(count, Items(s).Count);
        Eq("""{"price": 27.0, "success": true}""", Reply(s.BuyReply(ME, "item_id=19&amount=3&wallet=GOLD"u8.ToArray())));
        Assert.Equal(count + 3, Items(s).Count);
        Eq("""{"price": 9000.0, "success": true}""", Reply(s.BuyReply(ME, "item_id=19&amount=1000&wallet=GOLD"u8.ToArray())));
    }

    [Theory]
    [InlineData("""{"events":5}""")]
    [InlineData("""{"events":"x"}""")]
    [InlineData("""{"events":{}}""")]
    [InlineData("""{"events":[1]}""")]
    [InlineData("""{"events":[null]}""")]
    [InlineData("[1]")]
    [InlineData("not json")]
    [InlineData("""{"events":[],"events":[]}""")]
    [InlineData("""{"events":[{"event":1,"event":1}]}""")]
    public void TestHeartbeatBodiesOfTheWrongShapeAreIgnored(string body)
    {
        var items = Items();
        var wallet = state.Wallet(ME)["em"]!.DeepClone();
        HbOf(state);  // the connect toast
        Eq("""{"updates": [], "err": 0}""", Reply(state.HeartbeatReply(ME, Encoding.UTF8.GetBytes(body))));
        Eq(items, Items());
        Eq(wallet, state.Wallet(ME)["em"]);
    }

    [Fact]
    public void TestBuyBetweenHunts()
    {
        // launcher store, no hunt running, 112 em; item 6 at 95 % off
        var connect = CONNECT;
        connect["wallet"]!["em"] = 112.0;
        var app = APP;
        app["items"]!.AsArray().Add(O("""
            {"id": 6, "name": "Test Rifle Two", "price": 730, "silver_price": 9800, "notbuyable": 0, "type": 1}
            """));
        var info = O("""
            {"allowedSlots": [0, 1, 2, 3, 30, 40], "group": 1, "name": "Test Rifle Two", "weight": 4000,
             "description": "With a walnut stock.", "fitItems": [2, 3, 701, 702, 703, 11],
             "usesCombinationSlots": false, "cat": 1, "units": -2, "client_type": 1, "item_id": 6, "capacity": 0,
             "allowedCombinationSlots": [], "type": 1, "image": "test_rifle_two", "variationName": "Walnut",
             "define": "TEST_RIFLE_TWO"}
            """);
        var s = new State(Path.Combine(tmp, "buy.db"), Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES,  // own db: 112 em
                          sampleInfos: new JsonArray(info.DeepClone()));
        s.LoadStoreSales(SALES(6, 95));
        Assert.Equal("{\"price\": 37.0, \"success\": true}"u8.ToArray(),
                     s.BuyReply(ME, "item_id=6&oauth_access_token=x&amount=1&wallet=GOLD"u8.ToArray()));  // 730 at 95 % off
        Eq("75.0", s.Wallet(ME)["em"]);  // Me/poll ems
        var reply = Reply(s.ConnectReply(ME));
        Eq("""{"em": 75.0, "gm": 33.0}""", reply["wallet"]);
        var row = (JsonObject)reply["inventory"]!["items"]!.AsArray().Single(i => Py.Eq(i!["item_id"], 6))!.DeepClone();
        row.Remove("guid");  // a new guid
        Eq("""{"item_id": 6, "slot": 0, "metadata": {}, "units": null}""", row);
        Eq(info, reply["inventory"]!["infos"]!.AsArray().Single(i => Py.Eq(i!["item_id"], 6)));
        // the first heartbeat: the balance again, no update 10 (the connect toast aside)
        var updates = HbOf(s);
        Eq("""{"amount": 75.0, "type": "em", "update": 15}""", updates[0]);
        Assert.DoesNotContain(updates, u => Py.Eq(u!["update"], 10));
    }

    [Fact]
    public void TestConsumedUnitsFollowEvent6()
    {
        // 7 uses of a 10-use stack left 3; quantity -7 refilled it
        Hb(Repeat(O("""{"event": 6, "item": "200", "parent_item": "300", "quantity": 1}"""), 7));
        Eq("3", Items()["200"]!["units"]);
        Hb(O("""{"event": 6, "item": "200", "parent_item": "", "quantity": -7}"""));
        Eq("10", Items()["200"]!["units"]);
        Hb(O("""{"event": 6, "item": "200", "quantity": 10}"""), O("""{"event": 6, "item": "100", "quantity": 1}"""),
           O("""{"event": 6, "item": "999", "quantity": 1}"""));
        var items = Items();
        Eq("0", items["200"]!["units"]);  // used up: the row stays at 0 until the game's quantity-0 report at the next connect deletes it (#1802)
        Hb(O("""{"event": 6, "item": "200", "parent_item": "", "quantity": 0}"""));
        Assert.False(Items().ContainsKey("200"));
        Eq("null", items["100"]!["units"]);
    }

    [Fact]
    public void TestConnectStartsAtLaunchedLodge()
    {
        state.NoteLaunch(ME, "start=101&loctype=LODGE&reserve=2&time=540"u8.ToArray());
        var spawn = Reply(state.ConnectReply(ME))["expedition"]!;
        Eq("[101, -6420.0, 150.0, 3310.0]", T(spawn["lodge"], spawn["x"], spawn["y"], spawn["z"]));
        Eq("-6420", Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["expedition"]!["x"]);
        state.Disconnect(ME, []);
        spawn = Reply(state.ConnectReply(ME))["expedition"]!;  // direct launch: the connect's own lodge
        Eq("[100, -9150.0]", T(spawn["lodge"], spawn["x"]));
    }

    /// <summary>A weapon finish newer than the recorded definitions (#1242): the recorded ammunition and scope name only the older finish, and the game's inventory offers an item beside a weapon
    /// only when the item's own `fitItems` names it, so the catalogue's `fit` completes them: every finish gets the same ammunition and scopes.</summary>
    [Fact]
    public void TestNewerWeaponFinishGetsTheAmmunitionAndScopesTheCatalogueFits()
    {
        var app = APP;
        JsonObject Weapon(int id) => O($$$"""
            {"id": {{{id}}}, "name": "Test Lever", "cat": 1, "client_type": 1, "inventory": {"slots": [0, 1, 2, 3], "weight": 3000},
             "fit": {"2": [{"id": 12, "name": "Test Glass"}], "3": [{"id": 13, "name": "Test Round"}]}}
            """);
        JsonObject Fitting(int id, int cat) => O($$$"""{"id": {{{id}}}, "name": "Test Fitting", "cat": {{{cat}}}, "client_type": {{{cat}}}, "fit": {"1": [{"id": 20}, {"id": 21}]}}""");
        foreach (var item in new[] { Weapon(20), Weapon(21), Fitting(12, 2), Fitting(13, 3) })
            app["items"]!.AsArray().Add(item);
        var s = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, sampleInfos: new JsonArray(
            O("""{"item_id": 12, "fitItems": [20]}"""), O("""{"item_id": 13, "fitItems": [20, 5]}""")));
        Eq("[20, 21]", s.ItemInfo(12)!["fitItems"]);
        Eq("[20, 5, 21]", s.ItemInfo(13)!["fitItems"]);
        Eq("[12, 13]", s.ItemInfo(21)!["fitItems"]);
        Eq(s.StoreItemPage(20)!["fits"], s.StoreItemPage(21)!["fits"]);
    }

    [Fact]
    public void TestAdminGrantsItemsAndCurrency()
    {
        var ammo = O("""{"item_id": 13, "name": "Test Cartridge", "units": 10}""");
        var s = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, sampleInfos: new JsonArray(ammo.DeepClone()));
        Assert.False(s.GrantItems(ME, 99999));
        Assert.True(s.GrantItems(ME, 13, 2));
        Assert.Null(s.Give(ME, "gm", -1000));  // below 0: refused
        Eq("100.0", s.Give(ME, "gm", 67));
        var updates = HbOf(s);
        Assert.Equal(2, updates.Count);
        var (items, balance) = (updates[0]!, updates[1]!);
        Eq("[[13, 10], [13, 10]]", new JsonArray(items["items"]!["items"]!.AsArray().Select(r => (JsonNode?)T(r!["item_id"], r["units"])).ToArray()));
        Eq(T(new JsonArray(ammo), O("""{"amount": 100.0, "type": "gm", "update": 15}""")), T(items["items"]!["infos"], balance));
    }

    [Fact]
    public void TestLastHuntStatsAfterDisconnect()
    {
        Hb(O("""{"event": 1, "individual": 5, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 1}"""));  // before the hunt
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        Hb(O("""{"event": 7, "individual": 5, "species": 1}"""), O("""{"event": 7, "individual": 6, "species": 4}"""),
           O("""{"event": 11, "individual": 5}"""), O("""{"event": 11, "individual": 5}"""),
           O("""{"event": 12, "individual": 6, "track_type": 24}"""),
           O("""{"event": 21, "weapon_id": 5, "ammunition_id": 10}"""),
           O("""{"event": 1, "individual": 5, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 4000}"""),
           O("""{"event": 1, "individual": 5, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 6000}"""),
           O("""{"event": 3, "individual": 5, "extended_species": 1}"""));
        var ongoing = Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["stats"]!;  // the hunt so far, the same counts as at its end; no distance until then
        const string data = """
                            {"achievements": [], "weapon": {"5": {"10": {"ethical_kills": 1, "hits": 2, "misses": 1, "kills": 1, "distance": 60000}}}, "animal": {"1": {"ethical_kills": 1, "spots": 1, "kills": 1}, "4": {"tracks": 1}}}
                            """;
        Eq("0", ongoing["distance"]);
        Assert.Equal(data, Py.Dumps(ongoing["data"]));
        state.Disconnect(ME, "{\"distance_travelled\": 466, \"shots_fired\": 3, \"shots_hit\": 2}"u8.ToArray());
        var stats = Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["stats"]!;
        Eq("466", stats["distance"]);
        // finished hunt: achievements first, zero counters left out, Statistics/total key order
        Assert.Equal(data, Py.Dumps(stats["data"]));
    }

    [Fact]
    public void TestHuntStatsCountDistinctAnimalsShotsAndDistance()
    {
        // spots and tracks count once per animal (the identified-track event does not count) under the animal's species;
        // a hit and a miss count per shot under weapon and ammo; the hit's distance is cm x 10; the kill counts for
        // the species and for the ammo of its last hit; the hunt's distance is the disconnect's
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        Hb(O("""{"event": 7, "individual": 31, "species": 1}"""), O("""{"event": 7, "individual": 32, "species": 1}"""),
           O("""{"event": 7, "individual": 33, "species": 4}"""), O("""{"event": 7, "individual": 34, "species": 17}"""));
        Hb(O("""{"event": 11, "individual": 31}"""), O("""{"event": 11, "individual": 32}"""), O("""{"event": 11, "individual": 31}"""));
        Hb([.. Repeat(O("""{"event": 12, "individual": 31, "track_type": 4}"""), 3), O("""{"event": 13, "individual": 31}"""),
            O("""{"event": 12, "individual": 33, "track_type": 9}"""), O("""{"event": 12, "individual": 34, "track_type": 33}"""),
            O("""{"event": 12, "individual": 33, "track_type": 9}""")]);
        Hb(O("""{"event": 21, "weapon_id": 5, "ammunition_id": 10}"""),
           O("""{"event": 1, "individual": 31, "weapon_id": 5, "ammunition_id": 10, "distance_cms": 8200}"""),
           O("""{"event": 3, "individual": 31, "extended_species": 1}"""));
        state.Disconnect(ME, """{"distance_travelled": 740, "shots_fired": 2, "shots_hit": 1}"""u8.ToArray());
        var stats = Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["stats"]!;
        Eq("740", stats["distance"]);
        Eq("""
           {"achievements": [], "weapon": {"5": {"10": {"ethical_kills": 1, "hits": 1, "misses": 1, "kills": 1, "distance": 82000}}},
            "animal": {"1": {"ethical_kills": 1, "tracks": 1, "spots": 2, "kills": 1}, "4": {"tracks": 1}, "17": {"tracks": 1}}}
           """, stats["data"]);
    }

    [Fact]
    public void TestPickupsGetTheirScoreAsTextAndCountOncePerHunt()
    {
        // a mushroom of 3 to 78 g and a shed antler of 25 to 215 points: the game reads update 7's score as a text (a number closed it)
        state = new State(Path.Combine(tmp, "pickups.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES)
        {
            Collectables = new Dictionary<long, JsonObject>
            {
                [9] = O("""{"id": 9, "cat": "MUSHROOM", "score": {"min": 3, "max": 78}}"""),
                [2005] = O("""{"id": 2005, "cat": "ANTLER", "score": {"min": 25, "max": 215}}"""),
            },
        };
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        var pickup = O("""{"event": 24, "collectable_id": 77, "type": 9, "x": 1, "y": 2, "z": 3, "scale": 35}""");
        var antler = O("""{"event": 36, "collectable_id": 78, "species_id": 105, "double_antler": 1, "antlers_score_percentage": 0.5, "x": 1, "y": 2, "z": 3}""");
        var unknown = O("""{"event": 24, "collectable_id": 80, "type": 4444, "x": 1, "y": 2, "z": 3, "scale": 50}""");
        var updates = Hb(pickup, antler, unknown).Where(u => Py.Eq(u!["update"], 7)).ToList();
        Eq("""
           [{"collectable_id": 77, "score": "29g / 1.03oz", "update": 7}, {"collectable_id": 78, "score": "120", "update": 7},
            {"collectable_id": 80, "score": "0", "update": 7}]
           """, new JsonArray(updates.Select(u => C(u)).ToArray()));
        Assert.Single(Hb(C(pickup)!), u => Py.Eq(u!["update"], 7));  // the game repeats an event until its update arrives: answered again, counted once
        Hb(O("""{"event": 24, "collectable_id": 79, "type": 9, "x": 1, "y": 2, "z": 3, "scale": 100}"""));
        var shed = Assert.Single(Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["antler_collectables"]!.AsArray())!;
        Eq("""{"species": 105, "score": 120, "type": "double"}""", new JsonObject { ["species"] = C(shed["species"]), ["score"] = C(shed["score"]), ["type"] = C(shed["type"]) });
        Eq("4", Reply(state.ExpeditionListReply(ME, "{}"u8.ToArray(), "limit=10&offset=0"u8.ToArray()))["expeditions"]![0]!["collectables"]);
        state.Disconnect(ME, """{"distance_travelled": 1, "shots_fired": 0, "shots_hit": 0}"""u8.ToArray());
        Eq("""{"9": {"collected": 2, "max": 78, "sum": "107.25"}, "2005": {"collected": 1, "max": 120, "sum": "120"}, "4444": {"collected": 1, "max": 0, "sum": "0"}}""",
           Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["stats"]!["data"]!["collectables"]);
    }

    [Fact]
    public void TestAPickupTypeWithItsRangeOnlyInTheFactsFileScoresFromIt()
    {
        // invented ranges: type 7 only in the facts file (an antler), type 9 in both (the install's range wins)
        var facts = Facts.Parse("""{"format": 1, "collectables": {"7": {"score": {"min": 10, "max": 20}}, "2007": {"cat": "ANTLER", "score": {"min": 40, "max": 90}}, "9": {"score": {"min": 500, "max": 900}}}}""");
        state = new State(Path.Combine(tmp, "facts-score.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, facts: facts)
        {
            Collectables = new Dictionary<long, JsonObject> { [9] = O("""{"id": 9, "cat": "MUSHROOM", "score": {"min": 3, "max": 78}}""") },
        };
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        var updates = Hb(O("""{"event": 24, "collectable_id": 1, "type": 7, "x": 1, "y": 2, "z": 3, "scale": 50}"""),
                         O("""{"event": 36, "collectable_id": 2, "species_id": 7, "antlers_score_percentage": 0.5, "x": 1, "y": 2, "z": 3}"""),
                         O("""{"event": 24, "collectable_id": 3, "type": 9, "x": 1, "y": 2, "z": 3, "scale": 100}""")).Where(u => Py.Eq(u!["update"], 7));
        Eq("""[{"collectable_id": 1, "score": "15", "update": 7}, {"collectable_id": 2, "score": "65", "update": 7}, {"collectable_id": 3, "score": "78g / 2.75oz", "update": 7}]""",
           new JsonArray(updates.Select(u => C(u)).ToArray()));
    }

    [Fact]
    public void TestHuntEndsAtLastHeartbeatWithoutDisconnect()
    {
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        state.HeartbeatReply(ME, "{\"events\": []}"u8.ToArray());
        Assert.Equal("""{"achievements": []}""", Py.Dumps(Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()))["stats"]!["data"]));  // still within the timeout: the hunt so far, nothing yet
        double lastSeen;
        using (var con = new SqliteConnection($"Data Source={Db};Pooling=False"))  // the client quit: last heartbeat 200 s ago
        {
            con.Open();
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "UPDATE expeditions SET last_seen = last_seen - 200";
                cmd.ExecuteNonQuery();
            }
            using var get = con.CreateCommand();
            get.CommandText = "SELECT last_seen FROM expeditions";
            lastSeen = (double)get.ExecuteScalar()!;
        }
        var reply = Reply(state.ExpeditionReply(ME, "{}"u8.ToArray()));
        Assert.Equal((long)lastSeen, Py.L(reply["expedition"]!["end_ts"]));
        Assert.True(Py.IsInt(reply["expedition"]!["end_ts"]) && Py.IsInt(reply["expedition"]!["start_ts"]));  // whole seconds once closed
        Assert.NotNull(reply["stats"]);
        Assert.False(Py.Eq(Reply(state.ConnectReply(ME))["expedition"]!["expedition_id"], reply["expedition"]!["id"]));  // a later connect opens a new one
    }

    [Fact]
    public void TestWalletHistoryJoinsTheRestoredPagesAndThisServersChangesNewestFirst()
    {
        using (var con = state.Store.Open(ME))
        {
            PlayerRows.SetExtra(con, "Wallet_transactions__lang=en__offset=0.json", JsonNode.Parse("""[{"id": 5, "created": 2000, "amount": 30.0, "preBalance": 100.0, "postBalance": 70.0, "summary": "In-game payment.", "type": {"id": "D", "name": "Debit"}, "items": [], "qty": 1, "mission": ""}]"""));
            PlayerRows.SetExtra(con, "Wallet_transactions__lang=en__offset=50.json", JsonNode.Parse("""[{"id": 4, "created": 1000, "amount": 40.0, "preBalance": 140.0, "postBalance": 100.0, "summary": "In-game payment.", "type": {"id": "D", "name": "Debit"}, "items": [], "qty": 1, "mission": ""}]"""));
            PlayerRows.SetExtra(con, "Wallet_silver_transactions__lang=en__offset=0.json", JsonNode.Parse("""[{"id": 9, "created": 1500, "amount": 7.0, "preBalance": 0.0, "postBalance": 7.0, "summary": "CSS Reward (Animal Id: 99)", "type": {"id": "C", "name": "Credit"}, "items": [], "qty": 1, "mission": ""}]"""));
            PlayerRows.SetExtra(con, "Wallet_spent.json", JsonNode.Parse("""{"spent": 196.0, "silver_spent": 595.0}"""));
        }
        Assert.Equal(2, Reply(state.WalletListReply(ME, "em", ""u8.ToArray())!).AsArray().Count);  // nothing of this server yet
        Eq("""{"spent": 196.0, "silver_spent": 595.0}""", Reply(state.WalletSpentReply(ME, ""u8.ToArray())!));
        Eq("""{"price": 170.0, "success": true}""", Reply(state.BuyReply(ME, "item_id=19&amount=1&wallet=GOLD"u8.ToArray())));
        var e22 = O("""{"event": 22, "individual": 460, "greatest_spread": 640, "tip_to_tip_spread": 600, "inside_spread_of_main_beams": 560}""");
        e22["right_antler"] = MuleAntler(750, [125, 125, 100, 100], [125, 500, 375, 250]);
        e22["left_antler"] = MuleAntler(800, [150, 125, 125, 100], [125, 450, 375, 250]);
        Hb(O("""{"event": 7, "individual": 460, "species": 1, "gender": 0, "weight_grams": 98120, "texture": 1}"""), e22, O("""{"event": 3, "individual": 460, "extended_species": 1, "trophy_integrity": 100000}"""));
        Eq("20.0", state.Give(ME, "em", 8));
        Assert.Null(state.Give(ME, "em", -1000));  // refused: no row

        JsonArray Rows(string currency, string form = "") => new(Reply(state.WalletListReply(ME, currency, Encoding.ASCII.GetBytes(form))!).AsArray()
            .Select(r => (JsonNode?)$"{r!["type"]!["id"]} {r["summary"]} {Py.D(r["amount"])} {Py.D(r["preBalance"])}>{Py.D(r["postBalance"])}").ToArray());
        Eq("""["C Adjustment by the operator. 8 12>20", "D In-game payment. 170 182>12", "D In-game payment. 30 100>70", "D In-game payment. 40 140>100"]""", Rows("em"));
        Eq("""["D In-game payment. 40 140>100"]""", Rows("em", "offset=3&lang=en"));
        Eq("""["C CSS Reward (Animal Id: 1) 66 33>99", "C CSS Reward (Animal Id: 99) 7 0>7"]""", Rows("gm"));
        var bought = Reply(state.WalletListReply(ME, "em", ""u8.ToArray())!)[1]!;
        Eq("[19, 1]", T(bought["items"]![0]!["id"], bought["qty"]));
        Eq("""{"spent": 366.0, "silver_spent": 595.0}""", Reply(state.WalletSpentReply(ME, ""u8.ToArray())!));
        var community = new State(Path.Combine(tmp, "community.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);  // a local server has one player: every request is the own
        Assert.Null(community.WalletListReply(ME, "em", "user_id=999"u8.ToArray()));  // another player's: not served
        Assert.Null(community.WalletSpentReply(ME, "user_id=999"u8.ToArray()));
        Assert.NotNull(community.WalletListReply(ME, "em", ""u8.ToArray()));
    }

    static JsonNode? C(JsonNode? n) => n?.DeepClone();
}

public class SkillTests : StateTestBase
{
    public SkillTests()
    {
        var connect = CONNECT;
        connect["skills"] = LEVELS;
        var app = APP;  // the weapons are catalogue items (category 1): 5 and its variant 706 are one weapon family, the shotgun 391 is its own
        var items = app["items"]!.AsArray();
        items.First(i => (long)i!["id"]! == 5)!["cat"] = 1;
        items.Add(O("""{"id": 706, "name": "Test Rifle Variant", "cat": 1}"""));
        items.Add(O("""{"id": 391, "name": "Test Shotgun", "cat": 1}"""));
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, itemDefs: ITEM_DEFS);
    }

    JsonNode Numbers() => Reply(state.SkillListReply(ME, "user_id=7"u8.ToArray())!);

    [Fact]
    public void TestANonTypicalWrongAmmunitionToastNamesTheSpeciesWithoutItsType()
    {
        var app = APP;
        app["species"]!.AsArray().Add(O("""{"id": 117, "name": "Test Rabbit (Non-Typical)", "define": "COTTONTAIL_RABBIT"}"""));
        state = new State(Path.Combine(tmp, "non-typical.db"), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES);
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        Hb(O("""{"event": 7, "individual": 413, "species": 117, "gender": 0, "weight_grams": 1100}"""),
           O("""{"event": 1, "individual": 413, "ammunition_id": 10, "weapon_id": 5}"""));  // .243 on a non-typical rabbit: the typical one's list applies
        Assert.Equal("Not permitted: Test Bullet may not be used on Test Rabbit. See your inbox.", (string)Assert.Single(Hb())!["text"]!);
    }

    [Fact]
    public void TestSeedAndReplies()
    {
        Assert.Null(state.SkillListReply(ME, "user_id=8"u8.ToArray()));  // another player: no answer
        var numbers = Numbers();
        Eq("[1.007, 2, 1.007]", T(numbers["weapon"]!["5"], numbers["spotting"]![17], numbers["spotting"]![16]));  // a level is its threshold, a fresh skill 0.1 XP
        Eq(LEVELS, Reply(state.ConnectReply(ME))["skills"]);
    }

    [Fact]
    public void TestSpotAndPermittedHits()
    {
        Hb(O("""{"event": 7, "individual": 9, "species": 1}"""), O("""{"event": 11, "individual": 9}"""),
           O("""{"event": 1, "individual": 9, "weapon_id": 5, "ammunition_id": 10, "animal_state": 3}"""),
           O("""{"event": 21, "weapon_id": 391, "ammunition_id": 14}"""),  // a miss earns nothing
           O("""{"event": 7, "individual": 4, "species": 17}"""),  // rabbit: .243 not permitted, no XP
           O("""{"event": 1, "individual": 4, "weapon_id": 391, "ammunition_id": 10, "animal_state": 3}"""),
           O("""{"event": 7, "individual": 3, "species": 7}"""),  // pheasant: half on the ground, full in flight
           O("""{"event": 1, "individual": 3, "weapon_id": 391, "ammunition_id": 14, "animal_state": 3}"""),
           O("""{"event": 1, "individual": 3, "weapon_id": 391, "ammunition_id": 14, "animal_state": 6}"""));
        var numbers = Numbers();
        Eq("1.14", numbers["spotting"]![1]);  // 0.1 + 2 XP
        Eq("[1.14, 1.14]", T(numbers["weapon"]!["5"], numbers["weapon"]!["706"]));  // the family: 0.1 + 2
        Eq("1.207", numbers["weapon"]!["391"]);  // 0.1 + 1 + 2
    }

    [Fact]
    public void TestTrackCluesPayByCountPerAnimalAndHunt()
    {
        // clue XP is paid per animal and hunt: 16 clues on one animal and 2 on another add 8.4 mule deer tracking
        static JsonObject Clue(int individual) => new() { ["event"] = 12, ["individual"] = individual, ["track_type"] = 4 };
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        Hb([O("""{"event": 7, "individual": 67, "species": 1}"""), .. Repeat(Clue(67), 3), O("""{"event": 13, "individual": 67}""")]);
        Hb([.. Repeat(Clue(67), 13), O("""{"event": 7, "individual": 112, "species": 1}"""), Clue(112), Clue(112)]);
        Eq("1.567", Numbers()["tracking"]![1]);  // 0.1 + 6.4 + 2.0
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());  // a new hunt counts the same animal from its first clue
        Hb(Clue(67));
        Eq("1.62", Numbers()["tracking"]![1]);  // + 0.8
    }

    [Fact]
    public void TestLevelUpToastNextHeartbeat()
    {
        var hit = O("""{"event": 1, "individual": 9, "weapon_id": 5, "ammunition_id": 10, "animal_state": 3}""");
        Assert.Empty(Hb([O("""{"event": 7, "individual": 9, "species": 1}"""), .. Repeat(hit, 7)]));  // 0.1 + 14 XP
        Assert.Empty(Hb(hit));  // 16.1 XP: level 2 from 15
        Eq(new JsonArray(new JsonObject
        {
            ["text"] = "Test Rifle: level 2 reached", ["colour"] = 4294967040,
            ["destination"] = ICON, ["update"] = 3, ["timer"] = 1000, ["type"] = 100,
        }), Hb());
        Eq("2", Reply(state.ConnectReply(ME))["skills"]!["weapon"]!["706"]);  // same family
    }

    [Fact]
    public void TestSpottingLevelUpAndToastText()
    {
        Hb([O("""{"event": 7, "individual": 9, "species": 1}"""), .. Repeat(O("""{"event": 11, "individual": 9}"""), 8)]);
        var toasts = Hb();
        Assert.True(toasts.Any(u => (string?)u!["text"] == "Test Deer Spotting: level 2 reached"), Py.Dumps(toasts));  // without the variant suffix
        Assert.Equal("Mule Deer Tracking: level 2 reached", Skills.LevelUpText("tracking", "Mule Deer", 2));
        Assert.Equal("None: level 3 reached", Skills.LevelUpText("weapon", null, 3));
    }

    [Fact]
    public void TestItemMetadataEventMerges()
    {
        Hb(O("""{"event": 23, "item": "100", "metadata": {"dog_name": "Rex", "experience": 4.0, "stamina": 1288.0}}"""));
        Hb(O("""{"event": 23, "item": "100", "metadata": {"experience": 8.5}}"""));
        Eq("""{"dog_name": "Rex", "experience": 8.5, "stamina": 1288.0}""", Items()["100"]!["metadata"]);
    }

    [Fact]
    public void TestDogLevelRewardPaidOnce()
    {
        double gm;
        using (var con = state.Store.Open(ME))
        {
            PlayerRows.AddItem(con, 300, 700, 0, null, O("""{"experience": 100}"""));
            gm = Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'gm'"));
        }
        JsonArray Gm(string xp) => new(Hb(O("{\"event\": 23, \"item\": \"300\", \"metadata\": {\"dog_name\": \"Rex\", \"experience\": " + xp + "}}"))
            .Where(u => (int?)u!["update"] == 15).Select(u => u!.DeepClone()).ToArray());
        Eq(new JsonArray(new JsonObject { ["amount"] = gm + 400, ["type"] = "gm", ["update"] = 15 }), Gm("650.5"));  // levels at 300 and 600 in one event
        Eq("""["Dog level reward.", 400.0]""", T(state.WalletPage(ME, "gm", 0)[0]!["summary"], state.WalletPage(ME, "gm", 0)[0]!["amount"]));
        Assert.Empty(Gm("650.5"));
        Assert.Empty(Gm("50"));
        Assert.Empty(Gm("650"));
        Assert.Empty(Gm("null"));
        Assert.Empty(Gm("650.5"));
        using (var con = state.Store.Open(ME))
            Assert.Equal("""{"experience":650.5,"dog_name":"Rex"}""", (string)con.Scalar("SELECT metadata FROM items WHERE account_id = $a AND guid = 300")!);
        Assert.Empty(new JsonArray(Hb(O("""{"event": 23, "item": "100", "metadata": {"experience": 900}}"""), O("""{"event": 23, "item": "999", "metadata": {"experience": 900}}"""))
            .Where(u => (int?)u!["update"] == 15).ToArray()));  // not a dog, not an item
    }
}

/// <summary>A drive-relative photo name ("C:x") resolves against the current directory, which this test moves.</summary>
[Collection("ProcessState")]
public class DriveRelativePhotoNameTests : StateTestBase
{
    [Fact]
    public void TestADriveRelativePhotoNameStaysInThePhotosFolder()
    {
        if (!OperatingSystem.IsWindows()) return;  // drive-relative names exist only there
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        var cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = tmp;
            File.WriteAllText(Path.Combine(tmp, "secret.txt"), "x");
            Assert.Null(state.PhotoBytes($"/photos/{Path.GetPathRoot(tmp)![..2]}secret.txt"));
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
        }
    }
}

[Collection("ProcessState")]  // Scoring's variant table is process-wide: the facts file's here
public class EventCreatureTests : StateTestBase
{
    public EventCreatureTests()
    {
        var connect = CONNECT;  // its `ethical` lists no ammo for the event creatures, like a recording from before the event; the facts file's rules apply
        connect["species"] = new JsonArray(Enumerable.Range(0, 59).Select(i => (JsonNode?)new JsonObject { ["scale_factor"] = 1.0, ["variant_id"] = i }).ToArray());
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES);
        Scoring.Load(O("""{"game_web_host": "static.test"}"""), null);  // no variants file: the facts file's bounds are all there is
        Scoring.Variants[1] = (30, 260, 1.1);  // what the other state tests pin, since the table is shared
        Scoring.Variants[17] = (600, 1800, 0.9);
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
    }

    public override void Dispose()
    {
        base.Dispose();
        PinScoring();
    }

    JsonNode Kill(int individual, int species, int weightGrams, int ammo)
    {
        Hb(O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": 0, "weight_grams": {{weightGrams}}}"""),
           O($$"""{"event": 1, "individual": {{individual}}, "ammunition_id": {{ammo}}, "weapon_id": 5}"""),
           O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{species}}}"""));
        return Hb().Single(u => Py.Eq(u!["update"], 6) && Py.Eq(u["individual"], individual))!;
    }

    [Fact]
    public void TestAWerewolfAndAWendigoShotWithSilverAreScoredByWeightAndPaid()
    {
        // pounds of the weight, css = 100 x (pounds - 190) / 200: 264.5547 lb pay round(37.3), 286.6009 lb round(48.3)
        var werewolf = Kill(600, 50, 120000, 962);
        Eq("[1, 264.5547, 37.3]", T(werewolf["trophy_shot"], werewolf["score"], werewolf["css"]));
        var wendigo = Kill(601, 58, 130000, 1142);
        Eq("[1, 286.6009, 48.3]", T(wendigo["trophy_shot"], wendigo["score"], wendigo["css"]));
        Eq("118.0", Reply(state.ConnectReply(ME))["wallet"]!["gm"]);  // 33 + 37 + 48
    }

    [Fact]
    public void TestARecordedListForTheEventCreaturesWinsOverTheFactsFile()
    {
        var connect = CONNECT;
        connect["species"] = new JsonArray(Enumerable.Range(0, 59).Select(i => (JsonNode?)new JsonObject { ["scale_factor"] = 1.0, ["variant_id"] = i }).ToArray());
        var ethical = (JsonArray)connect["ethical"]!;
        while (ethical.Count < 50) ethical.Add(new JsonArray());
        ethical.Add(new JsonArray(10));  // the recording's list for 50
        var own = new State(Path.Combine(tmp, "own.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES);
        own.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        var u = Reply(own.HeartbeatReply(ME, Events(O("""{"event": 7, "individual": 604, "species": 50, "gender": 0, "weight_grams": 120000}"""),
            O("""{"event": 1, "individual": 604, "ammunition_id": 10, "weapon_id": 5}"""), O("""{"event": 3, "individual": 604, "extended_species": 50}"""))))["updates"]!.AsArray();
        Assert.Contains(u, x => Py.Eq(x!["update"], 15));  // ammo 10 is permitted by the recording, and the kill pays
        Eq("[10]", Reply(own.ConnectReply(ME))["ethical"]![50]);
    }

    [Fact]
    public void TestAnAmmoOutsideTheSilverIsDisqualifiedAsForOtherSpecies()
    {
        var werewolf = Kill(602, 50, 120000, 10);
        Eq("""[0, -1, 0.0]""", T(werewolf["trophy_shot"], werewolf["score"], werewolf["css"]));
        var reply = Reply(state.ConnectReply(ME));
        Eq("33.0", reply["wallet"]!["gm"]);
        Eq("[962, 963, 1142]", reply["ethical"]![50]);  // the game gets the same list
    }
}
