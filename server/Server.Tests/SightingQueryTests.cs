using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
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
        harvests.AddRange(Shapes(con));

        var now = harvests.Select(h => Read(con, h, State.SightingId("?1", "?2"), State.KillEventRows(con, h.Individual, h.Body))).ToList();
        con.Script("DROP INDEX expeditions_account_id");
        var before = harvests.Select(h => Read(con, h, SightingBefore("?1", "?2"), Before(con, h.Individual, h.Body))).ToList();

        Assert.Equal(before, now);
        // the generated data reaches every branch
        Assert.Contains(before, r => r.PickUp && r.E7 != 0);
        Assert.Contains(before, r => !r.PickUp && r.E7 != 0 && r.E22 != 0 && r.Hits != "");
        Assert.Contains(before, r => !r.PickUp && r.E7 == 0);
        Assert.Contains(before, r => !r.PickUp && r.E7 != 0 && r.E22 == 0);
    }

    [Fact]
    public void TheHarvestIsFoundOnceAndTheAnimalsRowsReadBetweenTheTwo()
    {
        state = New("sighting.db", Catalogue(["Harvest an animal"]));
        using var con = state.Store.Open(ME);

        var plan = con.Rows("EXPLAIN QUERY PLAN " + State.KillRowSql(" AND events.id > ?4", "events.id DESC"), 1, "{}", 22, 0).Select(r => (string)r[3]).ToList();

        // the harvest is searched among the events of its animal number, not among all of the account's harvests
        Assert.Contains("events_individual (account_id=? AND event=? AND individual=?)", plan.First(line => line.Contains("events_individual")));
        var rows = plan.FindLastIndex(line => line.Contains("events_individual"));
        Assert.Contains("id>? AND id<?", plan[rows]);
        Assert.InRange(plan.FindIndex(line => line == "SCAN k"), 0, rows - 1);  // the harvest is the outer side of the join
    }

    /// <summary>What a harvest's `individual` can be, as JSON; null: the body has no such member.</summary>
    static readonly string?[] Numbers = ["5", "\"5\"", "\"05\"", "5.0", "9223372036854775808", "true", "null", null, "{\"a\": 1}"];

    static string Member(string? number) => number is null ? "" : $"\"individual\": {number}, ";

    [Fact]
    public void TheHarvestsOwnNumberFindsEveryStoredShapeOfIt()
    {
        state = New("sighting.db", Catalogue(["Harvest an animal"]));
        using var con = state.Store.Open(ME);

        foreach (var number in Numbers)
        {
            var body = $$"""{"event": 3, {{Member(number)}}"n": 1}""";
            var id = con.Insert("INSERT INTO events (account_id, event, body) VALUES ($a, 3, ?)", body);
            Assert.Equal(id, con.Scalar("SELECT MAX(id) FROM events WHERE account_id = $a AND event = 3 AND individual IS json_extract(?1, '$.individual') AND body = ?1", body));
        }
        // no text that is no JSON reaches the lookup: its first statement, the carcass test of the body, refuses it
        foreach (var text in new[] { "", "not json" })
            Assert.Throws<SqliteException>(() => State.KillEventRows(con, 5, text));
        Assert.Empty(con.Rows(State.KillRowSql("", "events.id DESC"), 5, null, 7));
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

    static Found Read(Db con, Harvest h, string sighting, ((long Id, JsonObject Body) E7, (long Id, JsonObject Body) E22) rows) =>
        new(h.Body.Contains(Carcass), con.Scalar($"SELECT {sighting}", h.Individual, long.MaxValue) as long?, rows.E7.Id, rows.E22.Id,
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

    // for each shape of a harvest's number: a sighting, a hit and a measurement under it and under the number 5, then two harvests of one body with a sighting between them, each asked for as the body and as the kill's row give the number
    static List<Harvest> Shapes(Db con)
    {
        List<Harvest> harvests = [];
        var nonce = 1000;
        foreach (var number in Numbers)
        {
            void Add(int ev, string? of) => con.Insert("INSERT INTO events (account_id, event, body) VALUES ($a, ?, ?)", ev,
                $$"""{"event": {{ev}}, {{Member(of)}}"gender": 0, "texture": 1, "n": {{++nonce}}}""");
            var body = $$"""{"event": 3, {{Member(number)}}"n": {{++nonce}}}""";
            foreach (var ev in new[] { 7, 1, 22 })
            {
                Add(ev, number);
                Add(ev, "5");
            }
            con.Insert("INSERT INTO events (account_id, event, body) VALUES ($a, 3, ?)", body);
            Add(7, number);
            con.Insert("INSERT INTO events (account_id, event, body) VALUES ($a, 3, ?)", body);

            var own = JsonNode.Parse(body)!["individual"];
            if (own is JsonObject || number == "9223372036854775808")
                continue;  // neither binds: no kill is stored with it
            harvests.Add(new(own, body));
            con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, 0, ?)", nonce, own, body);
            harvests.Add(new(Py.FromSql(con.Scalar("SELECT individual FROM kills WHERE account_id = $a AND kill_id = ?", nonce)), body));
        }
        return harvests;
    }

    // State.SightingId and State.KillEventRows as they were before #2386, written out: a change of today's must not change what they are compared with
    const string AnimalBefore =
        "NOT (json_extract(body, '$.gender') IS 1 AND json_extract(body, '$.texture') IS 6 AND json_extract(body, '$.population') IS 0"
        + " AND IFNULL(json_type(body, '$.weight_grams') IN ('integer', 'real'), 0) AND json_extract(body, '$.weight_grams') >= 150000)"
        + " AND NOT (json_extract(body, '$.gender') IS 1 AND json_extract(body, '$.texture') IS 112)";

    static string SightingBefore(string individual, string before)
    {
        var sighted = $"(SELECT MAX(id) FROM events WHERE account_id = $a AND event = 7 AND individual = {individual} AND id < {before}";
        var start = $"COALESCE((SELECT first_event FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < {before} ORDER BY id DESC LIMIT 1), 0)";
        return $"COALESCE({sighted} AND {AnimalBefore} AND id > {start}), {sighted}))";
    }

    static ((long Id, JsonObject Body) E7, (long Id, JsonObject Body) E22) Before(Db con, JsonNode individual, string harvest)
    {
        var pickUp = harvest.Contains(Carcass);
        var sighting = SightingBefore("?1", "k.id");
        (long, JsonObject) Latest(long ev)
        {
            var row = con.Rows(
                "WITH k AS (SELECT MAX(id) AS id FROM events WHERE account_id = $a AND event = 3 AND body = ?2)"
                + " SELECT events.id, body FROM events, k WHERE account_id = $a AND event = ?3 AND individual = ?1 AND events.id < k.id"
                + (pickUp ? $" ORDER BY ({AnimalBefore}), +events.id DESC LIMIT 1"
                    : $" AND (?3 = 7 AND events.id = {sighting} OR ?3 <> 7 AND events.id > COALESCE({sighting}, 0)) ORDER BY events.id DESC LIMIT 1"),
                individual, harvest, ev).FirstOrDefault();
            return row is null ? (0, new JsonObject()) : ((long)row[0], (JsonObject)JsonNode.Parse((string)row[1])!);
        }
        if (pickUp)
            return (Latest(7), (0, new JsonObject()));
        return (Latest(7), Latest(22));
    }
}
