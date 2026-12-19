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
        var app = APP;
        app["locations"] = new JsonArray([.. new[] { 0, 100, 200, 500 }.Select(l => (JsonNode?)O(
            $$"""{"id": {{l}}, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": {{l / 100 + 1}}}"""))]);
        var s = new State(Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".db"), Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES,
                          offline: false, facts: Facts.Default, seasonal: Halloween);
        s.Clock = () => Start.ToUnixTimeSeconds() + 3600;
        s.Store.SetPlaysEvents(ME, true);
        s.NoteLaunch(ME, Encoding.ASCII.GetBytes($"start={reserve * 100}&reserve={reserve + 1}"));
        s.ConnectReply(ME);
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
             "weapon": 391, "ammunition": 962, "scope": -1, "xp": 2.0}
            """, HitContext(s, hits[0]));
        Assert.Equal(1142, (long)HitContext(s, hits[1])!["ammunition"]!);
        var kill = KillContext(s, 402)!;
        Eq($$"""
            {"species": 17, "kind": {"event": "halloween_2026", "basis": "hunt"}, "hunt": {"event": "halloween_2026"}, "allowed": [962, 963, 1142],
             "verdict": {"disqualified": false}, "sighting": {{sighting}}, "hits": [{{hits[0]}}, {{hits[1]}}]}
            """, new JsonObject(kill.Where(p => p.Key is not ("score" or "pay" or "versions")).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))));
        Assert.StartsWith("Score: ", (string)kill["score"]!["text"]!);
        Assert.Equal(Facts.Default.Version, (string)kill["versions"]!["facts"]!);
    }

    [Fact]
    public void TestAKillInANormalHuntAndTheHitThatDisqualifiedItAreReadBackFieldByField()
    {
        var s = Hunt(5);  // a reserve the event has no content on: the normal rule
        Kill(s, 401, "K1", 14, 962);  // silver on a normal rabbit
        var (sighting, hits) = (Rows(s, 7).Single(), Rows(s, 1));
        Eq("""{"kind": {"basis": "hunt"}, "allowed": [241, 14], "ammo": {"permitted": false, "reason": "silver_on_normal"}}""",
           Pick(HitContext(s, hits[1])!, "kind", "allowed", "ammo"));
        Eq("""{"ammo": {"permitted": true}}""", Pick(HitContext(s, hits[0])!, "ammo"));
        var kill = KillContext(s, 401)!;
        Eq($$"""{"disqualified": true, "reason": "silver_on_normal", "ammo": 962, "hit": {{hits[1]}}}""", kill["verdict"]);
        Assert.Equal("Disqualified ", (string)kill["score"]!["text"]!);
        Assert.Null(kill["pay"]!["wallet"]);
        Assert.Equal(0, (long)kill["pay"]!["gm"]!);
    }

    [Fact]
    public void TestAPaidKillRecordsItsBaseBonusAndWalletRow()
    {
        var s = Hunt(5);
        Kill(s, 401, "K1", 14);
        var kill = KillContext(s, 401)!;
        long wallet;
        using (var con = s.Store.Open(ME))
            wallet = (long)con.Scalar("SELECT n FROM wallet_log WHERE account_id = $a AND summary = 'CSS Reward (Animal Id: 1)'")!;
        Assert.Equal(wallet, (long)kill["pay"]!["wallet"]!);
        Assert.Equal(1, (double)kill["pay"]!["multiplier"]!);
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
        Eq("""{"weapon": 391, "ammunition": 14, "scope": 2}""", HitContext(s, miss));
    }

    [Fact]
    public void TestRecordingChangesNothingThePlayerSeesOrIsPaid()
    {
        var s = Hunt(5);
        Kill(s, 401, "K1", 14);
        using var con = s.Store.Open(ME);
        var killId = (long)con.Scalar("SELECT kill_id FROM kills WHERE account_id = $a")!;
        var sheet = s.PublicSheet(ME, killId)!.ToJsonString();
        var wallet = con.Rows("SELECT amount, summary, base, bonus_event FROM wallet_log WHERE account_id = $a ORDER BY n").Select(r => string.Join("|", r)).ToList();
        Assert.NotNull(State.StoredKillContext(con, killId));
        con.Exec("UPDATE kills SET context = NULL WHERE account_id = $a");
        con.Exec("DELETE FROM hit_context WHERE account_id = $a");
        Assert.Equal(sheet, s.PublicSheet(ME, killId)!.ToJsonString());
        Assert.Equal(wallet, con.Rows("SELECT amount, summary, base, bonus_event FROM wallet_log WHERE account_id = $a ORDER BY n").Select(r => string.Join("|", r)).ToList());
        var (_, rescored, paid, _, _) = Assert.Single(s.Rescore(ME, dryRun: true));
        Assert.Equal((0, 0), (rescored, paid));  // today's rescore reads the same events and finds nothing to change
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

    static JsonObject Pick(JsonObject o, params string[] keys) => new(keys.Select(k => KeyValuePair.Create(k, o[k]?.DeepClone())));
}
