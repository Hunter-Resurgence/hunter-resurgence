using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The harvest checks (#1975, docs/server.md#harvest-checks): each check's valid, forged and exact-bound cases, what a flag takes a harvest out of and what the operator's decision brings back,
/// the settings reload, and the write routes' caps.</summary>
public class HarvestCheckTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long P = 12, Deer = 1, Start = 1_900_000_000;
    const string Launch = "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0";
    double now = Start;
    Loopback server = null!;
    readonly List<(long Account, string Limit)> alerts = [], reads = [];

    public async ValueTask InitializeAsync()
    {
        var app = APP;
        var rifle = app["items"]!.AsArray().First(i => Py.Eq(i!["id"], 5))!;
        rifle["cat"] = 1;
        rifle["subcat"] = JsonNode.Parse("""{"name": "Rifles"}""");
        app["items"]!.AsArray().Add(JsonNode.Parse("""{"id": 706, "name": "Test Rifle Variant", "cat": 1, "subcat": {"name": "Rifles"}}"""));
        rifle["fit"] = new JsonObject();
        rifle["inventory"] = JsonNode.Parse("""{"slots": [0, 1, 11], "capacity": 0, "weight": 500}""");
        var defs = ITEM_DEFS;
        defs.Add(JsonNode.Parse("""{"id": 10, "define": "TEST_BULLET", "extra": {"ammo": {"ammo_max_range": 100}}}"""));
        var connect = CONNECT;
        connect["collectables"] = JsonNode.Parse("""[{"id": 3, "extra": {"count_per_area": 2}}]""");
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, itemDefs: defs, offline: false) { Clock = () => now };
        state.CreateAccount(P, "player");
        state.HarvestRules = new(HarvestRules.Normalize(null, null));  // the defaults of the settings
        using (var con = state.Store.Open(P))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 900, 5, 1, '{}', NULL)");  // the rifle the kills are made with
        state.NoteLaunch(P, Encoding.UTF8.GetBytes(Launch));
        state.ConnectReply(P, null, "203.0.113.1");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        state.WriteAlert = (account, limit) => alerts.Add((account, limit));
        state.ReadAlert = (account, limit) => reads.Add((account, limit));
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    static HarvestRules Rules(string checks, string bounds = "{}") => new(HarvestRules.Normalize(JsonNode.Parse(checks), JsonNode.Parse(bounds)));

    static JsonNode Spawn(int individual, int weightGrams = 50000) =>
        O($$"""{"event": 7, "individual": {{individual}}, "species": {{Deer}}, "gender": 0, "weight_grams": {{weightGrams}}, "texture": 0}""");

    static JsonNode Hit(int individual, int cms = 1000, int weapon = 5, int ammo = 10) =>
        O($$"""{"event": 1, "individual": {{individual}}, "shot_id": 1, "distance_cms": {{cms}}, "organ1": 1, "organ2": 2, "weapon_id": {{weapon}}, "ammunition_id": {{ammo}}, "scope_id": 2, "animal_state": 3}""");

    static JsonNode Harvest(int individual) => O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{Deer}}, "antlers_seed": 46658, "base_texture": "b.dds", "fur_texture": "", "scale": 0.9, "antlers_score_percentage": 0.25, "trophy_integrity": 96731, "harvest_value": 89795, "wound_time": 6123}""");

    /// <summary>One heartbeat of the player with a whole kill (sighting, hit, harvest): the kill id of the harvest.</summary>
    long Kill(int individual, int cms = 1000, int weapon = 5, int ammo = 10, int weightGrams = 50000)
    {
        now += 10;
        var events = AccountIsolationTests.Harvest(individual, weightGrams);
        events[1]["distance_cms"] = cms;
        events[1]["weapon_id"] = weapon;
        events[1]["ammunition_id"] = ammo;
        state.HeartbeatReply(P, Events([.. events[..^1], O($$"""{"event": 22, "individual": {{individual}}, "greatest_spread": 900, "tip_to_tip_spread": 800, "inside_spread_of_main_beams": 700, "weight": 9000, "volume": 200000, "color": 2, "pearling": 1, "coronets": 1, "age_rings": 1, "horn_curve": 1}"""), events[^1]]));
        using var con = state.Store.Open(P);
        var kill = (long)con.Scalar("SELECT MAX(kill_id) FROM kills WHERE account_id = $a")!;
        con.Exec("UPDATE harvests SET body = json_set(body, '$.score', 100) WHERE account_id = $a AND kill_id = ?", kill);  // the fixture scores no trophy: the boards need a value
        Aggregates.Rebuild(con, P);
        return kill;
    }

    /// <summary>The findings of one harvest page against the player's stored hunt: "check:reason" lines. `hits` are (row id, body) pairs.</summary>
    string[] Judge(HarvestRules rules, string page, string[]? hits = null, string e3 = """{"event": 3, "individual": 900, "extended_species": 1}""", double? at = null, long? sighting = null)
    {
        using var con = state.Store.Open(P);
        var id = (con.Scalar("SELECT MAX(id) FROM events WHERE account_id = $a") as long? ?? 0) + 1000;
        var rows = (hits ?? []).Select((h, i) => (id - 500 + i, (JsonObject)JsonNode.Parse(h)!)).ToList();
        return [.. state.JudgeHarvest(con, rules, c => rules.Action(c) != CheckAction.Off, id, at ?? now, (JsonObject)JsonNode.Parse(e3)!, (JsonObject)JsonNode.Parse(page)!, sighting, rows)
            .Select(f => $"{f.Check}{(f.Impossible ? "!" : "")}")];
    }

    static string Page(string weight = "50000", string score = "10") => $$"""{"species": 1, "gender": 0, "weight": {{weight}}, "score": {{score}}}""";

    [Fact]
    public void RangeFlagsAWeightOrScoreOutsideTheOperatorsBoundAtTheExactEdgesAndNeverOneWithoutABound()
    {
        var bounds = """{"1": {"weight_kg": [50, 60], "score": [10, 20]}}""";
        var r = Rules("""{"range": "flag"}""", bounds);
        Assert.Empty(Judge(r, Page("50000", "10")));  // the lower edges
        Assert.Empty(Judge(r, Page("60000", "20")));  // the upper edges
        Assert.Equal(["range"], Judge(r, Page("49999")));
        Assert.Equal(["range"], Judge(r, Page("60001")));
        Assert.Equal(["range"], Judge(r, Page(score: "9.9")));
        Assert.Equal(["range"], Judge(r, Page(score: "20.1")));
        Assert.Empty(Judge(r, Page("50000", "0")));  // no score (disqualified)
        Assert.Empty(Judge(Rules("""{"range": "flag"}"""), Page("1", "99999")));  // no bound: only the sign is checked
        Assert.Equal(["range!"], Judge(Rules("""{"range": "flag"}"""), Page("-1")));
        Assert.Equal(["range!"], Judge(Rules("""{"range": "flag"}"""), Page(score: "-0.1")));
        Assert.Empty(Judge(Rules("""{"range": "off"}""", bounds), Page("1")));
        Assert.Equal(["range"], Judge(Rules("""{"range": "flag"}""", """{"1/0": {"weight_kg": [1, 2]}, "1": {"weight_kg": [0, 100]}}"""), Page()));  // species/gender before species
    }

    [Fact]
    public void DistanceFlagsAShotBeyondTheAmmunitionsRangePlusTheMarginAndANegativeOneIsImpossible()
    {
        string Hit(int cms) => $$"""{"event": 1, "distance_cms": {{cms}}, "ammunition_id": 10, "weapon_id": 5}""";
        var r = Rules("""{"distance": "flag"}""");
        Assert.Empty(Judge(r, Page(), [Hit(10000)]));  // exactly the 100 m
        Assert.Equal(["distance"], Judge(r, Page(), [Hit(10001)]));
        Assert.Equal(["distance!"], Judge(r, Page(), [Hit(-1)]));
        Assert.Empty(Judge(Rules("""{"distance": "flag", "distance_margin_m": 5}"""), Page(), [Hit(10500)]));
        Assert.Equal(["distance"], Judge(Rules("""{"distance": "flag", "distance_margin_m": 5}"""), Page(), [Hit(10501)]));
        Assert.Empty(Judge(Rules("""{"distance": "flag"}"""), Page(), ["""{"event": 1, "distance_cms": 99999999, "ammunition_id": 4242}"""]));  // no range known for it
    }

    [Fact]
    public void HitsFlagsAWeaponOrAmmunitionTheAccountDoesNotOwnAHitBeforeTheHuntAndTooManyHitsAndAFamilyMemberCounts()
    {
        var r = Rules("""{"hits": "flag", "max_hits": 2}""");
        string Hit(int weapon, int ammo) => $$"""{"event": 1, "weapon_id": {{weapon}}, "ammunition_id": {{ammo}}}""";
        Assert.Empty(Judge(r, Page(), [Hit(5, 10), Hit(5, 10)]));  // two hits are the ceiling
        Assert.Equal(["hits"], Judge(r, Page(), [Hit(5, 10), Hit(5, 10), Hit(5, 10)]));
        Assert.Empty(Judge(r, Page(), [Hit(706, 10)]));  // 706 is in the family of the owned 5
        Assert.Equal(["hits"], Judge(r, Page(), [Hit(9999, 10)]));
        Assert.Equal(["hits"], Judge(r, Page(), [Hit(5, 9999)]));
        Assert.Empty(Judge(Rules("""{"hits": "off"}"""), Page(), [Hit(9999, 9999)]));
        Kill(1);
        using var con = state.Store.Open(P);
        var first = (long)con.Scalar("SELECT first_event FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1")!;
        var rules = Rules("""{"hits": "flag"}""");
        var before = state.JudgeHarvest(con, rules, _ => true, first + 1000, now, O("""{"event": 3}""").AsObject(), O(Page()).AsObject(), null, [(first, O("""{"event": 1}""").AsObject())]);
        var after = state.JudgeHarvest(con, rules, _ => true, first + 1000, now, O("""{"event": 3}""").AsObject(), O(Page()).AsObject(), null, [(first + 1, O("""{"event": 1}""").AsObject())]);
        Assert.Equal(["hits"], before.Select(f => f.Check));  // the hunt's own first event is not a hit of it
        Assert.Empty(after);
    }

    [Fact]
    public void TimingFlagsLateHarvestsAndTooManyInAHuntOrAnHourAndOneOutsideAnyHuntIsImpossible()
    {
        Kill(1);
        var r = Rules("""{"timing": "flag"}""");
        Assert.Empty(Judge(r, Page()));
        using (var con = state.Store.Open(P))
            con.Exec("UPDATE expeditions SET end_ts = ? WHERE account_id = $a", now - State.HEARTBEAT_TIMEOUT);
        Assert.Empty(Judge(r, Page(), at: now));  // exactly the timeout after the end
        Assert.Equal(["timing"], Judge(r, Page(), at: now + 1));
        using (var con = state.Store.Open(P))
            Assert.Empty(state.JudgeHarvest(con, r, _ => true, (long)con.Scalar("SELECT MAX(id) FROM events WHERE account_id = $a")! + 1, now + 1, O("""{"event": 3, "individual": 900}""").AsObject(),
                O(Page()).AsObject(), null, [], credited: true));  // a harvest credited to this account's animal is never late: a stale close may have ended its hunt in the credit window
        using (var con = state.Store.Open(P))
            con.Exec("UPDATE expeditions SET end_ts = NULL WHERE account_id = $a");
        Kill(2);
        Kill(3);
        var inHunt = Judge(Rules("""{"timing": "flag", "harvests_per_hunt": 2}"""), Page());  // three stored harvests
        Assert.Equal(["timing"], inHunt);
        Assert.Empty(Judge(Rules("""{"timing": "flag", "harvests_per_hunt": 3}"""), Page()));  // three stored harvests: the ceiling
        Assert.Equal(["timing"], Judge(Rules("""{"timing": "flag", "harvests_per_hour": 2}"""), Page()));
        Assert.Empty(Judge(Rules("""{"timing": "flag", "harvests_per_hour": 3}"""), Page()));
        now += 3601;
        Assert.Empty(Judge(Rules("""{"timing": "flag", "harvests_per_hour": 1}"""), Page()));  // an hour later the three are not counted
        state.CreateAccount(P + 1, "nohunt");
        using var other = state.Store.Open(P + 1);
        Assert.Equal(["timing!"], state.JudgeHarvest(other, r, _ => true, 5, now, O("""{"event": 3}""").AsObject(), O(Page()).AsObject(), null, []).Select(f => $"{f.Check}{(f.Impossible ? "!" : "")}"));
    }

    [Fact]
    public void DuplicatesFlagsTheSameAnimalHarvestedTwiceInAHuntAsImpossibleButNotAnotherOne()
    {
        var first = Kill(1);
        Assert.Empty(state.HarvestFlagList());
        var again = Kill(2);
        Assert.Empty(state.HarvestFlagList());
        state.HeartbeatReply(P, Events(Harvest(1)));  // the first animal's harvest sent again
        var line = Assert.Single(state.HarvestFlagList());
        Assert.Contains("duplicates: the same animal was harvested at event", line);
        Assert.Contains($"kill {again + 1}", line);
        Assert.NotEqual(first, again);
        using var con = state.Store.Open(P);
        Assert.Equal("refused", con.Scalar("SELECT state FROM harvest_flags WHERE account_id = $a"));  // `duplicates` refuses by default: the copy the game sent again pays nothing
        Kill(1);  // the id spawned again (a new sighting): another animal
        Assert.Single(state.HarvestFlagList());
    }

    [Fact]
    public void TheDryRunCountsWhatLiveFlagsAndAnOffCheckApart()
    {
        Kill(1);
        state.HeartbeatReply(P, Events(Harvest(1)));  // live flags this second harvest of the animal, not the first
        Kill(2, weapon: 9999);  // a weapon not owned: `hits` is off by default
        var lines = state.HarvestFlagDryRun().ToList();
        var totals = JsonNode.Parse(lines[^2])!;
        Assert.Equal(1, (int)totals["flagged_kills"]!);
        Assert.Equal(1, (int)totals["per_check"]!["duplicates"]!);
        Assert.Equal(0, (int)totals["per_check"]!["hits"]!);
        Assert.Equal(1, (int)totals["off_checks"]!["hits"]!);
        Assert.Equal(state.HarvestFlagList().Count, (int)totals["flagged_kills"]!);
    }

    [Fact]
    public void AFlagMovesWithAnAdoptedAccountAndGoesWithADeletedOne()
    {
        state.HarvestRules = Rules("""{"range": "flag"}""", """{"1": {"weight_kg": [0, 10]}}""");
        Kill(1);
        long Flags(long account) { using var all = state.Store.Open(); return (long)all.Scalar("SELECT COUNT(*) FROM harvest_flags WHERE account_id = ?", account)!; }
        Assert.Equal(1, Flags(P));
        using (var con = state.Store.Open(P))
        {
            con.Begin();
            Restorer.Adopt(con, P, 99);
            con.Commit();
        }
        Assert.Equal((0L, 1L), (Flags(P), Flags(99)));
        state.Store.DeleteAccount(99);
        Assert.Equal(0, Flags(99));
    }

    [Fact]
    public void ACreditedHarvestIsCheckedOnTheShooterAndIsNotLateAfterAStaleCloseOfHisHunt()
    {
        const long Host = 30;
        state.CreateAccount(Host, "host");
        state.HostGame(Host, "host-session", "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp&max_players=3"u8.ToArray());
        state.HeartbeatReply(Host, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        var game = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(P, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={game}&loadout_id=0")).Error);
        var kill = AccountIsolationTests.Harvest(36, 90000);
        state.HeartbeatReply(Host, Events(kill[0], kill[1]));  // the host shoots
        using (var con = state.Store.Open(Host))
            con.Exec("UPDATE expeditions SET end_ts = last_seen WHERE account_id = $a AND end_ts IS NULL");  // the host loses the server: the stale close ends his hunt
        now += 300;  // within the credit window
        state.HarvestRules = Rules("""{"range": "flag", "timing": "flag"}""", """{"1": {"weight_kg": [0, 10]}}""");
        state.HeartbeatReply(P, Events(kill[0], kill[2]));  // the guest harvests it: credited to the host
        var line = Assert.Single(state.HarvestFlagList());
        Assert.StartsWith($"{Host} ", line);
        Assert.Contains("range: weight 90 kg outside 0 to 10", line);
        Assert.DoesNotContain("timing", line);
        var totals = JsonNode.Parse(state.HarvestFlagDryRun().ToList()[^2])!["per_check"]!;
        Assert.Equal((1, 0), ((int)totals["range"]!, (int)totals["timing"]!));  // the dry run judges it as live did
    }

    [Fact]
    public void RefuseRefusesOnlyAnImpossibleValueAndFlagKeepsItAsFlagged()
    {
        state.HarvestRules = Rules("""{"range": "refuse", "duplicates": "refuse"}""", """{"1": {"weight_kg": [0, 60]}}""");
        Kill(1, weightGrams: 72270);  // over the operator's bound: flagged, not impossible
        state.HeartbeatReply(P, Events());  // answered: the harvest below is no resend of the heartbeat
        state.HeartbeatReply(P, Events(Harvest(1)));  // the same animal again: impossible
        using var con = state.Store.Open(P);
        string States() => string.Join(",", con.Rows("SELECT state FROM harvest_flags WHERE account_id = $a ORDER BY event_id").Select(r => (string)r[0]));
        Assert.Equal("flagged,refused", States());
        state.HarvestRules = Rules("""{"duplicates": "flag"}""");
        state.HeartbeatReply(P, Events());
        state.HeartbeatReply(P, Events(Harvest(1)));
        Assert.Equal("flagged,refused,flagged", States());
    }

    [Fact]
    public void PickupsFlagsATypeTheConnectDoesNotPlaceAndNoCount()
    {
        static JsonNode Pickup(int id, int type) => O($$"""{"event": 24, "collectable_id": {{id}}, "type": {{type}}, "x": 1, "y": 2, "z": 3, "scale": 1}""");
        state.HeartbeatReply(P, Events(Pickup(1, 3), Pickup(2, 3), Pickup(3, 3)));  // more than its count_per_area: a hunt crosses many areas
        Assert.Empty(state.HarvestFlagList());
        state.HeartbeatReply(P, Events(Pickup(4, 99)));
        Assert.Contains("type 99 is not placed by the connect reply", Assert.Single(state.HarvestFlagList()));
        state.HeartbeatReply(P, Events(Pickup(4, 99)));  // the game repeats one until update 7: judged once
        Assert.Single(state.HarvestFlagList());
    }

    [Fact]
    public void AFlaggedKillIsOutOfTheBoardsAndCompetitionsUntilClearedAndStaysOutWhenVoided()
    {
        state.HarvestRules = Rules("""{"range": "flag"}""", """{"1": {"weight_kg": [0, 60]}}""");
        state.LoadCompetitions(JsonNode.Parse($$"""[{"id": 1000001, "name": "Cup", "from": "2000-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "rule": {"species": 1, "metric": "weight"}, "prizes": []}]"""));
        double Range() => state.Boards.Rows(true, 0, 1, 0, 10).Single().Value;
        double Weight() => state.CompetitionDetails(1000001, P, 1, "")!["rows"]!.AsArray().Single()!["value"]!.GetValue<double>();
        Kill(5, 1000, weightGrams: 50000);  // within the bound: counts
        var near = Range();
        var kill = Kill(1, 9000, weightGrams: 72270);  // over the bound, and a longer shot
        Assert.Contains($"kill {kill}", Assert.Single(state.HarvestFlagList()));
        Assert.Equal((near, 50), (Range(), Weight()));  // the flagged kill is on neither board
        Assert.False(state.HarvestFlagDecide("player", kill + 1, true).Ok);  // no such flagged kill
        Assert.Equal((true, $"account {P} kill {kill}: flagged -> cleared"), state.HarvestFlagDecide("player", kill, true));
        Assert.True(Range() > near);
        Assert.Equal(72.27, Weight(), 2);
        Assert.Contains("cleared", Assert.Single(state.HarvestFlagList()));
        Assert.Equal((true, $"account {P} kill {kill}: cleared -> voided"), state.HarvestFlagDecide("player", kill, false));
        Assert.Equal((near, 50), (Range(), Weight()));
        Kill(2, weightGrams: 50000);  // within the bound: never flagged
        Assert.Single(state.HarvestFlagList());
    }

    [Fact]
    public void TheWatcherReadsTheHarvestSettingsAgainAndAWrongValueKeepsThePreviousOnesAndSaysWhy()
    {
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        void Write(string json)
        {
            File.WriteAllText(file, SettingsJson(json));
            File.SetLastWriteTimeUtc(file, new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file, null) { Log = log.Add };
        Assert.Equal(CheckAction.Flag, state.HarvestRules.Action("range"));
        Write("""{"harvest_checks": {"range": "off", "hits": "refuse", "max_hits": 9}, "harvest_bounds": {"1": {"weight_kg": [1, 2]}}, "write_limits": {"store": {"minute": 5, "day": 7}}}""");
        watch.Check();
        Assert.Equal((CheckAction.Off, CheckAction.Refuse, 9), (state.HarvestRules.Action("range"), state.HarvestRules.Action("hits"), state.HarvestRules.Ceiling("max_hits")));
        Assert.Equal((1d, 2d), state.HarvestRules.Bound(1, 0, "weight_kg"));
        Assert.Equal(5, (int)state.WriteLimits["store"]!["minute"]!);
        Write("""{"harvest_checks": {"range": "sometimes"}}""");
        watch.Check();
        Assert.Equal(CheckAction.Off, state.HarvestRules.Action("range"));  // kept
        Assert.Contains(log, l => l.Contains("harvest_checks.range: off, flag or refuse"));
        Write("""{}""");
        watch.Check();
        Assert.Equal((CheckAction.Flag, CheckAction.Off), (state.HarvestRules.Action("range"), state.HarvestRules.Action("hits")));  // absent: the defaults
        Assert.Equal(300, (int)state.WriteLimits["store"]!["minute"]!);
    }

    async Task<int> Beat(string token) =>
        (await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, [("Authorization", "Bearer " + token), ("Content-Type", "application/json")], "{\"events\": []}"u8.ToArray())).Status;

    [Fact]
    public async Task ARouteAnswers429PastItsMinuteCapAndAlertsAtHalfTheCap()
    {
        state.WriteLimits = State.WriteLimitsOf(JsonNode.Parse("""{"heartbeat": {"minute": 4, "day": 100}}"""));
        var token = state.Store.CreateToken(P);
        Assert.Equal(200, await Beat(token));
        Assert.Empty(alerts);
        Assert.Equal(200, await Beat(token));  // the 2nd of 4: half
        Assert.Equal([(P, "2 heartbeat calls a minute (alert only)")], alerts);
        Assert.Equal(200, await Beat(token));
        Assert.Equal(200, await Beat(token));
        var limited = await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, [("Authorization", "Bearer " + token)], "{\"events\": []}"u8.ToArray());
        Assert.Equal(429, limited.Status);
        Assert.Contains("rate_limited", Encoding.UTF8.GetString(limited.Body));
        Assert.Contains(("Retry-After", "60"), limited.Headers);
        Assert.Single(alerts);  // the refusal within the hour of the alert at half adds none
        for (var i = 0; i < State.ReadAlertPerMinute; i++) state.ReadAllowed(P);
        Assert.Single(alerts);
        Assert.Single(reads);  // the write alert does not silence the read limits' own
        now += 60;
        Assert.Equal(200, await Beat(token));  // the minute is over
    }

    [Fact]
    public async Task ARouteAnswers429PastItsDayCapAndTheNextUtcDayStartsAgain()
    {
        state.WriteLimits = State.WriteLimitsOf(JsonNode.Parse("""{"heartbeat": {"minute": 0, "day": 3}}"""));
        var token = state.Store.CreateToken(P);
        now = Start - Start % 86400 + 80000;
        for (var i = 0; i < 3; i++) Assert.Equal(200, await Beat(token));
        var limited = await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, [("Authorization", "Bearer " + token)], "{\"events\": []}"u8.ToArray());
        Assert.Equal(429, limited.Status);
        Assert.Contains("wait until 00:00 UTC", Encoding.UTF8.GetString(limited.Body));
        Assert.Contains(("Retry-After", $"{86400 - 80000 + 1}"), limited.Headers);
        now += 7000;  // past midnight UTC
        Assert.Equal(200, await Beat(token));
    }

    [Fact]
    public void TheCapsAreOffAtZeroAndTheRoutesOfOneAccountDoNotCountForAnother()
    {
        state.WriteLimits = State.WriteLimitsOf(JsonNode.Parse("""{"store": {"minute": 0, "day": 0}, "mission": {"minute": 1, "day": 0}}"""));
        for (var i = 0; i < 500; i++) Assert.Equal(0, state.WriteRetryAfter(P, State.Write.Store));
        Assert.Equal(0, state.WriteRetryAfter(P, State.Write.Mission));
        Assert.Equal(60, state.WriteRetryAfter(P, State.Write.Mission));
        Assert.Equal(0, state.WriteRetryAfter(P + 1, State.Write.Mission));
        Assert.Throws<InvalidDataException>(() => State.WriteLimitsOf(JsonNode.Parse("""{"nope": {"minute": 1}}""")));
        Assert.Throws<InvalidDataException>(() => State.WriteLimitsOf(JsonNode.Parse("""{"store": {"minute": -1}}""")));
    }
}

