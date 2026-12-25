using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The event's campaign (#962): the community count of the possessed animal of the event, the tiers, the board, the panel's mission rewards and `admin event-prizes`.</summary>
public class EventCampaignTests : StateTestBase
{
    const long A = 12, B = 8, C = 9, D = 10, E = 11;  // ME is the recorded player's account, which no campaign count includes

    // the animal is species 5 with the coats 45 and 79; the tiers' numbers are 20 times the ones the divisor 20 gives
    const string CampaignFactsJson = """
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [1], "items": [10], "community": [], "mission_trophy": "Halloween 2026 Mission",
           "ethical": {"ammo": [1], "species": [5]}, "coats": {"5": {"possessed": [45, 79], "normal": []}},
           "campaign": {"species": 5, "qualify": 5, "tiers": [
             {"level": 1, "min": 400, "em": 150, "trophy_id": null, "name": "Season Campaign Turquoise", "image": "season_campaign_turquoise"},
             {"level": 2, "min": 800, "em": 300, "trophy_id": null, "name": "Season Campaign Hematite", "image": "season_campaign_hematite"},
             {"level": 3, "min": 1200, "em": 350, "trophy_id": 77, "name": "Season Campaign Bronze", "image": "season_campaign_bronze"}]}}}}
        """;

    internal static readonly Facts CampaignFacts = Facts.Parse(CampaignFactsJson);

    /// <summary>The same campaign under the name of another event.</summary>
    static Facts CampaignFactsOf(string name) => Facts.Parse(CampaignFactsJson.Replace("\"season\": {", $"\"{name}\": {{"));

