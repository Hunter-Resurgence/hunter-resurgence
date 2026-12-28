using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The items and the trophy of an event's personal mission (#1356): given with the gm$ and em$, once, grouped in every list, the subscription left out under `unlimited_ammo`, and the catch-up for completions before.</summary>
public class EventMissionRewardsTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    // the 21 reward lines of 1201 with the repeats where they sit in the catalogue (the first appearance of each text orders the panel); 9001 the subscription, 9002 First Aid Kit, 9003 Camping Supplies, 9004 Scent Eliminator Mini,
    // 9005 Wind Indicator, 9006 Face Paint "Shapeless" (the first of that name), 9008 Face Paint "Halloween" (the one `mission_items` names)
    static readonly string Rewards = "[" + string.Join(", ", new[]
    {
        "15000 gm$", "Unlimited Ammo Subscription", "First Aid Kit", "450 em$", "Camping Supplies", "Scent Eliminator Mini", "Wind Indicator", "Face Paint", "Halloween 2026 Mission",
        "First Aid Kit", "First Aid Kit", "Unlimited Ammo Subscription", "Camping Supplies", "Face Paint", "First Aid Kit", "Unlimited Ammo Subscription", "Camping Supplies", "First Aid Kit", "Unlimited Ammo Subscription", "First Aid Kit", "Unlimited Ammo Subscription",
    }.Select(t => $$"""{"text": "{{t}}"}""")) + "]";

    const string FactsJson = """{"format": 1, "events": {"halloween_2026": {"title": "Halloween 2026", "missions": [1201], "items": [], "community": [], "mission_trophy": "Halloween 2026 Mission", "mission_items": {"Face Paint": 9008}}}}""";

    const string Granted = "6× First Aid Kit, 3× Camping Supplies, Scent Eliminator Mini, Wind Indicator, 2× Face Paint, Halloween 2026 Mission";

    State New(bool unlimitedAmmo, string? file = null, long firstAidLimit = 0, bool rifle = false)
    {
        var app = APP;
        foreach (var (id, name) in new[] { (9001, "Unlimited Ammo Subscription"), (9002, "First Aid Kit"), (9003, "Camping Supplies"), (9004, "Scent Eliminator Mini"), (9005, "Wind Indicator"), (9006, "Face Paint"), (9007, "Test Scope"), (9008, "Face Paint") })
            app["items"]!.AsArray().Add(O($$$"""{"id": {{{id}}}, "name": "{{{name}}}", "inventory": {"weight": 0, "capacity": 0, "slots": []}, "fit": {}{{{(id == 9002 && firstAidLimit > 0 ? $", \"ownLimit\": {firstAidLimit}" : "")}}}}"""));
        if (rifle)  // "Wind Indicator", a reward of the event mission, becomes a weapon that fits the ammunitions 9009 and 9004 (a reward too)
        {
            var weapon = app["items"]!.AsArray().Single(i => (long)i!["id"]! == 9005)!;
            (weapon["cat"], weapon["fit"]) = (1, O("""{"3": [{"id": 9009}, {"id": 9004}]}"""));
            app["items"]!.AsArray().Single(i => (long)i!["id"]! == 9004)!["cat"] = 3;
            app["items"]!.AsArray().Add(O("""{"id": 9009, "name": "Test Round", "cat": 3, "inventory": {"weight": 0, "capacity": 0, "slots": []}, "fit": {}}"""));
        }
        app["missions"] = JsonNode.Parse($$"""
            [{"id": 1201, "title": "Progressive Pursuits", "dependencies": [], "rewards": {{Rewards}}, "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
             {"id": 11, "title": "Regular", "dependencies": [], "rewards": [{"text": "10 gm$"}, {"text": "Test Scope"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]
            """);
        return state = new State(Path.Combine(tmp, file ?? $"{unlimitedAmmo}.db"), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: Facts.Parse(FactsJson),
            seasonal: new SeasonalEvent("halloween_2026", "HALLOWEEN", [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200)),  // the event mission is there only while its event runs
            sampleInfos: (JsonArray)JsonNode.Parse("""[{"item_id": 9004, "units": 10}, {"item_id": 9009, "units": 10}]""")!)
        { UnlimitedAmmo = unlimitedAmmo };
    }

    static JsonNode[] Kill(int individual) => AccountIsolationTests.Harvest(individual, 72270);

    Dictionary<long, long> Owned(long account = ME)
    {
        using var con = state.Store.Open(account);
        return con.Rows("SELECT item_id, COUNT(*) FROM items WHERE account_id = $a AND item_id >= 9000 GROUP BY item_id").ToDictionary(r => (long)r[0], r => (long)r[1]);
    }

    List<JsonNode> Trophies(long account = ME)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT node FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'").Select(r => JsonNode.Parse((string)r[0])!)];
    }

    [Fact]
    public void AWeaponGivenAsAMissionRewardComesWithItsAmmunition()
    {
        New(unlimitedAmmo: true, rifle: true);
        Complete();
        Assert.Equal((1, 1, 1), (Owned()[9005], Owned()[9009], Owned()[9004]));  // 9004 comes in the same grant as the weapon: one box, not two
    }

    double Gm() => state.Wallet(ME)["gm"]!.GetValue<double>();
    double Em() => state.Wallet(ME)["em"]!.GetValue<double>();

    /// <summary>The event mission 1201 completed by one harvest.</summary>
    void Complete(long id = 1201)
    {
        Assert.True(state.MissionCall(ME, "activate", System.Text.Encoding.ASCII.GetBytes($"mission_id={id}")));
        Hb(Kill(71 + (int)id));
    }

    [Fact]
    public void TestCompletingTheEventMissionGivesItsItemsAndTrophyOnceWithTheMoney()
    {
        New(unlimitedAmmo: true);
        var (gm, em) = (Gm(), Em());
        Complete();
        Assert.True(Gm() >= gm + 15000);
        Assert.Equal(em + 450, Em());
        Assert.Equal(new Dictionary<long, long> { [9002] = 6, [9003] = 3, [9004] = 1, [9005] = 1, [9008] = 2 }, Owned());  // no subscription: every player has unlimited ammunition
        var trophy = Assert.Single(Trophies());
        Eq("""["Halloween 2026 Mission", null, 1]""", T(trophy["name"], trophy["competition_id"], trophy["id"]));
        Assert.EndsWith("/content/trophies/halloween_2026_mission.png", (string)trophy["image"]!);
        Assert.Null(trophy["trophy_id"]);
        Assert.True((long)trophy["ts"]! > 0);
        Hb(Kill(90));  // a heartbeat after the completion: nothing more
        Assert.Equal(6, Owned()[9002]);
        Assert.Single(Trophies());
        Assert.Equal(em + 450, Em());
    }

    [Fact]
    public void TestAMissionOpenedAgainGivesItsItemsAndTrophyNoMore()
    {
        New(unlimitedAmmo: true);
        Complete();
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE missions SET state = 2, objectives = '[]', since = (SELECT MAX(id) FROM events WHERE account_id = $a), seen = (SELECT MAX(id) FROM events WHERE account_id = $a) WHERE account_id = $a AND mission_id = 1201");
        var em = Em();
        Hb(Kill(91));
        Assert.Equal(em + 450, Em());  // the money is paid at every completion (an operator's reset says so)
        Assert.Equal(new Dictionary<long, long> { [9002] = 6, [9003] = 3, [9004] = 1, [9005] = 1, [9008] = 2 }, Owned());
        Assert.Single(Trophies());
    }

    [Fact]
    public void TestTheSubscriptionIsGivenAndShownOnlyWithoutUnlimitedAmmo()
    {
        New(unlimitedAmmo: false);
        Complete();
        Assert.Equal(5, Owned()[9001]);
        Assert.Equal("15000 gm$, 450 em$, 5× Unlimited Ammo Subscription, 6× First Aid Kit, 3× Camping Supplies, Scent Eliminator Mini, Wind Indicator, 2× Face Paint, Halloween 2026 Mission", Reward(1201));
    }

    [Fact]
    public void TestAnItemOverItsOwnLimitIsGivenUpToTheLimitAndTheRestIsLogged()
    {
        New(unlimitedAmmo: true, firstAidLimit: 4);
        var log = ConsoleLines(() => Complete());
        Assert.Equal(4, Owned()[9002]);
        Assert.Contains(log, l => l.Contains("2 of 6 x First Aid Kit not given"));
        Assert.Equal(3, Owned()[9003]);
    }

    [Fact]
    public void TestAReplacingRestoreMakesTheMissionGiveItsItemsAndTrophyAgain()
    {
        New(unlimitedAmmo: true);
        Complete();
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            PlayerRows.ClearModel(con);  // what a restore over the account does first: its items, trophies and missions go
            con.Commit();
        }
        Assert.Empty(Owned());
        Assert.Empty(Trophies());
        Hb();  // the kill before was answered: an equal one now is no resend
        Complete();
        Assert.Equal(6, Owned()[9002]);
        Assert.Single(Trophies());
    }

    [Fact]
    public void TestAnAdoptedAccountKeepsItsGivenRows()
    {
        New(unlimitedAmmo: true);
        Complete();
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            Restorer.Adopt(con, ME, 99);
            con.Commit();
        }
        using (var con = state.Store.Open(99))
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM mission_rewards WHERE account_id = $a"));
        Assert.Equal(6, Owned(99)[9002]);
    }

    [Fact]
    public void TestAFaceTextTheEventNamesIsThatVariantAndAnyOtherTheFirstOfItsName()
    {
        New(unlimitedAmmo: true);
        Complete();
        Assert.Equal(2, Owned()[9008]);
        Assert.False(Owned().ContainsKey(9006));
        Assert.Equal(3, Owned()[9003]);
    }

    [Fact]
    public void TestARegularMissionsItemsAreNotGiven()
    {
        New(unlimitedAmmo: true);
        Complete(11);
        Assert.Empty(Owned());
        Assert.Empty(Trophies());
    }

    // the shipped Christmas mission (#1989): each reward text that names several catalogue items (the sweater, the mittens, the tents, the tripod) is the variant `mission_items` names
    [Fact]
    [Trait("Category", "Integration")]
    public async Task TestTheShippedChristmasMissionGivesTheNamedVariantsAndTheTrophy()
    {
        string[] texts = ["Santa Hat", "Holiday Sweater", "Holiday Mittens", "Classicly Ugly Sweater", "Happy Camper Tent", "Trapper Tent", "Tripod Stand"];
        var items = new (long Id, string Name)[] { (971, texts[0]), (709, texts[1]), (383, texts[1]), (711, texts[2]), (581, texts[2]), (1169, texts[3]), (1168, texts[3]), (1193, texts[4]), (1194, texts[4]), (367, texts[5]), (1195, texts[5]), (156, texts[6]), (522, texts[6]) };
        var app = APP;
        foreach (var (id, name) in items)
            app["items"]!.AsArray().Add(O($$$"""{"id": {{{id}}}, "name": "{{{name}}}", "inventory": {"weight": 0, "capacity": 0, "slots": []}, "fit": {}}"""));
        var rewards = string.Join(", ", new[] { "20000 gm$", "375 em$" }.Concat(texts).Append("Christmas 2026 Mission").Select(t => $$"""{"text": "{{t}}"}"""));
        app["missions"] = JsonNode.Parse($$"""[{"id": 1301, "title": "Christmas in Hemmeldal", "dependencies": [], "rewards": [{{rewards}}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]""");
        state = new State(Path.Combine(tmp, "xmas.db"), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")),
                          seasonal: new("christmas", "CHRISTMAS", [1], DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
        { UnlimitedAmmo = true };
        // a player who finished the mission before the picture was named by year: his row, and its record
        state.CreateAccount(8, "second");
        using (var con = state.Store.Open(8))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "1", O($$"""{"id": 1, "name": "Christmas 2026 Mission", "image": "{{BASE}}/content/trophies/christmas_mission.png", "ts": 1}"""));
            con.Exec("INSERT INTO missions (account_id, mission_id, state, objectives, since, seen, kept) VALUES ($a, 1301, 3, '[]', 0, 0, '[]')");
            con.Exec("INSERT INTO mission_rewards (account_id, mission_id, ts) VALUES ($a, 1301, 1)");
            con.Commit();
        }
        Complete(1301);
        Assert.StartsWith("gave the items and trophy of completed event missions to 0 mission rows", state.MissionRewardsCatchUp(true)[^1]);
        Assert.Equal("trophy-christmas-2026-mission", (string)state.EventPanel(ME)!["missions"]![0]!["rewards"]!.AsArray().Single(r => (string)r!["kind"]! == "trophy")!["slot"]!);
        // the game's own trophy list: the new name for the new row, the old row's address unchanged
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        foreach (var (account, picture) in new[] { (ME, "christmas_2026_mission"), (8L, "christmas_mission") })
        {
            var token = state.Store.CreateToken(account);
            var reply = await server.SendAsync("POST", "api.test", Replay.TROPHY_LIST, [("Content-Type", "application/x-www-form-urlencoded"), ("X-Hun-Session", token), ("Authorization", "Bearer " + token)],
                                               System.Text.Encoding.ASCII.GetBytes($"user_id={account}&oauth_access_token={token}"));
            var row = Assert.Single(JsonNode.Parse(reply.Body)!["trophies"]!.AsArray())!;
            Assert.EndsWith($"/content/trophies/{picture}.png", (string)row["image"]!);
        }
        using (var con = state.Store.Open(ME))
            Assert.Equal<long>([383, 522, 581, 971, 1168, 1194, 1195], con.Rows($"SELECT item_id FROM items WHERE account_id = $a AND item_id IN ({string.Join(",", items.Select(i => i.Id))}) ORDER BY item_id").Select(r => (long)r[0]));
        Assert.Equal("Christmas 2026 Mission", (string)Assert.Single(Trophies())["name"]!);
    }

    // an event key without a year is reused by a later year: every shipped mission trophy's picture is named by year
    [Fact]
    public void TestEveryShippedMissionTrophyPictureIsNamedByYear()
    {
        var facts = Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json"));
        foreach (var name in facts.EventNames.Where(n => facts.EventOf(n)?["mission_trophy"] is not null))
            Assert.Matches(@"_\d{4}_mission\z", (string?)facts.EventOf(name)!["mission_trophy_image"] ?? $"{name}_mission");
    }

    [Fact]
    public void TestTheMissionsPageAndThePanelListOneGroupedRowPerReward()
    {
        New(unlimitedAmmo: true);
        Assert.Equal($"15000 gm$, 450 em$, {Granted}", Reward(1201));
        Assert.Equal("10 gm$, Test Scope", Reward(11));
    }

    string Reward(long mission) => (string)state.WebMissions(ME)!["missions"]!.AsArray().Single(m => (long)m!["id"]! == mission)!["reward"]!;

    [Fact]
    public void TestTheCatchUpGivesACompletedMissionItsMissingRewardsOnce()
    {
        New(unlimitedAmmo: true);
        state.CreateAccount(8, "second");
        state.CreateAccount(9, "restored");
        state.CreateAccount(10, "open");
        foreach (var (account, kept, done) in new[] { (8L, "[]", 3), (9L, "*", 3), (10L, "[]", 2) })
        {
            using var con = state.Store.Open(account);
            con.Begin();
            con.Exec("INSERT INTO missions (account_id, mission_id, state, objectives, since, seen, kept) VALUES ($a, 1201, ?, '[]', 0, 0, ?)", done, kept);
            con.Commit();
        }
        Complete();  // ME completes after the change: already recorded
        var lines = state.MissionRewardsCatchUp(false);
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("8 second: mission 1201: would give " + Granted, lines[0]);
        Assert.Empty(Owned(8));  // a dry run writes nothing
        state.MissionRewardsCatchUp(true);
        Assert.Equal(new Dictionary<long, long> { [9002] = 6, [9003] = 3, [9004] = 1, [9005] = 1, [9008] = 2 }, Owned(8));
        Assert.Equal("Halloween 2026 Mission", (string)Assert.Single(Trophies(8))["name"]!);
        Assert.Empty(Owned(9));  // a restored completion is the original's
        Assert.Empty(Owned(10));  // not completed
        Assert.Equal(6, Owned()[9002]);  // ME was not given again
        Assert.Single(Trophies());
        Assert.StartsWith("gave the items and trophy of completed event missions to 0 mission rows", state.MissionRewardsCatchUp(true)[^1]);  // a second run gives nothing
        Assert.Equal(6, Owned(8)[9002]);
    }
}
