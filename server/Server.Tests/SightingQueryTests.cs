using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The lookup of a kill's sighting, hits and measurements (#2386): the same rows as before it was made cheap, and no lookup that reads all of an account's hunts.</summary>
public class SightingQueryTests : MissionTestBase
{
    const string Carcass = "deer_female_carcass_dif.dds";
    const int CarcassCoat = 112;

    [Fact]
    public void TheSameRowsAsBeforeOnMixedHunts()
    {
        state = New("sighting.db", Catalogue(["Harvest an animal"]));
        using var con = state.Store.Open(ME);
        var harvests = Generate(con, new Random(2386));

        var now = harvests.Select(h => Read(con, h, State.KillEventRows(con, h.Individual, h.Body))).ToList();
        con.Script("DROP INDEX expeditions_account_id");
        var before = harvests.Select(h => Read(con, h, Before(con, h.Individual, h.Body))).ToList();

        Assert.Equal(before, now);
        // the generated data reaches every branch
        Assert.Contains(before, r => r.PickUp && r.E7 != 0);
        Assert.Contains(before, r => !r.PickUp && r.E7 != 0 && r.E22 != 0 && r.Hits != "");
        Assert.Contains(before, r => !r.PickUp && r.E7 == 0);
        Assert.Contains(before, r => !r.PickUp && r.E7 != 0 && r.E22 == 0);
    }

    [Fact]
    public void AHuntsStartIsFoundInTheIndexAlone()
    {
        state = New("sighting.db", Catalogue(["Harvest an animal"]));
        using var con = state.Store.Open(ME);

        var plan = con.Rows($"EXPLAIN QUERY PLAN SELECT {State.SightingId("?1", "?2")}", 1, 2).Select(r => (string)r[3]).ToList();

        var hunts = plan.Where(line => line.Contains("expeditions")).ToList();
        Assert.NotEmpty(hunts);
        Assert.All(hunts, line => Assert.Contains("USING COVERING INDEX expeditions_account_id", line));
        Assert.DoesNotContain(plan, line => line.Contains("TEMP B-TREE"));
        // the index takes nothing from the one of the shadowed hunts (State.Withholds, asked at every harvest and rebuild)
        var shadowed = con.Rows("EXPLAIN QUERY PLAN SELECT 1 FROM expeditions WHERE account_id = $a AND shadowed = 1").Select(r => (string)r[3]);
        Assert.Contains(shadowed, line => line.Contains("expeditions_shadowed_account"));
    }

    sealed record Harvest(JsonNode Individual, string Body);

    sealed record Found(bool PickUp, long? Sighting, long E7, long E22, string Hits);

    static Found Read(Db con, Harvest h, ((long Id, JsonObject Body) E7, (long Id, JsonObject Body) E22) rows) =>
        new(h.Body.Contains(Carcass), con.Scalar($"SELECT {State.SightingId("?1", "?2")}", h.Individual, long.MaxValue) as long?, rows.E7.Id, rows.E22.Id,
            string.Join(',', State.KillHitRows(con, h.Individual, h.Body).Select(x => x.Id)));

    // hunts that reuse four animal numbers: sightings (of the living and of carcasses) and hits that may come in one hunt and their harvest in a later one, hunts whose start is unknown (NULL, 0)
    static List<Harvest> Generate(Db con, Random random)
    {
        List<Harvest> harvests = [];
        var nonce = 0;
        for (var hunt = 0; hunt < 60; hunt++)
        {
            long? first = null;
            for (var i = random.Next(0, 14); i > 0; i--)
            {
                var individual = random.Next(1, 5);
                var (ev, body) = random.Next(8) switch
                {
                    0 or 1 => (7, $$"""{"event": 7, "individual": {{individual}}, "gender": {{random.Next(2)}}, "texture": 1, "n": {{++nonce}}}"""),
                    2 => (7, $$"""{"event": 7, "individual": {{individual}}, "gender": 1, "texture": {{CarcassCoat}}, "n": {{++nonce}}}"""),
                    3 => (22, $$"""{"event": 22, "individual": {{individual}}, "n": {{++nonce}}}"""),
                    4 or 5 => (1, $$"""{"event": 1, "individual": {{individual}}, "n": {{++nonce}}}"""),
                    6 => (3, $$"""{"event": 3, "individual": {{individual}}, "n": {{++nonce}}}"""),
                    _ => (3, $$"""{"event": 3, "individual": {{individual}}, "base_texture": "{{Carcass}}", "n": {{++nonce}}}"""),
                };
                var id = con.Insert("INSERT INTO events (account_id, event, body) VALUES ($a, ?, ?)", ev, body);
                first ??= id;
                if (ev == 3) harvests.Add(new(JsonValue.Create(individual), body));
            }
            var stored = random.Next(6) switch { 0 => null, 1 => 0L, _ => first };
            con.Exec("INSERT INTO expeditions (account_id, start_ts, first_event) VALUES ($a, ?, ?)", hunt, stored);
        }
        return harvests;
    }

    // State.KillEventRows as it was before #2386
    static ((long Id, JsonObject Body) E7, (long Id, JsonObject Body) E22) Before(Db con, JsonNode individual, string harvest)
    {
        var pickUp = harvest.Contains(Carcass);
        var sighting = State.SightingId("?1", "k.id");
        (long, JsonObject) Latest(long ev)
        {
            var row = con.Rows(
                "WITH k AS (SELECT MAX(id) AS id FROM events WHERE account_id = $a AND event = 3 AND body = ?2)"
                + " SELECT events.id, body FROM events, k WHERE account_id = $a AND event = ?3 AND individual = ?1 AND events.id < k.id"
                + (pickUp ? $" ORDER BY ({Facts.AnimalSighting}), +events.id DESC LIMIT 1"
                    : $" AND (?3 = 7 AND events.id = {sighting} OR ?3 <> 7 AND events.id > COALESCE({sighting}, 0)) ORDER BY events.id DESC LIMIT 1"),
                individual, harvest, ev).FirstOrDefault();
            return row is null ? (0, new JsonObject()) : ((long)row[0], (JsonObject)JsonNode.Parse((string)row[1])!);
        }
        if (pickUp)
            return (Latest(7), (0, new JsonObject()));
        return (Latest(7), Latest(22));
    }
}