/// <summary>A flagged harvest is not counted by the missions (the event's community mission here), and counts once cleared; a mission the player already completed with it stays his.</summary>
public class HarvestCheckMissionTests : StateTestBase
{
    static readonly Facts EventFacts = Facts.Parse("""
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [1], "items": [10], "community": [
           {"id": 1, "title": "Harvest a Test Deer", "target": 41, "gm": 100, "em": 5}]}}}
        """);

    static readonly DateTimeOffset Start = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AFlaggedHarvestAddsNothingToACommunityMissionUntilTheOperatorClearsIt()
    {
        var app = APP;
        app["missions"] = JsonNode.Parse("""[{"id": 1, "title": "Personal", "dependencies": [], "rewards": [{"text": "50 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]""");
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: EventFacts, seasonal: new("season", "SEASON", [], Start, Start.AddDays(10), OptOut: true))
        { Clock = () => Start.ToUnixTimeSeconds() + 3600 };
        state.CreateAccount(8, "second");
        state.NoteLaunch(ME, Encoding.UTF8.GetBytes("start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0"));
        state.ConnectReply(ME, null, "203.0.113.1");
        string Count() => (string)state.EventPanel(ME)!["community"]![0]!["progress"]!.ToString();
        state.HarvestRules = new(HarvestRules.Normalize(JsonNode.Parse("""{"range": "flag"}"""),
            new JsonObject(Enumerable.Range(0, 100).Select(i => KeyValuePair.Create($"{i}", (JsonNode?)JsonNode.Parse("""{"weight_kg": [0, 0]}"""))))));
        state.HeartbeatReply(ME, Events(AccountIsolationTests.Harvest(1, 72270)));
        Assert.Equal("0", Count());
        Assert.Single(state.HarvestFlagList());
        state.HarvestRules = new(HarvestRules.Normalize(null, null));
        state.HeartbeatReply(ME, Events(AccountIsolationTests.Harvest(2, 72270)));
        Assert.Equal("1", Count());
        long kill;
        using (var con = state.Store.Open(ME))
            kill = (long)con.Scalar("SELECT MIN(kill_id) FROM harvest_flags WHERE account_id = $a")!;
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, true).Ok);
        Assert.Equal("2", Count());  // cleared: it counts now
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, true).Ok);
        Assert.Equal("2", Count());  // cleared again: a kill counts once
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, false).Ok);
        Assert.Equal((false, $"account {ME} kill {kill} is voided: a void is final"), state.HarvestFlagDecide(ME.ToString(), kill, true));
        Assert.Contains("\tvoided\t", Assert.Single(state.HarvestFlagList(), l => l.Contains($"kill {kill}\t")));
    }
}

