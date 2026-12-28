using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A picked-up wolf-kill carcass (#2175): the game sends whatever its memory held as its species.</summary>
public class CarcassTests : MissionTestBase
{
    const string Skin = "rocky_mountains_elk_tset6_dif.dds";

    static readonly Facts Ranks = Fixtures.FactsNotJudgingAmmo("""
        {"format": 1, "ranks": {"cap": 1000, "rows": [
          {"id": 1, "title": "Whitetail", "category": "animal", "species": 0},
          {"id": 2, "title": "Elk", "category": "animal", "species": 38}]}}
        """);

    static JsonNode[] Animal(int individual, int species, int texture, int grams, int population, string skin) =>
    [
        O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": 1, "weight_grams": {{grams}}, "texture": {{texture}}, "population": {{population}}}"""),
        O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{species}}, "gender": 1, "texture_id": {{texture}}, "base_texture": "{{skin}}"}"""),
    ];

    static JsonNode[] Carcass(int species, string skin = Skin, int population = 0) => Animal(0, species, 6, 250_000, population, skin);

    static JsonNode[] Doe(int individual) => Animal(individual, 0, 0, 60_000, 1, "white_tailed_deer_dif.dds");

    const long ACC = 7, B = 8;  // not the recorded player, who gets no hunterscore

    void Play(params JsonNode[] events) => state.HeartbeatReply(B, Events(events));

    void Join()
    {
        state.CreateAccount(B, "second");
        state.ConnectReply(B);
    }

    long Count(string sql) { using var con = state.Store.Open(B); return Convert.ToInt64(con.Scalar(sql)); }

    long Kills(int species) => Stat(species, "kills");

    long Hunterscore() => state.Store.AccountJson(B)["hunterscore"] is { } h ? Py.L(h) : 0;

    void End() => state.Disconnect(B, "{}"u8.ToArray());

    long Stat(int species, string counter) => Count($"SELECT COALESCE(SUM(json_extract(stats, '$.data.animal.\"{species}\".{counter}')), 0) FROM expeditions WHERE account_id = $a");

    static bool Is(JsonNode e, int kind) => (int)e["event"]! == kind;

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(1852142194)]
    public void APickedUpCarcassIsAnElkThatCountsForNothing(int sent)
    {
        state = New("carcass.db", Catalogue(["Harvest an animal"]), rules: Rules(("1/0", "harvest")), facts: Ranks);
        Join();
        state.MissionCall(B, "activate_all_available", []);
        var gm = Gm(account: B);
        Play(Carcass(sent));
        Assert.Equal("", Completed(B));
        Assert.Equal(gm, Gm(account: B));
        Assert.Equal(38, Count("SELECT species FROM kills WHERE account_id = $a"));
        Assert.Equal(38, Count("SELECT json_extract(body, '$.species') FROM harvests WHERE account_id = $a"));
        Assert.Equal(38, Count("SELECT json_extract(body, '$.species') FROM events WHERE account_id = $a AND event = 7"));
        Assert.Equal(0, Count("SELECT json_extract(body, '$.score') FROM harvests WHERE account_id = $a"));

        // real animals go on counting, the elk cow too
        Play([.. Doe(1), .. Animal(2, 38, 6, 250_000, 1, "rocky_mountains_elk_tset5_dif.dds"), .. Animal(3, 1, 6, 60_000, 1, "mule_deer_dif.dds")]);
        Assert.Equal("1", Completed(B));
        End();
        Assert.Equal((1L, 1L, 1L, 2L), (Kills(0), Kills(1), Kills(38), Hunterscore()));
        // the hunt page says which kill is the carcass, and names no coat for its skin
        var page = state.PublicHunt(B, null)!["kills"]!.AsArray();
        var first = Count("SELECT MIN(kill_id) FROM kills WHERE account_id = $a");
        Assert.Equal([first], page.Where(k => k!["carcass"] is not null).Select(k => Py.L(k!["id"])));
        // the carcass has no coat, the real cow of the same coat number keeps its own; the carcass is drawn and its sheet says what it is
        var shown = page.Single(k => Py.L(k!["id"]) == first)!;
        Assert.Equal(("common", "rocky_mountain_elk", "female"), ((string)shown["texture"]!, (string)shown["define"]!, (string)shown["gender"]!));
        Assert.Contains(page, k => (string)k!["texture"]! == "tset6_blonde");
        Assert.True((bool)state.PublicSheet(B, first)!["carcass"]!);
        Assert.Contains("Found carcass", Encoding.UTF8.GetString(state.ScorePageReply(B, first)!));
        // no mount for the carcass; one bought before the server knew it stays
        Assert.DoesNotContain(first, state.TaxidermyOffers(B).Keys);
        Assert.Equal((403, "disqualified"), state.Taxidermize(B, first, State.TAXIDERMY, "em"));
        using (var mounted = state.Store.Open(B))
            mounted.Exec("UPDATE harvests SET body = json_set(body, '$.taxidermized', json('true')) WHERE account_id = $a AND kill_id = ?", first);
        Assert.Equal(State.TAXIDERMY, (string)state.TaxidermyOffers(B)[first]["done"]!);
        using var con = state.Store.Open(B);
        Assert.Equal("38,0,38,1", con.Scalar("SELECT group_concat(json_extract(body, '$.species') ORDER BY id) FROM events WHERE account_id = $a AND event = 7"));
    }

    const string DoeSkin = "deer_female_carcass_dif.dds";

    /// <summary>The doe carcass as the game sends it (#2224), its pick-up with junk for a species.</summary>
    static JsonNode[] DoeCarcass(int sent) =>
    [
        O($$"""{"event": 7, "species": {{sent}}, "texture": 112, "gender": 1, "individual": 0, "population": 0, "special": 0, "weight_grams": 53581}"""),
        O($$"""{"event": 11, "individual": 0, "location": 0}"""),
        O($$"""{"event": 12, "individual": 0, "track_type": 2}"""),
        O($$"""{"event": 3, "base_texture": "{{DoeSkin}}", "extended_species": {{sent}}, "individual": 0, "harvest_value": 0, "trophy_integrity": 0, "scale": 0.8, "antlers_score_percentage": 0.509, "fur_texture": "", "wound_time": 6743}"""),
    ];

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void APickedUpDoeCarcassCountsForNothingAndRealDoesStillCount(int sent)
    {
        state = New("doecarcass.db", Catalogue(["Harvest an animal"]), rules: Rules(("1/0", "harvest")), facts: Ranks);
        Join();
        state.MissionCall(B, "activate_all_available", []);
        using (var skills = state.Store.Open(B))
            skills.Exec("INSERT OR IGNORE INTO skills (account_id, kind, key, xp) VALUES ($a, 'spotting', 0, 0), ($a, 'tracking', 0, 0)");
        var gm = Gm(account: B);
        Play(DoeCarcass(sent));
        Assert.Equal("", Completed(B));
        Assert.Equal(gm, Gm(account: B));
        Assert.Equal(0, Count("SELECT species FROM kills WHERE account_id = $a"));
        Assert.Equal(0, Count("SELECT json_extract(body, '$.score') FROM harvests WHERE account_id = $a"));
        Assert.Equal(0, Count("SELECT (SELECT COUNT(*) FROM bests WHERE account_id = $a) + (SELECT COUNT(*) FROM competition_entries WHERE account_id = $a)"));
        Assert.Equal(0, Count("SELECT SUM(xp) FROM skills WHERE account_id = $a AND kind IN ('spotting', 'tracking')"));
        Assert.Equal(3, Count("SELECT COUNT(*) FROM harvest_flags WHERE account_id = $a AND state = 'carcass'"));
        var first = Count("SELECT MIN(kill_id) FROM kills WHERE account_id = $a");
        Assert.DoesNotContain(first, state.TaxidermyOffers(B).Keys);
        Assert.Equal((403, "disqualified"), state.Taxidermize(B, first, State.TAXIDERMY, "em"));
        Assert.True((bool)state.PublicSheet(B, first)!["carcass"]!);
        Assert.Equal([first], state.PublicHunt(B, null)!["kills"]!.AsArray().Where(k => k!["carcass"] is not null).Select(k => Py.L(k!["id"])));

        // the same species counts in every coat, the carcass's too, when the skin is not the carcass's
        Play([.. Doe(1), .. Animal(2, 0, 112, 53_581, 1, "white_tailed_deer_dif.dds")]);
        var real = Reply(state.HarvestReply(B, Count("SELECT MAX(kill_id) FROM kills WHERE account_id = $a"))!);
        Assert.Equal((53_581L, 1L, 112L), (Py.L(real["weight"]), Py.L(real["gender"]), Py.L(real["texture_id"])));
        Assert.Equal("1", Completed(B));
        End();
        Assert.Equal((2L, 0L), (Kills(0), Stat(0, "spots") + Stat(0, "tracks")));
        Assert.Empty(state.CorrectCarcasses(apply: false));
    }

    [Fact]
    public void ADoeCarcassWithJunkNumbersIsACarcass()
    {
        state = New("doejunk.db", Catalogue(["Harvest an animal"]), rules: Rules(("1/0", "harvest")), facts: Ranks);
        Join();
        state.MissionCall(B, "activate_all_available", []);
        var gm = Gm(account: B);
        Play(O("""{"event": 7, "species": 237, "individual": 239, "population": 238, "gender": 1, "texture": 112, "weight_grams": 43725}"""),
             O($$"""{"event": 3, "base_texture": "{{DoeSkin}}", "extended_species": 237, "individual": 239, "harvest_value": 0, "trophy_integrity": 0, "scale": 0.8, "wound_time": 0}"""));
        Play(O("""{"event": 7, "species": 0, "individual": 0, "population": 0, "gender": 1, "texture": 112, "weight_grams": 46425}"""),
             O("""{"event": 11, "individual": 0, "location": 0}"""));
        Assert.Equal("", Completed(B));
        Assert.Equal(gm, Gm(account: B));
        Assert.Equal(0, Count("SELECT species FROM kills WHERE account_id = $a"));
        Assert.Equal(0, Count("SELECT json_extract(body, '$.species') FROM harvests WHERE account_id = $a"));
        using (var con = state.Store.Open(B))
            Assert.Equal("0,0", con.Scalar("SELECT group_concat(json_extract(body, '$.species') ORDER BY id) FROM events WHERE account_id = $a AND event = 7"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM harvest_flags WHERE account_id = $a AND state = 'carcass'"));  // the pick-up and the second carcass's spot
        End();
        Assert.Equal((0L, 0L, 0L), (Kills(0), Stat(0, "spots"), Hunterscore()));
    }

    static JsonNode Seen(int carcass, bool elk, int individual) => O(elk
        ? $$"""{"event": 7, "individual": {{individual}}, "species": {{carcass}}, "gender": 1, "weight_grams": 250000, "texture": 6, "population": 0}"""
        : $$"""{"event": 7, "individual": {{individual}}, "species": {{carcass}}, "gender": 1, "weight_grams": 43725, "texture": 112, "population": {{carcass}}}""");

    /// <summary>A buck (species 1) sighted, spotted, tracked, measured, shot and harvested; `carcass` is sighted with its number before the buck or after it (null: none).</summary>
    (double Gm, string Page, string Completed, string Stats, long Xp, long Toasts, long Flags, int Entries) Buck(string file, int individual, JsonNode? carcass, bool first)
    {
        state = New(file, Catalogue(["Harvest an animal"]), rules: Rules(("1/0", "harvest")), facts: Ranks);
        Join();
        state.MissionCall(B, "activate_all_available", []);
        using (var skills = state.Store.Open(B))
            skills.Exec("INSERT OR IGNORE INTO skills (account_id, kind, key, xp) VALUES ($a, 'spotting', 1, 0), ($a, 'tracking', 1, 0)");
        var gm = Gm(account: B);
        var buck = Shot(individual);
        JsonNode[] sighted = first ? [carcass?.DeepClone()!, buck[0]] : [buck[0], carcass?.DeepClone()!];
        Play([.. sighted.Where(e => e is not null),
              O($$"""{"event": 11, "individual": {{individual}}, "location": 0}"""), O($$"""{"event": 12, "individual": {{individual}}, "track_type": 2}"""),
              O($$"""{"event": 22, "individual": {{individual}}, "typical": 1}"""), .. buck[1..]]);
        var page = Reply(state.HarvestReply(B, 1)!);
        var shown = string.Join(" ", new[] { "species", "gender", "weight", "texture_id", "score", "score_type" }.Select(k => $"{k}={page[k]?.ToJsonString()}"));
        long entries;
        using (var con = state.Store.Open(B))
            entries = State.KillEvents(con, individual, (string)con.Scalar("SELECT harvest FROM kills WHERE account_id = $a")!).E22.Count;
        End();
        return (Gm(account: B) - gm, shown, Completed(B), $"{Stat(1, "kills")} {Stat(1, "spots")} {Stat(1, "tracks")} {Stat(1, "ethical_kills")} {Hunterscore()}",
                Count("SELECT CAST(SUM(xp) * 10 AS INTEGER) FROM skills WHERE account_id = $a AND key = 1"), Count("SELECT COUNT(*) FROM messages WHERE account_id = $a"),
                Count("SELECT COUNT(*) FROM harvest_flags WHERE account_id = $a"), (int)entries);
    }

    [Theory]
    [InlineData(false, 0, 0, false)]
    [InlineData(false, 0, 0, true)]
    [InlineData(false, 239, 237, false)]
    [InlineData(false, 239, 237, true)]
    [InlineData(true, 0, 0, false)]
    [InlineData(true, 0, 0, true)]
    public void ALivingAnimalWinsOverACarcassWithItsNumber(bool elk, int individual, int sent, bool first)
    {
        var alone = Buck("alone.db", individual, null, first);
        Assert.NotEqual(0, alone.Entries);
        Assert.Equal(alone, Buck("carcass.db", individual, Seen(sent, elk, individual), first));
    }

    [Fact]
    public void ADoeCarcassSightedByAnotherPlayerDoesNotTakeTheShootersAnimal()
    {
        state = New("together.db", Catalogue([]), facts: Ranks);
        state.ConnectReply(ACC);
        state.HostGame(ACC, "host-session", Encoding.UTF8.GetBytes("start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp&max_players=3"));
        state.HeartbeatReply(ACC, Events(O("""{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}""")));
        Join();
        var network = (long)Reply(state.NetworkListReply())[0]!["id"]!;
        Assert.Null(state.JoinGame(B, Encoding.UTF8.GetBytes($"start=101&loctype=LODGE&network_id={network}&loadout_id=0")).Error);
        var buck = Shot(0);
        Play(buck[0].DeepClone(), buck[1], Seen(237, elk: false, 0));  // the guest shoots it
        state.HeartbeatReply(ACC, Events(buck[0].DeepClone(), Seen(237, elk: false, 0),
                                         O($$"""{"event": 3, "base_texture": "{{DoeSkin}}", "extended_species": 237, "individual": 0}"""), buck[^1].DeepClone()));
        using var con = state.Store.Open(ACC);
        Assert.Equal(1, Convert.ToInt64(con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a")));  // the carcass alone: the buck is the shooter's
        Assert.Equal(1, Count("SELECT COUNT(*) FROM harvests WHERE account_id = $a"));
        Assert.Equal(1, Count("SELECT json_extract(body, '$.species') FROM harvests WHERE account_id = $a"));
    }

    [Fact]
    public void NoContentCoatUsesTheDoeCarcasssCoat()
    {
        var facts = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!;
        var coats = facts["content_coats"]!.AsObject().SelectMany(s => s.Value!["coats"]!.AsArray().Select(c => (long)c!))
            .Concat(facts["coat_mounts"]!.AsObject().SelectMany(s => s.Value!.AsObject().Select(c => long.Parse(c.Key)))).ToList();
        Assert.NotEmpty(coats);
        Assert.DoesNotContain(112, coats);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APickedUpCarcassHasNoHitsOfAnAnimalShotBeforeWithItsNumber(bool elk)
    {
        state = New("nohits.db", Catalogue([]), facts: Ranks);
        Join();
        var buck = Shot(0);
        Play(buck);
        End();
        state.ConnectReply(B);
        Play(Seen(0, elk, 0), O($$"""{"event": 3, "base_texture": "{{(elk ? Skin : DoeSkin)}}", "extended_species": 0, "individual": 0}"""));
        using var con = state.Store.Open(B);
        List<int> Hits() => [.. con.Rows("SELECT individual, harvest FROM kills WHERE account_id = $a ORDER BY kill_id").ToList()
            .Select(k => State.KillHits(con, Py.FromSql(k[0]), (string)k[1]).Count)];
        Assert.Equal([1, 0], Hits());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ACarcassSpottedDoesNotUseUpTheNumberOfALivingAnimal(bool elk, bool carcassFirst)
    {
        state = New("spotted.db", Catalogue([]), facts: Ranks);
        Join();
        JsonNode[] Watched(JsonNode sighting) => [sighting, O("""{"event": 11, "individual": 0, "location": 0}"""), O("""{"event": 12, "individual": 0, "track_type": 2}""")];
        var carcass = Watched(Seen(0, elk, 0));
        var buck = Watched(Shot(0)[0]);
        Play(carcassFirst ? [.. carcass, .. buck] : [.. buck, .. carcass]);
        End();
        Assert.Equal((1L, 1L), (Stat(1, "spots"), Stat(1, "tracks")));
        Assert.Equal(0, Stat(elk ? 38 : 0, "spots") + Stat(elk ? 38 : 0, "tracks"));
    }

    [Fact]
    public void ARealCowThatMatchesTheElkCarcasssRuleKeepsItsSightingAndMissions()
    {
        state = New("match.db", Catalogue(["Harvest a female Test Rocky Elk"]), facts: ElkDaily);
        Join();
        state.MissionCall(B, "activate_all_available", []);
        Play(Animal(1, 38, 6, 60_000, 1, "mule_deer_dif.dds"));  // an earlier hunt had the number
        End();
        state.ConnectReply(B);
        Play(Animal(1, 38, 6, 250_000, 0, "rocky_mountains_elk_tset5_dif.dds"));
        var page = Reply(state.HarvestReply(B, Count("SELECT MAX(kill_id) FROM kills WHERE account_id = $a"))!);
        Assert.Equal((250_000L, 1L, 6L), (Py.L(page["weight"]), Py.L(page["gender"]), Py.L(page["texture_id"])));
        Assert.True(DailyDone());
    }

    [Fact]
    public void ACarcassPickUpHasNoTrophyOfALivingAnimalWithItsNumber()
    {
        state = New("trophy.db", Catalogue([]), facts: Ranks);
        Join();
        Play(Seen(0, elk: false, 0), Shot(0)[0], O("""{"event": 22, "individual": 0, "typical": 1}"""),
             O($$"""{"event": 3, "base_texture": "{{DoeSkin}}", "extended_species": 0, "individual": 0}"""));
        using var con = state.Store.Open(B);
        var (e7, e22) = State.KillEvents(con, 0, (string)con.Scalar("SELECT harvest FROM kills WHERE account_id = $a")!);
        Assert.Equal((112L, 0), (Py.L(e7["texture"]), e22.Count));
    }

    [Fact]
    public void ACarcasssSkinInsideANestedObjectMakesNoCarcass()
    {
        state = New("nested.db", Catalogue([]), facts: Ranks);
        Join();
        var buck = Shot(0);
        buck[^1]["more"] = new JsonObject { ["base_texture"] = DoeSkin };
        Play(buck);
        using var con = state.Store.Open(B);
        Assert.Single(State.KillHits(con, 0, (string)con.Scalar("SELECT harvest FROM kills WHERE account_id = $a")!));
    }

    [Fact]
    public void TheCommandTakesBackTheWeaponsKillTheOldServerCounted()
    {
        state = New("weapon.db", Catalogue([]), facts: Ranks);
        Join();
        // as a server from before stored it: shot under the carcass's number and picked up; the skin is renamed afterwards
        var shot = Shot(0);
        Play(O("""{"event": 7, "individual": 0, "species": 0, "gender": 1, "weight_grams": 250000, "texture": 6, "population": 1}"""), shot[1],
             O("""{"event": 3, "individual": 0, "extended_species": 0, "texture_id": 6, "base_texture": "before.dds"}"""));
        End();
        using (var con = state.Store.Open(B))
        {
            foreach (var (table, column) in new[] { ("kills", "harvest"), ("harvests", "body"), ("events", "body") })
                con.Exec($"UPDATE {table} SET {column} = replace({column}, 'before.dds', '{Skin}') WHERE account_id = $a");
            con.Exec("UPDATE events SET body = json_set(body, '$.population', 0) WHERE account_id = $a AND event = 7");
            con.Exec("UPDATE expeditions SET stats = json_remove(stats, '$.noCarcasses') WHERE account_id = $a");
        }
        var statistics = state.CorrectCarcasses(apply: false).Single(l => (string)l["change"]! == "huntStatistics");
        Assert.Equal(1, (long)statistics["from"]!["weapon.50.52.kills"]!);
        Assert.Equal(0, (long)statistics["to"]!["weapon.50.52.kills"]!);
    }

    static readonly Facts ElkDaily = Fixtures.FactsNotJudgingAmmo("""
        {"format": 1,
         "reserves": [{"id": 2, "name": "Test Reserve", "species": [38]}],
         "daily_missions": {
          "cycle": [2],
          "difficulties": [{"id": 2, "title": "Medium", "alias": "MEDIUM", "cooldown": 20, "color": "blue", "reward_id": 131, "reward": 500}],
          "templates": [{"id": 13, "difficulty": 2, "title": "Harvest a female Test Rocky Elk", "giver": {"id": 16, "alias": "GIVER"}, "objectives": ["Harvest a female Test Rocky Elk"]}]}}
        """);

    /// <summary>An elk cow that is no carcass.</summary>
    static JsonNode[] Cow(int individual) => Animal(individual, 38, 6, 250_000, 1, "rocky_mountains_elk_tset5_dif.dds");

    static JsonNode[] SpottedAndTracked(JsonNode[] animal) =>
        [animal[0], O($$"""{"event": 11, "individual": {{animal[0]["individual"]}}, "location": 0}"""), O($$"""{"event": 12, "individual": {{animal[0]["individual"]}}, "track_type": 2}"""), animal[1]];

    bool DailyDone() => Reply(state.DailyCalendarReply(B)!)["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!["objectives"] is { } o
                        && JsonNode.Parse((string)o!)!.AsArray().All(x => x!["objective_data"]!["completed"] is not null);

    [Fact]
    public void ACarcassSpottedTrackedOrPickedUpMeetsNoMissionNowOrWhenReadAgain()
    {
        state = New("elk.db", Catalogue(["Harvest a female Test Rocky Elk", "Spot a female Test Rocky Elk"]), facts: ElkDaily);
        Join();
        state.MissionCall(B, "activate_all_available", []);
        Assert.False(DailyDone());
        using (var skills = state.Store.Open(B))
            skills.Exec("INSERT OR IGNORE INTO skills (account_id, kind, key, xp) VALUES ($a, 'spotting', 38, 0), ($a, 'tracking', 38, 0)");
        const string Xp = "SELECT SUM(xp) FROM skills WHERE account_id = $a AND key = 38 AND kind IN ('spotting', 'tracking')";
        Play(SpottedAndTracked(Carcass(101)));
        Assert.Equal("", Completed(B));
        Assert.False(DailyDone());
        Assert.Equal(0, Count(Xp));
        // the three events carry a flag a server from before #2175 obeys, which is no finding of the harvest checks
        Assert.Equal(3, Count("SELECT COUNT(*) FROM harvest_flags WHERE account_id = $a AND state = 'carcass'"));
        Assert.Empty(state.HarvestFlagList());
        Assert.Equal(0, state.ConfirmMissions());
        using (var con = state.Store.Open(B))
            con.Exec("DELETE FROM harvest_flags");
        Assert.Equal(0, state.ConfirmMissions());  // the stored harvest is told by its skin too
        Assert.Equal("", Completed(B));

        Play(SpottedAndTracked(Cow(2)));
        Assert.NotEqual(0, Count(Xp));
        Assert.Equal("1,2", Completed(B));
        Assert.True(DailyDone());
    }

    [Fact]
    public void AnAnimalOfALaterHuntWithACarcasssNumberIsARealOne()
    {
        state = New("hunts.db", Catalogue([]), facts: Ranks);
        Join();
        Play(Carcass(0));
        End();
        state.ConnectReply(B);
        using (var skills = state.Store.Open(B))
            skills.Exec("INSERT OR IGNORE INTO skills (account_id, kind, key, xp) VALUES ($a, 'tracking', 38, 0)");
        Play(O("""{"event": 12, "individual": 0, "track_type": 2}"""));  // no sighting of this hunt says what it is: not the carcass, and no elk either
        End();
        Assert.Equal(0, Stat(38, "tracks"));
        Assert.Equal(0, Count("SELECT SUM(xp) FROM skills WHERE account_id = $a AND kind = 'tracking' AND key = 38"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM harvest_flags WHERE account_id = $a"));  // the pick-up's alone
        Assert.Empty(state.CorrectCarcasses(apply: false));
    }

    [Fact]
    public void AChallengeCountsNoCarcass()
    {
        var challenge = new JsonObject
        {
            ["id"] = 950, ["update_message"] = "done", ["objectives_hash"] = "h",
            ["objectives"] = new JsonArray(new JsonObject { ["event_type"] = "CONFIRMKILL", ["objective_data"] = new JsonObject { ["id"] = 1, ["conditions"] = "e.animalCount(300) >= 2" } }).ToJsonString(),
        };
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, challenges: new JsonArray(challenge));
        Join();
        Play([.. Carcass(0), .. Cow(2)]);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM challenges WHERE account_id = $a"));
        Play(Cow(3));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM challenges WHERE account_id = $a"));
    }

    [Fact]
    public void ACarcassEntersNoCompetitionBoardOrTrophyFeed()
    {
        state = New("boards.db", Catalogue([]), facts: Ranks);
        Join();
        static string Iso(double ts) => DateTimeOffset.FromUnixTimeSeconds((long)ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        state.LoadCompetitions(JsonNode.Parse($$"""
            [{"id": 1000001, "name": "Elk Cup", "from": "{{Iso(state.Clock() - 3600)}}", "until": "{{Iso(state.Clock() + 3600)}}", "rule": {"species": 38, "metric": "weight"}, "prizes": []}]
            """));
        long Rows() => Count("SELECT (SELECT COUNT(*) FROM bests WHERE account_id = $a) + (SELECT COUNT(*) FROM competition_entries WHERE account_id = $a)");
        string? TrophySkip(int photo)  // a trophy shot of the latest kill
        {
            using (var con = state.Store.Open(B))
                con.Exec("INSERT INTO photos (id, account_id, hash, photo_type, kill_id, file, ts) VALUES (?1, $a, 'h', 2, (SELECT MAX(kill_id) FROM kills WHERE account_id = $a), 'x.jpg', 0)", photo);
            return state.JudgeTrophy(B, photo, new TrophyFeedConfig("https://hooks.test/x", 0, 10)).Skip;
        }
        void Scored()  // as if every harvest had a score, and no flag: the skin alone keeps a carcass out
        {
            using var con = state.Store.Open(B);
            con.Exec("DELETE FROM harvest_flags WHERE account_id = $a");
            con.Exec("UPDATE harvests SET body = json_set(body, '$.score', 100) WHERE account_id = $a");
            con.Begin();
            Aggregates.Rebuild(con, B);
            con.Commit();
        }
        Play(Carcass(0));
        Scored();
        Assert.Equal((0L, "disqualified"), (Rows(), TrophySkip(1)));
        Play(Shot(2, species: 38, gender: 1, grams: 250_000));
        Scored();
        Assert.NotEqual(0, Rows());
        Assert.Null(TrophySkip(2));
    }

    [Fact]
    public void ADoeOfTheCarcasssCoatAndNoPopulationIsNoCarcass()
    {
        state = New("doe.db", Catalogue([]), facts: Ranks);
        Join();
        Play(Animal(1, 0, 6, 60_000, 0, "white_tailed_deer_dif.dds"));
        End();
        Assert.Equal((1L, 0L), (Kills(0), Count("SELECT COUNT(*) FROM harvest_flags WHERE account_id = $a")));
        Assert.Empty(state.CorrectCarcasses(apply: false));
    }

    [Fact]
    public void TheCommandTakesStoredCarcassesOutOnce()
    {
        var (connect, app) = (CONNECT, APP);
        connect["achievements"] = JsonNode.Parse("""[{"id": 25, "category": 1, "group": 0, "title": "Deer", "description": "%d", "value": "animal.0.kills", "triggers": [1, 5]}]""");
        state = new(Db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: Ranks);
        Join();
        var carcass = Carcass(0, "before.dds", population: 1);
        // picked up twice, so two kills with one harvest text; spotted and tracked, as the doe was spotted
        Play([.. SpottedAndTracked(carcass), carcass[1].DeepClone(), .. SpottedAndTracked(Doe(1)).Where(e => !Is(e, 12))]);
        End();
        using (var con = state.Store.Open(B))  // as a server from before #2175 stored it
        {
            foreach (var (table, column) in new[] { ("kills", "harvest"), ("events", "body"), ("harvests", "body") })
                con.Exec($"UPDATE {table} SET {column} = replace({column}, 'before.dds', '{Skin}') WHERE account_id = $a");
            con.Exec("UPDATE events SET body = json_set(body, '$.population', 0) WHERE account_id = $a AND event = 7 AND json_extract(body, '$.texture') = 6");
            con.Exec("UPDATE expeditions SET stats = json_remove(stats, '$.noCarcasses') WHERE account_id = $a");
            // a counter today's rules would not count from the hunt's events: the command recounts nothing
            con.Exec("UPDATE expeditions SET stats = json_set(stats, '$.data.animal.\"1\"', json('{\"kills\": 5}')) WHERE account_id = $a");
        }
        const string Achievement = "SELECT value FROM achievements WHERE account_id = $a AND id = 25";
        // a harvest check had flagged one of the stored pick-ups: nothing to decide, and the command makes the row a carcass's
        using (var con = state.Store.Open(B))
            con.Exec("INSERT INTO harvest_flags (account_id, event_id, kill_id, checks, state, ts) SELECT $a, MIN(id), (SELECT MIN(kill_id) FROM kills WHERE account_id = $a), '[]', 'flagged', 0"
                     + " FROM events WHERE account_id = $a AND event = 3");
        Assert.False(state.HarvestFlagDecide($"{B}", Count("SELECT MIN(kill_id) FROM kills WHERE account_id = $a"), clear: true).Ok);
        Assert.Single(state.HarvestFlagList());

        // the next hunts reuse the number 0: one stores no sighting of it, one sees a real animal. Neither is the carcass
        state.ConnectReply(B);
        Play(O("""{"event": 12, "individual": 0, "track_type": 2}"""));
        End();
        state.ConnectReply(B);
        Play([.. SpottedAndTracked(Animal(0, 0, 0, 60_000, 1, "white_tailed_deer_dif.dds"))]);
        End();

        (long, long, long, long, long) Stored() => (Kills(0), Stat(0, "spots"), Stat(0, "tracks"), Hunterscore(), Count(Achievement));
        var before = Stored();
        Assert.Equal((4L, 3L, 2L, 4L), (before.Item1, before.Item2, before.Item3, before.Item5));

        static string Text(IEnumerable<JsonObject> lines) => string.Join("\n", lines.Select(l => l.ToJsonString()));
        var dry = state.CorrectCarcasses(apply: false).ToList();
        Assert.Equal(before, Stored());
        Assert.Equal("achievement:1 flag:4 harvestEvent:2 harvestPage:2 huntStatistics:1 hunterscore:1 kill:2 sighting:1",
                     string.Join(" ", dry.GroupBy(l => (string)l["change"]!).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}:{g.Count()}")));
        // something of his is left out for others, so the score they see is stored beside his own
        using (var con = state.Store.Open(B))
            con.Exec("INSERT INTO expeditions (account_id, id, start_ts, end_ts, first_event, shadowed) VALUES ($a, 999999, 0, 0, 999999999, 1)");
        state.Store.Filter(true);
        long Shown() => Count("SELECT shown_hunterscore FROM accounts WHERE id = $a");
        var (shown, real) = (Shown(), Hunterscore());
        Assert.Equal(Text(dry), Text(state.CorrectCarcasses(apply: true)));
        Assert.Equal(real - Hunterscore(), shown - Shown());
        Assert.True(shown > Shown());
        Assert.Equal((2L, 2L, 1L, before.Item4 - 2, 2L), Stored());  // the later hunts' spot and kill stay, and no clue of an unknown animal is an elk's
        Assert.Equal(5, Kills(1));
        Assert.Empty(state.HarvestFlagList());
        Assert.Equal(2, Count("SELECT COUNT(DISTINCT kill_id) FROM harvest_flags WHERE account_id = $a AND state = 'carcass' AND kill_id IS NOT NULL"));
        Assert.Empty(state.CorrectCarcasses(apply: true));

        // this server's statistics left the carcasses out: an elk they hold above today's rules is a real one and stays
        const string First = " WHERE account_id = $a AND id = (SELECT MIN(id) FROM expeditions WHERE account_id = $a AND stats IS NOT NULL)";
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE expeditions SET stats = json_set(stats, '$.data.animal.\"38\"', json('{\"kills\": 1}'))" + First);
        Assert.Empty(state.CorrectCarcasses(apply: true));
        Assert.Equal(1, Kills(38));

        // a rolled-back server counted the first hunt again, carcasses and all, and left no mark; after rolling forward the command takes them out again
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE expeditions SET stats = json_remove(json_set(stats, '$.data.animal.\"38\"', json('{\"kills\": 2, \"ethical_kills\": 2, \"spots\": 1, \"tracks\": 1}')), '$.noCarcasses')" + First);
        Assert.Equal(2, Kills(38));
        Assert.NotEmpty(state.CorrectCarcasses(apply: true).ToList());
        Assert.Equal((0L, 0L, 0L), (Kills(38), Stat(38, "spots"), Stat(38, "tracks")));
        Assert.Empty(state.CorrectCarcasses(apply: true));
    }
}
