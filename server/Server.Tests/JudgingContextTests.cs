using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What the server recorded when it judged a hit, a miss and a kill (#1965): the context next to the raw rows, which changes nothing a player sees or is paid.</summary>
public class JudgingContextTests : StateTestBase
{
    static readonly DateTimeOffset Start = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);
    static readonly SeasonalEvent Halloween = new("halloween_2026", "HALLOWEEN_2026", [0, 1, 2, 8, 9], Start, Start.AddDays(10));

    /// <summary>A hunt on the game's <paramref name="reserve"/> with the shipped facts and event (reserve 1 has its content, reserve 5 none): rabbits (17) are permitted 241 and 14 outside the event.</summary>
    State Hunt(int reserve)
    {
        var connect = CONNECT;
        var lists = (JsonArray)connect["ethical"]!;
        lists[17] = new JsonArray(241, 14);
        connect["populations"] = new JsonArray(O("""{"index": 996, "animal": "dog_german_pointer", "reserve": -1}"""));
        connect["species_ammo"] = new JsonArray(O("""{"species_id": "17", "ammo": [999]}"""));
        var app = APP;  // the weapon 391 fits the ammunition 14 and no other
        app["items"]!.AsArray().Add(O("""
            {"id": 391, "name": "Test Item 391", "description": "", "define": "TEST_ITEM_391", "type": 1, "group": 1, "cat": 1, "client_type": 1, "image": "x", "variationname": null,
             "units": null, "fit": {"3": [{"id": 14}]}, "inventory": {"slots": [0, 1, 2, 3, 4, 8, 9, 10], "capacity": 0, "weight": 1},
             "price": 5, "silver_price": 100, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 0}, "hidden": 0}
            """));
        app["locations"] = new JsonArray([.. new[] { 0, 100, 200, 500 }.Select(l => (JsonNode?)O(
            $$"""{"id": {{l}}, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": {{l / 100 + 1}} }"""))]);
        var s = new State(Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".db"), Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES,
                          offline: false, facts: Facts.Default, seasonal: Halloween);
        s.Clock = () => Start.ToUnixTimeSeconds() + 3600;
        s.Store.SetPlaysEvents(ME, true);
        s.NoteLaunch(ME, Encoding.ASCII.GetBytes($"start={reserve * 100}&reserve={reserve + 1}&launcher=1.2.3"));
        s.ConnectReply(ME, clientVersion: "1");
        return s;
    }

    /// <summary>A rabbit sighting (population 5), one hit of weapon 391 with each ammunition in turn (population key <paramref name="key"/>), then the harvest.</summary>
    static void Kill(State s, int individual, string key, params int[] ammo) =>
        s.HeartbeatReply(ME, Events([
            O($$"""{"event": 7, "individual": {{individual}}, "species": 17, "gender": 0, "weight_grams": 1100, "feature": 1100250, "population": 5}"""),
            .. ammo.Select(a => (JsonNode)O($$"""{"event": 1, "individual": {{individual}}, "ammunition_id": {{a}}, "weapon_id": 391, "scope_id": -1, "animal_state": 3, "population_key": "{{key}}"}""")),
            O($$"""{"event": 3, "individual": {{individual}}, "extended_species": 17}""")]));

    static JsonObject? HitContext(State s, long eventId)
    {
        using var con = s.Store.Open(ME);
        return State.StoredHitContext(con, eventId);
    }

    static JsonObject? KillContext(State s, int individual)
    {
        using var con = s.Store.Open(ME);
        return State.StoredKillContext(con, (long)con.Scalar("SELECT kill_id FROM kills WHERE account_id = $a AND individual = ?", individual)!);
    }

    static List<long> Rows(State s, int ev)
    {
        using var con = s.Store.Open(ME);
        return [.. con.Rows("SELECT id FROM events WHERE account_id = $a AND event = ? ORDER BY id", ev).Select(r => (long)r[0])];
    }

    [Fact]
    public void TestAKillInAnEventHuntAndItsHitsAreReadBackFieldByField()
    {
        var s = Hunt(1);
        Kill(s, 402, "K1", 962, 1142);  // a rabbit has no coat: the event hunt makes it a possessed animal, whose permitted list is the event's
        var (sighting, hits) = (Rows(s, 7).Single(), Rows(s, 1));
        Eq($$"""
            {"sighting": {{sighting}}, "matched_by": "individual", "sighting_population": 5, "species": 17, "kind": {"event": "halloween_2026", "basis": "hunt"},
             "hunt": {"event": "halloween_2026"}, "allowed": [962, 963, 1142], "ammo": {"permitted": true},
             "weapon": 391, "ammunition": 962, "scope": -1, "fits": false, "xp": 2.0}
            """, HitContext(s, hits[0]));
        Assert.Equal(1142, (long)HitContext(s, hits[1])!["ammunition"]!);
        var kill = KillContext(s, 402)!;
        var server = (string)kill["versions"]!["server"]!;
        Assert.NotEmpty(server);
        Assert.Equal(Facts.Default.Version, (string)kill["versions"]!["facts"]!);
        kill["versions"]!.AsObject().Remove("server");
        kill["versions"]!.AsObject().Remove("facts");
        Eq($$"""
            {"species": 17, "kind": {"event": "halloween_2026", "basis": "hunt"}, "hunt": {"event": "halloween_2026"}, "allowed": [962, 963, 1142],
             "verdict": {"disqualified": false}, "sighting": {{sighting}}, "hits": {"count": 2, "first": {{hits[0]}}, "last": {{hits[1]}} },
             "score": {"value": 1100.25, "text": "Score: 1100.2500", "variant": {"min": 600.0, "max": 1800.0, "multiplier": 0.9} },
             "pay": {"base": 38, "due": 38, "multiplier": 1.0, "gm": 38, "wallet": 1},
             "versions": {"launcher": "1.2.3", "client": "1"} }
            """, kill);
    }

    [Fact]
    public void TestAKillInANormalHuntAndTheHitThatDisqualifiedItAreReadBackFieldByField()
    {
        var s = Hunt(5);  // a reserve the event has no content on: the normal rule
        Kill(s, 401, "K1", 14, 962);  // silver on a normal rabbit
        var (sighting, hits) = (Rows(s, 7).Single(), Rows(s, 1));
        Eq("""{"kind": {"basis": "hunt"}, "allowed": [241, 14], "ammo": {"permitted": false, "reason": "silver_on_normal"}}""",
           Pick(HitContext(s, hits[1])!, "kind", "allowed", "ammo"));
        Eq("""{"ammo": {"permitted": true}, "fits": true}""", Pick(HitContext(s, hits[0])!, "ammo", "fits"));
        var kill = KillContext(s, 401)!;
        Eq($$"""{"disqualified": true, "reason": "silver_on_normal", "ammo": 962, "hit": {{hits[1]}} }""", kill["verdict"]);
        Assert.Equal("Disqualified ", (string)kill["score"]!["text"]!);
        Assert.Null(kill["pay"]!["wallet"]);
        Assert.Equal(0, (long)kill["pay"]!["gm"]!);
    }

    [Fact]
    public void TestAKillPaidUnderABonusRecordsItsBaseMultiplierBonusRowAndTheSettingsInForce()
    {
        var s = Hunt(5);
        var file = Path.Combine(tmp, "settings.json");
        File.WriteAllText(file, """{"harvest_gm_bonus": {"multiplier": 2, "from": "2031-03-01T00:00:00Z", "until": "2031-03-31T00:00:00Z"}}""");
        Assert.Null(s.GmDecision(s.Clock()).Settings);
        var watch = new GmBonusWatch(s, file, null) { Log = _ => { } };
        watch.Check();
        var applied = s.GmDecision(s.Clock()).Settings;
        Assert.NotNull(applied);
        watch.Check();  // the file is unchanged: nothing is applied and the stamp stays
        Assert.Equal(applied, s.GmDecision(s.Clock()).Settings);
        Kill(s, 401, "K1", 14);
        var kill = KillContext(s, 401)!;
        long bonus, wallet;
        using (var con = s.Store.Open(ME))
            (wallet, bonus) = ((long)con.Scalar("SELECT n FROM wallet_log WHERE account_id = $a AND summary = 'CSS Reward (Animal Id: 1)'")!,
                               (long)con.Scalar("SELECT bonus_event FROM wallet_log WHERE account_id = $a AND summary = 'CSS Reward (Animal Id: 1)'")!);
        Eq($$"""{"base": 38, "due": 75, "multiplier": 2.0, "bonus": {{bonus}}, "gm": 75, "wallet": {{wallet}} }""", kill["pay"]);
        Assert.Equal(applied, (string)kill["versions"]!["settings"]!);
    }

    [Fact]
    public void TestAnUnchangedSettingsFileHasTheSameVersionAtStartAndAfterTheWatcherAppliedIt()
    {
        var o = new JsonObject();
        foreach (var k in Replay.HostKeys) o[k] = k[..^"_host".Length] + ".test";
        o["install_dir"] = "game-copy";
        o["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 });
        o["harvest_gm_bonus"] = JsonNode.Parse("""{"multiplier": 2, "from": "2031-03-01T00:00:00Z", "until": "2031-03-31T00:00:00Z"}""");
        var file = Path.Combine(tmp, "settings.json");
        File.WriteAllText(file, o.ToJsonString());
        var s = Hunt(5);
        var loaded = Settings.Load(file);
        s.SettingsStart = loaded.Raw!.ToJsonString();  // as the server's start sets them
        s.LoadHarvestGmBonuses(loaded.Cfg["harvest_gm_bonus"]);
        var atStart = s.GmDecision(s.Clock()).Settings;
        Assert.NotNull(atStart);
        new GmBonusWatch(s, file, loaded.Cfg["harvest_gm_bonus"]) { Log = _ => { } }.Check();  // the file the server started with: the bonus in force is the one it read
        Assert.Equal(atStart, s.GmDecision(s.Clock()).Settings);
    }

    [Fact]
    public void TestTheConnectsClientVersionIsReadFromTheGamesNumberAndFromAShortText()
    {
        Assert.Equal("1", GameApi.ClientVersion("""{"client_version": 1, "g_data": {}, "suspicious_dll": 0}"""u8.ToArray()));
        Assert.Equal("1.2-beta", GameApi.ClientVersion("""{"client_version": "1.2-beta"}"""u8.ToArray()));
        foreach (var bad in new[] { "{}", """{"client_version": 1, "client_version": 2}""", """{"g_data": {"a": 1, "a": 2}, "client_version": 1}""", """{"client_version": "a\q"}""", """{"client_version": null}""", """{"client_version": 1.5}""", """{"client_version": true}""", """{"client_version": "a b"}""",
                                    """{"client_version": "123456789012345678901234567890123"}""", """{"client_version": {}}""", "[1]", "x", "" })
            Assert.Null(GameApi.ClientVersion(Encoding.UTF8.GetBytes(bad)));
        Assert.Null(GameApi.ClientVersion("""{"client_version": "\uD800"}"""u8.ToArray()));  // an unpaired surrogate escape: valid JSON, no valid text
        Assert.Null(GameApi.ClientVersion([.. "{\"client_version\": \"1"u8, 0xFF, .. "\"}"u8]));  // bytes that are no UTF-8
        var s = Hunt(5);
        using var con = s.Store.Open(ME);
        Assert.Equal("1", con.Scalar("SELECT client_version FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1"));
    }

    [Fact]
    public void TestRecordingChangesNothingThePlayerSeesOrIsPaid()
    {
        var s = Hunt(5);
        Kill(s, 401, "K1", 14);
        using var con = s.Store.Open(ME);
        var killId = (long)con.Scalar("SELECT kill_id FROM kills WHERE account_id = $a")!;
        string Wallet() => string.Join(";", con.Rows("SELECT amount, summary, base, bonus_event FROM wallet_log WHERE account_id = $a ORDER BY n").Select(r => string.Join("|", r)));
        var (sheet, wallet) = (s.PublicSheet(ME, killId)!.ToJsonString(), Wallet());
        Assert.NotNull(State.StoredKillContext(con, killId));
        con.Exec("UPDATE kills SET context = NULL WHERE account_id = $a");
        con.Exec("DELETE FROM hit_context WHERE account_id = $a");
        var (_, rescored, paid, _, _) = Assert.Single(s.Rescore(ME, dryRun: false));  // the score and the payment are judged again from the raw rows alone
        Assert.Equal((0, 0), (rescored, paid));
        Assert.Equal(sheet, s.PublicSheet(ME, killId)!.ToJsonString());
        Assert.Equal(wallet, Wallet());
    }

    [Fact]
    public void TestAMissIsRecordedAndAHitOnAReusedAnimalIdSaysWhichSightingItWasMatchedToAndWhetherThePopulationAgrees()
    {
        var s = Hunt(5);
        s.HeartbeatReply(ME, Events(
            O("""{"event": 7, "individual": 10, "species": 17, "population": 5}"""),
            O("""{"event": 1, "individual": 10, "ammunition_id": 14, "weapon_id": 391, "population_key": "K1"}"""),
            O("""{"event": 21, "shot_id": 3, "ammunition_id": 14, "weapon_id": 391, "scope_id": 2, "distance_cms": 1000}"""),
            O("""{"event": 1, "individual": 10, "ammunition_id": 14, "weapon_id": 391, "population_key": "K1"}"""),
            // the animal id is given to another animal (population 7): a hit that still carries the first one's key is matched to the newer sighting
            O("""{"event": 7, "individual": 10, "species": 17, "population": 7}"""),
            O("""{"event": 1, "individual": 10, "ammunition_id": 14, "weapon_id": 391, "population_key": "K1"}""")));
        var (sightings, hits, miss) = (Rows(s, 7), Rows(s, 1), Rows(s, 21).Single());
        Assert.Null(HitContext(s, hits[0])!["population_agrees"]);  // nothing known of the key yet
        Assert.True((bool)HitContext(s, hits[1])!["population_agrees"]!);
        var reused = HitContext(s, hits[2])!;
        Assert.Equal(sightings[1], (long)reused["sighting"]!);
        Assert.Equal(7, (long)reused["sighting_population"]!);
        Assert.False((bool)reused["population_agrees"]!);
        // the miss: the gear and the hunt, no animal
        Eq("""{"weapon": 391, "ammunition": 14, "scope": 2, "fits": true}""", HitContext(s, miss));
    }

    [Fact]
    public void TestTheTableAndTheColumnsAreAddedToAnOlderDatabaseAtStart()
    {
        var file = Path.Combine(tmp, "old.db");
        _ = new Store(file);
        using (var con = new Store(file).Open())
        {
            con.Exec("DROP TABLE hit_context");
            con.Exec("ALTER TABLE kills DROP COLUMN context");
            con.Exec("ALTER TABLE expeditions DROP COLUMN client_version");
        }
        using var again = new Store(file).Open();
        Assert.Equal(1L, again.Scalar("SELECT COUNT(*) FROM pragma_table_info('hit_context') WHERE name = 'body'"));
        Assert.Equal(1L, again.Scalar("SELECT COUNT(*) FROM pragma_table_info('kills') WHERE name = 'context'"));
        Assert.Equal(1L, again.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'client_version'"));
        Assert.Equal((long)Store.Version, again.Scalar("PRAGMA user_version"));
    }

    [Fact]
    public void TestTheTableHasNoForeignKeyAndGoesWithItsAccount()
    {
        var s = Hunt(5);
        s.CreateAccount(9, "third");
        using (var con = s.Store.Open())
        {
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('hit_context')"));  // a server of the version before, after a rollback, does not know the table
            con.Exec("INSERT INTO hit_context (account_id, event_id, pop_key, body) VALUES (9, 1, NULL, '{}'), (?, 1, NULL, '{}')", ME);
        }
        s.Store.DeleteAccount(9);
        using var check = s.Store.Open();
        Assert.Equal([(long)ME], check.Rows("SELECT account_id FROM hit_context").Select(r => (long)r[0]));
    }

    [Fact]
    public void TestAHugeOrFractionalPopulationIsNoAnswerNeverFailsTheHeartbeatAndStoresNothingLong()
    {
        var s = Hunt(5);
        var digits = new string('7', 3000);
        var reply = s.HeartbeatReply(ME, Events(
            O("""{"event": 7, "individual": 10, "species": 17, "population": 5}"""),
            O("""{"event": 1, "individual": 10, "ammunition_id": 14, "weapon_id": 391, "population_key": "K1"}"""),  // teaches the key: population 5
            O($$"""{"event": 7, "individual": 10, "species": 17, "population": {{digits}} }"""),
            O($$"""{"event": 1, "individual": 10, "ammunition_id": 14, "weapon_id": 391, "scope_id": {{digits}}, "population_key": "K1"}"""),
            O("""{"event": 7, "individual": 10, "species": 17, "population": 5.5}"""),
            O("""{"event": 1, "individual": 10, "ammunition_id": 14, "weapon_id": 391, "population_key": "K1"}"""),
            O($$"""{"event": 7, "individual": 10, "species": 17, "population": {{digits}} }"""),
            O("""{"event": 1, "individual": 10, "ammunition_id": 14, "weapon_id": 391, "population_key": "K2"}""")));
        Assert.NotNull(reply);
        var hits = Rows(s, 1);
        Assert.Equal(4, hits.Count);  // every hit of the batch was stored
        Assert.Equal(5, (long)HitContext(s, hits[0])!["sighting_population"]!);
        foreach (var hit in hits.Skip(1))
        {
            var ctx = HitContext(s, hit)!;
            Assert.Null(ctx["sighting_population"]);  // a number that is no whole number of 64 bits is kept as none
            Assert.Null(ctx["population_agrees"]);
        }
        Assert.Null(HitContext(s, hits[1])!["scope"]);
        using var con = s.Store.Open(ME);
        Assert.True((long)con.Scalar("SELECT MAX(length(body)) FROM hit_context WHERE account_id = $a")! < 400);  // nothing of the 3000 digits is copied
    }

    [Fact]
    public void TestTheHitsOfAKillAreRecordedAsTheirCountAndRowRangeSoItsContextDoesNotGrowWithThem()
    {
        var s = Hunt(5);
        Kill(s, 401, "K1", 241, 241);
        Kill(s, 402, "K1", Enumerable.Repeat(241, 80).ToArray());
        var (few, many) = (KillContext(s, 401)!, KillContext(s, 402)!);
        var range = many["hits"]!;
        Assert.Equal(80, (long)range["count"]!);
        Assert.True((long)range["first"]! < (long)range["last"]!);
        Assert.True(many.ToJsonString().Length - few.ToJsonString().Length < 12);  // the digits of larger row ids only
    }

    [Fact]
    public void TestAKillBelowTheMinimumScoreRecordsWhatWasDueAndThatTheWalletTookNothing()
    {
        var s = Hunt(5);
        var gm = Py.D(s.Wallet(ME)["gm"]);
        s.HeartbeatReply(ME, Events(
            O("""{"event": 7, "individual": 403, "species": 17, "gender": 0, "weight_grams": 1100, "feature": 100250, "population": 5}"""),
            O("""{"event": 1, "individual": 403, "ammunition_id": 14, "weapon_id": 391, "scope_id": -1, "animal_state": 3}"""),
            O("""{"event": 3, "individual": 403, "extended_species": 17}""")));
        var pay = KillContext(s, 403)!["pay"]!;
        Assert.True((long)pay["due"]! < 0);  // the rating is not clamped: a score under the variant's minimum is a negative amount
        Assert.Equal(0, (long)pay["gm"]!);
        Assert.Null(pay["wallet"]);
        Assert.Equal(gm, Py.D(s.Wallet(ME)["gm"]));
    }

    [Fact]
    public void TestTheSettingsVersionIsThatOfTheBonusesAppliedNotOfTheFileThatWasRead()
    {
        var s = Hunt(5);
        var file = Path.Combine(tmp, "settings.json");
        var watch = new GmBonusWatch(s, file, null) { Log = _ => { } };
        string? Stamp() => s.GmDecision(s.Clock()).Settings;
        File.WriteAllText(file, """{"harvest_gm_bonus": {"multiplier": 2, "from": "2031-03-01T00:00:00Z", "until": "2031-03-31T00:00:00Z"}, "mission_reward_bonus": {"multiplier": 0, "until": "2031-03-31T00:00:00Z"}}""");
        watch.Check();  // the bonus is applied, the mission bonus (a multiplier of 0) refused
        var applied = Stamp();
        Assert.NotNull(applied);
        File.WriteAllText(file, """{"harvest_gm_bonus": {"multiplier": 0, "until": "2031-03-31T00:00:00Z"}, "mission_reward_bonus": {"multiplier": 3, "from": "2031-03-01T00:00:00Z", "until": "2031-03-31T00:00:00Z"}}""");
        watch.Check();  // the other way round: the mission bonus is applied, the harvest bonus refused and the one in force stays
        Assert.Equal(applied, Stamp());
        Kill(s, 401, "K1", 14);
        var kill = KillContext(s, 401)!;
        Assert.Equal(applied, (string)kill["versions"]!["settings"]!);
        Assert.Equal(2.0, (double)kill["pay"]!["multiplier"]!);
    }

    [Fact]
    public void TestACoatWrittenAsAWholeNumberWithADecimalPointIsJudgedAndRecordedLikeTheSameCoatWithout()
    {
        var s = Hunt(5);  // a normal hunt: only the coat can make an animal a possessed one
        foreach (var (individual, coat) in new[] { (410, "57"), (411, "57.0") })
            s.HeartbeatReply(ME, Events(
                O($$"""{"event": 7, "individual": {{individual}}, "species": 0, "gender": 0, "weight_grams": 90000, "texture": {{coat}}}"""),
                O($$"""{"event": 1, "individual": {{individual}}, "ammunition_id": 962, "weapon_id": 391, "scope_id": -1, "animal_state": 3}"""),
                O($$"""{"event": 3, "individual": {{individual}}, "extended_species": 0}""")));
        var (plain, decimalPoint) = (KillContext(s, 410)!, KillContext(s, 411)!);
        Eq("""{"event": "halloween_2026", "basis": "coat"}""", plain["kind"]);
        foreach (var kill in new[] { plain, decimalPoint })
        {
            Assert.Equal(57, (long)kill["coat"]!);
            Eq(plain["kind"], kill["kind"]);
            Eq(plain["allowed"], kill["allowed"]);
        }
        var hits = Rows(s, 1);
        foreach (var hit in hits)
        {
            var ctx = HitContext(s, hit)!;
            Assert.Equal(57, (long)ctx["coat"]!);
            Eq("""{"event": "halloween_2026", "basis": "coat"}""", ctx["kind"]);
        }
    }

    static JsonObject Pick(JsonObject o, params string[] keys) => new(keys.Select(k => KeyValuePair.Create(k, o[k]?.DeepClone())));
}

/// <summary>The missions a kill counted for, as its context records them.</summary>
public class JudgingContextMissionTests : MissionTestBase
{
    [Fact]
    public void TestAKillRecordsTheMissionObjectiveItFinished()
    {
        state = New("counted.db", """{"missions": [{"id": 1, "title": "Harvest a Test Deer", "dependencies": [], "rewards": [{"text": "750 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]}""");
        ActivateAll();
        Launch();
        Hb(Shot(1));
        Assert.Equal("1", Completed());
        using var con = state.Store.Open(ME);
        Eq("""[{"mission": 1, "objectives": [0], "done": true}]""", State.StoredKillContext(con, 1)!["counted"]);
    }
}
