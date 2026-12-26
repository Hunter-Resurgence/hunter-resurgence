using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;

using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>In a multiplayer game a harvest counts for the player who shot the animal last, and only for that player (#857): `State.CreditOf` and `CreditHarvest`, and the cleanup of past harvests
/// (`admin mp-harvests`, `State.MoveMpHarvests`). The players are invented; the mule deer buck scores 168.8186 and pays round(66.4) gm$, as in `StateTests`.</summary>
public partial class MpHarvestTests : StateTestBase
{
    const long HOST = 11, GUEST = 12, THIRD = 13;
    const string Start = "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0";
    double now = 1_000_000;

    public MpHarvestTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        foreach (var (id, handle) in new[] { (HOST, "host"), (GUEST, "guest"), (THIRD, "third") })
            state.CreateAccount(id, handle);
    }

    JsonArray Beat(long who, params JsonNode[] events) => Reply(state.HeartbeatReply(who, Events(events)))["updates"]!.AsArray();

    /// <summary>HOST hosts a game and `guests` join it.</summary>
    void Game(params long[] guests)
    {
        state.HostGame(HOST, "host-session", Encoding.UTF8.GetBytes($"{Start}&name=Camp&max_players=3"));
        Beat(HOST, O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}"""));
        var id = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        foreach (var guest in guests)
            Assert.Null(state.JoinGame(guest, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={id}&loadout_id=0")).Error);
    }

    /// <summary>`minutes` pass, HOST and GUEST sending a heartbeat every minute, so their game goes on.</summary>
    void Pass(int minutes)
    {
        for (var i = 0; i < minutes; i++)
        {
            now += 60;
            Beat(HOST);
            Beat(GUEST);
        }
    }

    static JsonNode Spawn(int individual, int weight = 98120) =>
        O($$"""{"event": 7, "individual": {{individual}}, "species": 1, "gender": 0, "weight_grams": {{weight}}, "texture": 1}""");

    static JsonNode Hit(int individual, int distance = 8250, int species = 2) =>
        O($$"""{"event": 1, "individual": {{individual}}, "species": {{species}}, "distance_cms": {{distance}}, "organ1": 17, "organ2": 8388610, "weapon_id": 5, "ammunition_id": 10, "animal_state": 3}""");

    static JsonObject MuleAntler(int beam, int[] h, int[] g)
    {
        var antler = new JsonObject { ["circumference_h1"] = h[0], ["circumference_h2"] = h[1], ["circumference_h3"] = h[2], ["circumference_h4"] = h[3] };
        antler["points"] = new JsonArray(new[] { new JsonObject { ["length"] = beam, ["type"] = 0 } }
            .Concat(g.Select((v, i) => new JsonObject { ["length"] = v, ["type"] = i + 1 })).ToArray<JsonNode?>());
        return antler;
    }

    /// <summary>What the player who shoots the buck sends.</summary>
    static JsonNode[] Shot(int individual, int distance = 8250) => [Spawn(individual), Hit(individual, distance)];

    /// <summary>What the player who skins the buck sends: its spawn (unless he sent it with his shot), its trophy measurement and the harvest (the seed makes each event 3 unique, as a real one is).</summary>
    static JsonNode[] Skinned(int individual, int seed = 1, bool spawn = true, int weight = 98120)
    {
        var trophy = O($$"""{"event": 22, "individual": {{individual}}, "greatest_spread": 640, "tip_to_tip_spread": 600, "inside_spread_of_main_beams": 560}""");
        trophy["right_antler"] = MuleAntler(750, [125, 125, 100, 100], [125, 500, 375, 250]);
        trophy["left_antler"] = MuleAntler(800, [150, 125, 125, 100], [125, 450, 375, 250]);
        var harvest = O($$"""{"event": 3, "individual": {{individual}}, "extended_species": 1, "trophy_integrity": 100000, "antlers_seed": {{seed}}}""");
        return spawn ? [Spawn(individual, weight), trophy, harvest] : [trophy, harvest];
    }

    [Theory]
    [InlineData(14, 0, 104, 98120, 1)]  // the guest's game lacks the host's event coat
    [InlineData(14, 104, 0, 98120, 1)]
    [InlineData(14, 104, 104, 98120, 1)]
    [InlineData(14, 0, 12, 98120, 1)]  // two ordinary coats: the games' content versions share them out differently
    [InlineData(49, 1, 0, 98120, 1)]  // lynx
    [InlineData(8, 0, 1, 98120, 1)]  // moose
    [InlineData(14, 0, 104, 7000, 2)]  // another weight: two animals, whatever the coats
    public void OneAnimalStaysOneHarvestWhenTheTwoGamesDrawDifferentCoats(int species, int guestCoat, int hostCoat, int hostWeight, long harvests)
    {
        Game(GUEST);
        Beat(GUEST, Hit(460, species: species + 1));
        Beat(GUEST, Sighted(species, guestCoat, 98120, 1));
        Beat(HOST, Sighted(species, hostCoat, hostWeight, 2));
        Assert.Equal(harvests, Count(GUEST, "harvests") + Count(HOST, "harvests"));
    }

    [Fact]
    public void AThirdPlayersCoatIsNotComparedWithTheShootersEither()
    {
        Game(GUEST, THIRD);
        Beat(GUEST, Hit(460, species: 15));
        Beat(GUEST, Sighted(14, 12, 98120, 1)[0]);
        Beat(THIRD, Sighted(14, 104, 98120, 2));  // the shooter's harvest
        Beat(HOST, Sighted(14, 0, 98120, 3));
        Assert.Equal((1L, 0L, 0L), (Count(GUEST, "harvests"), Count(THIRD, "harvests"), Count(HOST, "harvests")));
    }

    /// <summary>The spawn record and the harvest of one player's game.</summary>
    static JsonNode[] Sighted(int species, int coat, int weight, int seed) =>
        [O($$"""{"event": 7, "individual": 460, "species": {{species}}, "gender": 0, "weight_grams": {{weight}}, "texture": {{coat}}}"""),
         O($$"""{"event": 3, "individual": 460, "extended_species": {{species}}, "trophy_integrity": 100000, "antlers_seed": {{seed}}}""")];

    long Count(long account, string table, string where = "1")
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE account_id = $a AND {where}")!;
    }

    double Gm(long account) => Py.D(state.Wallet(account)["gm"]);

    JsonArray KillsOf(long account) => Reply(state.ExpeditionReply(account, "{}"u8.ToArray()))["kills"]!.AsArray();

    static bool Paid(JsonArray updates, double balance) => updates.Any(u => Py.Eq(u!["update"], 15) && Py.D(u["amount"]) == balance);

    JsonObject? StoredContext(State s, long account, long kill)
    {
        using var con = s.Store.Open(account);
        return State.StoredKillContext(con, kill);
    }

    [Fact]
    public void TestAKillCreditedToItsShooterRecordsTheGameTheShootersHitsAndThatItWasPickedUp()
    {
        Game(GUEST);
        state.SetHarvestGmBonuses([new(2, now - 10, now + 3600, "Weekend")]);
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));
        var hits = new List<long>();
        using (var con = state.Store.Open(GUEST))
            hits.AddRange(con.Rows("SELECT id FROM events WHERE account_id = $a AND event = 1").Select(r => (long)r[0]));
        var kill = StoredContext(state, GUEST, 1)!;
        Assert.Null(StoredContext(state, HOST, 1));  // the harvester holds no kill
        Eq($$"""{"game": {{kill["session"]!["game"]}}, "host": {{HOST}}, "is_host": false}""", kill["session"]);
        Assert.True((bool)kill["picked"]!);
        Eq($$"""{"count": 1, "first": {{hits.Single()}}, "last": {{hits.Single()}} }""", kill["hits"]);
        Assert.Equal(2.0, (double)kill["pay"]!["multiplier"]!);
        Assert.Equal(133, (long)kill["pay"]!["gm"]!);
        Assert.Equal(66, (long)kill["pay"]!["base"]!);
        Eq("""{"min": 30.0, "max": 260.0, "multiplier": 1.1}""", kill["score"]!["variant"]);
        Assert.Equal(168.8186, (double)kill["score"]!["value"]!);
    }

    [Fact]
    public void TestAKillRecordsTheSettingsVersionOfItsDecisionAlthoughTheyAreReloadedBeforeItIsRecorded()
    {
        Game();  // the host is alone in it: its hits read the session, which is where the reload happens
        state.SetHarvestGmBonuses([new(3, now - 10, now + 3600, "Weekend")]);  // the bonus the reload will bring is in the events log already: the reload inside the heartbeat's write reads it and writes nothing
        state.SetHarvestGmBonuses([new(2, now - 10, now + 3600, "Weekend")]);
        var decided = state.GmDecision(now).Settings;
        var (calls, reloadAt) = (0, int.MaxValue);
        var hidden = state.games.Hidden;
        state.games.Hidden = ids =>
        {
            if (++calls == reloadAt)
                state.SetHarvestGmBonuses([new(3, now - 10, now + 3600, "Weekend")]);  // after the heartbeat decided its pay, before the kill is recorded
            return hidden!(ids);
        };
        Beat(HOST, Spawn(461));  // a heartbeat with no hit reads the session as often as it does before it decides: the next read is the hit's
        reloadAt = calls + 1;
        calls = 0;
        Beat(HOST, [.. Shot(460), .. Skinned(460, spawn: false)]);
        Assert.True(calls >= reloadAt);
        Assert.NotEqual(decided, state.GmDecision(now).Settings);
        var kill = StoredContext(state, HOST, 1)!;
        Assert.Equal(decided, (string)kill["versions"]!["settings"]!);
        Assert.Equal(2.0, (double)kill["pay"]!["multiplier"]!);
    }

    [Fact]
    public void TestAShooterWhoLeftAfterAnEarlierRecordedEventOfTheHeartbeatIsNotPaidForTheHarvest()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        var (calls, hideAt) = (0, int.MaxValue);
        var hidden = state.games.Hidden;
        state.games.Hidden = ids => ++calls == hideAt ? [GUEST] : hidden!(ids);  // the shooter is banned at the session read of the harvest
        Beat(HOST, Spawn(461));
        hideAt = calls + 2;  // the reads before the heartbeat decides, then the miss's (the cached one), then the harvest's own
        calls = 0;
        Beat(HOST, [O("""{"event": 21, "individual": 460, "weapon_id": 5, "ammunition_id": 10}"""), .. Skinned(460, spawn: false)]);
        Assert.True(calls >= hideAt);
        Assert.Equal((1L, 0L), (Count(HOST, "kills"), Count(GUEST, "kills")));  // the harvest stays the harvester's, as it does when the shooter is hidden before the heartbeat
    }

    [Fact]
    public void TestAKillCreditedOnTheHarvestersSpawnRecordsWhichRowItWasJudgedBy()
    {
        Game(GUEST);
        Beat(GUEST, Hit(460));  // the shooter sent no spawn of the animal
        Beat(HOST, Skinned(460));
        long spawn;
        using (var con = state.Store.Open(HOST))
            spawn = (long)con.Scalar("SELECT id FROM events WHERE account_id = $a AND event = 7")!;
        Eq($$"""{"source": "harvester", "row": {{spawn}} }""", StoredContext(state, GUEST, 1)!["fallback"]);
        Assert.Null(StoredContext(state, GUEST, 1)!["sighting"]);
    }

    [Fact]
    public void TestTheHarvestOfAnAnimalAnotherPlayerShotIsThatPlayersAndTheHarvesterGetsNothing()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        var mine = Beat(HOST, Skinned(460));
        Assert.DoesNotContain(mine, u => Py.Eq(u!["update"], 15));
        var screen = Assert.Single(mine, u => Py.Eq(u!["update"], 6))!;  // the harvester's confirm-kill screen shows the shooter's score and the reward he was paid (#1441), and has nothing to taxidermize
        Eq("""[460, 1, 168.8186, "Score: 168.8186", 66.4, 0]""", T(screen["individual"], screen["trophy_shot"], screen["score"], screen["score_text"], screen["css"], screen["kill_id"]));
        Assert.DoesNotContain(mine, u => Py.Eq(u!["update"], 3));  // no notice
        Assert.False(state.HarvestScreenOwn(HOST));  // the page keeps Taxidermize disabled
        Assert.Equal(404, state.Taxidermize(HOST, 0, State.TAXIDERMY, "em").Status);
        Assert.Empty(Beat(HOST));  // nothing more is queued for him
        Assert.Equal((0L, 0L, 33.0), (Count(HOST, "kills"), Count(HOST, "harvests"), Gm(HOST)));
        Assert.Equal((0L, 0L), (Count(HOST, "wallet_log", "summary LIKE 'CSS Reward%'"), Count(HOST, "pending")));  // the amount on his screen is no payment of his
        Assert.Equal(0L, Count(HOST, "events", "event = 3"));  // not in the harvester's events: no statistic, no mission replay
        Assert.Null(state.HarvestReply(HOST, 1));

        var next = Beat(GUEST);  // the shooter's running hunt gets the gold with its next heartbeat, but no update 6: its game never opened a confirm-kill screen for it
        Assert.DoesNotContain(next, u => Py.Eq(u!["update"], 6));
        Assert.True(Paid(next, 99));
        Assert.Equal((1L, 1L, 99.0, 1L), (Count(GUEST, "kills"), Count(GUEST, "harvests"), Gm(GUEST), Count(GUEST, "wallet_log", "summary LIKE 'CSS Reward%'")));  // paid once
        Eq("168.8186", Reply(state.HarvestReply(GUEST, 1)!)["score"]);
        var kill = Assert.Single(KillsOf(GUEST))!;
        var hit = Assert.Single(kill["hits"]!.AsArray())!;  // the shooter's weapon and distance are on the score sheet
        Assert.Equal((82500.0, 5.0, 10.0), (Py.D(hit["distance"]), Py.D(hit["weapon_id"]), Py.D(hit["ammo_id"])));
        Assert.Empty(KillsOf(HOST));
    }

    const long LOCKED = 14;
    const string LockedSteam = "76561190000004099";

    [Fact]
    public void TestAHarvestIsNotCreditedToAMemberLockedBeforeThePickupAndAScreenStopsNamingOneLockedAfterwards()
    {
        state.CreateAccount(LOCKED, "locked_hunter", LockedSteam);
        Game(LOCKED);
        Beat(LOCKED, Shot(470));
        Assert.Equal(200, Locks.LockAccount(state, LockedSteam, "a dispute").Status);  // locked after the shot, before the pickup
        Beat(HOST, Skinned(470));
        Assert.Equal((1L, 0L), (Count(HOST, "kills"), Count(LOCKED, "kills")));  // the harvest stays the harvester's, and nothing is written to the locked account
        Assert.Equal(0L, Count(LOCKED, "harvests"));
    }

    [Fact]
    public void TestAHarvestScreenThatNamedTheShooterStopsNamingHimOnceHeIsLocked()
    {
        state.CreateAccount(LOCKED, "locked_hunter", LockedSteam);
        Game(LOCKED);
        Beat(LOCKED, Shot(471));
        Beat(HOST, Skinned(471));
        Eq("""{"taxidermy": false, "credited_to": "locked_hunter"}""", state.HarvestScreen(HOST));
        Assert.Equal(200, Locks.LockAccount(state, LockedSteam, null).Status);  // between the credit and the screen's read
        Eq("""{"taxidermy": false}""", state.HarvestScreen(HOST));  // still not the harvester's to taxidermize, but no name
    }

    [Fact]
    public void TestTheHarvestScreenNamesTheShooterAndTheRunningBonusAndTheHarvesterGetsTheBonusAmountButNoPayment()
    {
        Game(GUEST);
        Eq("""{"taxidermy": true}""", state.HarvestScreen(HOST));  // no bonus, no harvest of a friend's: neither field
        state.SetHarvestGmBonuses([new(2, now - 10, now + 3600, "Weekend")]);
        Beat(GUEST, Shot(460));
        var screen = Assert.Single(Beat(HOST, Skinned(460)), u => Py.Eq(u!["update"], 6))!;
        Assert.Equal((132.8, 0.0), (Py.D(screen["css"]), Py.D(screen["kill_id"])));  // what the shooter is paid: round(66.4 x 2) = 133 gm$, the bonus included
        Eq("""{"taxidermy": false, "credited_to": "guest", "bonus": {"multiplier": 2.0, "name": "Weekend"}}""", state.HarvestScreen(HOST));
        Eq("""{"taxidermy": true, "bonus": {"multiplier": 2.0, "name": "Weekend"}}""", state.HarvestScreen(GUEST));  // every confirm-kill page shows a running bonus; the shooter's own screen has no "Shot by"
        Assert.Null(state.Store.Rename(GUEST, "guest2", true, false, (long)now, 0).Refusal);  // the shooter renames: the line names him as he is now
        Eq("""{"taxidermy": false, "credited_to": "guest2", "bonus": {"multiplier": 2.0, "name": "Weekend"}}""", state.HarvestScreen(HOST));
        Beat(GUEST);
        Assert.Equal((33.0, 0L, 33.0 + 133, 1L), (Gm(HOST), Count(HOST, "wallet_log", "summary LIKE 'CSS Reward%'"), Gm(GUEST), Count(GUEST, "wallet_log", "summary LIKE 'CSS Reward%'")));  // paid once, to the shooter
        Beat(HOST, Skinned(461, 2));  // his own next harvest: no "Shot by", the bonus stays
        Eq("""{"taxidermy": true, "bonus": {"multiplier": 2.0, "name": "Weekend"}}""", state.HarvestScreen(HOST));
        state.SetHarvestGmBonuses([new(1.25, now - 10, now + 3600)]);  // a bonus with no name of its own
        Eq("""{"taxidermy": true, "bonus": {"multiplier": 1.25, "name": null}}""", state.HarvestScreen(HOST));
        state.SetHarvestGmBonuses([new(1, now - 10, now + 3600)]);  // x1 changes nothing: no line
        Eq("""{"taxidermy": true}""", state.HarvestScreen(HOST));
        state.SetHarvestGmBonuses([new(2, now - 10, now + 3600, "Weekend")]);
        now += 7200;  // the period is over
        Eq("""{"taxidermy": true}""", state.HarvestScreen(HOST));
    }

    [Fact]
    public void TestAHarvestOfAnAnimalTheHarvesterShotLastIsUnchanged()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        var updates = Beat(HOST, [.. Shot(460, 5000), .. Skinned(460, spawn: false)]);  // the host's hit is the newest
        Assert.True(Paid(updates, 99));
        Assert.Equal((1L, 99.0, 0L, 33.0), (Count(HOST, "kills"), Gm(HOST), Count(GUEST, "kills"), Gm(GUEST)));
        Assert.Equal(50000.0, Py.D(Assert.Single(KillsOf(HOST)[0]!["hits"]!.AsArray())!["distance"]));
        Assert.True(state.HarvestScreenOwn(HOST));
    }

    [Fact]
    public void TestTheTaxidermyAnswerFollowsTheLatestHarvest()
    {
        Game(GUEST);
        Assert.True(state.HarvestScreenOwn(HOST));  // no harvest yet
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));  // the guest's
        Assert.False(state.HarvestScreenOwn(HOST));
        Assert.True(state.HarvestScreenOwn(GUEST));  // the shooter's own screen is not touched
        Beat(HOST);  // a heartbeat with no harvest keeps the answer
        Assert.False(state.HarvestScreenOwn(HOST));
        Beat(HOST, Skinned(461, 2));  // his own next harvest (nobody hit it)
        Assert.True(state.HarvestScreenOwn(HOST));
        Beat(GUEST, Shot(462));
        Beat(HOST, [.. Skinned(462, 3), .. Skinned(463, 4)]);  // one heartbeat: the guest's harvest, then his own: the screen is the last one's
        Assert.True(state.HarvestScreenOwn(HOST));
        Beat(GUEST, Shot(464));
        Beat(HOST, [.. Skinned(465, 5), .. Skinned(464, 6)]);  // and the other way round
        Assert.False(state.HarvestScreenOwn(HOST));
    }

    [Fact]
    public void TestWithTwoShootersTheLastOneWins()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460, 8250));
        Beat(HOST, Shot(460, 5000));  // newer
        Beat(GUEST, Skinned(460));  // the guest skins it, the host shot it last
        Assert.Equal((1L, 99.0, 0L, 33.0), (Count(HOST, "kills"), Gm(HOST), Count(GUEST, "kills"), Gm(GUEST)));
        Beat(HOST);
        Assert.Equal(50000.0, Py.D(Assert.Single(KillsOf(HOST)[0]!["hits"]!.AsArray())!["distance"]));
    }

    [Fact]
    public void TestASecondHarvestOfTheSameAnimalIsIgnored()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460, 1));  // the guest's
        Beat(HOST, Skinned(460, 2));  // the host skins it again
        var third = Beat(GUEST, Skinned(460, 3));  // and the guest too
        Assert.Equal((1L, 99.0, 1L, 1L), (Count(GUEST, "kills"), Gm(GUEST), Count(GUEST, "events", "event = 3"), Count(GUEST, "harvests")));
        Assert.Equal((0L, 33.0, 0L), (Count(HOST, "kills"), Gm(HOST), Count(HOST, "events", "event = 3")));
        Assert.DoesNotContain(third, u => Py.Eq(u!["update"], 6));  // the moved harvest's score is the harvester's screen's only, and the dropped harvest has none
        // a new animal is a new harvest
        Beat(GUEST, Shot(461));
        Beat(HOST, Skinned(461, 4));
        Assert.Equal(2L, Count(GUEST, "kills"));
    }

    [Fact]
    public void TestAnAnimalNobodyHitIsTheHarvestersAndSoIsOneHitAsAnotherSpecies()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(461));  // found dead
        Assert.Equal((1L, 0L), (Count(HOST, "kills"), Count(GUEST, "kills")));
        Beat(GUEST, Spawn(462), Hit(462, species: 17));  // a hit on a rabbit with that individual number
        Beat(HOST, Skinned(462, 2));
        Assert.Equal((2L, 0L), (Count(HOST, "kills"), Count(GUEST, "kills")));
    }

    [Fact]
    public void TestTwoDifferentAnimalsWithOneNumberBothCountForTheHarvester()
    {
        Game(GUEST);
        Beat(HOST, Skinned(460, 1));  // nobody hit it: the host's
        Pass(20);
        Beat(GUEST, Spawn(460, 75400));  // the number is used by another animal (its spawn record differs), found dead again
        Beat(HOST, Skinned(460, 2, weight: 75400));
        Assert.Equal((2L, 0L, 2L), (Count(HOST, "kills"), Count(GUEST, "kills"), Count(HOST, "events", "event = 3")));
        Assert.Equal(33.0 + 66 * 2, Gm(HOST));
    }

    [Fact]
    public void TestAHarvestLongAfterTheHitStillCountsForTheShooter()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        Pass(36);  // no time limit, as in the original
        var mine = Beat(HOST, Skinned(460));
        Assert.Equal((0L, 1L), (Count(HOST, "kills"), Count(GUEST, "kills")));
        Assert.Single(mine, u => Py.Eq(u!["update"], 6));
    }

    [Fact]
    public void TestAnAnimalThatReusesTheNumberAfterAnEarlierHarvestIsTheHarvesters()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460, 1));  // the guest's
        Pass(40);
        Beat(GUEST, Spawn(460, 75400));  // another animal with that number, which nobody in the game hit: the guest's hit was on the first one
        Beat(HOST, Skinned(460, 2, weight: 75400));
        Assert.Equal((1L, 1L, 1L), (Count(HOST, "kills"), Count(GUEST, "kills"), Count(HOST, "events", "event = 3")));
        Beat(GUEST, Spawn(460, 60100), Hit(460));  // a third one, which the guest shoots: its hit is newer than the harvests of the number, so the harvest is the guest's
        Beat(HOST, Skinned(460, 3, weight: 60100));
        Assert.Equal((1L, 2L), (Count(HOST, "kills"), Count(GUEST, "kills")));
    }

    [Fact]
    public void TestASinglePlayerHarvestIsTheHarvestersEvenWhenAnotherPlayerHitTheSameNumber()
    {
        Game(GUEST);
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // a hunt of its own: in no game
        Beat(GUEST, Shot(460));
        var updates = Beat(THIRD, Skinned(460));
        Assert.True(Paid(updates, 99));
        Assert.Equal((1L, 99.0, 0L, 33.0), (Count(THIRD, "kills"), Gm(THIRD), Count(GUEST, "kills"), Gm(GUEST)));
    }

    // ---- the cleanup of the harvests stored before the rule

    /// <summary>A database as the live server had it: two players in one reserve, each in a hunt of his own (no game kept), the host skinning what the guest shot.</summary>
    (State State, Func<long, long> Hs) Past(bool campaign = false, string? missions = null, bool daily = false)
    {
        var facts = Fixtures.FactsNotJudgingAmmo("""
            {"format": 1, "ranks": {"cap": 1000, "rows": [{"id": 1, "title": "One", "category": "animal", "species": 1}, {"id": 3, "title": "Five", "category": "weapon", "items": [5]}]}}
            """);
        if (daily)
            facts = Fixtures.FactsNotJudgingAmmo("""
                {"format": 1, "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}],
                 "daily_missions": {
                  "cycle": [1],
                  "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
                  "templates": [{"id": 21, "difficulty": 1, "title": "Harvest three Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Harvest three Test Deer within 30 minutes"]}]}}
                """);
        var app = APP;
        if (missions is not null)
            app["missions"] = JsonNode.Parse(missions);
        var past = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: campaign ? CampaignFacts : facts,
                             seasonal: campaign ? new("season", "SEASON", [], DateTimeOffset.FromUnixTimeSeconds(0), DateTimeOffset.FromUnixTimeSeconds(2_000_000_000)) : null);
        state = past;
        past.NoteLaunch(HOST, Encoding.UTF8.GetBytes(Start));
        past.NoteLaunch(GUEST, Encoding.UTF8.GetBytes(Start));
        foreach (var who in new[] { HOST, GUEST })  // a game's players send their port and network id (event 29)
            Beat(who, O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}"""));
        return (past, account => past.Store.AccountJson(account)["hunterscore"] is { } h ? Py.L(h) : 0);
    }

    [Fact]
    public void TestAMovedHarvestTakesItsCountOfAnUnfinishedObjectiveWithIt()
    {
        var (past, _) = Past(missions: """[{"id": 1, "title": "Counted", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Harvest three Test Deer within 30 minutes."}]}]""");
        foreach (var who in new[] { HOST, GUEST })
            past.MissionCall(who, "activate_all_available", []);
        long Far(long who) => (long)past.WebMissions(who)!["missions"]![0]!["objective_counts"]![0]!["count"]!;
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));  // the host was paid for the guest's animal: it counts for him
        Assert.Equal((1L, 0L), (Far(HOST), Far(GUEST)));
        Assert.StartsWith("moved kill 1", past.MoveMpHarvests(apply: true).First());
        Assert.Equal((0L, 1L), (Far(HOST), Far(GUEST)));
    }

    [Fact]
    public void TestAMovedHarvestTakesTheDailyMissionsCountWithItOnAServerWithNoMissionCatalogue()
    {
        var (past, _) = Past(missions: "[]", daily: true);
        var at = past.Clock();
        past.Clock = () => at;  // one instant for the day's mission and its harvest: a run across UTC midnight cannot part them
        foreach (var who in new[] { HOST, GUEST })
            past.DailyActivate(who);
        long Far(long who)
        {
            var reply = past.WebDaily(who)!;
            var today = reply["days"]!.AsArray().Select((d, i) => (d, i)).Single(x => (long)x.d!["number"]! == (long)reply["today"]!).i;
            return (long)reply["missions"]![today]!["objective_counts"]![0]!["count"]!;
        }
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));
        Assert.Equal((1L, 0L), (Far(HOST), Far(GUEST)));
        Assert.StartsWith("moved kill 1", past.MoveMpHarvests(apply: true).First());
        Assert.Equal((0L, 1L), (Far(HOST), Far(GUEST)));
    }

    /// <summary>The mule deer (species 1) with the coat 1 is the possessed animal of an event whose campaign counts it, the hits of ammunition 10 and 962 are permitted on it.</summary>
    static readonly Facts CampaignFacts = Fixtures.FactsNotJudgingAmmo("""
        {"format": 1, "ranks": {"cap": 1000, "rows": [{"id": 1, "title": "One", "category": "animal", "species": 1}, {"id": 3, "title": "Five", "category": "weapon", "items": [5]}]},
         "events": {"season": {"title": "Season", "missions": [], "items": [], "community": [], "ethical": {"ammo": [10, 962], "species": [1]}, "coats": {"1": {"possessed": [1, 77], "normal": []}},
           "campaign": {"species": 1, "qualify": 1, "tiers": [{"level": 1, "min": 20, "em": 1, "trophy_id": null, "name": "Season Campaign Turquoise", "image": "season_campaign_turquoise"}]}}}}
        """);

    [Fact]
    public void TestTheRealCleanupMovesTheCampaignCountWithTheHarvest()
    {
        var (past, _) = Past(campaign: true);
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));  // the host was paid for the guest's animal: his harvest, counted for the campaign
        Assert.Equal(past.CampaignLines(true), past.CampaignLines(false));
        Assert.Contains($"count {HOST} host True 1", past.CampaignLines(false)!);
        Assert.Equal("season", (string)StoredContext(past, HOST, 1)!["campaign"]!);
        Assert.StartsWith("moved kill 1", past.MoveMpHarvests(apply: true).First());
        Assert.Null(StoredContext(past, GUEST, 1));  // the context named the harvester's hits and wallet row: the moved kill has none
        Assert.Equal(past.CampaignLines(true), past.CampaignLines(false));
        Assert.Contains($"count {GUEST} guest True 1", past.CampaignLines(false)!);
        Assert.DoesNotContain(past.CampaignLines(false)!, l => l.StartsWith($"count {HOST} "));
    }

    [Fact]
    public void TestTheAdminEthicsApplyMakesTheCampaignCountAgainForADisqualifiedKill()
    {
        var past = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: CampaignFacts,
                             seasonal: new("season", "SEASON", [], DateTimeOffset.FromUnixTimeSeconds(0), DateTimeOffset.FromUnixTimeSeconds(2_000_000_000)))
        { Clock = () => now };
        state = past;
        Game(GUEST);
        Beat(GUEST, O("""{"event": 1, "individual": 460, "species": 2, "distance_cms": 8250, "organ1": 17, "organ2": 8388610, "weapon_id": 5, "ammunition_id": 962, "animal_state": 3}"""));
        Beat(HOST, [O("""{"event": 7, "individual": 460, "species": 1, "gender": 0, "weight_grams": 98120, "texture": 77}"""), .. Skinned(460, spawn: false)]);  // credited to the shooter, a possessed coat
        Assert.Equal(past.CampaignLines(true), past.CampaignLines(false));
        Assert.Contains($"count {GUEST} guest True 1", past.CampaignLines(false)!);
        using (var con = state.Store.Open(GUEST))
            con.Exec("UPDATE events SET body = json_set(body, '$.ammunition_id', 5) WHERE account_id = $a AND event = 1 AND individual = 460");  // a round the event does not permit
        Assert.NotEqual(past.CampaignLines(true), past.CampaignLines(false));  // the table is still the old rule's until the apply
        Assert.Single(past.JudgeKills(GUEST, dryRun: false));
        Assert.Equal(past.CampaignLines(true), past.CampaignLines(false));
        Assert.Contains("community 0", past.CampaignLines(false)!);
    }

    [Fact]
    public void TestTheCleanupMovesTheHarvestToItsShooterAndNoWalletChanges()
    {
        var (past, hs) = Past();
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));  // the host was paid for the guest's animal
        Beat(GUEST, Shot(461));
        Beat(HOST, [.. Shot(461, 5000), .. Skinned(461, 2, spawn: false)]);  // his own animal, shot after the guest's hit: stays
        Beat(HOST, Skinned(462, 3));  // found dead: stays
        Assert.Equal((3L, 0L, 33.0 + 66 * 3, 33.0), (Count(HOST, "kills"), Count(GUEST, "kills"), Gm(HOST), Gm(GUEST)));
        Assert.Equal((4L, 0L), (hs(HOST), hs(GUEST)));  // three kills of the species and one of the weapon (the host's own hit)

        var dry = past.MoveMpHarvests(apply: false).ToList();
        Assert.Equal(2, dry.Count);
        Assert.StartsWith($"would move kill 1, species 1, from account {HOST} to account {GUEST}, gm$ 66 stay with {HOST}", dry[0]);
        Assert.StartsWith("would move 1 harvests (gm$ 66 stay with the harvesters, none are moved), would reopen 0 mission objectives; kept 0 second harvests", dry[1]);
        Assert.Equal((3L, 0L, 4L, 0L), (Count(HOST, "kills"), Count(GUEST, "kills"), hs(HOST), hs(GUEST)));  // a dry run writes nothing

        var applied = past.MoveMpHarvests(apply: true).ToList();
        Assert.StartsWith($"moved kill 1, species 1, from account {HOST} to account {GUEST}, gm$ 66 stay with {HOST} (kill 1 of account {GUEST})", applied[0]);
        Assert.Equal((2L, 1L), (Count(HOST, "kills"), Count(GUEST, "kills")));
        Assert.Equal((2L, 1L), (Count(HOST, "events", "event = 3"), Count(GUEST, "events", "event = 3")));
        Assert.Null(past.HarvestReply(HOST, 1));
        Eq("168.8186", Reply(past.HarvestReply(GUEST, 1)!)["score"]);
        // both hunterscores are made again: the guest has his buck (the species and his weapon), the host has the two he keeps; no wallet moved
        Assert.Equal((3L, 2L), (hs(HOST), hs(GUEST)));
        Assert.Equal((33.0 + 66 * 3, 33.0), (Gm(HOST), Gm(GUEST)));
        using (var con = state.Store.Open(GUEST))
        {
            var paid = Assert.Single(con.Rows("SELECT amount, after, summary FROM wallet_log WHERE account_id = $a AND summary LIKE 'CSS Reward%'"));
            Assert.Equal((0.0, 33.0, "CSS Reward (Animal Id: 1)"), ((double)paid[0], (double)paid[1], (string)paid[2]));  // a row of 0: `rescore` pays the shooter nothing
        }
        // a record per account, and a second run finds nothing
        Assert.Equal((1L, 1L), (Count(HOST, "mission_rollbacks"), Count(GUEST, "mission_rollbacks")));
        Assert.StartsWith("moved 0 harvests", past.MoveMpHarvests(apply: true).Single());
        Assert.Equal((2L, 1L), (Count(HOST, "kills"), Count(GUEST, "kills")));
    }

    [Fact]
    public void TestTheCleanupFindsASwappedFlockAndLeavesAHuntThatWasNoGame()
    {
        var (past, _) = Past();
        past.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // a hunt of its own: it sends no network event
        // two players in one game shot the same flock: the guest three birds, the host one; each skinned the other's
        Beat(GUEST, [.. Shot(460), .. Shot(461), .. Shot(462)]);
        Beat(HOST, Shot(463));
        Beat(HOST, Skinned(460, 1));
        Beat(HOST, Skinned(461, 2));
        Beat(HOST, Skinned(462, 3));
        Beat(GUEST, Skinned(463, 4));
        // an animal the host shot, skinned in a hunt that was no game
        Beat(HOST, Shot(470));
        Beat(THIRD, Skinned(470, 5));
        Assert.Equal((3L, 1L, 1L), (Count(HOST, "kills"), Count(GUEST, "kills"), Count(THIRD, "kills")));

        var lines = past.MoveMpHarvests(apply: false).ToList();
        Assert.Equal(5, lines.Count);
        Assert.Equal(3, lines.Count(l => l.Contains($"from account {HOST} to account {GUEST}")));
        Assert.Equal(1, lines.Count(l => l.Contains($"from account {GUEST} to account {HOST}")));
        Assert.DoesNotContain(lines, l => l.Contains($"account {THIRD}"));
        Assert.StartsWith("would move 4 harvests", lines[^1]);

        past.MoveMpHarvests(apply: true).ToList();
        Assert.Equal((1L, 3L, 1L), (Count(HOST, "kills"), Count(GUEST, "kills"), Count(THIRD, "kills")));  // each has the birds he shot; the hunt that was no game is untouched
    }

    [Fact]
    public void TestAHarvestOfAnotherAnimalThatReusesTheNumberIsNotMoved()
    {
        var (past, _) = Past();
        Beat(GUEST, Shot(460));
        var other = Skinned(460);  // the host's animal 460 is a heavier one: the number was reused
        other[0]["weight_grams"] = 51000;
        Beat(HOST, other);
        var lines = past.MoveMpHarvests(apply: false).ToList();
        Assert.StartsWith("would move 0 harvests", Assert.Single(lines));
        Assert.Equal((1L, 0L), (Count(HOST, "kills"), Count(GUEST, "kills")));
    }

    [Fact]
    public void TestAMovedHarvestsKillIdIsNotGivenAgainWhileItsGmPaymentNamesIt()
    {
        var (past, _) = Past();
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));  // the host's kill 1, paid
        Assert.StartsWith("moved kill 1,", past.MoveMpHarvests(apply: true).First());
        Assert.Equal(0L, Count(HOST, "kills"));
        Beat(HOST, Skinned(461, 2));  // a new harvest of the host's
        var update = Assert.Single(Beat(HOST), u => Py.Eq(u!["update"], 6))!;
        Assert.Equal(2L, (long)update["kill_id"]!);  // not 1: the payment `CSS Reward (Animal Id: 1)` still names it
        Assert.Equal(2L, (long)Assert.Single(KillsOf(HOST))!["id"]!);
        Assert.Null(past.HarvestReply(HOST, 1));
    }

    [Fact]
    public void TestAMoveThatFailsHalfWayIsUndoneWholeAndTheOthersGoOn()
    {
        var (past, hs) = Past();
        Beat(GUEST, [.. Shot(460), .. Shot(461)]);
        Beat(HOST, Skinned(460));
        Beat(HOST, Skinned(461, 2));
        var before = (Count(HOST, "kills"), Count(GUEST, "kills"), Count(HOST, "events", "event = 3"), hs(HOST), hs(GUEST));
        using (var shared = state.Store.Open())  // the guest's record fails after everything else of the move is written
            shared.Exec($"CREATE TRIGGER boom BEFORE INSERT ON mission_rollbacks WHEN NEW.account_id = {GUEST} AND NEW.record LIKE '%\"kill\": 1,%' BEGIN SELECT RAISE(ABORT, 'boom'); END");
        var lines = past.MoveMpHarvests(apply: true).ToList();
        Assert.Contains(lines, l => l.StartsWith("failed to move kill 1,") && l.Contains("boom"));
        Assert.Contains(lines, l => l.StartsWith("moved kill 2,"));
        Assert.EndsWith("; 1 failed and undone", lines[^1]);
        Assert.Equal((before.Item1 - 1, before.Item2 + 1, before.Item3 - 1), (Count(HOST, "kills"), Count(GUEST, "kills"), Count(HOST, "events", "event = 3")));  // only kill 2 moved
        Assert.NotNull(past.HarvestReply(HOST, 1));  // kill 1 is whole where it was
        Assert.Equal(1L, Count(GUEST, "wallet_log", "summary LIKE 'CSS Reward%'"));  // the one of the kill that moved; the failed one left no row
    }

    [Fact]
    public void TestAHarvestTheShooterCannotBeWrittenToStaysWithItsHarvesterAndNothingIsLost()
    {
        Game(GUEST);
        Beat(GUEST, Shot(460));
        using (var shared = state.Store.Open())
            shared.Exec($"CREATE TRIGGER boom BEFORE INSERT ON harvests WHEN NEW.account_id = {GUEST} BEGIN SELECT RAISE(ABORT, 'boom'); END");
        var updates = Beat(HOST, Skinned(460));
        Assert.True(Paid(updates, 99));  // the harvester has it, with its gold
        Assert.Equal((1L, 99.0, 0L, 33.0), (Count(HOST, "kills"), Gm(HOST), Count(GUEST, "kills"), Gm(GUEST)));
        Assert.Equal((1L, 0L), (Count(HOST, "events", "event = 3"), Count(GUEST, "events", "event = 3")));
        Assert.Single(Beat(HOST), u => Py.Eq(u!["update"], 6));
        Assert.Empty(Beat(GUEST));
    }

    [Theory]
    [InlineData(null, 77, true)]  // the shooter never saw it: the harvester's sighting, a possessed coat, judges his normal round (#582)
    [InlineData(null, 1, false)]
    [InlineData(1, 77, false)]  // the shooter's own sighting wins
    [InlineData(77, 1, true)]
    public void TestACreditedHarvestIsJudgedByTheSpawnItWasScoredWith(int? shooterCoat, int harvesterCoat, bool disqualified)
    {
        var connect = CONNECT;
        ((JsonArray)connect["ethical"]!)[1] = new JsonArray(10);  // the mule deer permits the shot's ammunition 10
        state = new State(Path.Combine(tmp, "rule.db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        foreach (var (id, handle) in new[] { (HOST, "host"), (GUEST, "guest") })
            state.CreateAccount(id, handle);
        Game(GUEST);
        static JsonNode Seen(int coat) => O($$"""{"event": 7, "individual": 460, "species": 1, "gender": 0, "weight_grams": 98120, "texture": {{coat}}}""");
        Beat(GUEST, shooterCoat is { } own ? [Seen(own), Hit(460)] : [Hit(460)]);
        var score = Assert.Single(Beat(HOST, [Seen(harvesterCoat), .. Skinned(460, spawn: false)]), u => Py.Eq(u!["update"], 6))!;  // the harvester's screen shows the shooter's verdict
        Assert.Equal(disqualified, Py.Eq(score["score_text"], "Disqualified "));
        Assert.Equal(!disqualified, (bool)Assert.Single(KillsOf(GUEST))!["kill"]!["ethical"]!);  // the page judges it the same
    }

    [Fact]
    public void TestACreditedHarvestKeepsItsVerdictInTheAdminCommandsAndItsBoardRowsAreCounted()
    {
        Game(GUEST);
        Beat(GUEST, O("""{"event": 1, "individual": 460, "species": 2, "distance_cms": 8250, "organ1": 17, "organ2": 8388610, "weapon_id": 5, "ammunition_id": 962, "animal_state": 3}"""));
        Beat(HOST, [O("""{"event": 7, "individual": 460, "species": 1, "gender": 0, "weight_grams": 98120, "texture": 77}"""), .. Skinned(460, spawn: false)]);  // possessed by the harvester's sighting: silver
        Assert.True((bool)Assert.Single(KillsOf(GUEST))!["kill"]!["ethical"]!);
        Assert.Empty(state.JudgeKills(GUEST, dryRun: true));  // the admin command judges it by the same animal as its score
        using (var con = state.Store.Open(GUEST))
            con.Exec("UPDATE events SET body = json_set(body, '$.ammunition_id', 10) WHERE account_id = $a AND event = 1 AND individual = 460");  // it now reads as a normal round on the possessed animal
        Assert.False((bool)Assert.Single(KillsOf(GUEST))!["kill"]!["ethical"]!);
        var line = Assert.Single(state.JudgeKills(GUEST, dryRun: true));
        Assert.Equal(("disqualify", (string?)"not_silver_on_possessed", (string?)"coat"), (line.Change, line.Reason, line.Basis));
        Assert.True(line.Board && line.Top10 == line.BoardRows);  // the shooter's buck holds rows of the boards, each in the top 10
        Assert.Equal(0, state.Rescore(GUEST, dryRun: true).Single().Rescored);  // the rescore leaves it, as a disqualified harvest
        using (var con = state.Store.Open())
            Assert.True((long)con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = ?", GUEST)! > 0);  // stored for the shooter with the harvest
        Assert.Single(state.JudgeKills(GUEST, dryRun: false));  // the apply disqualifies it
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = ?", GUEST));  // and the kill leaves the boards in the same transaction
    }

    [Fact]
    public void TestMovingAHarvestToItsShooterMovesItsBoardRowsWithIt()
    {
        Past();  // two players in one reserve, each in a hunt of his own with a network event: the harvest the credit rule did not see is the harvester's
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));
        long Rows(long account) { using var con = state.Store.Open(); return (long)con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = ?", account)!; }
        Assert.Equal((1L, 0L), (Count(HOST, "kills"), Count(GUEST, "kills")));
        Assert.True(Rows(HOST) > 0);
        Assert.Equal(0L, Rows(GUEST));
        Assert.Contains(state.MoveMpHarvests(apply: true), l => l.StartsWith("moved 1 harvests"));
        Assert.Equal((0L, 1L), (Count(HOST, "kills"), Count(GUEST, "kills")));
        Assert.Equal(0L, Rows(HOST));  // the harvester loses the kill's rows and the shooter has them, in the move's transaction
        Assert.True(Rows(GUEST) > 0);
        Assert.Equal(BoardCheck.Lines(BoardCheck.Scan(state.Store, state.LocalAccount)), BoardCheck.Lines(state.Boards.All()));
    }

    [Fact]
    public void TestAHarvestTheGameSentAgainIsRefusedAndALaterRescorePaysItNothing()
    {
        Past();
        state.HarvestRules = new(HarvestRules.Normalize(null, null));  // the defaults: `duplicates` refuses
        Beat(HOST, Skinned(460));
        var paid = Gm(HOST);
        Beat(HOST, Skinned(460, spawn: false));  // the same harvest again
        Assert.Contains("\trefused\t", Assert.Single(state.HarvestFlagList()));
        Assert.Equal(paid, Gm(HOST));
        state.Rescore(HOST, dryRun: false);
        Assert.Equal(paid, Gm(HOST));  // its 0 row tells the rescore it is settled
    }

    [Fact]
    public void TestMovingAFlaggedHarvestToItsShooterMovesItsFlagWithIt()
    {
        Past();
        state.HarvestRules = new(HarvestRules.Normalize(JsonNode.Parse("""{"range": "flag"}"""),
            new JsonObject(Enumerable.Range(0, 100).Select(i => KeyValuePair.Create($"{i}", (JsonNode?)JsonNode.Parse("""{"weight_kg": [0, 0]}"""))))));
        Beat(GUEST, Shot(460));
        Beat(HOST, Skinned(460));
        Assert.StartsWith($"{HOST} ", Assert.Single(state.HarvestFlagList()));
        Assert.Contains(state.MoveMpHarvests(apply: true), l => l.StartsWith("moved 1 harvests"));
        var line = Assert.Single(state.HarvestFlagList());  // the shooter's now, on his kill: still out of the boards
        Assert.StartsWith($"{GUEST} ", line);
        using var con = state.Store.Open(GUEST);
        Assert.Equal((long)con.Scalar("SELECT kill_id FROM kills WHERE account_id = $a")!, (long)con.Scalar("SELECT kill_id FROM harvest_flags WHERE account_id = $a")!);
    }
}

/// <summary>The mission rollback of a moved harvest reopens only what that harvest finished.</summary>
public class MpHarvestMissionTests : MissionTestBase
{
    const long HOST = 11, GUEST = 12;

    [Fact]
    public void TestOnlyTheObjectivesTheMovedHarvestFinishedAreReopened()
    {
        state = New("mp.db", Catalogue(["Harvest a Test Deer", "Harvest a Test Mallard", "Harvest a Test Fox"]));
        foreach (var (id, handle) in new[] { (HOST, "host"), (GUEST, "guest") })
        {
            state.CreateAccount(id, handle);
            state.NoteLaunch(id, System.Text.Encoding.ASCII.GetBytes("start=101&reserve=2"));
            state.HeartbeatReply(id, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
            state.MissionCall(id, "activate_all_available", []);
        }
        JsonArray Beat(long who, params JsonNode[] events) => Reply(state.HeartbeatReply(who, Events(events)))["updates"]!.AsArray();
        Beat(GUEST, Shot(1)[..2]);  // the guest shoots the deer, the host skins it
        Beat(HOST, Shot(1, hits: 0));
        Beat(HOST, Shot(2, species: 7));  // the host's own mallard
        using (var con = state.Store.Open(HOST))  // a fox finished earlier by rules that did not read its title: no event meets it, and it is no business of this move
            con.Exec("UPDATE missions SET state = 3, objectives = '[]' WHERE account_id = $a AND mission_id = 3");
        Assert.Equal("1,2,3", Completed(HOST));

        var dry = state.MoveMpHarvests(apply: false).ToList();
        Assert.Equal(3, dry.Count);
        Assert.Contains("would reopen account 11: mission 1 (completed, active again) objectives 0", dry[1]);
        Assert.StartsWith("would move 1 harvests", dry[2]);
        Assert.Equal("1,2,3", Completed(HOST));  // a dry run writes nothing

        Assert.Contains("reopened 1 mission objectives", state.MoveMpHarvests(apply: true).Last());
        Assert.Equal("2,3", Completed(HOST));  // the deer is reopened; the mallard stays, and so does the fox
    }
}

/// <summary>A harvest of an animal another member shot finishes the harvester's mission objectives, whatever the title says (Kill, Take or Harvest), judged on the shooter's hit (#1041, #2000); nothing else of it is the harvester's,
/// his daily mission included. The shooter keeps the kill, but none of his mission objectives is finished by it, when it is made or when the missions are checked again; a pick stored before #2000 keeps the rule it was counted under (#1124).
/// A single-player mission gets nothing from a harvest made in a session.</summary>
public class MpHarvesterObjectiveTests : MissionTestBase
{
    const long HOST = 11, GUEST = 12, THIRD = 13;
    const string Start = "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0";

    // missions 1 to 7, 10 gm$ each: a weapon, a kill and a take, three harvests behind a prefix, a sequence
    static readonly string[] Titles =
    [
        "Harvest a Test Deer with the Test Carbine", "Kill a Test Deer", "Take a Test Deer", "Then harvest a Test Deer", "At any point during the same hunt, harvest a Test Deer",
        "After spotting the deer, harvest a Test Deer", "Harvest two Test Deer within 5 minutes",
    ];

    // one daily mission every day, 100 gm$: "Harvest a Test Deer"
    static readonly Facts Daily = Facts.Parse("""
        {"format": 1, "reserves": [{"id": 2, "name": "Test Reserve", "species": [1]}],
         "daily_missions": {"cycle": [1], "difficulties": [{"id": 1, "title": "Easy", "alias": "EASY", "cooldown": 30, "color": "green", "reward_id": 130, "reward": 100}],
          "templates": [{"id": 11, "difficulty": 1, "title": "Harvest a Test Deer", "giver": {"id": 15, "alias": "TEST_GIVER"}, "objectives": ["Harvest a Test Deer"]}]}}
        """);

    public MpHarvesterObjectiveTests() => Setup(Catalogue(Titles), "mp.db");

    void Setup(string catalogue, string file, JsonObject? rules = null, JsonArray? areas = null)
    {
        state = New(file, catalogue, facts: Daily, rules: rules, areas: areas);
        foreach (var (id, handle) in new[] { (HOST, "host"), (GUEST, "guest"), (THIRD, "third") })
            state.CreateAccount(id, handle);
        state.HostGame(HOST, "host-session", Encoding.UTF8.GetBytes($"{Start}&name=Camp&max_players=3"));
        Beat(HOST, O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}"""));
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(GUEST, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={game}&loadout_id=0")).Error);
        foreach (var id in new[] { HOST, GUEST, THIRD })
            state.MissionCall(id, "activate_all_available", []);
        foreach (var id in new[] { HOST, THIRD })
            state.DailyActivate(id);
        DailyDoneToday(GUEST);  // the guest's daily is done: his gm$ are the kill's and the missions'
    }

    /// <summary>The account's daily mission of today is done already: its events count for no daily mission.</summary>
    void DailyDoneToday(long account)
    {
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, ?1) ON CONFLICT (account_id) DO UPDATE SET body = ?1",
                 """{"frozen": false, "day": 0, "date": "DATE", "done": true, "objectives": [], "has_broken": false, "larger": 0, "days": {}}"""
                     .Replace("DATE", DateTime.UnixEpoch.AddSeconds(state.Clock()).ToString("yyyy-MM-dd")));
    }

    JsonArray Beat(long who, params JsonNode[] events) => Reply(state.HeartbeatReply(who, Events(events)))["updates"]!.AsArray();

    object? Scalar(long account, string sql)
    {
        using var con = state.Store.Open(account);
        return con.Scalar(sql);
    }

    long Kills(long account) => (long)Scalar(account, "SELECT COUNT(*) FROM kills WHERE account_id = $a")!;

    double KillGm(long account) => (double)Scalar(account, "SELECT COALESCE(SUM(amount), 0.0) FROM wallet_log WHERE account_id = $a AND summary LIKE 'CSS Reward%'")!;

    static bool Daily17(JsonArray updates) => updates.Any(u => Py.Eq(u!["update"], 17));

    [Fact]
    public void TestTheShootersKillRecordsTheObjectivesItCountedForHimAndForTheHarvesterByRole()
    {
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));
        using var con = state.Store.Open(GUEST);
        var kill = State.StoredKillContext(con, 1)!;
        static long[] Missions(JsonNode? entries) => [.. entries!.AsArray().Select(c => c!["mission"]).Where(m => m is not null).Select(m => (long)m!).Order()];
        Assert.Null(kill["counted"]);  // the shooter's: no mission (his daily mission is done)
        Assert.Equal([1, 2, 3, 4, 5, 6], Missions(kill["counted_harvester"]));  // the harvester's: every mission but the sequence; mission and objective ids only, nothing that names him
        Assert.All(kill["counted_harvester"]!.AsArray(), c => Assert.DoesNotContain("account", c!.AsObject().Select(p => p.Key)));
    }

    [Fact]
    public void TestTheHarvesterGetsEveryObjectiveOnTheShootersHitAndNothingElse()
    {
        var (host, guest) = (Gm(account: HOST), Gm(account: GUEST));
        Beat(GUEST, Shot(1)[..2]);  // the guest shoots the deer with the carbine
        var updates = Beat(HOST, Shot(1, hits: 0));  // the host, who never fired, skins it
        Assert.Equal("1,2,3,4,5,6", Completed(HOST));  // the harvests, the carbine's on the guest's hit, whatever the prefix, the kill and the take; not the sequence
        Assert.Equal(host + 60, Gm(account: HOST));  // the six missions' rewards only: no gm$ for the kill, no daily mission
        Assert.Equal(host + 60, Py.D(Assert.Single(updates, u => Py.Eq(u!["update"], 15))!["amount"]));
        Assert.False(Daily17(updates));
        Assert.Equal(0.0, Py.D(Assert.Single(updates, u => Py.Eq(u!["update"], 6))!["css"]));  // the shooter's score on the host's screen, with no reward
        Assert.Equal((0L, 0L, 0.0), (Kills(HOST), (long)Scalar(HOST, "SELECT COUNT(*) FROM events WHERE account_id = $a AND event = 3")!, KillGm(HOST)));
        Assert.Equal("[0]", Scalar(HOST, "SELECT kept FROM missions WHERE account_id = $a AND mission_id = 1"));  // no stored harvest of the host meets it
        Assert.StartsWith("would reopen 0 objectives", state.RollbackMissions(apply: false, only: HOST).Last());

        Assert.DoesNotContain(Beat(GUEST), u => Py.Eq(u!["update"], 6));  // the shooter's game never opened a screen for it
        Assert.Equal(("", 1L), (Completed(GUEST), Kills(GUEST)));  // the shooter's kill, no mission objective of it (#2000)
        Assert.Equal(guest + KillGm(GUEST), Gm(account: GUEST));  // the kill's gm$ only (this deer's css rounds to none)
    }

    [Fact]
    public void TestTheShooterGetsNoObjectiveOfAPickedAnimalEvenWhenTheMissionsAreCheckedAgain()
    {
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));
        Beat(GUEST);
        Assert.Equal(("1,2,3,4,5,6", ""), (Completed(HOST), Completed(GUEST)));  // every objective is the host's
        Assert.Equal(0, state.ConfirmMissions());  // a restart finishes nothing late: the guest's stored harvest of it is the host's pick
        Assert.StartsWith("would reopen 0 objectives", state.RollbackMissions(apply: false, only: GUEST).Last());
        Assert.Equal(("", "1,2,3,4,5,6"), (Completed(GUEST), Completed(HOST)));
    }

    [Fact]
    public void TestATakeObjectiveIsThePickersJudgedOnTheShootersDistance()
    {
        Setup(Catalogue(["Take a Test Deer buck with at least 8 typical points from 115m (approx. 377ft.) or more"]), "take.db");
        Assert.DoesNotContain(state.MissionCoverage(), l => l.StartsWith("mission 1", StringComparison.Ordinal));  // the title is understood
        Beat(GUEST, Shot(1, distance: 10000)[..2]);  // the guest shoots from 100 m, the host skins the 8-pointer
        Beat(HOST, MissionAntlerTests.Rack(Shot(1, hits: 0), 1, 4, 4));
        Assert.Equal("", Completed(HOST));  // judged on the guest's distance
        Beat(GUEST, Shot(2, distance: 15800)[..2]);  // then from 158 m
        Beat(HOST, MissionAntlerTests.Rack(Shot(2, hits: 0), 2, 4, 4));
        Beat(GUEST);
        Assert.Equal(("1", ""), (Completed(HOST), Completed(GUEST)));  // the host's, not the guest's
        Assert.Equal(0, state.ConfirmMissions());
        Assert.Equal(("1", ""), (Completed(HOST), Completed(GUEST)));
    }

    [Fact]
    public void TestAPickedAnimalIsNoStepOfTheShootersKillSequence()
    {
        Setup(Catalogue(["Kill two Test Deer within 5 minutes"]), "kill-two.db");
        Beat(GUEST, Shot(1)[..2]);  // the guest shoots, the host skins it
        Beat(HOST, Shot(1, hits: 0));
        Beat(GUEST, Shot(2));  // then the guest's own deer, within 5 minutes: his first
        Assert.Equal("", Completed(GUEST));
        Assert.Equal(0, state.ConfirmMissions());
        Beat(GUEST, Shot(3));  // his own second
        Assert.Equal("1", Completed(GUEST));
    }

    [Fact]
    public void TestTheAuditAndTheStuckReportCountAPickForThePickerOnly()
    {
        Setup(Catalogue(["Kill a Test Deer", "Harvest a Test Deer"]), "reports.db");
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));
        Beat(GUEST);
        Assert.Equal(("1,2", ""), (Completed(HOST), Completed(GUEST)));
        var audit = state.AuditMissions(24).ToList();
        Assert.StartsWith("missions audit, the last 24 h: 0 objectives completed by 0 accounts", audit[0]);  // the host's are kept (no stored harvest of his meets them), the guest holds none
        Assert.Equal("borderline 0, unmet 0, rule changed 0, fast 0, shared 0, spike 0", audit[^1]);
        Assert.StartsWith("missions stuck, the last 1 days: 0 objectives listed of 0 with candidates among 2 open on 1 accounts", state.StuckMissions(1, minCandidates: 1).First());  // the guest's two open: the pick is no candidate
    }

    [Fact]
    public void TestAPickStoredBeforeTheChangeKeepsTheRuleItWasCountedUnder()
    {
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));
        Beat(GUEST);
        Assert.Equal(("1,2,3,4,5,6", ""), (Completed(HOST), Completed(GUEST)));
        using (var con = state.Store.Open())  // an older server stored the pick (no `hand`, as after a rollback to it): it was counted under #1124, the kill and the take for the guest
            con.Script("UPDATE events SET hand = NULL");
        Assert.Equal(2, state.ConfirmMissions());  // as the earlier server's re-check did: what the shooter had, not the harvests
        Assert.Equal("2,3", Completed(GUEST));
        Assert.StartsWith("would reopen 0 objectives", state.RollbackMissions(apply: false).Last());  // nothing finished then is judged by the new rule
        Assert.Contains(", unmet 0, rule changed 0,", state.AuditMissions(24).Last());  // the audit judges them as the re-check did
        Assert.Equal(("1,2,3,4,5,6", "2,3"), (Completed(HOST), Completed(GUEST)));
    }

    [Fact]
    public void TestASinglePlayerMissionGetsNothingFromAHarvestMadeInASession()
    {
        Setup(Catalogue(["Kill a Test Deer", "Harvest a Test Deer"], extra: ", \"singleplayer\": true"), "solo.db");
        state.DailyActivate(HOST);
        Assert.True(Daily17(Beat(HOST, Shot(1))));  // the host's own deer in his game: his daily mission counts it
        Beat(GUEST, Shot(2)[..2]);  // the guest's, picked up by the host
        Beat(HOST, Shot(2, hits: 0));
        Beat(GUEST);
        Beat(GUEST, Shot(3));  // the guest's own
        Assert.Equal(("", ""), (Completed(HOST), Completed(GUEST)));
        Assert.Equal(0, state.ConfirmMissions());
        Assert.StartsWith("missions stuck, the last 1 days: 0 objectives listed of 0 with candidates", state.StuckMissions(1, minCandidates: 1).First());
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // in no game
        Beat(THIRD, Shot(4));
        Assert.Equal("1,2", Completed(THIRD));
    }

    [Fact]
    public void TestASinglePlayerMissionGetsNoArrivalMadeInASession()
    {
        Setup(Catalogue(["Arrive at the Test Pond"], extra: ", \"singleplayer\": true"), "solo-arrive.db");  // its only objective an arrival, as mission 284's
        Beat(HOST, [Enter("TEST_RESERVE_TEST_POND")]);
        Beat(GUEST, [Enter("TEST_RESERVE_TEST_POND")]);
        Assert.Equal(("", ""), (Completed(HOST), Completed(GUEST)));
        Assert.Equal(0, state.ConfirmMissions());
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // in no game
        Beat(THIRD, [Enter("TEST_RESERVE_TEST_POND")]);
        Assert.Equal("1", Completed(THIRD));
        using (var con = state.Store.Open())  // an arrival an older server stored keeps the rule it was counted under: no session rule
            con.Script("UPDATE events SET hand = NULL");
        Assert.Equal(2, state.ConfirmMissions());
        Assert.Equal(("1", "1"), (Completed(HOST), Completed(GUEST)));
    }

    [Fact]
    public void TestASinglePlayerMissionGetsNoClueFoundInASession()
    {
        Setup(Catalogue(["ID droppings from a Test Deer", "ID tracks from a Test Deer"], extra: ", \"singleplayer\": true"), "solo-clue.db");  // a clue first, as mission 579's
        Beat(GUEST, Clue(1, 1));
        Beat(GUEST, Clue(2, 2));
        Assert.Equal("", Completed(GUEST));
        Assert.Equal(0, state.ConfirmMissions());
        Assert.StartsWith("missions stuck, the last 1 days: 0 objectives listed of 0 with candidates", state.StuckMissions(1, minCandidates: 1).First());
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // in no game
        Beat(THIRD, Clue(3, 1));
        Beat(THIRD, Clue(4, 2));
        Assert.Equal("1,2", Completed(THIRD));
    }

    [Fact]
    public void TestASinglePlayerMissionGetsNoStartOfAHuntInASession()
    {
        Setup(Catalogue(["Start at Test Lodge"], extra: ", \"singleplayer\": true"), "solo-start.db");
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(GUEST, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={game}&loadout_id=0")).Error);  // a hunt started at the lodge, in the game
        Assert.Equal("", Completed(GUEST));
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // in no game
        Assert.Equal("1", Completed(THIRD));
    }

    [Fact]
    public void TestAHuntStartedInASessionIsNoStartOfASinglePlayerMissionWhenTheMissionsAreCheckedAgain()
    {
        Setup("""
            {"missions": [{"id": 1, "title": "Travel", "singleplayer": true, "dependencies": [], "rewards": [{"text": "10 gm$"}], "objectives": [
              {"id": 0, "title": "Start at Test Lodge."}, {"id": 1, "title": "Then arrive at the Test Pond"}]}]}
            """, "solo-start-floor.db");
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(GUEST, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={game}&loadout_id=0")).Error);  // a hunt started at the lodge, in the game
        state.NoteLaunch(GUEST, Encoding.UTF8.GetBytes("start=103&reserve=2"));  // then a hunt of his own, from another lodge
        Beat(GUEST, [Enter("TEST_RESERVE_TEST_POND")]);  // before the start: held back
        Beat(GUEST, [Enter("TEST_RESERVE_LODGE")]);  // the lodge entered on his own: the start
        Assert.Equal(0, state.ConfirmMissions());  // the hunt started in the game is no earlier start: the arrival before the lodge stays unmet
        using var con = state.Store.Open(GUEST);
        Assert.Equal("[0]", con.Scalar("SELECT objectives FROM missions WHERE account_id = $a AND mission_id = 1"));
    }

    [Fact]
    public void TestAMissionOfAGroupTitledSinglePlayerIsASinglePlayerMission()
    {
        // the missions carry no mark: the group's title says it, as the catalogue's "... Travel Missions (Single Player)" (group 34)
        Setup(Catalogue(["Kill a Test Deer", "Harvest a Test Deer"])[..^1] + ", \"mission_groups\": [{\"id\": 34, \"title\": \"Test Travel Missions (Single Player)\", \"missions\": [1]}]}", "solo-group.db");
        Beat(HOST, Shot(1));
        Assert.Equal("2", Completed(HOST));  // his own deer in his game: the group's mission 1 gets nothing
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // in no game
        Beat(THIRD, Shot(2));
        Assert.Equal("1,2", Completed(THIRD));
    }

    [Fact]
    public void TestThePageMarksEveryMissionTheJudgingTreatsAsSinglePlayerInEveryState()
    {
        // 1: the catalogue's mark; 2: its group's title; 3: neither; 4: the mark, locked behind 3
        const string objectives = "\"objectives\": [{\"id\": 0, \"title\": \"Harvest a Test Deer\"}]";
        Setup("{\"missions\": [{\"id\": 1, \"title\": \"One\", \"singleplayer\": true, \"dependencies\": [], \"rewards\": [], " + objectives + "}, "
            + "{\"id\": 2, \"title\": \"Two\", \"dependencies\": [], \"rewards\": [], " + objectives + "}, "
            + "{\"id\": 3, \"title\": \"Three\", \"dependencies\": [], \"rewards\": [], " + objectives + "}, "
            + "{\"id\": 4, \"title\": \"Four\", \"singleplayer\": true, \"dependencies\": [3], \"rewards\": [], " + objectives + "}], "
            + "\"mission_groups\": [{\"id\": 34, \"title\": \"Test Travel Missions (Single Player)\", \"missions\": [2]}]}", "solo-page.db");
        string Page(long account) => string.Join(" ", state.WebMissions(account)!["missions"]!.AsArray().Select(m => $"{m!["id"]}:{m["state"]}:{m["solo"]?.ToJsonString()}"));
        Assert.Equal("1:active:true 2:active:true 3:active: 4:locked:true", Page(THIRD));
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));
        Beat(THIRD, Shot(1));
        Assert.Equal("1:completed:true 2:completed:true 3:completed: 4:available:true", Page(THIRD));
    }

    [Fact]
    public void TestAShooterWhoSkinsHisOwnAnimalFinishesHisHarvestAndKillObjectives()
    {
        Beat(GUEST, Shot(1));
        Assert.Equal(("1,2,3,4,5,6", 1L, ""), (Completed(GUEST), Kills(GUEST), Completed(HOST)));
        Assert.Equal(0, state.ConfirmMissions());
    }

    [Fact]
    public void TestAnAnimalThePickerSkinsIsOneOfHisHarvestsForHisSecondHarvestObjective()
    {
        Setup("""
            {"missions": [{"id": 1, "title": "Pair", "dependencies": [], "rewards": [{"text": "10 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}, {"id": 1, "title": "Harvest a second Test Deer"}]}]}
            """, "second.db");
        Beat(HOST, Shot(2));  // the host's own deer: the first objective
        Assert.Equal("", Completed(HOST));
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));  // the guest's deer, skinned by the host: the second
        Assert.Equal("1", Completed(HOST));
        Beat(GUEST);
        Assert.Equal("[]", Scalar(GUEST, "SELECT objectives FROM missions WHERE account_id = $a AND mission_id = 1"));  // the same animal finishes no harvest objective of the shooter's: none of his two is done
    }

    [Fact]
    public void TestTheShootersDailyMissionStillCountsAPickedHarvest()
    {
        using (var con = state.Store.Open(GUEST))
            con.Exec("DELETE FROM daily_missions WHERE account_id = $a");  // his daily is open
        state.DailyActivate(GUEST);
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));
        Assert.True(Daily17(Beat(GUEST)));  // "Harvest a Test Deer" of the day is the shooter's, as the issue says
    }

    [Fact]
    public void TestAHarvestStoredBeforeThePickedColumnStillCountsForTheShooterAsBefore()
    {
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));
        Assert.Equal("", Completed(GUEST));
        using (var con = state.Store.Open(GUEST))
            con.Exec("UPDATE events SET picked = NULL WHERE account_id = $a AND event = 3");  // a row of the shooter's made before the column: no pick is known
        Assert.NotEqual(0, state.ConfirmMissions());  // the credits it had given stay as they were: his harvest objectives are met by it, as they were
        Assert.Equal("1,2,3,4,5,6", Completed(GUEST));
    }

    [Fact]
    public void TestTheHarvestersObjectiveIsJudgedOnTheShootersWeapon()
    {
        Beat(GUEST, Shot(1, weapon: 51)[..2]);  // a shotgun
        Beat(HOST, Shot(1, hits: 0));
        Assert.Equal("2,3,4,5,6", Completed(HOST));  // not the carbine's
        Beat(GUEST);
        Assert.Equal("", Completed(GUEST));
    }

    [Fact]
    public void TestTheHarvestersPlaceIsWhereTheShooterStoodAtHisHit()
    {
        Setup(Catalogue(["Harvest a Test Deer in the marsh"]), "mp-area.db", Rules(("1/0", "harvest; species: Test Deer; place: TEST_MARSH")),
            JsonNode.Parse("""[{"define": "TEST_MARSH", "type": "cube", "p1": {"x": 0, "y": 0, "z": 0}, "p2": {"x": 10, "y": 10, "z": 10}}]""")!.AsArray());
        JsonNode[] ShotFrom(int individual, int x)
        {
            var events = Shot(individual)[..2];
            (events[1]["player_x"], events[1]["player_y"], events[1]["player_z"]) = (x, 5, 5);
            return events;
        }
        Beat(GUEST, ShotFrom(1, 50));
        Beat(HOST, Shot(1, hits: 0));
        Assert.Equal("", Completed(HOST));
        Beat(GUEST, ShotFrom(2, 5));
        Beat(HOST, Shot(2, hits: 0));
        Beat(GUEST);
        Assert.Equal(("1", ""), (Completed(HOST), Completed(GUEST)));  // the harvester's objective (#2000), by the shooter's place
    }

    [Fact]
    public void TestASequenceIsNotCreditedToTheHarvester()
    {
        Beat(HOST, Shot(2));  // the host's own deer: every mission but the sequence
        Assert.Equal("1,2,3,4,5,6", Completed(HOST));
        Beat(GUEST, Shot(3));  // the guest's own deer, so the guest's harvests (the kill's events) make a sequence of two
        Beat(GUEST, Shot(1)[..2]);
        Beat(HOST, Shot(1, hits: 0));  // a second deer within 5 minutes, but the guest's
        Assert.Equal("1,2,3,4,5,6", Completed(HOST));
        Assert.Equal("1,2,3,4,5,6", Completed(GUEST));  // the host's pick is not the guest's second harvest (#1124)
        Beat(GUEST, Shot(4));  // his own second deer within 5 minutes
        Assert.Equal("1,2,3,4,5,6,7", Completed(GUEST));  // the sequence is the shooter's
    }

    [Fact]
    public void TestAHarvestTheShooterDidNotMakeIsNoStepOfHisHarvestSequence()
    {
        Beat(GUEST, Shot(1)[..2]);  // the guest shoots, the host skins it
        Beat(HOST, Shot(1, hits: 0));
        Beat(GUEST, Shot(2));  // then the guest's own deer, within 5 minutes: his first harvest, with the host's pick not counted
        Assert.Equal("1,2,3,4,5,6", Completed(GUEST));  // not "Harvest two Test Deer within 5 minutes"
        Assert.Equal(0, state.ConfirmMissions());  // nor late, when the missions are checked again
    }

    [Fact]
    public void TestASecondHarvestOfTheAnimalFinishesNothing()
    {
        Beat(GUEST, Shot(1));  // the guest shoots and skins it
        Beat(HOST, Shot(1, hits: 0));  // the host skins it again
        Assert.Equal("", Completed(HOST));
        Assert.Equal("1,2,3,4,5,6", Completed(GUEST));
    }

    [Fact]
    public void TestWhenTheHarvestersObjectiveCannotBeWrittenNothingOfItReachesTheReply()
    {
        var host = Gm(account: HOST);
        using (var con = state.Store.Open(HOST))  // only the carbine mission is open, and a daily mission that counts nothing: the host's own harvest pays nothing that could hide a stale balance
        {
            con.Exec("UPDATE missions SET state = 3, objectives = '[]' WHERE account_id = $a AND mission_id <> 1");
        }
        DailyDoneToday(HOST);
        Beat(GUEST, Shot(1)[..2]);
        using (var shared = state.Store.Open())  // the harvester's carbine mission is paid, then its toast fails
            shared.Exec($"CREATE TRIGGER boom BEFORE INSERT ON pending WHEN NEW.account_id = {HOST} AND NEW.body LIKE '%Carbine%' BEGIN SELECT RAISE(ABORT, 'boom'); END");
        var updates = Beat(HOST, Shot(1, hits: 0));
        Assert.Equal((1L, 0L), (Kills(HOST), Kills(GUEST)));  // the harvest stays the harvester's, as when the shooter's write fails
        Assert.Equal(0L, Scalar(HOST, "SELECT COUNT(*) FROM harvest_links WHERE account_id = $a"));  // its trophy-shot link was undone with it
        Assert.DoesNotContain(updates, u => Py.Eq(u!["update"], 15));  // not the undone reward's balance
        Assert.Equal(host, Gm(account: HOST));
        Assert.Equal(("2,3,4,5,6,7", "[]"), (Completed(HOST), Scalar(HOST, "SELECT kept FROM missions WHERE account_id = $a AND mission_id = 1")));
    }

    [Fact]
    public void TestASinglePlayerHarvestIsUnchanged()
    {
        state.NoteLaunch(THIRD, Encoding.UTF8.GetBytes(Start));  // in no game
        var updates = Beat(THIRD, Shot(1));
        Assert.Equal(("1,2,3,4,5,6", 1L), (Completed(THIRD), Kills(THIRD)));
        Assert.True(Daily17(updates));
    }
}

/// <summary>`events.picked` (schema 53, #1124) and `events.hand` (#2000) are added at start to a database that lacks them, whatever its schema number says.</summary>
public class EventsPickedColumnTests : StateTestBase
{
    const string LastTwo = "SELECT group_concat(name) FROM (SELECT name FROM pragma_table_info('events') ORDER BY cid DESC LIMIT 2)";

    [Fact]
    public void TestADatabaseWithoutThePickedColumnGetsItAtStartAndKeepsItsEvents()
    {
        var file = Path.Combine(tmp, "picked.db");
        var store = new Store(file);
        store.CreateAccount(7, "someone", new JsonObject());
        using (var mine = store.Open(7))
            mine.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 3, '{}', 1.0)");
        using (var con = store.Open())
        {
            con.Script("ALTER TABLE events DROP COLUMN hand; ALTER TABLE events DROP COLUMN picked");  // user_version stays at Store.Version, as when another branch's schema 53 made the database
            Assert.Equal((long)Store.Version, con.Scalar("PRAGMA user_version"));
        }
        var check = new Store(file);
        using var c2 = check.Open();
        Assert.Equal("hand,picked", c2.Scalar(LastTwo));  // last, as in a new database
        using var c3 = check.Open(7);
        Assert.Equal((1L, (long?)null, (long?)null), ((long)c3.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a")!, c3.Scalar("SELECT picked FROM events WHERE account_id = $a") as long?,
                                                     c3.Scalar("SELECT hand FROM events WHERE account_id = $a") as long?));
    }

    [Fact]
    public void TestANewDatabaseHasThePickedAndHandColumnsLast()
    {
        using var con = new Store(Path.Combine(tmp, "new.db")).Open();
        Assert.Equal("hand,picked", con.Scalar(LastTwo));
    }
}
