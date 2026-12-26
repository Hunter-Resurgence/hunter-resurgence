using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The presents of a seasonal event (#1977): the connect places them, a pickup pays by colour, the missions count pickups, the community's tiers give each qualified contributor their gift once.</summary>
public class PresentsTests : StateTestBase
{
    const long B = 8, C = 9;

    // made-up numbers: 2 to qualify, two tiers at 3 and 5 pickups of the community (the divisor is 1 here); item 901 may be owned once
    const string EventJson = """
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [1], "items": [10], "community": [],
           "presents": {"label": "Test present", "qualify": 2,
             "types": {"1032": {"colour": "Green", "count": 100, "gm": 10}, "1034": {"colour": "Red", "count": 200, "gm": 8}, "1037": {"colour": "Golden", "alias": "gold", "count": 50, "gm": 60, "em": 2}},
             "tiers": [{"level": 1, "min": 3, "items": [901]}, {"level": 2, "min": 5, "items": [901]}]}}}}
        """;
    static readonly Facts EventFacts = Facts.Parse(EventJson);

    /// <summary>The event as one with content: a coat only a game with the event's content shows (its connect to any other game is the one without the event).</summary>
    static readonly Facts WithContent = Facts.Parse(EventJson.Replace("\"events\"", "\"content_coats\": {\"18\": {\"event\": \"season\", \"base_texture\": \"reindeer.dds\", \"coats\": [83]}}, \"events\""));

    /// <summary>EventFacts with `reserves` (raw JSON: "all", a list, or a bad shape) in the presents.</summary>
    static Facts PresentsOn(string reserves) => Facts.Parse("""
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [1], "items": [10], "community": [],
           "presents": {"label": "Test present", "qualify": 2, "reserves": RESERVES,
             "types": {"1032": {"colour": "Green", "count": 100, "gm": 10}, "1034": {"colour": "Red", "count": 200, "gm": 8}, "1037": {"colour": "Golden", "alias": "gold", "count": 50, "gm": 60, "em": 2}},
             "tiers": [{"level": 1, "min": 3, "items": [901]}, {"level": 2, "min": 5, "items": [901]}]}}}}
        """.Replace("RESERVES", reserves));

    static readonly DateTimeOffset Start = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);

    static JsonObject Connect()
    {
        var connect = CONNECT;
        connect["collectables"] = JsonNode.Parse("""
            [{"id": 1032, "define": "CHRISTMAS_PRESENT_GREEN", "extra": {"count_per_area": 0}}, {"id": 1033, "define": "CHRISTMAS_PRESENT_BLUE", "extra": {"count_per_area": 0}},
             {"id": 1034, "define": "CHRISTMAS_PRESENT_RED", "extra": {"count_per_area": 0}}, {"id": 1037, "define": "CHRISTMAS_PRESENT_GOLD", "extra": {"count_per_area": 0}},
             {"id": 2000, "define": "ANTLER_WHITETAIL_DEER", "extra": {"count_per_area": 75}}]
            """);
        return connect;
    }

    /// <summary>The same facts with a second tier of two items (901 and 903), as the real third tier has.</summary>
    static readonly Facts TwoItems = Facts.Parse("""
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [1], "items": [10], "community": [],
           "presents": {"label": "Test present", "qualify": 2,
             "types": {"1032": {"colour": "Green", "count": 100, "gm": 10}, "1034": {"colour": "Red", "count": 200, "gm": 8}},
             "tiers": [{"level": 1, "min": 3, "items": [901]}, {"level": 2, "min": 5, "items": [901, 903]}]}}}}
        """);

    /// <summary>The same facts with the first tier's item changed to one the catalogue lacks (902).</summary>
    static readonly Facts MissingGift = Facts.Parse("""
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [1], "items": [10], "community": [],
           "presents": {"label": "Test present", "qualify": 2,
             "types": {"1032": {"colour": "Green", "count": 100, "gm": 10}},
             "tiers": [{"level": 1, "min": 3, "items": [902]}, {"level": 2, "min": 5, "items": [901]}]}}}}
        """);

    // moved: the event setting of the server is none (the next event's switch), on the database of an earlier State
    // yearOffset: the event comes back that many days later under the same name
    State New(int[]? reserves = null, int divisor = 1, string db = "state.db", bool started = true, string[]? titles = null, JsonObject? rules = null, Facts? facts = null, bool moved = false, int yearOffset = 0)
    {
        var app = APP;
        app["items"]!.AsArray().Add(JsonNode.Parse("""{"id": 903, "name": "Test Mittens", "description": "Warm.", "define": "TEST_MITTENS", "type": 4, "group": 13, "cat": 4, "client_type": 4, "image": "test_mittens", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0, 1, 11], "capacity": 0, "weight": 500}, "price": 10, "silver_price": 1000, "notbuyable": 0, "ownLimit": 1}"""));
        app["items"]!.AsArray().Add(JsonNode.Parse("""{"id": 901, "name": "Test Beanie", "description": "Warm.", "define": "TEST_BEANIE", "type": 4, "group": 13, "cat": 4, "client_type": 4, "image": "test_beanie", "variationname": null, "units": null, "fit": {}, "inventory": {"slots": [0, 1, 11], "capacity": 0, "weight": 500}, "price": 10, "silver_price": 1000, "notbuyable": 0, "ownLimit": 1}"""));
        titles ??= ["Find 2 Red presents", "Find a Golden Present", "Find three presents"];
        app["missions"] = JsonNode.Parse($$"""[{"id": 1, "title": "Personal", "dependencies": [], "rewards": [{"text": "50 gm$"}], "objectives": [{{string.Join(", ", titles.Select((t, i) => $$"""{"id": {{i}}, "title": "{{t}}"}"""))}}]}]""");
        var s = new State(Path.Combine(tmp, db), Py.DumpBytes(Connect()), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: facts ?? EventFacts, missionRules: rules,
                          seasonal: moved ? null : new("season", "SEASON", reserves ?? [1], Start.AddDays(yearOffset), Start.AddDays(yearOffset + 10)))
        { CommunityDivisor = divisor };
        s.Clock = () => Start.AddDays(yearOffset).ToUnixTimeSeconds() + (started ? 3600 : -3600);
        if (moved)
            return s;
        if (!s.Store.AccountExists(B))
            s.CreateAccount(B, "second");
        if (!s.Store.AccountExists(C))
            s.CreateAccount(C, "third");
        return s;
    }

    JsonArray Hb(long account, params JsonNode[] events) => Reply(state.HeartbeatReply(account, Events(events)))["updates"]!.AsArray();

    static JsonNode Pickup(int id, int type, int x = 1, int z = 3) => O($$"""{"event": 24, "collectable_id": {{id}}, "type": {{type}}, "x": {{x}}, "y": 2, "z": {{z}}, "scale": 100}""");

    string Counts(long account, string? session) => string.Join(",", Reply(state.ConnectReply(account, session))["collectables"]!.AsArray().Select(c => $"{c!["id"]}={c["extra"]!["count_per_area"]}"));

    string Counts(long account) => Counts(account, null);

    double Gm(long account) => state.Wallet(account)["gm"]!.GetValue<double>();

    long Rows(long account, string summary) => state.WalletPage(account, "gm", 0).Count(r => (string)r!["summary"]! == summary);

    long Owned(long account, int item)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = ?", item)!;
    }

    string Toasts(long account) => string.Join("|", Hb(account).Where(u => (long)u!["update"]! == 3).Select(u => (string)u!["text"]!));

    [Fact]
    public void TestTheConnectPlacesThePresentsOnlyForAHuntThatPlaysTheEventOnItsReserve()
    {
        state = New();
        Assert.Equal("1032=100,1033=0,1034=200,1037=50,2000=75", Counts(ME));  // the colours the event lists; the blue row it does not, and the antler, stay as the install sent them

        state = New(reserves: [3], db: "off-reserve.db");
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Counts(ME));

        state = New(started: false, db: "not-started.db");
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Counts(ME));

        state = New(db: "opted-out.db");
        state.Store.SetPlaysEvents(B, false);
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Counts(B));

        // a hunt decided without the event keeps none when the event starts under it
        var early = true;
        state = New(db: "decided.db");
        state.Clock = () => Start.ToUnixTimeSeconds() + (early ? -3600 : 3600);
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Counts(ME));
        early = false;
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Counts(ME));
    }

    string Launched(long account, bool? reported)
    {
        var session = state.Store.CreateToken(account, launch: Store.NewLaunch());
        if (reported is { } ok) state.SetSpeciesContent(account, session, ok);
        return session;
    }

    [Fact]
    public void TestAGameWithoutTheContentKeepsThePresentsOnAReserveTheEventDoesNotRunOn()
    {
        var facts = Facts.Parse(EventJson.Replace("\"events\"", "\"content_coats\": {\"18\": {\"event\": \"season\", \"base_texture\": \"reindeer.dds\", \"coats\": [83]}}, \"events\"").Replace("\"qualify\": 2,", "\"qualify\": 2, \"reserves\": \"all\","));
        state = New(reserves: [3], facts: facts);  // the hunt is on reserve 0: the event's content is for reserve 3 only
        Assert.Equal("1032=100,1033=0,1034=200,1037=50,2000=75", Counts(ME, Launched(ME, null)));
    }

    [Fact]
    public void TestAGameWithoutTheEventsContentGetsNoEventAndSoNoPresents()
    {
        state = New(facts: WithContent);
        string Placed(long account, bool? reported) => Counts(account, Launched(account, reported));
        Assert.Equal("1032=100,1033=0,1034=200,1037=50,2000=75", Placed(ME, true));
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Placed(B, false));  // its launcher's fixes failed
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Placed(C, null));  // no report at all
        Assert.Null(Reply(state.ConnectReply(B, Launched(B, false)))["ingame_event"]);
        Assert.Equal("season", (string?)Reply(state.ConnectReply(ME, Launched(ME, true)))["ingame_event"]!["name"]);  // a game that reported its content
    }

    [Fact]
    public void APresentOfAShadowedHuntIsInItsHuntersCountAndNotInTheCommunitys()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032));
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE expeditions SET shadowed = 1 WHERE account_id = $a");
        (long, long) Panel()
        {
            var presents = state.EventPanel(ME)!["presents"]!;
            return ((long)presents["own"]!, (long)presents["community"]!);
        }
        Assert.Equal((1L, 1L), Panel());
        state.Store.Filter(true);
        Assert.Equal((1L, 0L), Panel());
        state.Store.Filter(false);
        Assert.Equal((1L, 1L), Panel());
    }

    [Fact]
    public void TestAPickupToastSpeaksTheLaunchLanguageAndStaysEnglishWithoutTexts()
    {
        state = New();
        state.Texts = new([], new() { ["fr"] = new() { ["toast.present"] = "Cadeau ({0}) : {1}.{2}", ["colour.Green"] = "Vert", ["toast.stand.below"] = " Vos cadeaux : {0} sur {1}." } });
        state.ConnectReply(ME);
        state.NoteLanguage(ME, "fr_FR");
        Hb(ME, Pickup(1, 1032));
        Assert.Contains("Cadeau (Vert) : 10 gm$. Vos cadeaux : 1 sur 2.", Toasts(ME));
        state.NoteLanguage(ME, "de_DE");  // no German text: the English toast
        Hb(ME, Pickup(2, 1032));
        Assert.Contains("Green present: 10 gm$. Your presents: 2 - you share in the community gifts now!", Toasts(ME));
    }

    [Fact]
    public void TestAPresentPickupShowsItsRewardInTheLanguageAndAnAntlerKeepsItsNumber()
    {
        state = New();
        state.Texts = new([], new() { ["fr"] = new() { ["toast.and"] = " et " } });
        state.ConnectReply(ME);
        state.NoteLanguage(ME, "fr_FR");
        string Shown(JsonArray updates, int id) => (string)updates.Single(u => (long)u!["update"]! == 7 && (long)u["collectable_id"]! == id)!["score"]!;
        Assert.Equal("60 gm$ et 2 em$", Shown(Hb(ME, Pickup(1, 1037)), 1));  // a golden one: update 7 says the reward, not points
        state.NoteLanguage(ME, "en_US");
        Assert.Equal("10 gm$", Shown(Hb(ME, Pickup(2, 1032)), 2));
        var gm = Gm(ME);
        var resent = Hb(ME, Pickup(2, 1032));  // the same pickup resent: the same text, no second payment, no second toast
        Assert.Equal("10 gm$", Shown(resent, 2));
        Assert.Equal(gm, Gm(ME));
        Assert.DoesNotContain(resent, u => (long)u!["update"]! == 15);
        Assert.DoesNotContain("present:", Toasts(ME));  // the toast of the first payment came with that reply; a resend queues none
        var antler = Shown(Hb(ME, O("""{"event": 36, "collectable_id": 3, "species_id": 0, "antlers_score_percentage": 0.5}""")), 3);
        Assert.True(double.TryParse(antler, System.Globalization.CultureInfo.InvariantCulture, out _), antler);
    }

    [Fact]
    public void TestAPickupPaysItsColourOnceAndADayHasNoLimit()
    {
        state = New();
        state.ConnectReply(ME);
        var gm = Gm(ME);
        var first = Hb(ME, Pickup(1, 1032));
        Assert.Equal(gm + 10, Gm(ME));
        Assert.Contains(first, u => (long)u!["update"]! == 15 && (string)u["type"]! == "gm");
        Assert.Contains("Green present: 10 gm$. Your presents: 1 of 2.", Toasts(ME));
        Assert.Equal(1, Rows(ME, "Test present (Green)"));

        Hb(ME, Pickup(1, 1032));  // the game repeats an event until update 7 answers it: the same pickup counts once
        Assert.Equal(gm + 10, Gm(ME));
        Assert.Equal(1, Rows(ME, "Test present (Green)"));

        var em = state.Wallet(ME)["em"]!.GetValue<double>();
        Hb(ME, Pickup(2, 1037));  // a golden one pays gm$ and em$; it is the second present, which qualifies
        Assert.Contains("Golden present: 60 gm$ and 2 em$. Your presents: 2 - you share in the community gifts now!", Toasts(ME));
        Assert.Equal(gm + 70, Gm(ME));
        Assert.Equal(em + 2, state.Wallet(ME)["em"]!.GetValue<double>());
        Assert.Equal(1, Rows(ME, "Test present (Golden)"));

        Hb(ME, Pickup(3, 1034));
        Assert.Equal(gm + 78, Gm(ME));
        for (var n = 4; n <= 121; n++) Hb(ME, Pickup(n, 1034));  // the 121st pickup of the day pays like the first
        Assert.Equal(gm + 78 + 118 * 8 + 400, Gm(ME));  // the 121 pickups also open the second tier, whose beanie ME owns already: 400 gm$
        Hb(ME, Pickup(121, 1034));  // and only once
        Assert.Equal(gm + 78 + 118 * 8 + 400, Gm(ME));
    }

    [Fact]
    public void TestAPickupOfATypeTheConnectDidNotPlaceOrInAHuntWithoutThePresentsPaysNothing()
    {
        state = New();
        var gm = Gm(ME);
        Hb(ME, Pickup(1, 1032));  // no connect: the hunt has no decision
        Assert.Equal(gm, Gm(ME));
        state.ConnectReply(ME);
        Hb(ME, Pickup(2, 1033));  // blue: the event does not list it
        Hb(ME, O("""{"event": 24, "collectable_id": 3, "type": 9, "x": 1, "y": 2, "z": 3, "scale": 100}"""));  // another collectable
        Assert.Equal(gm, Gm(ME));
        state.Clock = () => Start.AddDays(11).ToUnixTimeSeconds();  // the event is over: the hunt that was placed while it ran still pays until it ends
        Hb(ME, Pickup(4, 1032));
        Assert.Equal(gm + 10, Gm(ME));
    }

    [Fact]
    public void TestAResentPickupPaysNothingEvenWhenTheReconnectOpenedAnotherHunt()
    {
        state = New();
        state.ConnectReply(ME);
        var gm = Gm(ME);
        Hb(ME, Pickup(1, 1032));  // paid, but the reply never reached the game
        Assert.Equal(gm + 10, Gm(ME));
        var now = state.Clock();
        state.Clock = () => now + 600;  // the next connect is after the heartbeat timeout: it closes that hunt and opens another, placed again
        state.ConnectReply(ME);
        Assert.Equal(2L, Hunts());  // another hunt, placed again
        Hb(ME, Pickup(1, 1032));  // the game sends the same event again
        Assert.Equal(gm + 10, Gm(ME));
        Assert.Equal(1, Rows(ME, "Test present (Green)"));
        Assert.Equal(1L, (long)state.EventPanel(ME)!["presents"]!["own"]!);

        long Hunts() { using var con = state.Store.Open(ME); return (long)con.Scalar("SELECT COUNT(*) FROM present_hunts WHERE account_id = $a")!; }
    }

    [Fact]
    public void TestAResentPickupInAHuntWithoutPresentsGetsTheRewardTextAndPaysNothing()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032));
        var gm = Gm(ME);
        state = New(reserves: [2]);  // the reserve the presents do not cover: the next hunt is not placed
        var now = state.Clock();
        state.Clock = () => now + 600;
        state.ConnectReply(ME);
        var resent = Hb(ME, Pickup(1, 1032));
        Assert.Equal("10 gm$", (string)resent.Single(u => (long)u!["update"]! == 7)!["score"]!);
        Assert.Equal(gm, Gm(ME));
        Assert.DoesNotContain(resent, u => (long)u!["update"]! == 15);
        Assert.DoesNotContain("present:", Toasts(ME));  // the toast of the first payment came with that reply; a resend queues none
    }

    [Fact]
    public void TestANewPresentThatTakesAnIdUsedBeforeAtAnotherPlacePaysAfterARestartInTheHunt()
    {
        state = New();
        state.ConnectReply(ME);
        var gm = Gm(ME);
        Hb(ME, Pickup(1, 1032));
        state.ConnectReply(ME);  // the game restarted inside the hunt and numbers its pickups from the start
        using (var con = state.Store.Open(ME))
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM present_hunts WHERE account_id = $a"));  // the same hunt
        Hb(ME, Pickup(1, 1032, x: 50));
        Assert.Equal(gm + 20, Gm(ME));
        Hb(ME, Pickup(1, 1032, x: 50));  // and a resend of it pays nothing
        Assert.Equal(gm + 20, Gm(ME));
        Assert.Equal(2L, (long)state.EventPanel(ME)!["presents"]!["own"]!);
    }

    [Fact]
    public void TestThePickupsOfTheGamesRestartsAndRecreatedPresentsPayOnceEach()
    {
        // what the live game does (checked on the installed client): ids restart from 0 after a restart inside the hunt, with a new seed and new positions; walking away and back
        // makes the presents nobody picked again with new ids at the same places; positions are whole metres
        state = New();
        state.ConnectReply(ME);
        var gm = Gm(ME);
        Hb(ME, Pickup(3, 1032, x: 8411, z: -3692), Pickup(6, 1034, x: 8300, z: -3794));  // the first run: 10 + 8
        Assert.Equal(gm + 18, Gm(ME));
        state.ConnectReply(ME);  // restart in the same hunt
        Hb(ME, Pickup(3, 1037, x: 8366, z: -3815), Pickup(6, 1032, x: 8500, z: -3500));  // the same ids, other types and places: 60 + 10
        Assert.Equal(gm + 88, Gm(ME));
        Hb(ME, Pickup(3, 1037, x: 8366, z: -3815));  // a resend of one: nothing
        Assert.Equal(gm + 88, Gm(ME));
        Hb(ME, Pickup(26, 1034, x: 8478, z: -3619));  // a present that was re-created by walking away and back (ids 8, 26, 47 at one place), picked as id 26: paid once
        Assert.Equal(gm + 96 + 400, Gm(ME));  // the fifth pickup opens the second tier too, whose beanie ME owns already: 400 gm$
        Hb(ME, Pickup(26, 1034, x: 8478, z: -3619));
        Assert.Equal(gm + 96 + 400, Gm(ME));
        Assert.Equal(5L, (long)state.EventPanel(ME)!["presents"]!["own"]!);
    }

    [Fact]
    public void TestAHuntPlacedBeforeTheSettingMovedOnKeepsPayingByItsOwnEvent()
    {
        state = New();
        state.ConnectReply(ME);
        state = New(db: "state.db", moved: true);  // the operator switched the event setting to none, the hunt goes on
        var gm = Gm(ME);
        Hb(ME, Pickup(1, 1032));
        Assert.Equal(gm + 10, Gm(ME));
        Assert.Contains("Green present: 10 gm$.", Toasts(ME));
    }

    [Fact]
    public void TestTheEventComingBackNextYearUnderTheSameNameCountsFromZero()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1032));  // the first tier, given at the next heartbeat
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));
        state = New(db: "state.db", yearOffset: 365);
        var panel = state.EventPanel(ME)!["presents"]!;
        Assert.Equal((0L, 0L), ((long)panel["own"]!, (long)panel["community"]!));
        state.ConnectReply(ME);
        var gm = Gm(ME);
        Hb(ME, Pickup(1, 1032));  // the same id at the same place: another year's present
        Assert.Equal(gm + 10, Gm(ME));
        Assert.Equal(1L, (long)state.EventPanel(ME)!["presents"]!["own"]!);
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));  // below qualify: nothing is given from the first year's tiers again
    }

    [Fact]
    public void TestAnObjectiveWithAndBetweenTwoColoursIsReadAndMet()
    {
        state = New(titles: ["Pick up 2 Red and Green presents"]);
        state.ConnectReply(ME);
        Assert.Contains(state.RuleLines(), l => l.EndsWith("=> pickup; presents: Green, Red x2"));
        state.MissionCall(ME, "activate_all_available", []);
        string Done() => string.Join(",", state.WebMissions(ME)!["missions"]![0]!["objectives_done"]!.AsArray().Select(d => (bool)d!));
        Hb(ME, Pickup(1, 1037));
        Assert.Equal("False", Done());  // a golden one is no red or green
        Hb(ME, Pickup(2, 1034));
        Assert.Equal("False", Done());
        Hb(ME, Pickup(3, 1032));
        Assert.Equal("True", Done());
    }

    [Fact]
    public void TestThePresentTablesHaveNoForeignKeyAndAStartAndADeletionDropTheRowsOfAnIdNoAccountHas()
    {
        state = New();
        state.ConnectReply(B);
        Hb(B, Pickup(1, 1032));
        using (var con = state.Store.Open(ME))
        {
            foreach (var table in new[] { "present_hunts", "present_pickups", "present_prizes" })
                Assert.Equal(0L, con.Scalar($"SELECT COUNT(*) FROM pragma_foreign_key_list('{table}')"));  // an older server after a rollback does not know them, and its restore would fail at commit
            con.Exec("INSERT INTO present_pickups (account_id, hunt, collectable, event, type, event_id) VALUES (987654321, 1, '[1,1032,1,2,3]', 'season@1', 1032, 1)");  // an older server's restore moved the account
        }
        _ = new Store(Path.Combine(tmp, "state.db"), null, upkeep: false);
        using (var con = state.Store.Open(ME))
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM present_pickups"));
        state.Store.DeleteAccount(B);
        using (var con = state.Store.Open(ME))
            Assert.Equal((0L, 0L), ((long)con.Scalar("SELECT COUNT(*) FROM present_pickups")!, (long)con.Scalar("SELECT COUNT(*) FROM present_hunts")!));
    }

    [Fact]
    public void TestAConnectAfterTheEventsEndPlacesNoPresent()
    {
        state = New();
        state.Clock = () => Start.AddDays(11).ToUnixTimeSeconds();
        Assert.Equal("1032=0,1033=0,1034=0,1037=0,2000=75", Counts(ME));
    }

    [Fact]
    public void TestAMissionObjectiveAboutPresentsCompletesOnTheRightPickups()
    {
        state = New();
        state.ConnectReply(ME);
        Assert.Contains(state.RuleLines(), l => l.EndsWith("=> pickup; presents: Red x2"));
        Assert.Contains(state.RuleLines(), l => l.EndsWith("=> pickup; presents: Golden x1"));
        Assert.Contains(state.RuleLines(), l => l.EndsWith("=> pickup; presents: any x3"));
        string Done() => string.Join(",", state.WebMissions(ME)!["missions"]![0]!["objectives_done"]!.AsArray().Select(d => (bool)d!));
        state.MissionCall(ME, "activate_all_available", []);  // their progress counts from here
        Assert.Equal("False,False,False", Done());
        Hb(ME, Pickup(1, 1034));
        Assert.Equal("False,False,False", Done());
        Hb(ME, Pickup(1, 1034));  // a repeat is no second present
        Assert.Equal("False,False,False", Done());
        Hb(ME, Pickup(2, 1032));
        Assert.Equal("False,False,False", Done());
        Hb(ME, Pickup(3, 1034));
        Assert.Equal("True,False,False", Done());  // the third present also meets the third objective, but a pickup finishes one objective
        Hb(ME, Pickup(4, 1037));
        Assert.Equal("True,True,False", Done());
        Hb(ME, Pickup(5, 1032));
        Assert.Equal("True,True,True", Done());
    }

    // the window says where the presents lie (#2040): the event's reserves, an empty list for every reserve
    [Fact]
    public void TestThePanelNamesTheReservesOfThePresents()
    {
        state = New();
        int[] Shown() => System.Text.Json.JsonSerializer.Deserialize<int[]>(state.EventPanel(ME)!["presents"]!["reserves"]!.ToJsonString())!;
        Assert.Equal(state.Seasonal!.Reserves, Shown());  // no list in the facts: the event's own
        state = New(reserves: [3], facts: PresentsOn("\"all\""), db: "all.db");
        Assert.Empty(Shown());  // "all" is every map
        state = New(reserves: [3], facts: PresentsOn("[0, 1]"), db: "listed.db");
        Assert.Equal([0, 1], Shown());  // the facts' list first
    }

    [Fact]
    public void TestAResentPickupFinishesNoSecondObjective()
    {
        state = New(titles: ["Find a present", "Find a present"]);
        state.ConnectReply(ME);
        state.MissionCall(ME, "activate_all_available", []);
        string Done() => string.Join(",", state.WebMissions(ME)!["missions"]![0]!["objectives_done"]!.AsArray().Select(d => (bool)d!));
        Hb(ME, Pickup(1, 1032));
        Hb(ME, Pickup(1, 1032));  // the game resends the event until update 7 answers it: another event row of the same pickup
        Assert.Equal("True,False", Done());
        Hb(ME, Pickup(2, 1032));
        Assert.Equal("True,True", Done());
    }

    [Fact]
    public void TestThePickupRuleOfTheOperatorsFileReadsBackAndCountsLikeTheTitle()
    {
        var rules = JsonNode.Parse("""{"1/0": "pickup; presents: Green, Red x2"}""")!.AsObject();
        state = New(titles: ["Find 2 Red presents"], rules: rules);
        Assert.Contains(state.RuleLines(), l => l.Contains("(override)") && l.EndsWith("=> pickup; presents: Green, Red x2"));
        state.ConnectReply(ME);
        state.MissionCall(ME, "activate_all_available", []);
        Hb(ME, Pickup(1, 1032));
        Hb(ME, Pickup(2, 1034));
        Assert.True((bool)state.WebMissions(ME)!["missions"]![0]!["objectives_done"]![0]!);
        Assert.Throws<InvalidDataException>(() => New(titles: ["Find 2 Red presents"], rules: JsonNode.Parse("""{"1/0": "pickup; presents: Pink"}""")!.AsObject(), db: "bad.db"));
        Assert.Throws<InvalidDataException>(() => New(titles: ["Find 2 Red presents"], rules: JsonNode.Parse("""{"1/0": "harvest; presents: Red"}""")!.AsObject(), db: "bad2.db"));
    }

    [Fact]
    public void TestATitleWithAnUnknownWordIsNeverMet()
    {
        state = New(titles: ["Find 2 Red presents near the lodge"]);
        Assert.Contains(state.RuleLines(), l => l.Contains("not understood, left over: near lodge"));
    }

    [Fact]
    public void TestAGiftWhoseNameTheToastFontCannotDrawIsNamedInEnglishInTheTranslatedSentence()
    {
        state = New();
        state.Texts = new([], new() { ["tr"] = new() { ["toast.gift"] = "{0} hediyesi {1}: {2}.", ["toast.refund"] = "{1} sende var: {0} gm$", ["label.Test present"] = "Test arma\u011Fan\u0131" } });
        state.ItemTexts = new(new([], new() { ["tr"] = new() { ["i901.name"] = "Test Atk\u0131s\u0131" } }));
        state.ConnectReply(ME);
        state.NoteLanguage(ME, "tr_TR");
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));  // the first tier
        Assert.Contains("Test present hediyesi 1: Test Beanie.", Toasts(ME));
        Hb(ME, Pickup(4, 1034), Pickup(5, 1034));  // the second tier: the beanie owned is paid back
        Assert.Contains("Test present hediyesi 2: Test Beanie sende var: 400 gm$.", Toasts(ME));
    }

    /// <summary>#2510: a gift owned already pays back 40 % of the regular gm$ price `store_items` set, also while a sale runs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // a 90 % sale on it
    public void TestAGiftOwnedAlreadyPaysBackByTheRegularPriceInForce(bool sale)
    {
        state = New();
        Assert.Single(state.StoreItemsReport(JsonNode.Parse("""{"items": {"901": {"gm": 500}}}""")),
            l => l.StartsWith("  present gift (", StringComparison.Ordinal) && l.EndsWith("): 200 gm$ when the player owns it already", StringComparison.Ordinal));
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));  // the first tier: the beanie
        state.LoadStoreItems(JsonNode.Parse("""{"items": {"901": {"gm": 500}}}"""));
        if (sale)
            state.LoadStoreSales(JsonNode.Parse("""[{"name": "Most", "from": "2000-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": 90, "currencies": ["gm"], "items": [901]}]"""));

        Hb(ME, Pickup(4, 1034), Pickup(5, 1034));  // the second tier: the beanie once more

        Assert.Equal(200.0, state.WalletPage(ME, "gm", 0).Single(r => (string)r!["summary"]! == "Test present gift (Test Beanie)")!["amount"]!.GetValue<double>());
    }

    [Fact]
    public void TestATierPassedGivesEachQualifiedContributorItsItemOnceAndTheSellBackFallbackWhenOwned()
    {
        state = New();
        foreach (var a in new[] { ME, B, C }) state.ConnectReply(a);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));  // 3 paid: the first tier (3), ME has 3 of his own
        Assert.Equal(1, Owned(ME, 901));
        Assert.Contains("Test present gift 1: Test Beanie.", Toasts(ME));
        Hb(B, Pickup(1, 1032));  // 4 in all; B has 1 of his own: under the 2 to qualify
        Hb(B);
        Assert.Equal(0, Owned(B, 901));
        Hb(C, Pickup(1, 1032), Pickup(2, 1032));  // 6 in all: both tiers; C is qualified
        Assert.Equal(1, Owned(C, 901));
        Assert.Equal(1, Rows(C, "Test present gift (Test Beanie)"));  // the second tier's beanie is one more than he may own: 40 % of 1,000 gm$
        Assert.Equal(2, Rows(C, "Test present (Green)"));
        Hb(B, Pickup(2, 1034));  // B has 2 of his own now: both gifts
        Assert.Equal(1, Owned(B, 901));
        Assert.Equal(1, Rows(B, "Test present gift (Test Beanie)"));
        Hb(ME);  // ME had the first tier's: the second is a beanie he owns, paid 400 gm$
        Assert.Equal(1, Owned(ME, 901));
        Assert.Equal(1, Rows(ME, "Test present gift (Test Beanie)"));
        var (me, b, c) = (Gm(ME), Gm(B), Gm(C));
        foreach (var a in new[] { ME, B, C }) { Hb(a); Hb(a); }  // a second pass gives nothing
        Assert.Equal((me, b, c), (Gm(ME), Gm(B), Gm(C)));
        Assert.Equal(1L, Owned(ME, 901));
    }

    [Fact]
    public void TestThePresentsListOfTheFactsDecidesTheReservesNotTheEventsOwn()
    {
        const string None = "1032=0,1033=0,1034=0,1037=0,2000=75", Placed = "1032=100,1033=0,1034=200,1037=50,2000=75";
        // the event is on reserve 3, the hunt (ME) on reserve 1
        state = New(reserves: [3], db: "absent.db");
        Assert.Equal(None, Counts(ME));
        state = New(reserves: [3], facts: PresentsOn("\"all\""), db: "all.db");
        Assert.Equal(Placed, Counts(ME));
        state = New(reserves: [3], facts: PresentsOn("[0, 1]"), db: "listed.db");
        Assert.Equal(Placed, Counts(ME));
        state = New(reserves: [1], facts: PresentsOn("[2]"), db: "lacking.db");  // the list replaces the event's own reserves
        Assert.Equal(None, Counts(ME));

        // the window, the player's setting and the hunt's start still gate it
        state = New(reserves: [3], facts: PresentsOn("\"all\""), started: false, db: "early.db");
        Assert.Equal(None, Counts(ME));
        state = New(reserves: [3], facts: PresentsOn("\"all\""), db: "off.db");
        state.Store.SetPlaysEvents(B, false);
        Assert.Equal(None, Counts(B));
        state = New(reserves: [3], facts: PresentsOn("\"all\""), db: "ended.db");
        state.Clock = () => Start.AddDays(11).ToUnixTimeSeconds();
        Assert.Equal(None, Counts(ME));
    }

    [Fact]
    public void TestAPickupOnAReserveOutsideTheEventPaysOnce()
    {
        state = New(reserves: [3], facts: PresentsOn("\"all\""));
        state.ConnectReply(ME);
        var gm = Gm(ME);
        Hb(ME, Pickup(1, 1032));
        Hb(ME, Pickup(1, 1032));
        Assert.Equal(gm + 10, Gm(ME));
        Assert.Equal(1, Rows(ME, "Test present (Green)"));
    }

    [Theory]
    [InlineData("\"every\"")]
    [InlineData("[]")]
    [InlineData("[-1]")]
    [InlineData("[100]")]
    [InlineData("[4294967299]")]
    [InlineData("3")]
    public void TestAFactsFileWithABadPresentsReservesShapeIsRefused(string reserves) =>
        Assert.Throws<InvalidDataException>(() => PresentsOn(reserves));

    [Fact]
    public void TestAGuestAndHisHostEachPayTheirOwnPickupOnce() => GuestAndHost(New());

    [Fact]
    public void TestAGuestAndHisHostOnAReserveOutsideTheEventEachPayTheirOwnPickupOnce() => GuestAndHost(New(reserves: [3], facts: PresentsOn("\"all\"")));

    void GuestAndHost(State started)
    {
        state = started;
        state.Store.SetPlaysEvents(B, false);  // the guest follows the host's decision, whatever his own setting is
        var session = state.Store.CreateToken(ME, launch: Store.NewLaunch());
        const string Start101 = "start=101&loctype=LODGE";
        state.HostGame(ME, session, Encoding.UTF8.GetBytes($"{Start101}&name=Camp&max_players=3"));
        state.ConnectReply(ME, session, "203.0.113.1");
        state.HeartbeatReply(ME, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        var join = state.JoinGame(B, Encoding.UTF8.GetBytes($"{Start101}&network_id={game}&loadout_id=0"));
        Assert.Null(join.Error);
        var guestCounts = string.Join(",", Reply(state.ConnectReply(B, join.Session, "203.0.113.2"))["collectables"]!.AsArray().Select(c => $"{c!["id"]}={c["extra"]!["count_per_area"]}"));
        Assert.Equal("1032=100,1033=0,1034=200,1037=50,2000=75", guestCounts);
        var (host, guest) = (Gm(ME), Gm(B));
        Hb(B, Pickup(1, 1032));  // the guest's pickup pays the guest only
        Assert.Equal((host, guest + 10), (Gm(ME), Gm(B)));
        Hb(B, Pickup(1, 1032));
        Hb(ME, Pickup(1, 1034));  // the same collectable id in the host's hunt is the host's own present
        Hb(ME, Pickup(1, 1034));
        Assert.Equal((host + 8, guest + 10), (Gm(ME), Gm(B)));
        Assert.Equal(2L, (long)state.EventPanel(ME)!["presents"]!["community"]!);
    }

    [Fact]
    public void TestARestoreGivesTheGiftsBackOnceAndAKeptWalletKeepsAGiftPaidBackInGm()
    {
        state = New();
        foreach (var a in new[] { ME, B, C }) state.ConnectReply(a);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));  // tier 1: the beanie
        Hb(C, Pickup(1, 1032), Pickup(2, 1032));  // tier 2: ME owns the beanie, so it pays 40 % of its price in gm$
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));
        Assert.Equal(1, Rows(ME, "Test present gift (Test Beanie)"));
        void Reset(bool keepWallet)
        {
            using var con = state.Store.Open(ME);
            con.Begin();
            state.ResetToStart(con, ME, state.Store.HandleOf(ME)!, keepWallet);
            con.Commit();
        }
        long Prizes(string where) { using var con = state.Store.Open(ME); return (long)con.Scalar($"SELECT COUNT(*) FROM present_prizes WHERE account_id = $a {where}")!; }

        Reset(keepWallet: true);  // a revoked claim: the wallet stays, with the 40 % in it
        Assert.Equal(1, Prizes(""));  // only the tier paid in gm$ is kept
        var gm = Gm(ME);
        Hb(ME);
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));  // the first tier's beanie is given back, once
        Assert.Equal(gm, Gm(ME));  // the second tier is not paid again
        Assert.Equal(2, Prizes(""));

        Reset(keepWallet: false);  // a backup that replaces the wallet: both tiers are given again
        Assert.Equal(0, Prizes(""));
        gm = Gm(ME);
        Hb(ME);
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));
        Assert.Equal(2, Prizes(""));
        Assert.Equal(gm + 400, Gm(ME));  // the second beanie pays 40 % of its price again
    }

    [Fact]
    public void TestARestoreFromABackupWithoutAWalletKeepsTheGmPaidBackAndPaysNoTierTwice()
    {
        state = New();
        foreach (var a in new[] { ME, B, C }) state.ConnectReply(a);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));
        Hb(C, Pickup(1, 1032), Pickup(2, 1032));
        Hb(ME);  // the beanie
        Hb(ME);  // tier 2: the beanie is owned, so 40 % of its price in gm$
        var gm = Gm(ME);
        Assert.Equal(2L, Prizes());

        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO event_prizes (event, account_id, level, em, ts) VALUES ('campaign', $a, 1, 150, 1)");  // the campaign's prize, in the wallet the restore keeps
        Restorer.Import(state, TestZip.Public("1001").Write(tmp, "public.zip"), ME, tmp);  // no wallet in it: the account's stays
        Assert.Equal(gm, Gm(ME));
        using (var con = state.Store.Open(ME))
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM event_prizes WHERE account_id = $a"));  // its row stays: a second `admin event-prizes --apply` must not pay the em$ again
        Assert.Equal((1, 2L), (Owned(ME, 901), Prizes()));  // the beanie got here stays (#1924), so both tiers stay recorded
        Hb(ME);
        Hb(ME);
        Assert.Equal(gm, Gm(ME));  // and neither is paid or given again
        Assert.Equal((1, 2L), (Owned(ME, 901), Prizes()));

        long Prizes() { using var con = state.Store.Open(ME); return (long)con.Scalar("SELECT COUNT(*) FROM present_prizes WHERE account_id = $a")!; }
    }

    [Fact]
    public void TestAKeptWalletKeepsOnlyTheItemsThatWerePaidBackInGm()
    {
        state = New(facts: TwoItems);
        foreach (var a in new[] { ME, B, C }) state.ConnectReply(a);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));
        Hb(C, Pickup(1, 1032), Pickup(2, 1032));
        Hb(ME);  // tier 1: the beanie
        Hb(ME);  // tier 2: the beanie is owned (40 % of its price in gm$), the mittens are given
        Assert.Equal((1L, 1L), (Owned(ME, 901), Owned(ME, 903)));
        var gm = Gm(ME);
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            state.ResetToStart(con, ME, state.Store.HandleOf(ME)!, keepWallet: true);
            con.Commit();
        }
        Hb(ME);
        Hb(ME);
        Assert.Equal((1L, 1L), (Owned(ME, 901), Owned(ME, 903)));  // the mittens, which were given, are given again; the beanie's gm$ is not paid again
        Assert.Equal(gm, Gm(ME));
    }

    [Fact]
    public void TestAnAdoptedAccountKeepsItsPickupsAndItsGifts()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));
        Assert.Equal(1, Owned(ME, 901));
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            Restorer.Adopt(con, ME, 99);
            con.Commit();
        }
        using (var con = state.Store.Open(99))
            Assert.Equal((3L, 1L, 1L), ((long)con.Scalar("SELECT COUNT(*) FROM present_pickups WHERE account_id = $a")!, (long)con.Scalar("SELECT COUNT(*) FROM present_prizes WHERE account_id = $a")!,
                                        (long)con.Scalar("SELECT COUNT(*) FROM present_hunts WHERE account_id = $a")!));
        var gm = Gm(99);
        Hb(99, Pickup(1, 1032));  // the same pickup under the new id is no second one
        Hb(99);
        Assert.Equal(gm, Gm(99));
        Assert.Equal(1, Owned(99, 901));
        Assert.Equal(3L, (long)state.EventPanel(99)!["presents"]!["own"]!);
    }

    [Fact]
    public void TestAStartMovesTheRowsAnOlderServersRestoreLeftUnderTheOldIdToTheHuntsOwner()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));
        Assert.Equal(1, Owned(ME, 901));
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            Restorer.Adopt(con, ME, 99);
            foreach (var table in new[] { "present_hunts", "present_pickups", "present_prizes" })
                con.Exec($"UPDATE {table} SET account_id = ? WHERE account_id = 99", ME);  // the older server moves the account and its hunts, and knows nothing of these tables
            con.Commit();
        }
        state.CreateAccount(ME, "newcomer");  // a new account takes the old id
        _ = new Store(Path.Combine(tmp, "state.db"), null, upkeep: false);  // the roll-forward's start
        var gm = Gm(99);
        Hb(99);
        Assert.Equal(gm, Gm(99));  // no gift again
        Assert.Equal(1, Owned(99, 901));
        Assert.Equal(3L, (long)state.EventPanel(99)!["presents"]!["own"]!);
        Assert.Equal(0L, (long)state.EventPanel(ME)!["presents"]!["own"]!);  // the newcomer inherits nothing
        using var check = state.Store.Open(ME);
        Assert.Equal((0L, 1L), ((long)check.Scalar("SELECT COUNT(*) FROM present_prizes WHERE account_id = $a")!, (long)check.Scalar("SELECT COUNT(*) FROM present_prizes WHERE account_id = 99")!));
    }

    [Fact]
    public void TestTheUsualRollbackLeavesNoGiftToGiveAgainAndTheNextPickupsCountOnTheMovedAccount()
    {
        state = New();
        foreach (var a in new[] { ME, C }) state.ConnectReply(a);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032));
        Hb(C, Pickup(1, 1032));  // 3 in all: tier 1
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            Restorer.Adopt(con, ME, 99);
            foreach (var table in new[] { "present_hunts", "present_pickups", "present_prizes" })
                con.Exec($"UPDATE {table} SET account_id = ? WHERE account_id = 99", ME);  // the older server moved the account and its hunts only; no account has the old id
            con.Commit();
        }
        _ = new Store(Path.Combine(tmp, "state.db"), null, upkeep: false);  // the roll-forward's start, and one more
        _ = new Store(Path.Combine(tmp, "state.db"), null, upkeep: false);
        var now = state.Clock();
        state.Clock = () => now + 600;
        state.ConnectReply(99);  // a new hunt
        var gm = Gm(99);
        Hb(99, Pickup(3, 1032), Pickup(4, 1032));  // +20 gm$; the 5 in all open tier 2
        Hb(99);
        Hb(99);
        Assert.Equal(gm + 20 + 400, Gm(99));  // tier 2's beanie is owned already: 400 gm$, once
        Assert.Equal(4L, (long)state.EventPanel(99)!["presents"]!["own"]!);
        Assert.Equal(1, Owned(99, 901));  // tier 1 is not given again
        using var check = state.Store.Open(99);
        Assert.Equal(2L, check.Scalar("SELECT COUNT(*) FROM present_prizes WHERE account_id = $a"));
    }

    [Fact]
    public void TestTheDivisorOfALiveSettingsReloadReachesTheTiersAndTheGifts()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032));
        var tier = state.EventPanel(ME)!["presents"]!["tiers"]![0]!;
        Assert.Equal((3L, false), ((long)tier["min"]!, (bool)tier["reached"]!));  // 3 over 1, and 2 found
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        void Write(string json)
        {
            File.WriteAllText(file, SettingsJson(json));
            File.SetLastWriteTimeUtc(file, new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        var watch = new GmBonusWatch(state, file, null) { Log = _ => { } };
        Write("{}");
        watch.Check();
        Write("""{"event_community_divisor": 3}""");
        watch.Check();
        tier = state.EventPanel(ME)!["presents"]!["tiers"]![0]!;
        Assert.Equal((1L, true), ((long)tier["min"]!, (bool)tier["reached"]!));  // 3 over 3: read live, not captured at the start
        Assert.Equal(0, Owned(ME, 901));
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));  // and the gift follows at the next heartbeat
    }

    [Fact]
    public void TestAnEditOfTheEventsStartWithinTheYearSplitsNothingAndGivesNothingAgain()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1034));
        Assert.Equal(1, Owned(ME, 901));
        var gm = Gm(ME);
        state = New(db: "state.db", yearOffset: 1);  // the operator moved the start a day later, mid-event
        var panel = state.EventPanel(ME)!["presents"]!;
        Assert.Equal((3L, 3L), ((long)panel["own"]!, (long)panel["community"]!));
        Assert.True((bool)panel["tiers"]![0]!["given"]!);
        Hb(ME);
        Assert.Equal(1, Owned(ME, 901));
        Assert.Equal(gm, Gm(ME));
    }

    [Fact]
    public void TestABannedAccountIsLeftOutOfTheCommunityTotal()
    {
        state = New();
        state.ConnectReply(ME);
        state.ConnectReply(B);
        Hb(ME, Pickup(1, 1032));
        Hb(B, Pickup(1, 1032), Pickup(2, 1032));
        Assert.Equal(3L, (long)state.EventPanel(ME)!["presents"]!["community"]!);
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", B);
        Assert.Equal(1L, (long)state.EventPanel(ME)!["presents"]!["community"]!);
    }

    [Fact]
    public void TestAGiftOfAnEarlierEventIsGivenAfterTheServerMovedOn()
    {
        state = New();
        foreach (var a in new[] { ME, B, C }) state.ConnectReply(a);
        Hb(B, Pickup(1, 1032), Pickup(2, 1032));
        Hb(C, Pickup(1, 1032));  // 3 in all: tier 1; B is qualified but has no heartbeat since
        Assert.Equal(0, Owned(B, 901));
        state = New(db: "state.db", moved: true);  // the server's event setting is none now
        Hb(B);
        Assert.Equal(1, Owned(B, 901));
        Hb(B);
        Assert.Equal(1, Owned(B, 901));
    }

    [Fact]
    public void TestATierWithAnItemTheCatalogueLacksIsRecordedForNobody()
    {
        state = New(facts: MissingGift);
        state.ConnectReply(ME);
        var log = ConsoleLines(() => Hb(ME, Pickup(1, 1032), Pickup(2, 1032), Pickup(3, 1032)), mayBeEmpty: true);
        Assert.Single(log, l => l.Contains("item 902 is not in the catalogue"));
        Assert.Equal(0L, Prizes());
        Assert.Equal(0, Owned(ME, 901));
        Assert.DoesNotContain(ConsoleLines(() => Hb(ME), mayBeEmpty: true), l => l.Contains("item 902"));  // said once
        Assert.Equal(0L, Prizes());

        long Prizes()
        {
            using var con = state.Store.Open(ME);
            return (long)con.Scalar("SELECT COUNT(*) FROM present_prizes WHERE account_id = $a")!;
        }
    }

    [Fact]
    public void TestThePanelShowsTheTotalTheOwnCountAndTheTiers()
    {
        state = New();
        state.ConnectReply(ME);
        Hb(ME, Pickup(1, 1032), Pickup(2, 1032));
        var presents = state.EventPanel(ME)!["presents"]!;
        Assert.Equal(2L, (long)presents["own"]!);
        Assert.Equal(2L, (long)presents["community"]!);
        Assert.True((bool)presents["qualified"]!);
        Eq("[{\"level\": 1, \"min\": 3, \"reached\": false, \"given\": false, \"items\": [{\"id\": 901, \"name\": \"Test Beanie\"}]}, {\"level\": 2, \"min\": 5, \"reached\": false, \"given\": false, \"items\": [{\"id\": 901, \"name\": \"Test Beanie\"}]}]", presents["tiers"]!);
        Eq("[{\"colour\": \"Red\", \"gm\": 8, \"em\": 0}, {\"colour\": \"Green\", \"gm\": 10, \"em\": 0}, {\"colour\": \"Golden\", \"gm\": 60, \"em\": 2}]", presents["types"]!);
        Hb(ME, Pickup(3, 1034));  // 3 in all: the first tier is reached and given to ME
        var after = state.EventPanel(ME)!["presents"]!["tiers"]!;
        Assert.Equal((true, true, false, false), ((bool)after[0]!["reached"]!, (bool)after[0]["given"]!, (bool)after[1]!["reached"]!, (bool)after[1]["given"]!));
        Assert.Equal(1L, (long)new State(Path.Combine(tmp, "divided.db"), Py.DumpBytes(Connect()), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: EventFacts,
                          seasonal: new("season", "SEASON", [1], Start, Start.AddDays(10)))
        { CommunityDivisor = 3, Clock = () => Start.ToUnixTimeSeconds() + 3600 }.EventPanel(ME)!["presents"]!["tiers"]![0]!["min"]!);  // 3 / 3: the divisor applies
    }
}