/// <summary>A flagged harvest is no step of an objective that needs several harvests, until the operator clears it.</summary>
public class HarvestCheckSequenceTests : MissionTestBase
{
    [Fact]
    public void AFlaggedHarvestIsNoStepOfATwoHarvestObjectiveUntilCleared()
    {
        var now = 1_800_000_000d;
        state = New("flag.db", Catalogue(["Harvest two Test Foxes with 5 minutes of the first harvest."]));
        state.Clock = () => now;
        state.HarvestRules = new(HarvestRules.Normalize(JsonNode.Parse("""{"range": "flag", "distance": "off", "timing": "off", "duplicates": "off", "pickups": "off"}"""),
            JsonNode.Parse("""{"5": {"weight_kg": [0, 10]}}""")));
        ActivateAll();
        Hb(Shot(1, species: 5, grams: 90000));  // over the bound: flagged
        now += 60;
        Hb(Shot(2, species: 5, grams: 5000));
        Assert.Equal("", Completed());
        long kill;
        using (var con = state.Store.Open(ME))
            kill = (long)con.Scalar("SELECT kill_id FROM harvest_flags WHERE account_id = $a")!;
        Assert.True(state.HarvestFlagDecide(ME.ToString(), kill, true).Ok);
        Assert.Equal("1", Completed());
    }
}

