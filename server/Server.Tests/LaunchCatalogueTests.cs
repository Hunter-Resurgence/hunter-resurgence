using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>GET /catalog/reserves (the reserves with their starts, public) and POST /auth/launch with a reserve and a lodge (the hunt opens there, as start_single_player does).</summary>
public class LaunchCatalogueTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    // fictional values: reserve 1 has three lodges (one with a description, one with an empty one) and a tower that has one too, its map the 2000 x 2000 square from (-500, -500); reserve 2 a lodge and a named point of interest, its map empty
    // (so the square around the starts); reserve 3 no start; a start of another type (a stash) is not offered; item 811 is the loadout slot of the store
    static readonly Facts MapFacts = Facts.Parse("""{"format": 1, "reserves": [{"id": 1, "name": "First Reserve", "map": [-500, -500, 1500, 1500]}, {"id": 2, "name": "Test Reserve", "map": [5, 5, 5, 9]}]}""");
    static JsonObject Catalogue()
    {
        var app = APP;
        app["reserves"] = JsonNode.Parse("""[{"id": 2, "name": "Test Reserve"}, {"id": 1, "name": "First Reserve"}, {"id": 3, "name": "Empty Reserve"}]""");
        app["locations"] = JsonNode.Parse("""
            [{"id": 13, "pos": {"x": 333, "y": 1, "z": -77}, "type": "LODGE", "reserve": 1},
             {"id": 12, "pos": {"x": 500, "y": 1, "z": 1000}, "type": "HUNTING_TOWER", "reserve": 1, "description": "Not shown for a tower."},
             {"id": 11, "pos": {"x": 1000, "y": 1, "z": 500}, "type": "LODGE", "reserve": 1, "description": ""},
             {"id": 10, "pos": {"x": 0, "y": 1, "z": 0}, "type": "LODGE", "reserve": 1, "description": "A lodge by the lake.<br/><br/><b>Common Prey</b><br/>Test Deer, Test Duck"},
             {"id": 101, "pos": {"x": -6420, "y": 150, "z": 3310}, "type": "LODGE", "reserve": 2},
             {"id": 102, "pos": {"x": -6000, "y": 150, "z": 3000}, "type": "INTEREST", "reserve": 2, "name": "Old Mill"},
             {"id": 103, "pos": {"x": -6000, "y": 150, "z": 3000}, "type": "STASH", "reserve": 2}]
            """);
        app["items"]!.AsArray().Add(JsonNode.Parse("""
            {"id": 811, "name": "Test Loadout Slot", "description": "", "define": "TEST_ITEM_811", "type": 41, "group": 13, "cat": 41, "client_type": 4,
             "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0, 1, 8], "capacity": 0, "weight": 1},
             "price": 10, "silver_price": 100, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 0}, "hidden": 0}
            """));
        foreach (var gear in new[] { Gear(901, "TENT02", "Test Tent"), Gear(902, "TREE_STAND01", "Test Stand"), Gear(903, "ELECTRONIC_CALLER", ""), Gear(904, "GROUND_BLIND01", "Test Blind"), Gear(912, "WATERFOWL_BLIND01", "Test Waterfowl Blind"),
                                     Gear(905, "CLIMBING_GEAR_01", "Test Climbing Gear"), Gear(908, "TRIPOD_STAND01", "Test Tripod"), Gear(909, "DEPLOYABLE_HUNTING_TOWER_01", "Test Tower"),
                                     Gear(910, "BEAR_BAIT_BARREL", "Test Barrel", "BEAR_BAIT"), Gear(911, "BROADCAST_FEEDER_01", "Test Feeder", "HOG_BAIT_01"),
                                     Gear(913, "CANADA_GOOSE_DECOY_01", "Canada Goose Decoy"), Gear(914, "TEST_GROUND_BLIND_DECOY", "Test Decoy Blind"), Gear(915, "TARGET_01", "Test Target"),
                                     Gear(916, "AMERICAN_BLACK_DUCK_SPINNING_DECOY_01", "Test Duck"), Gear(917, "MAGPIE_GOOSE_DECOY_02", "Test Goose"), Gear(918, "TURKEY_DECOY_01", "Test Turkey"),
                                     Gear(919, "WOOD_GROUSE_DECOY_01", "Test Grouse"), Gear(920, "MOTION_PREDATOR_DECOY_1", "Test Motion One"), Gear(921, "MOTION_PREDATOR_DECOY_2", "Test Motion Two"),
                                     Gear(922, "TEST_OWL_DECOY_01", "Test Owl"),
                                     Gear(923, "TENT09", "Test Heated Tent"), Gear(924, "DUAL_TREE_STAND_02", "Test Two Stand"), Gear(925, "DUAL_TRIPOD_STAND_01", "Test Two Tripod"),
                                     Gear(926, "GOAT_MINERAL_FEEDER", "Test Mineral Feeder", "HOG_BAIT_01"), Gear(927, "TRIPOD_REST_02", "Test Rest"), Gear(928, "DEPLOYABLE_TARGET_ARCHER_01", "Test Archery Target"),
                                     Gear(929, "DEPLOYABLE_SHOOTING_MAT_02", "Test Mat"), Gear(930, "MARKER_FLAG_01", "Test Red Flag"), Gear(931, "MARKER_FLAG_06", "Test White Flag"),
                                     Gear(932, "DISTANCE_MARKER_FLAG_01", "Test Distance Flag"), Gear(933, "CANADA_GOOSE_FLAG_01", "Test Goose Flag"),
                                     Gear(934, "TENT21", "Test Large Heated Tent") })
            app["items"]!.AsArray().Add(gear);
        return app;
    }

    /// <summary>An item that can be placed (slot 23), with an invented name and define.</summary>
    static JsonNode Gear(int id, string define, string name, string? bait = null) => JsonNode.Parse($$"""
        {"id": {{id}}, "name": "{{name}}", "description": "", "define": "{{define}}", "type": 41, "group": 13, "cat": 41, "client_type": 4,
         "image": "x", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0, 23], "capacity": 0, "weight": 1},
         "price": 10, "silver_price": 100, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 0}, "hidden": 0, "bait_item": {{(bait is null ? "null" : $"\"{bait}\"")}} }
        """)!;

    async Task<Loopback> Start(JsonObject? app = null, bool offline = false, Facts? facts = null)
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app ?? Catalogue(), LOCALE, TEXTURES, offline: offline, facts: facts);
        return await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    async Task<Reply> Reserves(JsonObject? app = null, bool offline = false)
    {
        await using var server = await Start(app, offline, MapFacts);
        return await server.SendAsync("GET", "web.test", "/catalog/reserves", []);
    }

    [Fact]
    public async Task TheReservesAreListedWithTheirStartsAsPercentOfTheirMapPicture()
    {
        var reply = await Reserves();
        Assert.Equal(200, reply.Status);
        var catalogue = JsonNode.Parse(reply.Body)!;
        var reserves = catalogue["reserves"]!.AsArray();
        Assert.Equal(["2:Test Reserve", "1:First Reserve", "3:Empty Reserve"], reserves.Select(r => $"{r!["id"]}:{r["name"]}"));  // the catalogue's order
        // a lodge sends its description as the catalogue has it (the launcher renders the markup); an empty one, a tower's and a lodge without one are not sent
        var firstStarts = reserves[1]!["starts"]!.AsArray();
        Assert.Equal(["A lodge by the lake.<br/><br/><b>Common Prey</b><br/>Test Deer, Test Duck", null, null, null], firstStarts.Select(s => (string?)s!["description"]));
        firstStarts[0]!.AsObject().Remove("description");
        // a start is at its percent of the facts file's map square, world x to the right and z down, two decimals; a start without a name is its kind and its number
        Assert.Equal("""[{"id":10,"kind":"lodge","name":"Lodge 1","x":25.0,"y":25.0},{"id":11,"kind":"lodge","name":"Lodge 2","x":75.0,"y":50.0},{"id":12,"kind":"tower","name":"Tower 1","x":50.0,"y":75.0},{"id":13,"kind":"lodge","name":"Lodge 3","x":41.65,"y":21.15}]""",
            reserves[1]!["starts"]!.ToJsonString());
        // a named start keeps its name; the stash is not offered; no usable map square: the square around the starts with a tenth of margin
        Assert.Equal("""[{"id":101,"kind":"lodge","name":"Lodge 1","x":10.0,"y":79.52},{"id":102,"kind":"interest","name":"Old Mill","x":90.0,"y":20.48}]""", reserves[0]!["starts"]!.ToJsonString());
        Assert.Empty(reserves[2]!["starts"]!.AsArray());
        Assert.Equal(["1:Test One:2", "2:Test Two:4", "3:Test Three:1", "4:Test Four:10", "5:Test Five:2"],
            catalogue["tutorials"]!.AsArray().Select(t => $"{t!["id"]}:{t["name"]}:{t["reserve"]}"));
    }

    // #2610: the facts file also lists what only the maps draw, and the symbol of a place that has its own; the game's catalogue gets neither
    [Fact]
    public async Task TheMapsDrawPlacesTheCatalogueDoesNotAndAPlaceWithItsOwnSymbolKeepsItsKind()
    {
        var facts = Facts.Parse("""
            {"format": 1, "reserves": [{"id": 1, "name": "First Reserve", "map": [-500, -500, 1500, 1500]}, {"id": 2, "name": "Test Reserve", "map": [-7000, 2000, -5000, 4000]}],
             "locations": [{"id": 102, "reserve": 2, "type": "INTEREST", "x": -6000, "y": 150, "z": 3000, "symbol": "archaeology"},
                           {"id": 10001, "reserve": 1, "type": "POWERLINE", "x": 500, "y": 1, "z": 500},
                           {"id": 10002, "reserve": 1, "type": "WIND_TURBINE", "x": 0, "y": 1, "z": 0}]}
            """);
        await using var server = await Start(facts: facts);

        var reserves = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/catalog/reserves", [])).Body)!["reserves"]!.AsArray();

        Assert.Equal("""{"id":102,"kind":"interest","name":"Old Mill","x":50.0,"y":50.0,"variant":"archaeology"}""", reserves[0]!["starts"]![1]!.ToJsonString());
        Assert.Equal(["""{"id":10001,"kind":"powerline","name":"Power line 1","x":50.0,"y":50.0}""", """{"id":10002,"kind":"windturbine","name":"Wind turbine 1","x":25.0,"y":25.0}"""],
            reserves[1]!["starts"]!.AsArray().Skip(4).Select(s => s!.ToJsonString()));
        Assert.Equal([102L], facts.ApplicationLocations().Select(l => (long)l!["id"]!));
    }

    // #2610: every such place of the shipped facts is on its reserve's map picture
    [Fact]
    public void TheShippedMapPlacesAreOnTheirReserves()
    {
        var places = Facts.Default.MapOnlyLocations();
        Assert.Equal(["POWERLINE x17", "WIND_TURBINE x3"], places.GroupBy(l => (string)l!["type"]!).Select(g => $"{g.Key} x{g.Count()}").Order());
        Assert.All(places, l =>
        {
            var box = Facts.Default.Map((long)l!["reserve"]!)!;
            Assert.InRange((double)l["pos"]!["x"]!, box[0], box[2]);
            Assert.InRange((double)l["pos"]!["z"]!, box[1], box[3]);
        });
        Assert.Equal(6, Facts.Default.LocationSymbols().Values.Count(s => s == "archaeology"));
    }

    [Fact]
    public async Task WithoutReservesThereIsNoCatalogue()
    {
        var app = Catalogue();
        app["reserves"] = new JsonArray();
        Assert.Equal(404, (await Reserves(app)).Status);
    }

    [Fact]
    public async Task ALocalServerDoesNotServeIt() => Assert.Equal("miss", (await Reserves(offline: true)).Source);

    /// <summary>POST /auth/launch as the launcher sends it, signed in as ME; prepare runs on the started state first.</summary>
    async Task<Reply> Launch(string? form, bool signedIn = true, bool ownPage = true, Action? prepare = null, string? agent = null)
    {
        await using var server = await Start();
        prepare?.Invoke();
        List<(string, string)> headers = [("Content-Type", "application/x-www-form-urlencoded")];
        if (ownPage) headers.Add(("X-Requested-With", "XMLHttpRequest"));
        if (agent is not null) headers.Add(("User-Agent", agent));
        if (signedIn) headers.Add(("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}"));
        return await server.SendAsync("POST", "web.test", "/auth/launch", headers, form is null ? [] : Encoding.UTF8.GetBytes(form));
    }

    /// <summary>"reserve:location" of each hunt ME has open, joined.</summary>
    string Open()
    {
        using var con = state.Store.Open(ME);
        return string.Join(",", con.Rows("SELECT reserve, location_id FROM expeditions WHERE account_id = $a AND end_ts IS NULL").Select(r => $"{r[0]}:{r[1]}"));
    }

    [Fact]
    public async Task AReserveAndALodgeOpenTheHuntThereAndGiveTheLaunchUrl()
    {
        var reply = await Launch("reserve=1&lodge=11&time=480&loadout=0");
        Assert.Equal(200, reply.Status);
        Assert.Matches($@"\A{ProtocolLiterals.LaunchScheme}://game_web\.test/[0-9a-f]{{40}}/lang/en_US/access_token/[\w.-]+/refresh_token/[\w.-]+\z", (string)JsonNode.Parse(reply.Body)!["url"]!);
        Assert.Equal("1:11", Open());
        // the connect of the hunt starts at that lodge, as one after start_single_player
        Assert.Equal(11L, (long)JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!["lodge"]!);
        Assert.Equal(480L, (long)JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!["start_time"]!);  // at the picked hour
    }

    [Theory]
    [InlineData("HunterResurgence-Launcher/0.50.1", "0.50.1")]
    [InlineData("HunterResurgence-Launcher/0.50.1-test.654", "0.50.1")]  // the numeric core
    [InlineData("HunterResurgence-Launcher/0.50.1+abc", "0.50.1")]
    [InlineData("Mozilla/5.0 HunterResurgence-Launcher/0.100.0", "0.100.0")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0 Safari/537.36", null)]  // a browser's
    [InlineData(null, null)]  // no header
    [InlineData("", null)]
    [InlineData("HunterResurgence-Launcher/0.50", null)]  // malformed
    [InlineData("HunterResurgence-Launcher/0.50.1.2", null)]
    [InlineData("HunterResurgence-Launcher/x.y.z", null)]
    [InlineData("HunterResurgence-Launcher/", null)]
    [InlineData("XHunterResurgence-Launcher/0.50.1", null)]
    [InlineData("HunterResurgence-Launcher/1234567890.0.0", null)]  // oversized number
    public void TheLauncherVersionIsTheNumericCoreOfItsUserAgentOrNone(string? agent, string? version) => Assert.Equal(version, StatsApi.LauncherOf(agent));

    [Fact]
    public void AnOversizedUserAgentGivesNoVersionAndNeverItsText()
    {
        Assert.Null(StatsApi.LauncherOf("HunterResurgence-Launcher/" + new string('9', 5000) + ".0.0"));
        Assert.Null(StatsApi.LauncherOf(new string('a', 100_000) + " HunterResurgence-Launcher/0.50.1x"));
        Assert.Equal("0.50.1", StatsApi.LauncherOf(new string('a', 100_000) + " HunterResurgence-Launcher/0.50.1-" + new string('b', 100_000)));  // only the core is kept
    }

    [Fact]
    public async Task TheHuntKeepsTheLauncherVersionOfTheLaunch()
    {
        string? Stored()
        {
            using var con = state.Store.Open(ME);
            return con.Scalar("SELECT launcher FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string;
        }
        await Launch("reserve=1&lodge=11", agent: "HunterResurgence-Launcher/0.50.1-test.7");
        Assert.Equal("0.50.1", Stored());
        await Launch("reserve=1&lodge=11", agent: "Mozilla/5.0 (X11) Firefox/120.0");
        Assert.Null(Stored());
        await Launch("reserve=1&lodge=11");
        Assert.Null(Stored());
        using var con = state.Store.Open(ME);  // the query docs/server.md gives, for one account (the connection insists on it)
        var rows = con.Rows("SELECT date(start_ts, 'unixepoch') AS day, COALESCE(launcher, 'none') AS launcher, COUNT(*) AS starts, SUM(end_ts IS NOT NULL AND last_seen IS NULL) AS failed_at_load FROM expeditions WHERE account_id = $a GROUP BY day, launcher ORDER BY day DESC, launcher");
        Assert.Equal(["0.50.1:1:1", "none:2:1"], rows.Select(r => $"{r[1]}:{r[2]}:{r[3]}"));  // the last start is still open: no heartbeat yet is no failure
    }

    [Fact]
    public async Task TheHuntKeepsTheConnectionReasonOfTheLaunchOnlyWhenItIsAPlainPhrase()
    {
        string? Why()
        {
            using var con = state.Store.Open(ME);
            return con.Scalar("SELECT connection_why FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string;
        }
        string Form(string why) => $"reserve=1&lodge=11&connection=kit&connection_why={Uri.EscapeDataString(why)}";
        await Launch(Form("game_web_host is not set"));
        Assert.Equal("game_web_host is not set", Why());
        await Launch(Form("the last direct start could not connect"));
        Assert.Equal("the last direct start could not connect", Why());
        await Launch(Form("x&lodge_id=12"));  // a field of its own in the stored form: refused
        Assert.Null(Why());
        await Launch(Form(new string('a', 101)));
        Assert.Null(Why());
        await Launch("reserve=1&lodge=11");  // an older launcher sends neither field
        Assert.Null(Why());
        using var con = state.Store.Open(ME);
        Assert.Null(con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND connection IS NOT NULL LIMIT 1"));  // no game connected: the launch alone records no mode
    }

    [Fact]
    public async Task TheLoadoutIsPutOnAsAtStartSinglePlayer()
    {
        long id = 0;
        long RifleSlot() => state.Inventory(ME).Where(i => (long)i!["item_id"]! == 5).Select(i => (long)i!["slot"]!).Single();
        var reply = await Launch(null, prepare: () =>
        {
            using (var rifle = state.Store.Open(ME))
            {
                rifle.Begin();
                PlayerRows.AddItem(rifle, 301, 5, 0, null, new JsonObject());
                rifle.Commit();
            }
            state.GrantItems(ME, 811);
            using (var con = state.Store.Open(ME))
                id = (long)con.Rows("SELECT id FROM loadouts WHERE account_id = $a ORDER BY id")[0][0];
            Assert.Equal(200, state.SaveLoadout(ME, id, Encoding.UTF8.GetBytes("""{"name": "My hunt", "color": 3, "items": [{"slot_id": 2, "item_id": 5}]}""")).Status);
            Assert.Equal(0, RifleSlot());
        });
        Assert.Equal(200, reply.Status);
        Assert.Equal(0, RifleSlot());  // no fields: the equipment stays
        reply = await Launch($"reserve=1&lodge=11&loadout={id}");  // a new state over the same database
        Assert.Equal(200, reply.Status);
        Assert.Equal(2, RifleSlot());
    }

    [Fact]
    public async Task WithoutTheFieldsTheLaunchUrlComesAloneAsBefore()
    {
        var reply = await Launch(null);
        Assert.Equal(200, reply.Status);
        Assert.StartsWith(ProtocolLiterals.LaunchScheme + "://", (string)JsonNode.Parse(reply.Body)!["url"]!);
        Assert.Equal("", Open());
    }

    [Theory]
    [InlineData("lang=fr_FR", "fr_FR")]
    [InlineData("reserve=1&lodge=11&lang=pt_BR", "pt_BR")]  // a hunt carries it too
    [InlineData("tutorial=2&lang=ru_RU", "ru_RU")]
    [InlineData("lang=ka_KA", "ka_KA")]
    [InlineData("", "en_US")]                              // none
    [InlineData("lang=", "en_US")]
    [InlineData("lang=xx_XX", "en_US")]                    // unknown
    [InlineData("lang=fr_fr", "en_US")]                    // the game's codes only, as written
    [InlineData("lang=en_US/../x", "en_US")]               // never part of the URL as it came
    public async Task TheLaunchUrlCarriesTheChosenGameLanguageAndEnUsWhenNoneOrUnknown(string form, string code)
    {
        var reply = await Launch(form);
        Assert.Equal(200, reply.Status);
        Assert.Matches($@"\A{ProtocolLiterals.LaunchScheme}://game_web\.test/[0-9a-f]{{40}}/lang/{code}/access_token/[\w.-]+/refresh_token/[\w.-]+\z", (string)JsonNode.Parse(reply.Body)!["url"]!);
    }

    // #1320: every start path, a hunt, a tutorial and the start page's bare launch, notes the game's language for the toasts; a launch without one (or an unknown one) is the English the game then starts in
    [Theory]
    [InlineData("reserve=1&lodge=11&lang=fr_FR", "fr_FR")]
    [InlineData("tutorial=2&lang=pt_BR", "pt_BR")]
    [InlineData("lang=de_DE", "de_DE")]
    [InlineData("reserve=1&lodge=11", "en_US")]
    [InlineData("lang=et_EE", "et_EE")]
    [InlineData("lang=xx_XX", "en_US")]
    public async Task ALaunchNotesTheGamesLanguageForTheToasts(string form, string? noted)
    {
        var reply = await Launch(form, prepare: () => state.NoteLanguage(ME, "ru_RU"));
        Assert.Equal(200, reply.Status);
        Assert.Equal(noted, state.LaunchLanguageOf(ME));
    }

    // #1320: the in-game pages take the profile's language (Me/me `locale`) over the game's own, so both it and the connect's account_info.locale are the language of the launch, whatever the profile says
    [Fact]
    public async Task TheGamesProfileAndConnectSpeakTheLaunchLanguageInsteadOfTheProfilesOwn()
    {
        string Me() => (string)state.MeReply(ME, new JsonObject())!["locale"]!;
        string Info() => (string)JsonNode.Parse(state.ConnectReply(ME))!["account_info"]!["locale"]!;
        Assert.Equal(200, (await Launch(null, prepare: () => Assert.Null(state.LaunchLanguageOf(ME)))).Status);  // none noted before it: the profile's own, which an account of this test has empty
        var own = ("", "");
        Assert.Equal(200, (await Launch("reserve=1&lodge=11&lang=fr_FR")).Status);
        Assert.Equal(("fr_FR", "fr_FR"), (Me(), Info()));
        Assert.Equal(200, (await Launch("reserve=1&lodge=11")).Status);  // a start with no language is an English game
        Assert.Equal(("en_US", "en_US"), (Me(), Info()));
        // a language the game has but the in-game page has no text file for keeps the profile's own (and the toasts, English)
        foreach (var form in new[] { "lang=et_EE", "lang=hr_HR", "lang=ka_KA" })
        {
            Assert.Equal(200, (await Launch("reserve=1&lodge=11&" + form)).Status);
            Assert.Equal(form[5..], state.LaunchLanguageOf(ME));
            Assert.Null(state.PageLanguageOf(ME));
            Assert.Equal(own, (Me(), Info()));
        }
        Assert.Equal(["en_US", "cs_CZ", "pt_PT"], new[] { "en_US", "cs_CZ", "pt_PT" }.Where(GameTokens.PageLanguages.Contains));
        Assert.Equal(19, GameTokens.PageLanguages.Length);
    }

    [Fact]
    public async Task ARefusedLaunchKeepsTheNotedLanguage()
    {
        var reply = await Launch("reserve=1&lodge=11&tutorial=x&lang=fr_FR&mp=nope", prepare: () => state.NoteLanguage(ME, "ru_RU"));
        Assert.Equal(400, reply.Status);
        Assert.Equal("ru_RU", state.LaunchLanguageOf(ME));
    }

    [Fact]
    public async Task TheSettingsRouteStoresTheUnitsOfTheAccountOnlyForASignedInPageOfTheServer()
    {
        await using var server = await Start();
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var own = ("X-Requested-With", "XMLHttpRequest");
        Task<Reply> Post(string form, params (string, string)[] headers) => server.SendAsync("POST", "web.test", "/account/settings", headers, Encoding.ASCII.GetBytes(form));

        Assert.Equal(401, (await Post("use_imperial=1", own)).Status);
        Assert.Equal(400, (await Post("use_imperial=1", cookie)).Status);  // not from our page
        Assert.Equal(400, (await Post("use_imperial=yes", cookie, own)).Status);
        Assert.Equal(400, (await Post("", cookie, own)).Status);
        Assert.False(state.Store.UsesImperial(ME));
        Assert.True((bool)JsonNode.Parse((await Post("use_imperial=1", cookie, own)).Body)!["use_imperial"]!);
        Assert.True(state.Store.UsesImperial(ME));
        Assert.Equal(1L, (long)JsonNode.Parse(state.ConnectReply(ME))!["account"]!["use_imperial"]!);  // what the game reads
        Assert.Equal(200, (await Post("use_imperial=0", cookie, own)).Status);
        Assert.Equal(0L, (long)JsonNode.Parse(state.ConnectReply(ME))!["account"]!["use_imperial"]!);
        var me = JsonNode.Parse((await server.SendAsync("GET", "web.test", "/auth/me", [cookie])).Body)!;
        Assert.False((bool)me["imperial"]!);
    }

    [Fact]
    public async Task TheSettingsRouteStoresTheTimeZoneOfTheAccountAndAuthMeSaysIt()
    {
        await using var server = await Start();
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var own = ("X-Requested-With", "XMLHttpRequest");
        Task<Reply> Post(string form) => server.SendAsync("POST", "web.test", "/account/settings", [cookie, own], Encoding.ASCII.GetBytes(form));
        async Task<string> Me() => (string)JsonNode.Parse((await server.SendAsync("GET", "web.test", "/auth/me", [cookie])).Body)!["timeZone"]!;

        Assert.Equal("", await Me());  // the browser's until one is chosen
        Assert.Equal("Europe/Paris", (string)JsonNode.Parse((await Post("time_zone=Europe%2FParis")).Body)!["time_zone"]!);
        Assert.Equal("Europe/Paris", await Me());
        Assert.False(state.Store.UsesImperial(ME));  // the units are left alone
        Assert.Equal(200, (await Post("use_imperial=1&time_zone=America%2FArgentina%2FBuenos_Aires")).Status);  // both at once
        Assert.True(state.Store.UsesImperial(ME));
        Assert.Equal("America/Argentina/Buenos_Aires", await Me());
        Assert.Equal(400, (await Post("time_zone=..%2F..%2Fetc")).Status);  // not the shape of a zone name
        Assert.Equal(400, (await Post("time_zone=%3Cb%3E")).Status);
        Assert.Equal(400, (await Post("time_zone=UTC%0A")).Status);  // a trailing newline is not part of a name
        Assert.Equal("America/Argentina/Buenos_Aires", await Me());
        Assert.Equal(200, (await Post("time_zone=")).Status);  // back to the browser's
        Assert.Equal("", await Me());
    }

    // #1497
    [Fact]
    public async Task TheSettingsRouteStoresTheDateFormatOfTheAccountAndAuthMeSaysIt()
    {
        await using var server = await Start();
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var own = ("X-Requested-With", "XMLHttpRequest");
        Task<Reply> Post(string form) => server.SendAsync("POST", "web.test", "/account/settings", [cookie, own], Encoding.ASCII.GetBytes(form));
        async Task<string> Me() => (string)JsonNode.Parse((await server.SendAsync("GET", "web.test", "/auth/me", [cookie])).Body)!["dateFormat"]!;

        Assert.Equal("yyyy-MM-dd", await Me());  // today's look until one is chosen
        Assert.Equal("dd/MM/yyyy", (string)JsonNode.Parse((await Post("date_format=dd%2FMM%2Fyyyy")).Body)!["date_format"]!);
        Assert.Equal("dd/MM/yyyy", await Me());
        Assert.False(state.Store.UsesImperial(ME));  // the units are left alone
        Assert.Equal(200, (await Post("use_imperial=1&time_zone=Europe%2FParis&date_format=MM%2Fdd%2Fyyyy")).Status);  // all at once
        Assert.Equal("MM/dd/yyyy", await Me());
        Assert.Equal("Europe/Paris", state.Store.TimeZoneOf(ME));
        // a page loaded before the gallery's switch was removed still sends it: taken and ignored, and it harms no other setting
        var old = await Post("photo_details=1");
        Assert.Equal(200, old.Status);
        Assert.Null(JsonNode.Parse(old.Body)!["photo_details"]);
        Assert.Equal(200, (await Post("photo_details=1&date_format=dd%2FMM%2Fyyyy")).Status);
        Assert.Equal(("dd/MM/yyyy", "Europe/Paris"), (await Me(), state.Store.TimeZoneOf(ME)));
        Assert.Equal(200, (await Post("date_format=MM%2Fdd%2Fyyyy")).Status);
        Assert.Equal(400, (await Post("date_format=dd-MM-yyyy")).Status);  // not one of the three
        Assert.Equal(400, (await Post("date_format=")).Status);
        Assert.Equal(400, (await Post("date_format=yyyy-MM-dd%0A")).Status);
        Assert.Equal(400, (await Post("use_imperial=1&date_format=nope")).Status);
        Assert.True(state.Store.UsesImperial(ME));
        Assert.Equal("MM/dd/yyyy", await Me());  // a refused value changes nothing
    }

    // the pages offer the formats of DisplayFormats and the server checks them against its own copy
    [Fact]
    public void TheServerAcceptsExactlyTheFormatsThePagesOffer()
    {
        Assert.Equal(Resurgence.Services.DisplayFormats.Dates, Store.DateFormats);
        Assert.Equal(Resurgence.Services.DisplayFormats.Times, Store.TimeFormats);
    }

    [Fact]
    public async Task TheSettingsRouteStoresTheTimeFormatOfTheAccountAndAuthMeSaysIt()
    {
        await using var server = await Start();
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        var own = ("X-Requested-With", "XMLHttpRequest");
        Task<Reply> Post(string form) => server.SendAsync("POST", "web.test", "/account/settings", [cookie, own], Encoding.ASCII.GetBytes(form));
        async Task<string> Me() => (string)JsonNode.Parse((await server.SendAsync("GET", "web.test", "/auth/me", [cookie])).Body)!["timeFormat"]!;

        Assert.Equal("HH:mm", await Me());  // today's look until one is chosen
        Assert.Equal("h:mm tt", (string)JsonNode.Parse((await Post("time_format=h%3Amm%20tt")).Body)!["time_format"]!);
        Assert.Equal("h:mm tt", await Me());
        Assert.Equal("yyyy-MM-dd", state.Store.DateFormatOf(ME));  // the date format is left alone
        Assert.Equal(200, (await Post("date_format=dd%2FMM%2Fyyyy&time_format=HH%3Amm")).Status);  // both at once
        Assert.Equal("HH:mm", await Me());
        Assert.Equal("dd/MM/yyyy", state.Store.DateFormatOf(ME));
        Assert.Equal(400, (await Post("time_format=h%3Amm")).Status);  // not one of the two
        Assert.Equal(400, (await Post("time_format=")).Status);
        Assert.Equal(400, (await Post("time_format=HH%3Amm%0A")).Status);
        Assert.Equal(400, (await Post("date_format=MM%2Fdd%2Fyyyy&time_format=nope")).Status);
        Assert.Equal("dd/MM/yyyy", state.Store.DateFormatOf(ME));  // a refused value changes nothing
        Assert.Equal("HH:mm", await Me());
    }

    [Fact]
    public void ADatabaseWithoutTheTimeFormatColumnGetsItAndKeepsTheVersion()
    {
        var file = Path.Combine(tmp, "time-format.db");
        var store = new Store(file);
        store.CreateAccount(5, "old", new JsonObject());
        long version;
        using (var con = store.Open())
        {
            con.Exec("ALTER TABLE accounts DROP COLUMN time_format");
            version = (long)con.Scalar("PRAGMA user_version")!;
        }
        var migrated = new Store(file);
        Assert.Equal("HH:mm", migrated.TimeFormatOf(5));
        migrated.SetTimeFormat(5, "h:mm tt");
        Assert.Equal("h:mm tt", migrated.TimeFormatOf(5));
        using var check = migrated.Open();
        Assert.Equal(version, check.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void ADatabaseWithoutTheDateFormatColumnGetsItAndKeepsTheVersion()
    {
        var file = Path.Combine(tmp, "date-format.db");
        var store = new Store(file);
        store.CreateAccount(5, "old", new JsonObject());
        long version;
        using (var con = store.Open())
        {
            con.Exec("ALTER TABLE accounts DROP COLUMN date_format");
            version = (long)con.Scalar("PRAGMA user_version")!;
        }
        var migrated = new Store(file);
        Assert.Equal("yyyy-MM-dd", migrated.DateFormatOf(5));
        migrated.SetDateFormat(5, "dd/MM/yyyy");
        Assert.Equal("dd/MM/yyyy", migrated.DateFormatOf(5));
        using var check = migrated.Open();
        Assert.Equal(version, check.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void ADatabaseAtVersion37WithoutTheUnitsColumnGetsIt()
    {
        var file = Path.Combine(tmp, "units.db");
        var store = new Store(file);
        store.CreateAccount(5, "old", new JsonObject());
        using (var con = store.Open())
        {
            con.Exec("ALTER TABLE accounts DROP COLUMN use_imperial");
            con.Exec("PRAGMA user_version = 37");  // the version stays: the step is guarded by the column
        }
        var migrated = new Store(file);
        Assert.False(migrated.UsesImperial(5));  // metric for every account before
        migrated.SetUsesImperial(5, true);
        Assert.True(migrated.UsesImperial(5));
        using var check = migrated.Open();
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM pragma_table_info('accounts') WHERE name = 'use_imperial'"));
    }

    [Theory]
    [InlineData("reserve=1")]                          // no lodge
    [InlineData("lodge=11")]                           // no reserve
    [InlineData("reserve=1&lodge=11&time=soon")]
    [InlineData("reserve=1&lodge=11&loadout=-1")]
    [InlineData("reserve=x&lodge=11")]
    [InlineData("reserve=99999999999999999999&lodge=11")]  // more digits than a whole number holds
    [InlineData("reserve=1&lodge=11&loadout=99999999999999999999")]
    public async Task AnIncompleteOrMalformedStartIsRefusedAndOpensNothing(string form)
    {
        Assert.Equal(400, (await Launch(form)).Status);
        Assert.Equal("", Open());
    }

    [Fact]
    public async Task TheLoadoutsOfThePlayerAreListedForTheSignedInPlayerOnly()
    {
        await using var server = await Start();
        state.GrantItems(ME, 811);  // one loadout per unit
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/loadouts", [])).Status);
        var reply = await server.SendAsync("GET", "web.test", "/account/loadouts", [cookie]);
        Assert.Equal(200, reply.Status);
        var loadouts = JsonNode.Parse(reply.Body)!.AsArray();
        using var con = state.Store.Open(ME);
        Assert.Equal(con.Rows("SELECT id FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => (long)r[0]), loadouts.Select(l => (long)l!["id"]!));
        Assert.NotEmpty(loadouts);
        Assert.All(loadouts, l => Assert.False(string.IsNullOrEmpty((string)l!["name"]!)));
        Assert.All(loadouts, l => Assert.Empty(l!["items"]!.AsArray()));  // the launcher leaves an empty one out of its list
    }

    [Fact]
    public async Task OnlyASignedInPlayerFromAPageOfTheServerStartsAHunt()
    {
        Assert.Equal(401, (await Launch("reserve=1&lodge=11", signedIn: false)).Status);
        Assert.Equal(400, (await Launch("reserve=1&lodge=11", ownPage: false)).Status);
        Assert.Equal("", Open());
    }

    [Fact]
    public async Task ATutorialOpensItsSessionAndNoHunt()
    {
        var reply = await Launch("tutorial=2");
        Assert.Equal(200, reply.Status);
        var session = System.Text.RegularExpressions.Regex.Match((string)JsonNode.Parse(reply.Body)!["url"]!, @"://game_web\.test/([0-9a-f]{40})/").Groups[1].Value;
        Assert.Equal(ME, state.Store.ResolveToken(session));
        var expedition = JsonNode.Parse(state.ConnectReply(ME, session))!["expedition"]!;
        Assert.Equal((1, 2), ((int)expedition["mode"]!, (int)expedition["tutorial"]!));
        Assert.Equal("", Open());
        Assert.Equal(400, (await Launch("tutorial=99")).Status);
    }

    /// <summary>A hunt of a launch whose game never sent a heartbeat and that is past State.NoHeartbeatTimeout stays closed at its start when a tutorial connects: it is not taken back (#1861), with or without the timer's sweep before.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATutorialConnectLeavesATimedOutHuntClosedAtItsStart(bool sweep)
    {
        var reply = await Launch("tutorial=2", prepare: () =>
        {
            state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
            state.Clock = () => Py.Now() + State.NoHeartbeatTimeout + 60;  // the server has been up since before the timeout ran out (#2114)
            if (sweep)
                state.CloseStaleHunts();
        });
        var session = System.Text.RegularExpressions.Regex.Match((string)JsonNode.Parse(reply.Body)!["url"]!, @"://game_web\.test/([0-9a-f]{40})/").Groups[1].Value;
        state.ConnectReply(ME, session);
        Assert.Equal("", Open());
        using var check = state.Store.Open(ME);
        var hunt = check.Rows("SELECT start_ts, end_ts, distance, stats FROM expeditions WHERE account_id = $a").Single();
        Assert.Equal((Convert.ToDouble(hunt[0]), 0.0), (Convert.ToDouble(hunt[1]), Convert.ToDouble(hunt[2])));
        Assert.True(hunt[3] is DBNull || Convert.ToDouble(check.Scalar("SELECT json_extract(stats, '$.duration') FROM expeditions WHERE account_id = $a")) == 0);  // never a recount of the time since the start
    }

    /// <summary>Two hunts from different lodges, one with no start and one from a place the catalogue does not list: the game's list carries each one's location id, the website's history and hunt page its name
    /// (the catalogue's `name`, else the game's `locations_descr` text of the connect, else the kind and its number); no start is no lodge, an unlisted place is no lodge too but `lodgeUnknown`.</summary>
    [Fact]
    public void EachHuntListsItsOwnStartingLodgeInTheGameAndOnTheWebsite()
    {
        var connect = CONNECT;
        connect["locations_descr"] = JsonNode.Parse("""[{"id": 11, "name": "Border Lodge", "description": null}, {"id": 102, "name": "Ignored", "description": null}]""");
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, Catalogue(), LOCALE, TEXTURES);
        state.NoteLaunch(ME, "start=10&reserve=1"u8.ToArray());
        state.NoteLaunch(ME, "reserve=1&lodge_id=11"u8.ToArray());  // the launcher's form
        state.NoteLaunch(ME, "start=102&reserve=2"u8.ToArray());  // a point of interest with a name of its own
        state.NoteLaunch(ME, "reserve=2"u8.ToArray());  // no start
        state.NoteLaunch(ME, "start=999&reserve=10"u8.ToArray());  // a place the catalogue does not list

        var game = JsonNode.Parse(state.ExpeditionListReply(ME, "{}"u8.ToArray(), []))!["expeditions"]!.AsArray();
        Eq("[999, null, 102, 11, 10]", new JsonArray(game.Select(e => e!["location_id"]?.DeepClone()).ToArray()));
        var rows = state.PublicHunts(ME, 1)["rows"]!.AsArray();
        Eq("""["", "", "Old Mill", "Border Lodge", "Lodge 1"]""", new JsonArray(rows.Select(r => (JsonNode?)r!["lodge"]!.DeepClone()).ToArray()));
        Eq("[true, null, null, null, null]", new JsonArray(rows.Select(r => (JsonNode?)r!["lodgeUnknown"]?.DeepClone()).ToArray()));  // only the unlisted place says so
        Eq("""["", "", "Old Mill", "Border Lodge", "Lodge 1"]""", new JsonArray(rows.Select(r => (JsonNode?)state.PublicHunt(ME, (long)r!["id"]!)!["lodge"]!.DeepClone()).ToArray()));
        Eq("[true, null]", T(state.PublicHunt(ME, (long)rows[0]!["id"]!)!["lodgeUnknown"], state.PublicHunt(ME, (long)rows[1]!["id"]!)!["lodgeUnknown"]));
        // a hunt started at a placed tent has no lodge, though it is recorded at the reserve's first one
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE expeditions SET tent = 4000000001 WHERE account_id = $a AND location_id = 11");
        Eq("""["Old Mill", ""]""", T(state.PublicHunts(ME, 1)["rows"]![2]!["lodge"], state.PublicHunts(ME, 1)["rows"]![3]!["lodge"]));
        var tent = state.PublicHunt(ME, (long)rows[3]!["id"]!)!;  // and so does its hunt page
        Eq("""["", null]""", T(tent["lodge"], tent["lodgeUnknown"]));
    }

    // ---- placed items and tents

    /// <summary>The game's way of placing: the player owns the item in slot 0, has a hunt in the reserve, then heartbeat event 25 (millimetres, direction x 1000) and event 8 into slot 23.</summary>
    void Place(long guid, long itemId, long reserve, long mmX, long mmZ, string direction = ", \"direction_x\": 500, \"direction_y\": 0, \"direction_z\": -500")
    {
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.AddItem(con, guid, itemId, 0, null, new JsonObject());
            con.Commit();
        }
        state.NoteLaunch(ME, Encoding.ASCII.GetBytes($"reserve={reserve}"));
        state.HeartbeatReply(ME, Events(O($$"""{"event": 25, "item": "{{guid}}", "position_x": {{mmX}}, "position_y": 1000, "position_z": {{mmZ}}{{direction}}}"""),
                                        O($$"""{"event": 8, "item": "{{guid}}", "slot": 23}""")));
    }

    // #1925: a decoy is listed like the other placed items; a define an earlier kind matches keeps that kind, and no other item becomes a decoy
    [Fact]
    public async Task APlacedDecoyIsListedInItsReserveAndAnEarlierKindKeepsItsItems()
    {
        await using var server = await Start(facts: MapFacts);
        Place(601, 913, 1, 500_000, 500_000);
        Place(602, 913, 2, -6_420_000, 3_310_000);   // another reserve's
        Place(603, 914, 1, 0, 0);                    // a blind, whatever else its define says
        Place(604, 915, 1, 0, 0);                    // a target stays off the map
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.AddItem(con, 605, 913, 23, null, O("""{"__reserve": 1}"""));  // a decoy with no position
            con.Commit();
        }

        var listed = state.PlacedItems(ME, onlyReserve: 1)["items"]!.AsArray().Select(i => $"{i!["id"]} {i["kind"]} {i["name"]}");

        Assert.Equal(["601 decoy Canada Goose Decoy", "603 groundblind Test Decoy Blind"], listed);
    }

    // #2548, #2610: the kind stays what an older launcher reads, which one of its kind an item is goes into a field of its own, by the define; a plain item has none
    [Fact]
    public async Task APlacedItemSaysWhichOneOfItsKindItIsInAFieldOfItsOwn()
    {
        await using var server = await Start(facts: MapFacts);
        foreach (var (guid, item) in new[] { (601, 913), (602, 916), (603, 917), (604, 918), (605, 919), (606, 920), (607, 921), (608, 922), (609, 914),
                                             (610, 901), (611, 923), (612, 924), (613, 902), (614, 925), (615, 908), (616, 926), (617, 911), (618, 927), (619, 928), (620, 929), (621, 930), (622, 931), (623, 932), (624, 933), (625, 934) })
            Place(guid, item, 1, 0, 0);

        var listed = state.PlacedItems(ME)["items"]!.AsArray().Select(i => $"{i!["id"]} {i["kind"]} {(i.AsObject().TryGetPropertyValue("variant", out var v) ? (string)v! : "-")}");

        Assert.Equal(["601 decoy goose", "602 decoy duck", "603 decoy goose", "604 decoy turkey", "605 decoy turkey", "606 decoy motion-1", "607 decoy motion-2", "608 decoy -", "609 groundblind -",
                      "610 tent -", "611 tent heated", "612 treestand dual", "613 treestand -", "614 tripod dual", "615 tripod -", "616 feeder mineral", "617 feeder -",
                      "618 tripodrest -", "619 target -", "620 shootingmat -", "621 flag red", "622 flag white", "625 tent heated"], listed);  // no distance marker and no goose flag (932, 933)
    }

    // #2610: a tower's state is told from its stored end time: what is left of it, none for a tower built, and 0 for one whose taking down is over
    [Fact]
    public async Task APlacedTowerSaysWhileItIsBuiltOrTakenDownAndForHowLong()
    {
        await using var server = await Start(facts: MapFacts);
        var now = 1_800_000_000.0;
        state.Clock = () => now;
        foreach (var (guid, constructing, end) in new[] { (631, 1, 600), (632, -1, 900), (633, 1, -5), (634, -1, -5), (635, 0, -5) })
        {
            Place(guid, 909, 1, 0, 0);
            using var con = state.Store.Open(ME);
            con.Exec("UPDATE items SET metadata = json_set(metadata, '$.is_constructing', ?, '$.deployable_timestamp', ?) WHERE account_id = $a AND guid = ?", constructing, (long)now + end, guid);
        }

        var listed = state.PlacedItems(ME)["items"]!.AsArray().Select(i => $"{i!["id"]} {(string?)i["variant"] ?? "-"} {i["left"]?.ToString() ?? "-"}");

        Assert.Equal(["631 building 600", "632 removing 900", "633 - -", "634 removing 0", "635 - -"], listed);
    }

    [Fact]
    public async Task EveryKindOfPlacedItemOfThePlayerIsListedAtItsPlaceWithItsOwnKind()
    {
        await using var server = await Start(facts: MapFacts);
        Place(501, 901, 1, 500_000, 500_000);        // a tent in the middle of the first reserve's map
        Place(502, 902, 1, -500_000, 1_500_000);     // a stand at its left edge, at the bottom
        Place(503, 903, 1, 1_500_000, -500_000);     // a caller the catalogue has no name for, at the right edge, at the top
        Place(504, 904, 2, -6_420_000, 3_310_000);   // a blind where the second reserve's lodge is
        Place(512, 912, 1, 500_000, 1_000_000);      // a waterfowl blind: its own kind, not the ground blind's
        Place(505, 905, 1, 0, 0);                    // a climbing rope in the corner of the first reserve's map
        Place(508, 908, 1, 500_000, -500_000);       // a tripod and a deployable tower: kinds of their own, not the stand's
        Place(509, 909, 1, 1_000_000, 1_000_000);
        Place(510, 910, 1, 250_000, 750_000);        // a bait barrel and another bait site: bait sites are told by the row's bait_item: the barrel is kind bait, any other one feeder
        Place(511, 911, 2, -6_420_000, 3_310_000);
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.AddItem(con, 506, 901, 0, null, new JsonObject());                                       // a tent that is not placed
            PlayerRows.AddItem(con, 507, 901, 23, null, O("""{"__position": {"x": 1, "y": 2, "z": 3}}"""));   // a placed one with no reserve
            con.Commit();
        }
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}");
        Assert.Equal(401, (await server.SendAsync("GET", "web.test", "/account/placed", [])).Status);
        var reply = await server.SendAsync("GET", "web.test", "/account/placed", [cookie]);
        Assert.Equal(200, reply.Status);
        var lodge = JsonNode.Parse(Py.DumpBytes(state.LaunchCatalogue()))!["reserves"]!.AsArray().Single(r => (int)r!["id"]! == 2)!["starts"]!.AsArray().Single(s => (int)s!["id"]! == 101)!;
        Eq($$"""
            {"items": [{"id": 501, "reserve": 1, "kind": "tent", "name": "Test Tent", "x": 50, "y": 50},
                       {"id": 502, "reserve": 1, "kind": "treestand", "name": "Test Stand", "x": 0, "y": 100},
                       {"id": 503, "reserve": 1, "kind": "caller", "name": "Caller", "x": 100, "y": 0},
                       {"id": 504, "reserve": 2, "kind": "groundblind", "name": "Test Blind", "x": {{lodge["x"]}}, "y": {{lodge["y"]}}},
                       {"id": 505, "reserve": 1, "kind": "climbing", "name": "Test Climbing Gear", "x": 25, "y": 25},
                       {"id": 508, "reserve": 1, "kind": "tripod", "name": "Test Tripod", "x": 50, "y": 0},
                       {"id": 509, "reserve": 1, "kind": "deployabletower", "name": "Test Tower", "x": 75, "y": 75},
                       {"id": 510, "reserve": 1, "kind": "bait", "name": "Test Barrel", "x": 37.5, "y": 62.5},
                       {"id": 511, "reserve": 2, "kind": "feeder", "name": "Test Feeder", "x": {{lodge["x"]}}, "y": {{lodge["y"]}}},
                       {"id": 512, "reserve": 1, "kind": "waterfowlblind", "name": "Test Waterfowl Blind", "x": 50, "y": 75}]}
            """, JsonNode.Parse(reply.Body));  // the second reserve's map is the square round its starts, so the blind has the lodge's own percent
    }

    [Fact]
    public async Task AReserveAndAPlacedTentOpenTheHuntAndTheGameSpawnsAtTheTent()
    {
        var reply = await Launch("reserve=1&tent=501&time=480", prepare: () => Place(501, 901, 1, 500_000, 500_000));
        Assert.Equal(200, reply.Status);
        Assert.Equal("1:0", Open());  // the hunt is at the reserve's first location number
        var expedition = JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!;  // lodge 0: the game reads reserve 1 from it (lodge / 100)
        Eq("[0, 503.0, 1.0, 497.0, 500, 0, -500, 480]", T(expedition["lodge"], expedition["x"], expedition["y"], expedition["z"], expedition["dir_x"], expedition["dir_y"], expedition["dir_z"], expedition["start_time"]));
        Eq("[0, 503.0]", T(JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!["lodge"], JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!["x"]));  // a second connect of the hunt starts there too

        // the tent is picked up: the hunt starts at its location, which the catalogue does not list, so at the recorded start
        state.HeartbeatReply(ME, Events(O("""{"event": 8, "item": "501", "slot": 0}""")));
        var recorded = JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!;
        Eq("[100, -9150.0]", T(recorded["lodge"], recorded["x"]));
    }

    [Theory]
    [InlineData("reserve=2&tent=501")]                // a tent of another reserve
    [InlineData("reserve=1&tent=502")]                // a stand, not a tent
    [InlineData("reserve=1&tent=999")]                // no item of the player's
    [InlineData("reserve=1&tent=506")]                // a tent that is not placed
    [InlineData("reserve=1&tent=501&lodge=11")]       // two starts
    [InlineData("reserve=1&tent=x")]
    public async Task OnlyAPlacedTentOfThePlayerInThatReserveIsATentStart(string form)
    {
        var reply = await Launch(form, prepare: () =>
        {
            Place(502, 902, 1, 0, 0);  // first: a launch refills the player's ammunition under the next free guids, above 502 and below 506
            Place(501, 901, 1, 500_000, 500_000);
            using var con = state.Store.Open(ME);
            con.Begin();
            PlayerRows.AddItem(con, 506, 901, 0, null, new JsonObject());
            con.Commit();
        });
        Assert.Equal(400, reply.Status);
        Assert.Equal("1:", Open());  // still the hunt the placing opened: nothing new
    }

    [Fact]
    public void LaunchStartWithATentLoctypeStartsAtTheTentAndAnythingElseAtNoStart()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, Catalogue(), LOCALE, TEXTURES);
        Place(501, 901, 1, 500_000, 500_000);
        state.NoteLaunch(ME, "start=501&loctype=TENT02&reserve=1&time=540"u8.ToArray());  // the original sent the item's define as the loctype
        var expedition = JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!;
        Eq("[0, 503.0, 540]", T(expedition["lodge"], expedition["x"], expedition["start_time"]));
        state.NoteLaunch(ME, "start=501&loctype=TENT09&reserve=2"u8.ToArray());  // not placed in reserve 2: no start, as with any start that is nothing
        Assert.Equal("2:", Open());
        Place(13, 901, 1, 0, 0);  // a placed tent whose guid is also a lodge number of its reserve
        state.NoteLaunch(ME, "start=13&loctype=LODGE&reserve=1"u8.ToArray());  // a lodge number, never an item guid
        Assert.Equal("1:13", Open());
    }

    /// <summary>The game loads the reserve of `lodge / 100` and the reply carries the animals of the launch's reserve: a lodge of another reserve (a launcher's map that still had the
    /// previous reserve's start) made the game place animals with no map of where they may go, and it crashed while loading (#1706). The hunt starts at the reserve's first location.</summary>
    [Theory]
    [InlineData("reserve=2&lodge=1", "2:100")]  // the launch map's first state: reserve 2 with lodge 1 of reserve 1
    [InlineData("reserve=5&lodge=100", "5:400")]  // a reserve picked while the map still showed the previous one's lodges
    [InlineData("reserve=2&lodge=101", "2:101")]  // a lodge of the reserve stays
    public async Task ALodgeOfAnotherReserveStartsTheHuntAtTheReservesFirstLocation(string form, string open)
    {
        Assert.Equal(200, (await Launch(form)).Status);
        Assert.Equal(open, Open());
    }

    /// <summary>The connect never pairs the reserve's animals with a lodge the game reads in another reserve: a hunt with no start, an unlisted one, or one opened before #1706 with a
    /// lodge of another reserve starts at the reserve's first location.</summary>
    [Theory]
    [InlineData(2, null, 100)]
    [InlineData(10, 999L, 900)]
    [InlineData(2, 11L, 100)]  // a lodge of reserve 1
    [InlineData(1, 11L, 11)]  // a lodge of the reserve stays
    [InlineData(13, 11L, 11)]  // a reserve with no data of its own gets the sample's animals and keeps its start, never 1200
    [InlineData(0, null, 100)]  // nor -100
    public void TheConnectsLodgeIsInTheHuntsReserve(long reserve, long? location, long lodge)
    {
        var none = """{"populations": []}"""u8.ToArray();
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, Catalogue(), LOCALE, TEXTURES, reserveConnects: new() { [1] = none, [2] = none, [10] = none });
        state.NoteLaunch(ME, Encoding.ASCII.GetBytes($"reserve={reserve}"));
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE expeditions SET location_id = ? WHERE account_id = $a AND end_ts IS NULL", location);
        Assert.Equal(lodge, (long)JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!["lodge"]!);
    }

    // the tent at (x, z) = (500.4, -300.6) metres; the direction is only a ratio, none (0, 0) is north
    [Theory]
    [InlineData(0, 1, 500, -296)]        // north: 4.6 m in front, 0.4 m beside the line
    [InlineData(0, -1, 500, -305)]       // south
    [InlineData(1, 0, 505, -301)]        // east
    [InlineData(-1, 0, 496, -301)]       // west
    [InlineData(1, 1, 503, -297)]        // diagonals: 4.2 to 4.8 m in front, up to 0.7 m beside the line
    [InlineData(1, -1, 503, -304)]
    [InlineData(-1, 1, 497, -298)]
    [InlineData(-1, -1, 497, -304)]
    [InlineData(0, 0, 500, -296)]
    public void ATentStartIsWholeMetresInFrontOfTheTent(double dirX, double dirZ, double x, double z) =>
        Assert.Equal((x, z), State.TentStartSpot(500.4, -300.6, dirX, dirZ));

    [Fact]
    public void ATentStartIsInsideTheInventoryAreaOutsideThePushAndClearOfTheTentForEveryFacingAndPlace()
    {
        // whole numbers, never a zero coordinate (the game then takes the location's start), 3.0 to 4.95 m from the tent, in front of it or well beside it,
        // for places far from and near the axes, and fractions of x and z that vary on their own
        foreach (var (tx, tz) in new[] { (1234.0, -2345.0), (-310.0, 777.0), (-4.4, 100.0), (-4.6, 100.0), (100.0, 3.0), (-1.0, -2.0), (0.3, -0.4), (4.4, -4.4), (-3.0, 5.0) })
            for (var deg = 0; deg < 360; deg++)
                for (var fx = 0; fx < 10; fx += 3)
                    for (var fz = 0; fz < 10; fz += 3)
                    {
                        var (x, z, dx, dz) = (tx + fx / 10.0, tz - fz / 10.0, Math.Sin(deg * Math.PI / 180), Math.Cos(deg * Math.PI / 180));
                        var (sx, sz) = State.TentStartSpot(x, z, dx, dz);
                        var where = $"({x}, {z}) facing {deg}: ({sx}, {sz})";
                        Assert.True(Math.Round(sx) == sx && Math.Round(sz) == sz && sx != 0 && sz != 0, where);
                        var (ahead, side, away) = ((sx - x) * dx + (sz - z) * dz, Math.Abs((sz - z) * dx - (sx - x) * dz), Math.Sqrt((sx - x) * (sx - x) + (sz - z) * (sz - z)));
                        Assert.True(away is >= 3.0 and <= 4.95, where + $" away {away}");  // beyond the 2 m push radius, inside the 5 m inventory area
                        Assert.True(ahead >= 3.95 || side >= 2.1, where + $" ahead {ahead} side {side}");  // clear of the tent's walls
                    }
    }

    [Fact]
    public void ATentStartNextToAnAxisKeepsBothCoordinatesNotZeroAndInsideTheArea()
    {
        // east of a tent at (-4.4, 100): the nearest whole metre is x = 0, which the game does not read as a pose; x = 1 is 5.4 m away, outside the inventory area
        var (x, z) = State.TentStartSpot(-4.4, 100, 1, 0);
        Assert.True(x != 0 && z != 0);
        Assert.InRange(Math.Sqrt((x + 4.4) * (x + 4.4) + (z - 100) * (z - 100)), 3.0, 4.95);
    }

    [Fact]
    public async Task ATentWithNoDirectionStartsInFrontOfItToo()
    {
        var reply = await Launch("reserve=1&tent=501&time=480", prepare: () => Place(501, 901, 1, 500_000, 500_000, direction: ""));
        Assert.Equal(200, reply.Status);
        var expedition = JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!;
        var (x, z) = ((double)expedition["x"]!, (double)expedition["z"]!);
        Assert.InRange(Math.Sqrt((x - 500) * (x - 500) + (z - 500) * (z - 500)), 3.95, 4.99);  // not the tent's centre, which the game pushes 6 m from
        Assert.Equal((x, z), ((double)JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!["x"]!, (double)JsonNode.Parse(state.ConnectReply(ME))!["expedition"]!["z"]!));
    }

    [Theory]
    [InlineData("0.50.0", "HunterResurgence-Launcher/0.49.9", 400)]  // below
    [InlineData("0.50.0", "HunterResurgence-Launcher/0.9.0", 400)]  // a text comparison would order 0.9.0 above 0.50.0
    [InlineData("0.50.0", "HunterResurgence-Launcher/0.50.0", 200)]  // equal
    [InlineData("0.50.0", "HunterResurgence-Launcher/0.50.0-test.7", 200)]  // the numeric core counts
    [InlineData("0.50.0", "HunterResurgence-Launcher/0.50.1", 200)]  // above
    [InlineData("0.50.0", null, 400)]  // a launcher before 0.41.1 names no version
    [InlineData("0.50.0", "Mozilla/5.0 (X11) Firefox/120.0", 400)]
    [InlineData(null, null, 200)]  // unset: every launcher, named or not
    [InlineData(null, "HunterResurgence-Launcher/0.1.0", 200)]
    public async Task AHuntStartsOnlyFromALauncherOfTheMinimumVersionOrAbove(string? minimum, string? agent, int status)
    {
        var reply = await Launch("reserve=1&lodge=11&time=480&loadout=0", agent: agent, prepare: () => state.MinLauncher = minimum is null ? null : Version.Parse(minimum));
        Assert.Equal(status, reply.Status);
        Assert.Equal(status == 400 ? "launcher_too_old" : null, (string?)JsonNode.Parse(reply.Body)!["error"]);
        Assert.Equal(status == 200 ? "1:11" : "", Open());  // a refused start opens no hunt
    }

    [Fact]
    public void TheTentColumnIsAddedToAnOlderDatabase()
    {
        var file = Path.Combine(tmp, "v20.db");
        var store = new Store(file);
        store.CreateAccount(5, "old", new JsonObject());
        using (var con = store.Open())
        {
            con.Exec("ALTER TABLE expeditions DROP COLUMN tent");
            con.Exec("PRAGMA user_version = 20");
        }
        using var check = new Store(file).Open();
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'tent'"));
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
    }
}