    static readonly DateTimeOffset Start = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);
    static readonly long End = Start.AddDays(10).ToUnixTimeSeconds();

    int kills;
    readonly Dictionary<long, long> em0 = [];  // each account's em$ when the state was made (the local account's wallet is the recording's)

    State New(int divisor = 20, Facts? facts = null, string rewards = """[{"text": "50 gm$"}]""", string? db = null, SeasonalEvent? season = null, JsonObject? connect = null, bool deferRefills = false)
    {
        var app = APP;
        foreach (var (id, name) in new[] { (9001, "Unlimited Ammo Subscription"), (9002, "First Aid Kit"), (9003, "Camping Supplies"), (9004, "Scent Eliminator Mini"), (9005, "Wind Indicator"), (9006, "Face Paint") })
            app["items"]!.AsArray().Add(O($$"""{"id": {{id}}, "name": "{{name}}"}"""));
        foreach (var (id, name) in new[] { (0, "Test Whitetail"), (14, "Test Fox"), (18, "Test Reindeer") })
            if (!app["species"]!.AsArray().Any(x => (long)x!["id"]! == id))
                app["species"]!.AsArray().Add(O($$"""{"id": {{id}}, "name": "{{name}}"}"""));
        app["missions"] = JsonNode.Parse($$"""[{"id": 1, "title": "Personal", "dependencies": [], "rewards": {{rewards}}, "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]""");
        var s = new State(db ?? Path.Combine(tmp, "state.db"), Py.DumpBytes(connect ?? CONNECT), BASE, ICON, app, LOCALE, new() { [2] = "albino", [87] = "hearth", [88] = "evergreen", [89] = "solstice", [90] = "clarice" }, offline: false, facts: facts ?? CampaignFacts,
                          seasonal: season ?? new("season", "SEASON", [], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())), deferRefills: deferRefills)
        { CommunityDivisor = divisor };
        s.Clock = () => Start.ToUnixTimeSeconds() + 3600;
        if (db is null)  // a database of an earlier state has its accounts
            foreach (var (id, handle) in new[] { (A, "hunter2"), (B, "second"), (C, "third"), (D, "fourth"), (E, "fifth") })
                s.CreateAccount(id, handle);
        foreach (var id in new[] { A, B, C, D, E })
            em0[id] = (long)Py.D(s.Wallet(id)["em"]);
        return s;
    }

    static string Iso(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>n harvest rows of this account: species, coat and time as given (by default the possessed hog, a day into the window). Each is added to `event_counts` as a stored harvest is (<see cref="Aggregates.OnHarvest"/>),
    /// unless <paramref name="counted"/> is false (a harvest from before the table).</summary>
    void Hogs(long account, int n, long species = 5, long coat = 45, long? at = null, bool counted = true)
    {
        using var con = state.Store.Open(account);
        for (var i = 0; i < n; i++)
        {
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", ++kills,
                     $$"""{"species": {{species}}, "texture_id": {{coat}}, "timestamp": "{{Iso(at ?? Start.ToUnixTimeSeconds() + 86400)}}", "score": 1}""");
            if (counted)
                Aggregates.OnHarvest(con, kills);
        }
    }

    JsonObject Campaign(long account = A) => state.EventPanel(account, null, "https://site.test")!["campaign"]!.AsObject();

    static readonly Facts OneCoatFacts = Facts.Parse(CampaignFactsJson.Replace("\"possessed\": [45, 79]", "\"possessed\": [45]"));

    [Fact]
    public void ARefillThatFailsKeepsTheOldRowsAndTheNextStartListensAndTriesAgain()
    {
        static string Cup(long id) => $$$"""{"id": {{{id}}}, "name": "Cup {{{id}}}", "from": "2026-01-01T00:00:00Z", "until": "2027-01-01T00:00:00Z", "rule": {"species": 18, "metric": "score"}, "prizes": []}""";
        state = New();
        Hogs(A, 2, coat: 79);
        state.LoadCompetitions(JsonNode.Parse($"[{Cup(1000001)},{Cup(1000002)}]"));
        using (var con = state.Store.Open())
        {
            con.Exec("INSERT INTO competition_entries (account_id, competition, kill, value, ts) VALUES (?, 1000002, 1, 1, 1)", A);  // gone once the table is filled without that competition
            con.Exec("CREATE TRIGGER broken BEFORE DELETE ON competition_entries BEGIN SELECT RAISE(ABORT, 'broken'); END");  // every fill of the table fails, in any start
        }
        var db = Path.Combine(tmp, "state.db");
        List<string> alerts = [];
        long Old() { using var con = state.Store.Open(); return (long)con.Scalar("SELECT COUNT(*) FROM competition_entries WHERE competition = 1000002")!; }
        object? Mark(string table) { using var con = state.Store.Open(); return con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = ?", table); }
        void Updated()  // as `serve` starts
        {
            state = New(facts: OneCoatFacts, db: db, deferRefills: true);
            state.LoadCompetitions(JsonNode.Parse($"[{Cup(1000001)}]"));
        }

        Updated();
        state.RefillDeferred(alerts.Add);
        Assert.StartsWith("competition_entries: not filled again", Assert.Single(alerts));
        Assert.Contains("broken", alerts[0]);
        Assert.Equal(1, Old());
        Assert.StartsWith("pending;", (string)Mark("competition_entries")!);
        Assert.DoesNotContain("pending;", (string)Mark("event_counts")!);  // the other table was filled

        Updated();  // the cause is still there: this start does not fill before it listens, so it does not fail
        state.RefillDeferred(alerts.Add);
        Assert.Equal(2, alerts.Count);
        Assert.Equal(1, Old());

        using (var con = state.Store.Open())
            con.Exec("DROP TRIGGER broken");
        Updated();
        state.RefillDeferred(alerts.Add);
        Assert.Equal(2, alerts.Count);
        Assert.Equal(0, Old());
        Assert.DoesNotContain("pending;", (string)Mark("competition_entries")!);
    }

    /// <summary>A first server's standing, then a start of a server whose facts count one coat less, as `serve` makes it.</summary>
    List<string> UpdatedToOneCoat()
    {
        state = New();
        Hogs(A, 2, coat: 79);
        Hogs(B, 1);
        var before = state.CampaignLines(recount: false)!;
        state = New(facts: OneCoatFacts, db: Path.Combine(tmp, "state.db"), deferRefills: true);
        return before;
    }

    [Fact]
    public void AStartThatListensFirstServesTheStandingItHadUntilTheCountsAreFilledAgain()
    {
        var before = UpdatedToOneCoat();
        Assert.Equal(before, state.CampaignLines(recount: false));
        Hogs(C, 1);  // a harvest between the listen and the refill
        state.RefillDeferred(Assert.Fail);
        var after = state.CampaignLines(recount: false)!;
        Assert.Equal(state.CampaignLines(recount: true), after);
        Assert.DoesNotContain(after, l => l.StartsWith($"count {A} "));  // the coat that no longer counts
        Assert.Contains(after, l => l.StartsWith($"count {C} "));
    }

    [Fact]
    public void AnEventEditWhileTheRefillWaitsFillsUnderTheEditAndStays()
    {
        UpdatedToOneCoat();
        state.SetSeasonal(new("season", "SEASON", [], Start, Start.AddDays(20)));
        Assert.Equal(state.CampaignLines(recount: true), state.CampaignLines(recount: false));
        state.RefillDeferred(Assert.Fail);
        Assert.Equal(state.CampaignLines(recount: true), state.CampaignLines(recount: false));
    }

    [Fact]
    public void AnotherEventIsCountedBeforeTheServerListens()
    {
        state = New();
        Hogs(A, 2);
        state = New(facts: CampaignFactsOf("other"), season: new("other", "OTHER", [], Start, Start.AddDays(10)), db: Path.Combine(tmp, "state.db"), deferRefills: true);
        Assert.Contains(state.CampaignLines(recount: false)!, l => l.StartsWith($"count {A} "));
    }

    [Fact]
    public void AShadowedHuntsAnimalsCountForTheirHunterAlone()
    {
        state = New();
        Hogs(A, 2);
        using (var con = state.Store.Open(A))
        {
            con.Exec("INSERT INTO expeditions (account_id, id, start_ts, shadowed) VALUES ($a, 77, ?, 1)", Start.ToUnixTimeSeconds());
            con.Exec("UPDATE harvests SET body = json_set(body, '$.expedition_id', 77) WHERE account_id = $a");
        }
        Hogs(B, 1);
        state.Store.Filter(true);
        Assert.Equal((2L, 1L), ((long)Campaign(A)["own"]!, (long)Campaign(B)["community"]!));
        Assert.Equal(["second"], Campaign(B)["leaderboard"]!["rows"]!.AsArray().Select(r => (string)r!["handle"]!));
        Assert.Equal(["hunter2", "second"], Campaign(A)["leaderboard"]!["rows"]!.AsArray().Select(r => (string)r!["handle"]!));
        Hogs(A, 1);  // a harvest stored after the decision, outside that hunt
        Assert.Equal((3L, 2L), ((long)Campaign(A)["own"]!, (long)Campaign(B)["community"]!));
        Assert.Equal(state.CampaignLines(recount: true), state.CampaignLines(recount: false));
    }

    public static TheoryData<string> Transitions() => [.. TransitionWalk.Names];

    [Theory]
    [MemberData(nameof(Transitions))]
    public void TheEventCountsAreFilledAgainAtEveryChangeOfWhatIsLeftOut(string transition)
    {
        state = New();
        var db = Path.Combine(tmp, "state.db");
        Hogs(A, 2);
        using (var con = state.Store.Open(A))
        {
            con.Exec("INSERT INTO expeditions (account_id, id, start_ts) VALUES ($a, 77, ?)", Start.ToUnixTimeSeconds());
            con.Exec("UPDATE harvests SET body = json_set(body, '$.expedition_id', 77) WHERE account_id = $a");
        }
        Hogs(B, 1);
        var service = new FakeService();
        TransitionWalk.Run(transition, mode =>
        {
            state = New(db: db);
            Decided.Seam(state, service, tmp, mode);
        }, v =>
        {
            using var con = state.Store.Open(A);
            con.Exec("UPDATE expeditions SET shadowed = ? WHERE account_id = $a AND id = 77", v);
            if (state.Store.Filtering) Aggregates.Rebuild(con, A);
        }, () =>
        {
            TransitionWalk.PreviousRelease(state);
            Assert.Equal(3L, (long)Campaign(B)["community"]!);  // that release leaves nothing out
        }, hidden =>
        {
            Assert.Equal(hidden ? 1L : 3L, (long)Campaign(B)["community"]!);
            Assert.Equal(2L, (long)Campaign(A)["own"]!);
        });
    }

    long Em(long account) => (long)Py.D(state.Wallet(account)["em"]);

    /// <summary>The `Trophy/list` row the prize gave A (the connection is closed at once, or the folder cannot be deleted).</summary>
    JsonNode PrizeRow()
    {
        using var con = state.Store.Open(A);
        return JsonNode.Parse((string)con.Scalar("SELECT node FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'")!)!;
    }

    [Fact]
    public void TestOnlyPossessedCoatsOfTheSpeciesInTheWindowCountAndEveryAccountIsInTheTotal()
    {
        state = New();
        Hogs(A, 5);
        Hogs(A, 2, coat: 79);
        Hogs(A, 3, coat: 0);  // a normal coat
        Hogs(A, 2, species: 6);  // another species
        Hogs(A, 2, at: Start.ToUnixTimeSeconds() - 1);  // before the start
        Hogs(A, 1, at: Start.ToUnixTimeSeconds());  // the start counts
        Hogs(A, 2, at: End);  // the end does not
        Hogs(B, 4);
        state.Store.SetPlaysEvents(B, false);  // an opted-out player's hogs count in the total
        Hogs(C, 9);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", C);  // a banned one's do not
        var campaign = Campaign();
        Assert.Equal(8L, campaign["own"]!.GetValue<long>());
        Assert.Equal(12L, campaign["community"]!.GetValue<long>());
        Assert.Equal(5L, campaign["qualify"]!.GetValue<long>());
        Assert.True(campaign["qualified"]!.GetValue<bool>());
        Assert.Equal(Iso(End), (string)campaign["ends"]!);
        Assert.Null(state.EventPanel(B));  // opted out: no panel
    }

    [Fact]
    public void TestAHunterBelowTheQualifyCountIsNotQualified()
    {
        state = New();
        Hogs(A, 4);
        Assert.False(Campaign()["qualified"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(20, "[20, 40, 60]", "[false, false, false]")]
    [InlineData(40, "[10, 20, 30]", "[true, false, false]")]
    [InlineData(10, "[40, 80, 120]", "[false, false, false]")]
    public void TestTheTiersAreDividedByTheDivisorAndReachedByTheCommunityTotal(int divisor, string mins, string reached)
    {
        state = New(divisor);
        Hogs(A, 6);
        Hogs(B, 5);
        Hogs(C, 3);
        var tiers = Campaign()["tiers"]!.AsArray();
        Eq(mins, new JsonArray([.. tiers.Select(t => t!["min"]!.DeepClone())]));
        Eq(reached, new JsonArray([.. tiers.Select(t => t!["reached"]!.DeepClone())]));
        Eq("""[[1, 150, "trophy-season-campaign-turquoise"], [2, 300, "trophy-season-campaign-hematite"], [3, 350, "trophy-season-campaign-bronze"]]""",
           new JsonArray([.. tiers.Select(t => (JsonNode?)T(t!["level"], t["em"], t["trophy"]))]));
    }

    [Fact]
    public void TestTheBoardIsByCountThenHandleWithTheOwnRankAndWithoutOptedOutHunters()
    {
        state = New();
        Hogs(A, 7);  // "hunter2"
        Hogs(B, 7);  // "second": ties with hunter, after it by handle
        Hogs(C, 9);  // "third"
        Hogs(D, 20);  // "fourth" opted out: counted, not listed
        state.Store.SetPlaysEvents(D, false);
        // E ("fifth") has none: not listed
        var board = Campaign(B)["leaderboard"]!;
        Eq("""[[1, "third", 9], [2, "hunter2", 7], [3, "second", 7]]""", new JsonArray([.. board["rows"]!.AsArray().Select(r => (JsonNode?)T(r!["rank"], r["handle"], r["count"]))]));
        Assert.Equal(3L, board["rank"]!.GetValue<int>());
        Assert.Equal(1L, Campaign(C)["leaderboard"]!["rank"]!.GetValue<int>());
        Assert.Null(Campaign(E)["leaderboard"]!["rank"]);
        Assert.Equal(43L, Campaign()["community"]!.GetValue<long>());
    }

    static SeasonalEvent Locked => new("season", "SEASON", [], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds()), OptOut: false);

    [Fact]
    public void TestALockedEventPutsAnOptedOutHunterOnTheBoard()
    {
        state = New(season: Locked);
        Hogs(A, 7);
        Hogs(D, 20);
        state.Store.SetPlaysEvents(D, false);
        var board = Campaign(B)["leaderboard"]!;
        Eq("""[[1, "fourth", 20], [2, "hunter2", 7]]""", new JsonArray([.. board["rows"]!.AsArray().Select(r => (JsonNode?)T(r!["rank"], r["handle"], r["count"]))]));
        Assert.NotNull(state.EventPanel(D));
        Assert.False(state.Store.PlaysEvents(D));
    }

    [Fact]
    public void TestALockedEventPaysTheOptedOutHunterThePrize()
    {
        state = New(40, season: Locked);
        Hogs(A, 12);
        Hogs(C, 10);
        state.Store.SetPlaysEvents(C, false);
        state.Clock = () => End;
        Assert.Contains(state.EventPrizes(true), l => l.Contains("third: 10: gave"));
    }

    [Fact]
    public void TestTheBoardHoldsTheTop50AndTheOwnRankStillShows()
    {
        state = New();
        for (var i = 0; i < 55; i++)
            state.CreateAccount(1000 + i, $"h{i:00}");
        for (var i = 0; i < 55; i++)
            Hogs(1000 + i, 1);
        Hogs(A, 1);
        var board = Campaign()["leaderboard"]!;
        Assert.Equal(50, board["rows"]!.AsArray().Count);
        Assert.Equal(56L, board["rank"]!.GetValue<int>());  // equal counts: "hunter2" is after every h<nn> by handle
    }

    [Fact]
    public void TestAMissionsRewardsAreStructuredGroupedAndEveryNumberIsAnInteger()
    {
        // the reward texts of the original's mission 1201 (repeated entries and all), the last one being its trophy
        state = New(rewards: """
            [{"text": "15000 gm$"}, {"text": "Unlimited Ammo Subscription"}, {"text": "First Aid Kit"}, {"text": "450 em$"}, {"text": "Camping Supplies"}, {"text": "Scent Eliminator Mini"},
             {"text": "Wind Indicator"}, {"text": "Face Paint"}, {"text": "Camping Supplies"}, {"text": "Face Paint"}, {"text": "Halloween 2026 Mission"}]
            """);
        Hogs(A, 6);
        var panel = state.EventPanel(A, null, "https://site.test")!;
        Eq("""
            [{"kind": "gm", "amount": 15000, "item_id": null, "name": "15000 gm$", "slot": null, "count": 1},
             {"kind": "em", "amount": 450, "item_id": null, "name": "450 em$", "slot": null, "count": 1},
             {"kind": "item", "amount": null, "item_id": 9001, "name": "Unlimited Ammo Subscription", "slot": "item-9001", "count": 1},
             {"kind": "item", "amount": null, "item_id": 9002, "name": "First Aid Kit", "slot": "item-9002", "count": 1},
             {"kind": "item", "amount": null, "item_id": 9003, "name": "2× Camping Supplies", "slot": "item-9003", "count": 2},
             {"kind": "item", "amount": null, "item_id": 9004, "name": "Scent Eliminator Mini", "slot": "item-9004", "count": 1},
             {"kind": "item", "amount": null, "item_id": 9005, "name": "Wind Indicator", "slot": "item-9005", "count": 1},
             {"kind": "item", "amount": null, "item_id": 9006, "name": "2× Face Paint", "slot": "item-9006", "count": 2},
             {"kind": "trophy", "amount": null, "item_id": null, "name": "Halloween 2026 Mission", "slot": "trophy-season-mission", "count": 1}]
            """, panel["missions"]![0]!["rewards"]);
        Eq("""["event-season-banner", "event-season-background"]""", T(panel["banner"], panel["background"]));
        Assert.DoesNotMatch(new Regex(@"\d\.0\b"), Py.Dumps(panel));
    }

    [Fact]
    public void TestAnEventWithoutACampaignHasNullAndNoPrizes()
    {
        state = New(facts: Facts.Parse("""{"format": 1, "events": {"season": {"title": "Season", "missions": [1], "items": [], "community": []}}}"""));
        Assert.Null(state.EventPanel(A)!["campaign"]);
        Assert.Equal(["no event with a campaign is set: nothing to give"], state.EventPrizes(true));
    }

    [Fact]
    public void TestTheShippedHalloweenCampaignIsTheOriginalsFiveTiers()
    {
        var campaign = Facts.Default.EventOf("halloween_2026")!["campaign"]!;
        Eq("[5, 30]", T(campaign["species"], campaign["qualify"]));
        Eq("[[1, 10000, 150], [2, 20000, 300], [3, 30000, 350], [4, 40000, 400], [5, 50000, 500]]",
           new JsonArray([.. campaign["tiers"]!.AsArray().Select(t => (JsonNode?)T(t!["level"], t["min"], t["em"]))]));
        Eq("""["turquoise", "hematite", "bronze", "silver", "gold"]""",
           new JsonArray([.. campaign["tiers"]!.AsArray().Select(t => (JsonNode?)((string)t!["image"]!).Replace("halloween_2026_campaign_", ""))]));
    }

    // the shipped Christmas entry (#1978): every reindeer the event spawns (the cow 0, the rare 2, 5 and 16, the winter coats 83 to 86, Clarice 90), no `ethical` rule, tiers 1,000 to 11,000 at divisor 20
    [Fact]
    public void TestTheShippedChristmasCampaignCountsEveryReindeerOfTheEventAndPaysTheTiers()
    {
        var shipped = Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json"));
        var connect = CONNECT;  // the species' own permitted list: ammunition 1 only
        var ethical = (JsonArray)connect["ethical"]!;
        while (ethical.Count <= 18) ethical.Add(new JsonArray());
        ethical[18] = new JsonArray(1);
        state = New(facts: shipped, season: new("christmas", "CHRISTMAS", [5], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())), connect: connect);
        foreach (var coat in new long[] { 0, 2, 5, 16, 83, 84, 85, 86, 90, 95, 96, 97 })
            Hogs(A, 1, species: 18, coat: coat);
        Hogs(A, 3, species: 18, coat: 14);  // the red nose does not spawn
        Hogs(A, 3, species: 8, coat: 83);  // another species
        Hogs(A, 5, species: 18, coat: 90);
        Hogs(B, 985, species: 18, coat: 90);
        HogHitWith(A, 1, species: 18, coat: 0);  // the species' own list permits it: counts
        HogHitWith(A, 99999, species: 18, coat: 0);  // ammunition outside the species' list: disqualified
        var campaign = Campaign();
        Eq("[18, 1003, 15, true]", T(campaign["own"], campaign["community"], campaign["qualify"], campaign["qualified"]));
        Eq("[1000, 2500, 4500, 7500, 11000]", new JsonArray([.. campaign["tiers"]!.AsArray().Select(t => t!["min"]!.DeepClone())]));
        Eq("[150, 300, 450, 650, 900]", new JsonArray([.. campaign["tiers"]!.AsArray().Select(t => t!["em"]!.DeepClone())]));
        state.Clock = () => End;
        Assert.Contains("would give 150 em$", state.EventPrizes(false)[0]);  // the community made 1003: tier 1 only
    }

    // a nosed rare bull (coat 95) is a campaign reindeer: its harvest raises the player's count
    [Fact]
    public void TestANosedRareBullRaisesTheChristmasCampaignCount()
    {
        var connect = CONNECT;
        var ethical = (JsonArray)connect["ethical"]!;
        while (ethical.Count <= 18) ethical.Add(new JsonArray());
        ethical[18] = new JsonArray(1);
        state = New(facts: Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")), season: new("christmas", "CHRISTMAS", [5], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())), connect: connect);
        Hogs(A, 1, species: 18, coat: 95);
        Hogs(A, 1, species: 8, coat: 95);  // another species does not count
        Eq("[1, 1]", T(Campaign()["own"], Campaign()["community"]));
    }

    // the animals block of the event window (#2028): the shipped list goes out as it is, an event without one sends null, a list that breaks its shape is refused at start
    [Fact]
    public void TestThePanelCarriesTheShippedChristmasAnimals()
    {
        state = New(facts: Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")), season: new("christmas", "CHRISTMAS", [5], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())));
        var animals = state.EventPanel(A)!["animals"]!.AsArray();
        Eq("""["reindeer", "clarice", "fox-hearth", "fox-evergreen", "fox-solstice", "yule-cat", "moose", "moose-rime", "roe", "roe-snowy-spruce"]""", new JsonArray([.. animals.Select(a => a!["key"]!.DeepClone())]));
        Eq("""{"key": "clarice", "species": 62, "coat": 90, "reserves": [5], "coats": [{"key": "common", "percent": 55}, {"key": "midnight", "percent": 20}, {"key": "nordic", "percent": 15}, {"key": "clarice", "percent": 10}], "rarity": {"one_in": 10, "of": "female_reindeer"}}""", animals[1]);
        Eq("""{"key": "reindeer", "species": 62, "reserves": [5], "coats": [{"key": "midnight", "percent": 60}, {"key": "nordic", "percent": 35}, {"key": "frost", "percent": 4}, {"key": "royal", "percent": 1}]}""", animals[0]);
    }

    // the competitions block names the event's animal a rule is about (#2040: the window draws its picture) and carries the prizes
    [Fact]
    public void TestThePanelsCompetitionsCarryTheirPrizesAndTheirAnimal()
    {
        state = New(facts: Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")), season: new("christmas", "CHRISTMAS", [5], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())));
        string Def(int n, string rule, string prizes = "[]") => $$"""{"id": {{1_000_000 + n}}, "name": "C{{n}}", "from": "{{Start:yyyy-MM-dd'T'HH:mm:ss'Z'}}", "until": "{{Start.AddDays(7):yyyy-MM-dd'T'HH:mm:ss'Z'}}", "rule": {{rule}}, "prizes": {{prizes}}}""";
        state.LoadCompetitions(JsonNode.Parse("[" + string.Join(",",
            Def(1, """{"species": 18, "client_species": 62, "metric": "score"}""", """[{"place": 1, "em": 600, "trophy": "xmas_gold"}, {"place": 2, "em": 400}]"""),
            Def(2, """{"species": 18, "client_species": 62, "coats": [90], "metric": "score", "order": "lowest"}"""),
            Def(3, """{"species": 14, "coats": [87, 88, 89], "metric": "score"}"""),
            Def(4, """{"species": 0, "metric": "score"}""")) + "]"));
        var block = state.EventPanel(A)!["competitions"]!.AsArray();
        Eq("""["reindeer", "clarice", "fox-hearth", null]""", new JsonArray([.. block.Select(c => c!["animal"]?.DeepClone())]));
        Eq("""[{"place": 1, "em": 600, "gm": 0, "trophy": "trophy-xmas-gold"}, {"place": 2, "em": 400, "gm": 0, "trophy": null}]""", block[0]!["prizes"]);
    }

    [Fact]
    public void TestThePanelCountsTheDaysOfTheEventsDailyTrophy()
    {
        state = New(facts: Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")), season: new("christmas", "CHRISTMAS", [5], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())));
        Eq("""{"days": 0, "goal": 10, "name": "Christmas 2026 Daily", "trophy": "trophy-christmas-2026-daily"}""", state.EventPanel(A)!["daily"]!);
        state.Texts = new([], new() { ["fr"] = new() { ["t.Christmas 2026 Daily"] = "Noël 2026 Quotidien" } });
        Assert.Equal("Noël 2026 Quotidien", (string?)state.EventPanel(A, "fr")!["daily"]!["name"]);  // the trophy's name in the player's language
        Assert.Equal("Christmas 2026 Daily", (string?)state.EventPanel(A, "de")!["daily"]!["name"]);

        using (var con = state.Store.Open(A)) con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, ?)", """{"events": {"christmas": 7, "other": 3}}""");

        Assert.Equal(7, (long)state.EventPanel(A)!["daily"]!["days"]!);
    }

    // a competition that ended since the event started is listed apart in `ended_competitions` with its final top three (#2040); an older one is not
    [Fact]
    public void TestThePanelListsTheCompetitionsThatEndedDuringTheEventApart()
    {
        state = New(season: new("christmas", "CHRISTMAS", [5], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())));
        const string Rule = """{"species": 0, "metric": "score"}""";
        string Def(int n, DateTimeOffset from, DateTimeOffset until) => $$"""{"id": {{1_000_000 + n}}, "name": "C{{n}}", "from": "{{from:yyyy-MM-dd'T'HH:mm:ss'Z'}}", "until": "{{until:yyyy-MM-dd'T'HH:mm:ss'Z'}}", "rule": {{Rule}}}""";
        state.LoadCompetitions(JsonNode.Parse("[" + string.Join(",", Def(1, Start.AddDays(-9), Start.AddDays(-2)), Def(2, Start.AddMinutes(-5), Start.AddMinutes(10)), Def(3, Start.AddDays(1), Start.AddDays(2))) + "]"));

        var panel = state.EventPanel(A)!;
        var (block, ended) = (panel["competitions"]!.AsArray(), panel["ended_competitions"]!.AsArray());

        Eq("""["C3"]""", new JsonArray([.. block.Select(c => c!["name"]!.DeepClone())]));  // an older launcher reads any state but running as upcoming: never an ended row here
        Eq("""["upcoming"]""", new JsonArray([.. block.Select(c => c!["state"]!.DeepClone())]));
        Eq("""["C2"]""", new JsonArray([.. ended.Select(c => c!["name"]!.DeepClone())]));
        Eq("""["ended"]""", new JsonArray([.. ended.Select(c => c!["state"]!.DeepClone())]));
        Assert.NotNull(ended[0]!["top"]);
    }

    [Fact]
    public void TestAnEventWithoutAnimalsSendsNull()
    {
        state = New();
        Assert.Null(state.EventPanel(A)!["animals"]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"key": "x", "species": 1, "rarity": {"one_in": 1, "of": "lynx"}}]""")]
    [InlineData("""[{"key": "x", "species": 1, "reserves": [-1]}]""")]
    [InlineData("""[{"species": 1}]""")]
    [InlineData("""[{"key": "x", "species": 1, "rarity": {"one_in": 5, "of": "unicorn"}}]""")]
    [InlineData("""[{"key": "x", "species": 1}, {"key": "x", "species": 2}]""")]
    [InlineData("""[{"key": "x", "species": 1, "coats": []}]""")]
    [InlineData("""[{"key": "x", "species": 1, "coats": [{"key": "a", "percent": 0}]}]""")]
    [InlineData("""[{"key": "x", "species": 1, "coats": [{"key": "a", "percent": 60}, {"key": "a", "percent": 30}]}]""")]
    [InlineData("""[{"key": "x", "species": 1, "coats": [{"key": "a", "percent": 60}, {"key": "b", "percent": 50}]}]""")]
    public void TestAnAnimalsListThatBreaksItsShapeIsRefused(string animals) =>
        Assert.Throws<InvalidDataException>(() => Facts.Parse("""{"format": 1, "events": {"season": {"title": "Season", "missions": [], "items": [], "community": [], "animals": """ + animals + "}}}"));

    // ---- admin event-prizes

    /// <summary>Divisor 40: the tiers are 10, 20 and 30. A and B qualify (12 each), C opted out (10), D has too few (3): the community made 37, so all three tiers.</summary>
    void PrizeHunt()
    {
        state = New(40);
        Hogs(A, 12);
        Hogs(B, 12);
        Hogs(C, 10);
        state.Store.SetPlaysEvents(C, false);
        Hogs(D, 3);
    }

    [Fact]
    public void TestThePrizesWaitForTheEnd()
    {
        PrizeHunt();
        Assert.Single(state.EventPrizes(true), l => l.Contains("ends at"));
        Assert.Equal(em0[A], Em(A));
        state.Clock = () => End - 1;
        Assert.Single(state.EventPrizes(true), l => l.Contains("ends at"));
    }

    [Fact]
    public void TestADryRunListsTheAccountsAndWritesNothing()
    {
        PrizeHunt();
        state.Clock = () => End;
        var lines = state.EventPrizes(false);
        Assert.Equal(3, lines.Count);
        Assert.Contains("second: 12: would give 350 em$ and Season Campaign Bronze", lines[0]);
        Assert.Contains("hunter2: 12: would give 350 em$ and Season Campaign Bronze", lines[1]);
        Assert.StartsWith("dry run: would give 350 em$ and Season Campaign Bronze to 2 accounts (the community made 37, tiers reached: 3)", lines[2]);
        Assert.Equal(em0[A], Em(A));
        Assert.Equal(0, (int)state.PublicTrophies(A, 1)["total"]!);
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM event_prizes"));
    }

    // the launcher's event window shows each level's own em$ (EventModal): the highest reached level's is what the prizes pay each account
    [Theory]
    [InlineData(5, 5, 150)]  // 10 hogs: level 1
    [InlineData(10, 10, 300)]  // 20 hogs: levels 1 and 2, the second pays alone
    [InlineData(15, 15, 350)]  // 30 hogs: all three, the third pays alone
    public void TestThePanelsHighestReachedTiersEmIsWhatThePrizesPayEachAccount(int hogsA, int hogsB, int paid)
    {
        state = New(40);
        Hogs(A, hogsA);
        Hogs(B, hogsB);
        var shown = Campaign()["tiers"]!.AsArray().Where(t => t!["reached"]!.GetValue<bool>()).Last()!["em"]!.GetValue<long>();
        state.Clock = () => End;
        var lines = state.EventPrizes(false);
        var pays = lines.Where(l => l.Contains("would give")).Select(l => Regex.Match(l, @"would give (\d+) em\$").Groups[1].Value).ToList();
        Assert.Equal(paid, shown);
        Assert.Equal([paid.ToString(), paid.ToString(), paid.ToString()], pays);  // each account, then the summary line
    }

    [Fact]
    public void TestApplyGivesTheHighestTiersEmAndOnlyTheHighestLanternOnceToTheQualifiedWhoPlay()
    {
        PrizeHunt();
        state.Clock = () => End + 5;
        Assert.Equal(3, state.EventPrizes(true).Count);
        foreach (var account in new[] { A, B })
        {
            Assert.Equal(em0[account] + 350, Em(account));  // the third tier only, not 150 + 300 + 350
            var trophies = state.PublicTrophies(account, 1);
            Assert.Equal(1, (int)trophies["total"]!);
            var row = trophies["rows"]![0]!;
            Eq("""["Season Campaign Bronze", "season_campaign_bronze"]""", T(row["name"], row["image"]));  // the trophies tab draws the slot trophy-season-campaign-bronze
            Assert.Contains(state.WalletPage(account, "em", 0), r => (string)r!["summary"]! == "Season community prize" && (double)r["amount"]! == 350);
        }
        Assert.Equal(em0[C], Em(C));  // opted out
        Assert.Equal(em0[D], Em(D));  // 3 is below the qualify count
        Assert.Equal(0, (int)state.PublicTrophies(D, 1)["total"]!);

        var stored = PrizeRow();
        Eq($$"""[1, 77, "https://gameserver.test/content/trophies/season_campaign_bronze.png", "Season Campaign Bronze", null, null, {{End + 5}}]""",
           T(stored["id"], stored["trophy_id"], stored["image"], stored["name"], stored["competition_id"], stored["competition_name"], stored["ts"]));

        // a second run gives nothing
        var again = state.EventPrizes(true);
        Assert.Single(again);
        Assert.Contains("to 0 accounts", again[0]);
        Assert.Equal(em0[A] + 350, Em(A));
        Assert.Equal(1, (int)state.PublicTrophies(A, 1)["total"]!);
        using var con = state.Store.Open();
        Assert.Equal(2L, con.Scalar("SELECT COUNT(*) FROM event_prizes"));
    }

    [Fact]
    public void TestARevokeThatKeepsTheWalletKeepsThePrizeRowSoARunDoesNotPayTwiceAndAReplacingRestoreForgetsIt()
    {
        PrizeHunt();
        state.Clock = () => End;
        state.EventPrizes(true);
        var paid = Em(A);
        Assert.Equal(em0[A] + 350, paid);
        void Reset(bool keepWallet)
        {
            using var con = state.Store.Open(A);
            con.Begin();
            state.ResetToStart(con, A, state.Store.HandleOf(A)!, keepWallet);
            con.Commit();
        }
        Reset(keepWallet: true);  // an archive claim's revoke: the wallet, with the prize em$ in it, stays
        Assert.Equal(paid, Em(A));
        Assert.Contains("to 0 accounts", state.EventPrizes(true).Last());
        Assert.Equal(paid, Em(A));

        Reset(keepWallet: false);  // a backup zip's revoke replaces the wallet: the prize is paid again
        Assert.Contains("to 1 accounts", state.EventPrizes(true).Last());
    }

    [Fact]
    public void TestAKeptPrizeRowWithoutItsTrophyGetsTheTrophyBackOnceAndNoEm()
    {
        PrizeHunt();
        state.Clock = () => End;
        state.EventPrizes(true);
        var paid = Em(A);
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            state.ResetToStart(con, A, state.Store.HandleOf(A)!, keepWallet: true);  // a claim or a revoke: the trophies go, the wallet and the prize row stay
            con.Commit();
        }
        Assert.Equal(0, (int)state.PublicTrophies(A, 1)["total"]!);
        Assert.Contains("would give back Season Campaign Bronze", Assert.Single(state.EventPrizes(false), l => l.StartsWith($"{A} ")));
        Assert.Equal(0, (int)state.PublicTrophies(A, 1)["total"]!);  // a dry run writes nothing
        var lines = state.EventPrizes(true);
        Assert.Contains(": 12: gave back Season Campaign Bronze (the em$ were paid)", Assert.Single(lines, l => l.StartsWith($"{A} ")));
        Assert.Contains("gave back the trophy to 1 accounts", lines[^1]);
        Assert.Equal(paid, Em(A));
        Assert.Equal(1, (int)state.PublicTrophies(A, 1)["total"]!);
        Assert.Contains("to 0 accounts", Assert.Single(state.EventPrizes(true)));  // once only
        Assert.Equal(paid, Em(A));
        Assert.Equal(1, (int)state.PublicTrophies(A, 1)["total"]!);
        Assert.Equal(1, (int)state.PublicTrophies(B, 1)["total"]!);  // an account that kept its trophy gets nothing
    }

    [Fact]
    public void TestTheGiveBackIgnoresTheOriginalsTrophyOfTheSameNameAndAHandDeletedLanternComesBack()
    {
        PrizeHunt();
        state.Clock = () => End;
        state.EventPrizes(true);
        var paid = Em(A);
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            state.ResetToStart(con, A, state.Store.HandleOf(A)!, keepWallet: true);  // a claim: the community lantern goes, the original's comes with the archived profile
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "7", O("""{"id": 7, "name": "Season Campaign Bronze", "image": "x", "competition_id": null, "competition_name": null, "ts": 1700000000}"""));
            con.Commit();
        }
        Assert.Contains(": 12: gave back Season Campaign Bronze", Assert.Single(state.EventPrizes(true), l => l.StartsWith($"{A} ")));
        Assert.Equal(2, (int)state.PublicTrophies(A, 1)["total"]!);  // the original's and the community's
        Assert.Contains("to 0 accounts", Assert.Single(state.EventPrizes(true)));
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            con.Exec("DELETE FROM trophies WHERE account_id = $a AND json_extract(node, '$.prize') IS NOT NULL");  // an operator deletes the lantern by hand
            con.Commit();
        }
        Assert.Contains(": 12: gave back", Assert.Single(state.EventPrizes(true), l => l.StartsWith($"{A} ")));
        Assert.Equal(2, (int)state.PublicTrophies(A, 1)["total"]!);
        Assert.Equal(paid, Em(A));
    }

    [Fact]
    public void TestATierWithNoKnownTrophyIdGivesARowWithoutOne()
    {
        state = New();  // divisor 20: the tiers are 20, 40 and 60
        Hogs(A, 25);
        state.Clock = () => End;
        state.EventPrizes(true);
        var stored = PrizeRow().AsObject();
        Assert.False(stored.ContainsKey("trophy_id"));
        Assert.Equal("Season Campaign Turquoise", (string)stored["name"]!);
    }

    [Fact]
    public void TestWithNoTierReachedNothingIsGiven()
    {
        state = New();  // divisor 20: the first tier needs 20
        Hogs(A, 6);
        state.Clock = () => End;
        Assert.Single(state.EventPrizes(true), l => l.Contains("no prize"));
        Assert.Equal(em0[A], Em(A));
    }

    [Fact]
    public void TestANewHogShowsAtOnceAndNoRequestCountsTheHarvests()
    {
        state = New();
        Hogs(A, 3);
        Assert.Equal(3L, Campaign()["own"]!.GetValue<long>());
        Hogs(A, 2);
        Assert.Equal(5L, Campaign()["own"]!.GetValue<long>());  // at once: no copy is kept
        Assert.Equal(5L, Campaign()["community"]!.GetValue<long>());
        Hogs(A, 4, counted: false);  // harvests the table was not told of: the panel reads the table, it does not count the harvests
        Assert.Equal(5L, Campaign()["own"]!.GetValue<long>());
        using (var con = state.Store.Open())
            Aggregates.Rebuild(con, A);  // what every hook point does when a harvest may count differently
        Assert.Equal(9L, Campaign()["own"]!.GetValue<long>());
    }

    /// <summary>A hog of the event whose kill has a hit of this ammunition (id 10 is not on the event's list, id 1 is); returns its kill id.</summary>
    long HogHitWith(long account, long ammo, long species = 5, long coat = 45)
    {
        using var con = state.Store.Open(account);
        var (kill, individual) = (++kills, 900 + kills);
        var harvest = $$"""{"event": 3, "individual": {{individual}}, "extended_species": {{species}}}""";
        con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 1, ?, 0)", $$"""{"event": 1, "individual": {{individual}}, "ammunition_id": {{ammo}}}""");
        con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 3, ?, 0)", harvest);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)", kill, individual, species, harvest);
        con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", kill,
                 $$"""{"species": {{species}}, "texture_id": {{coat}}, "timestamp": "{{Iso(Start.ToUnixTimeSeconds() + 86400)}}", "score": 1}""");
        Aggregates.OnHarvest(con, kill);
        return kill;
    }

    /// <summary>The standing from `event_counts` is the recount of every account's harvests (own count, total, board, tiers: <see cref="State.CampaignLines"/>), whatever happened to the harvests.</summary>
    [Fact]
    public void TestTheStandingOfTheTableIsTheRecountThroughEveryChange()
    {
        state = New(40);
        void Same(string what)
        {
            var recount = state.CampaignLines(true)!;
            Assert.True(recount.Count > 4, what);
            Assert.Equal(recount, state.CampaignLines(false));
        }
        long Community() => Campaign()["community"]!.GetValue<long>();
        Hogs(A, 5);
        Hogs(A, 2, coat: 79);
        Hogs(A, 3, coat: 0);  // a normal coat
        Hogs(A, 2, species: 6);  // another species
        Hogs(A, 2, at: End);  // after the window
        var hidden = HogHitWith(A, 1);  // permitted
        HogHitWith(A, 10);  // disqualified
        Hogs(B, 4);
        state.Store.SetPlaysEvents(B, false);  // opted out: counted in the total, not on the board
        HogHitWith(C, 10);  // its only hog is disqualified
        Hogs(ME, 3);  // the recorded player's account is left out
        var steam = "76561198000000070";
        state.Store.CreateAccount(70, "banned", new JsonObject(), steam);
        Hogs(70, 6);
        Same("scene");
        Assert.Equal(18L, Community());  // A 8 (the disqualified hog does not count), B 4 (opted out, still in the total), 70: 6
        // a hidden harvest: the rule never looked at it, so it counts as before
        Assert.Equal(200, state.HideTrophy(A, hidden, """{"hidden": true}"""u8.ToArray()));
        Same("hidden");
        Assert.Equal(18L, Community());
        // a ban takes the account's hogs out of the total and the board, its lifting brings them back
        state.Store.Ban(steam, "test", Start.ToUnixTimeSeconds());
        Same("banned");
        Assert.Equal(12L, Community());
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM event_counts WHERE account_id = 70"));
        Assert.True(state.Store.Unban(steam, Start.ToUnixTimeSeconds() + 1));
        Same("unbanned");
        Assert.Equal(18L, Community());
        // a multiplayer harvest moved to its shooter (State.MoveMpHarvests moves the rows and makes both accounts' rows again)
        using (var con = state.Store.Open(A))
        {
            Assert.Equal(1, con.Exec("UPDATE harvests SET account_id = ?, kill_id = 9000 WHERE account_id = $a AND kill_id = 1", D));
            Aggregates.Rebuild(con, A);
            Aggregates.Rebuild(con, D);
        }
        Same("moved");
        Assert.Equal(1L, Campaign(D)["own"]!.GetValue<long>());
        Assert.Equal(7L, Campaign()["own"]!.GetValue<long>());
        Assert.Equal(18L, Community());
        // a new possessed hog shows at once, and a deleted account's go
        Hogs(E, 1);
        Same("new");
        Assert.Equal(1L, Campaign(E)["own"]!.GetValue<long>());
        state.Store.DeleteAccount(70);
        Same("deleted");
        Assert.Equal(13L, Community());
    }

    [Fact]
    public void TestTheTableOfAnEarlierDatabaseIsFilledFromItsHarvestsAtTheStart()
    {
        state = New(40);
        Hogs(A, 7, counted: false);  // harvests from before the table
        Hogs(B, 3, counted: false);
        HogHitWith(C, 10);
        var want = state.CampaignLines(true)!;
        Assert.Contains("community 10", want);
        Assert.Equal("community 0", state.CampaignLines(false)!.Single(l => l.StartsWith("community")));  // nothing was told of them
        var file = state.Store.Backup();  // a consistent copy: the live file's changes may still be in its log
        using (var con = new Store(file).Open())
            con.Exec("DROP TABLE event_counts");
        var started = New(40, db: file);
        Assert.Equal(want, started.CampaignLines(false));
        state = started;
        Assert.Equal(7L, Campaign()["own"]!.GetValue<long>());
    }

    [Fact]
    public void TestASecondStartKeepsTheRowsAndAUnchangedRuleDoesNotCountAgain()
    {
        state = New(40);
        Hogs(A, 7);
        Hogs(B, 2);
        var want = state.CampaignLines(false)!;
        var file = state.Store.Backup();
        using (var con = new Store(file).Open())  // a store opened without a state leaves the table and its mark alone
            Assert.Equal(7L, con.Scalar("SELECT count FROM event_counts WHERE account_id = ?", A));
        var again = New(40, db: file);
        Assert.Equal(want, again.CampaignLines(false));  // the second start: same rule, no refill, nothing counted twice
        using (var con = again.Store.Open())
            con.Exec("UPDATE event_counts SET count = 99 WHERE account_id = ?", A);  // a row a refill would have written again
        var third = New(40, db: file);
        Assert.Equal("count 12 hunter2 True 99", third.CampaignLines(false)!.Single(l => l.StartsWith("count 12 ")));
    }

    /// <summary>A change of what the rule reads (the event's window, the possessed coats) refills the table at the next start: it equals the recount again.</summary>
    [Theory]
    [InlineData("window")]
    [InlineData("coats")]
    public void TestAChangedWindowOrCoatListRefillsAtTheNextStart(string change)
    {
        state = New(40);
        Hogs(A, 5);
        Hogs(A, 2, coat: 79);
        Hogs(B, 3, at: Start.ToUnixTimeSeconds() + 3600);
        Hogs(C, 4, at: End - 1000);
        var before = state.CampaignLines(false)!;
        Assert.Equal(before, state.CampaignLines(true));
        var file = state.Store.Backup();
        var changed = change == "window"
            ? New(40, db: file, season: new("season", "SEASON", [], Start, Start.AddSeconds(86400 + 1)))  // the end moves in: C's hogs are out
            : New(40, db: file, facts: Facts.Parse(CampaignFactsJson.Replace("[45, 79]", "[45]")));  // the coat 79 is no longer possessed: A's two are out
        var after = changed.CampaignLines(false)!;
        Assert.NotEqual(before, after);
        Assert.Equal(changed.CampaignLines(true), after);
        state = changed;
        Assert.Equal(change == "window" ? 7L : 5L, Campaign()["own"]!.GetValue<long>());
    }

    /// <summary>The same change made in settings.json while the server runs (<see cref="State.SetSeasonal"/>) refills the table at once.</summary>
    [Fact]
    public void TestAWindowChangedWhileTheServerRunsRefillsTheTable()
    {
        state = New(40);
        Hogs(A, 5);
        Hogs(C, 4, at: End - 1000);
        var before = state.CampaignLines(false)!;
        state.SetSeasonal(new("season", "SEASON", [], Start, Start.AddSeconds(86400 + 1)));  // the end moves in: C's hogs are out
        var after = state.CampaignLines(false)!;
        Assert.NotEqual(before, after);
        Assert.Equal(state.CampaignLines(true), after);
        state.SetSeasonal(state.Seasonal);  // the same rule: no refill
        Assert.Equal(after, state.CampaignLines(false));
    }

    [Fact]
    public void TestARefillTakenOverByOneOfTheSameRuleIsASuccess()
    {
        state = New(40);
        Hogs(A, 5);
        var first = state.Seasonal!;
        var moved = first with { End = Start.AddSeconds(86400 + 1) };
        string Mark()
        {
            using var con = state.Store.Open();
            return (string)con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'event_counts'")!;
        }
        state.SetSeasonal(moved);
        var rule = Mark();
        state.SetSeasonal(first);
        using (var con = state.Store.Open())  // another process takes the fill over and writes the mark of the same rule
            con.Script($"CREATE TRIGGER taken AFTER INSERT ON aggregate_touched WHEN NEW.account_id = 0 BEGIN UPDATE aggregate_touched SET fill = 0 WHERE account_id = 0; INSERT OR REPLACE INTO aggregate_marks (name, fingerprint) VALUES ('event_counts', '{rule.Replace("'", "''")}'); END");

        state.SetSeasonal(moved);

        Assert.Equal(moved, state.Seasonal);
        Assert.Equal(rule, Mark());
    }

    [Fact]
    public void TestAnEventThatCannotBeBuiltKeepsTheMarkAndAsksForNoRefill()
    {
        state = New(40, facts: Facts.Parse(CampaignFactsJson.Replace("\"events\": {", "\"events\": {\"other\": {\"title\": \"Other\", \"missions\": [], \"items\": [], \"community\": [{\"title\": \"Harvest a Test Deer\"}]}, ")));
        Hogs(A, 5);
        var first = state.Seasonal!;
        using (var con = state.Store.Open())
            con.Exec("UPDATE event_counts SET count = 99 WHERE account_id = ?", A);  // a refill would write it again

        Assert.ThrowsAny<Exception>(() => state.SetSeasonal(first with { Name = "other" }));
        Assert.Equal(first, state.Seasonal);
        state.SetSeasonal(first);

        using var after = state.Store.Open();
        Assert.Equal(99L, after.Scalar("SELECT count FROM event_counts WHERE account_id = ?", A));
    }

    /// <summary>The panel reads the event once: an edit that locks the event while the panel is built does not put a hunter who opted out on its board.</summary>
    [Fact]
    public void TestThePanelsBoardIsOfTheEventThePanelStartedWith()
    {
        state = New(40);
        Hogs(A, 5);
        Hogs(C, 4);
        state.Store.SetPlaysEvents(C, false);
        var build = typeof(State).GetMethod("EventPanelOf", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var standing = typeof(State).GetMethod("CampaignStanding", BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate(build.GetParameters()[3].ParameterType, state);
        Action<string> lap = part => { if (part == "open") state.SetSeasonal(state.Seasonal! with { OptOut = false }); };

        var panel = (JsonObject)build.Invoke(state, [A, null, "", standing, lap])!;

        Assert.True(state.Locked);
        Assert.Single(panel["campaign"]!["leaderboard"]!["rows"]!.AsArray());
    }

    const string SwapFails = "BEFORE DELETE ON event_counts BEGIN SELECT RAISE(ABORT, 'broken table'); END";

    /// <summary>A refill that fails (#2126) leaves the previous event in force, in memory and in `event_counts`: the watch then sets whatever the file says, the edit taken back or the same edit again.</summary>
    [Theory]
    [InlineData(true, SwapFails)]
    [InlineData(false, SwapFails)]
    [InlineData(false, "AFTER INSERT ON aggregate_touched WHEN NEW.account_id = 0 BEGIN UPDATE aggregate_touched SET fill = 0 WHERE account_id = 0; END")]  // another process's refill takes over
    [InlineData(false, "AFTER INSERT ON aggregate_touched WHEN NEW.account_id = 0 BEGIN UPDATE aggregate_touched SET fill = 0 WHERE account_id = 0; INSERT OR REPLACE INTO aggregate_marks (name, fingerprint) VALUES ('event_counts', 'another rule'); END")]
    [InlineData(true, "BEFORE INSERT ON aggregate_touched BEGIN SELECT RAISE(ABORT, 'locked'); END")]  // the first step: rolled back, the mark with it
    public void TestAFailedRefillLeavesThePreviousEventAndTheNextLookSetsWhatTheFileSays(bool takenBack, string broken)
    {
        state = New(40);
        Hogs(A, 5);
        Hogs(C, 4, at: End - 1000);
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        void Write(long end)
        {
            File.WriteAllText(file, SettingsJson($$$"""{"event": {"name": "season", "define": "SEASON", "reserves": [], "start": "{{{Iso(Start.ToUnixTimeSeconds())}}}", "end": "{{{Iso(end)}}}"}}"""));
            File.SetLastWriteTimeUtc(file, new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        var moved = Start.ToUnixTimeSeconds() + 86400 + 1;  // C's hogs are out
        Write(End);
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file, Settings.Load(file, (long)state.Clock())) { Log = log.Add };
        watch.Check();
        var before = state.CampaignLines(false)!;
        using (var con = state.Store.Open())
            con.Exec("CREATE TRIGGER broken " + broken);

        Write(moved);
        watch.Check();
        Assert.Contains(log, l => l.StartsWith("settings: not applied") && l.Contains("tried again at the next look"));
        Assert.Equal(End, state.Seasonal!.End.ToUnixTimeSeconds());
        Assert.Equal(before, state.CampaignLines(false));
        using (var con = state.Store.Open())
            Assert.Null(con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'event_counts'"));  // a start would fill again
        Hogs(A, 1, at: End - 500);  // counts for the previous event only
        Assert.Equal(state.CampaignLines(true), state.CampaignLines(false));

        using (var con = state.Store.Open())
        {
            con.Exec("DROP TRIGGER broken");
            con.Exec("UPDATE event_counts SET count = 99 WHERE account_id = ?", C);  // as a harvest counted by the other rule while the refill ran: filled again
        }
        if (takenBack) Write(End);  // else the next look tries the same edit again
        watch.Check();
        Assert.Equal(takenBack ? End : moved, state.Seasonal!.End.ToUnixTimeSeconds());
        Assert.Equal(state.CampaignLines(true), state.CampaignLines(false));
        Assert.Contains($"count {A} hunter2 True {(takenBack ? 6 : 5)}", state.CampaignLines(false)!);
    }

    /// <summary>A refill that fails before the table's mark is deleted (as `database is locked` on its first `BEGIN`): the community missions are the previous event's again, and the next call fills the table although its mark still matches.</summary>
    [Fact]
    public void TestARefillThatFailsAtItsFirstStepKeepsTheCommunityMissionsAndTheNextLookFillsAgain()
    {
        state = New(40, facts: Facts.Parse(CampaignFactsJson.Replace("\"community\": []", """
            "community": [{"id": 1, "title": "Harvest a Test Deer", "target": 40, "gm": 1, "em": 0}]
            """)));
        Hogs(A, 5);
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        void Write(string name)
        {
            File.WriteAllText(file, SettingsJson($$$"""{"event": {"name": "{{{name}}}", "define": "SEASON", "reserves": [], "start": "{{{Iso(Start.ToUnixTimeSeconds())}}}", "end": "{{{Iso(End)}}}"}}"""));
            File.SetLastWriteTimeUtc(file, new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        Write("season");
        var watch = new GmBonusWatch(state, file, Settings.Load(file, (long)state.Clock())) { Log = _ => { } };
        watch.Check();
        using (var con = state.Store.Open())
            con.Exec("CREATE TRIGGER broken BEFORE DELETE ON aggregate_marks BEGIN SELECT RAISE(ABORT, 'locked'); END");

        Write("other");
        watch.Check();
        Assert.Equal("season", state.Seasonal!.Name);
        Assert.Single(state.EventPanel(A)!["community"]!.AsArray());

        using (var con = state.Store.Open())
        {
            con.Exec("DROP TRIGGER broken");
            con.Exec("UPDATE event_counts SET count = 99 WHERE account_id = ?", A);  // as a harvest counted by the other rule while the refill ran
        }
        Write("season");
        watch.Check();
        Assert.Equal(state.CampaignLines(true), state.CampaignLines(false));
        Assert.Single(state.EventPanel(A)!["community"]!.AsArray());
    }

    /// <summary>A change of the ammunition the event permits changes which hogs count: the next start refills the table without `admin ethics`.</summary>
    [Fact]
    public void TestAChangedAmmunitionListRefillsAtTheNextStart()
    {
        state = New(40);
        Hogs(A, 5);
        HogHitWith(A, 10);  // ammunition 10 is not on the event's list: disqualified
        var before = state.CampaignLines(false)!;
        Assert.Equal(before, state.CampaignLines(true));
        Assert.Contains("community 5", before);
        var changed = New(40, db: state.Store.Backup(), facts: Facts.Parse(CampaignFactsJson.Replace("\"ammo\": [1]", "\"ammo\": [1, 10]")));
        Assert.Equal(changed.CampaignLines(true), changed.CampaignLines(false));
        Assert.Contains("community 6", changed.CampaignLines(false)!);
        state = changed;
    }

    [Fact]
    public void TestANewEventIsFilledAtTheStartAndTheOldOnesRowsAreNotTheStandingOfIt()
    {
        state = New(40);
        Hogs(A, 6);
        Hogs(B, 2);
        var file = state.Store.Backup();
        var winter = New(40, db: file, facts: CampaignFactsOf("winter"), season: new("winter", "WINTER", [], Start, Start.AddSeconds(End - Start.ToUnixTimeSeconds())));
        Assert.Equal(winter.CampaignLines(true), winter.CampaignLines(false));
        Assert.Contains("community 8", winter.CampaignLines(false)!);
        using var con = winter.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM event_counts WHERE event = 'season'"));
        Assert.Equal(2L, con.Scalar("SELECT COUNT(*) FROM event_counts WHERE event = 'winter'"));
        state = winter;
    }

    /// <summary>A rebuild through a store that has no counter (an admin tool) leaves the rows of a live account alone and still empties a banned one.</summary>
    [Fact]
    public void TestARebuildWithoutACounterLeavesTheRowsAndABannedAccountHasNone()
    {
        state = New(40);
        Hogs(A, 3);
        Hogs(B, 2);
        var bare = new Store(state.Store.Backup());
        using var con = bare.Open();
        Aggregates.Rebuild(con, A);
        Assert.Equal(3L, con.Scalar("SELECT count FROM event_counts WHERE account_id = ?", A));
        con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", B);
        Aggregates.Rebuild(con, B);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM event_counts WHERE account_id = ?", B));
    }

    [Fact]
    public void TestCampaignCheckExitsOneOnADifferenceAndPrintsThePanelTimes()
    {
        state = New(40);
        Hogs(A, 3);
        Hogs(B, 2);
        var output = new StringWriter();
        Assert.Equal(0, CampaignCheck.Run(state, 2, output));
        Assert.Contains("0 differ", output.ToString());
        Assert.Contains("with the standing kept", output.ToString());
        Assert.Contains("right after the standing expired", output.ToString());
        Assert.Contains("whole panel answer, from event_counts", output.ToString());
        Assert.Contains(" accounts, each answered once", output.ToString());  // every account that gets a panel, once, in parts, and again while a writer holds the write lock
        Assert.Contains("a writer holding the write lock 200 ms of every 250", output.ToString());
        Assert.Contains("slowest: account", output.ToString());
        using (var con = state.Store.Open())
            con.Exec("UPDATE event_counts SET count = count + 1 WHERE account_id = ?", A);
        output = new StringWriter();
        Assert.Equal(1, CampaignCheck.Run(state, 1, output));
        Assert.Contains("only in event_counts: count 12 hunter2 True 4", output.ToString());
        Assert.Contains("only in the recount: count 12 hunter2 True 3", output.ToString());
        Assert.True(state.RefillCampaignCounts() >= 0);  // the fill alone, as the command times it, makes the table right again
        Assert.Equal(0, CampaignCheck.Run(state, 1, new StringWriter()));
    }

    [Fact]
    public void TestADisqualifiedHogCountsNowhere()
    {
        state = New(40);
        Hogs(A, 5);  // no hit recorded: counts
        HogHitWith(A, 1);  // permitted: counts
        HogHitWith(A, 10);  // ammunition outside the event's list: disqualified
        HogHitWith(B, 10);
        var campaign = Campaign();
        Assert.Equal(6L, campaign["own"]!.GetValue<long>());
        Assert.Equal(6L, campaign["community"]!.GetValue<long>());
        Eq("""[[1, "hunter2", 6]]""", new JsonArray([.. campaign["leaderboard"]!["rows"]!.AsArray().Select(r => (JsonNode?)T(r!["rank"], r["handle"], r["count"]))]));
        Assert.Null(Campaign(B)["leaderboard"]!["rank"]);  // its only hog is disqualified
    }

    [Fact]
    public void TestADisqualifiedHogDoesNotQualifyOrEarnAPrize()
    {
        state = New(40);  // tiers 10, 20, 30; qualify 5
        Hogs(A, 4);
        HogHitWith(A, 10);  // the fifth is disqualified: 4 counted
        Hogs(B, 8);
        Hogs(C, 3);
        state.Clock = () => End;
        var lines = state.EventPrizes(true);
        Assert.Equal(2, lines.Count);
        Assert.Contains("second: 8: gave", lines[0]);
        Assert.StartsWith("gave 150 em$ and Season Campaign Turquoise to 1 accounts (the community made 15,", lines[1]);
    }

    [Fact]
    public void TestTheRecordedPlayersAccountIsNotCounted()
    {
        state = New();
        Hogs(A, 2);
        Hogs(ME, 9);
        var campaign = Campaign();
        Assert.Equal(2L, campaign["community"]!.GetValue<long>());
        Assert.DoesNotContain(campaign["leaderboard"]!["rows"]!.AsArray(), r => (string)r!["handle"]! == "hunter");
    }

    [Fact]
    public void TestAnAccountWithNoEmWalletIsReportedAndNotRecorded()
    {
        PrizeHunt();
        using (var con = state.Store.Open(B))
            con.Exec("DELETE FROM wallet WHERE account_id = $a AND currency = 'em'");
        state.Clock = () => End;
        var lines = state.EventPrizes(true);
        Assert.Contains(lines, l => l.StartsWith("8 second: 12: NOT given"));
        Assert.Contains(lines, l => l.StartsWith("12 hunter2: 12: gave 350 em$"));
        Assert.Contains("1 not given (no em$ wallet)", lines[^1]);
        using (var con = state.Store.Open())
            Eq("[12]", new JsonArray([.. con.Rows("SELECT account_id FROM event_prizes").Select(r => (JsonNode?)(long)r[0])]));
        Assert.Equal(0, (int)state.PublicTrophies(B, 1)["total"]!);
        // once it has a wallet row again the next run gives it the prize, and only it
        using (var con = state.Store.Open(B))
            con.Exec("INSERT INTO wallet (account_id, currency, amount) VALUES ($a, 'em', 0)");
        Assert.Contains(state.EventPrizes(true), l => l.StartsWith("8 second: 12: gave 350 em$"));
        Assert.Equal(1, (int)state.PublicTrophies(B, 1)["total"]!);
    }

    // ---- the website's service reads the real reply

    static readonly JsonObject WebCfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    /// <summary>Sends a service's requests through the loopback server, whatever host they name.</summary>
    sealed class Via(HttpClient server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            foreach (var h in request.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            return server.SendAsync(copy, ct);
        }
    }

    [Fact]
    public async Task TestTheWebsiteReadsTheEventPanelWithItsCampaignBoardAndRewards()
    {
        state = New(40, rewards: """[{"text": "15000 gm$"}, {"text": "Test Scope"}, {"text": "Halloween 2026 Mission"}]""");
        Hogs(A, 12);
        Hogs(B, 3);
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, state, tmp), tmp);
        var browser = new Resurgence.Services.ServerCookie { Value = state.Store.CreateWebSession(A, TimeSpan.FromHours(1)), Host = "web.test" };
        var service = new Resurgence.Services.ServerSeasonalEventsService(new HttpClient(new Via(server.Http)) { BaseAddress = new Uri("http://web.test/") }, browser,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.ServerSeasonalEventsService>.Instance);

        var panel = await service.PanelAsync();

        Assert.NotNull(panel);
        Assert.Equal("Season", panel.Title);
        Assert.Equal((Start, DateTimeOffset.FromUnixTimeSeconds(End)), (panel.Start, panel.End));
        Assert.Equal(("event-season-banner", "event-season-background"), (panel.Banner, panel.Background));
        var mission = Assert.Single(panel.Missions);
        Assert.Equal("Personal", mission.Mission.Name);
        Assert.Equal(
            new (string, int?, int?, string, string?)[]
            {
                ("gm", 15000, null, "15000 gm$", null), ("item", null, 2, "Test Scope", "item-2"), ("trophy", null, null, "Halloween 2026 Mission", "trophy-season-mission"),
            },
            mission.Rewards.Select(r => (r.Kind, r.Amount, r.ItemId, r.Name, r.Slot)));
        var campaign = panel.Campaign!;
        Assert.Equal((5, 12, true, 15), (campaign.Qualify, campaign.Own, campaign.Qualified, campaign.Community));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(End), campaign.Ends);
        Assert.Equal(
            new (int, int, int, string, bool)[]
            {
                (1, 10, 150, "trophy-season-campaign-turquoise", true), (2, 20, 300, "trophy-season-campaign-hematite", false), (3, 30, 350, "trophy-season-campaign-bronze", false),
            },
            campaign.Tiers.Select(t => (t.Level, t.Min, t.Em, t.Trophy, t.Reached)));
        Assert.Equal(1, campaign.Leaderboard.Rank);
        Assert.Equal(new (int, string, int)[] { (1, "hunter2", 12), (2, "second", 3) }, campaign.Leaderboard.Rows.Select(r => (r.Rank, r.Handle, r.Count)));
    }
}
