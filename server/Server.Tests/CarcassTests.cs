using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A picked-up wolf-kill carcass (#2175): the game sends whatever its memory held as its species.</summary>
public class CarcassTests : MissionTestBase
{
    const string Skin = "rocky_mountains_elk_tset6_dif.dds";

    static readonly Facts Ranks = Facts.Parse("""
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

    const long B = 8;  // not the recorded player, who gets no hunterscore

    void Play(params JsonNode[] events) => state.HeartbeatReply(B, Events(events));

    void Join()
    {
        state.CreateAccount(B, "second");
        state.ConnectReply(B);
    }

    long Count(string sql) { using var con = state.Store.Open(B); return Convert.ToInt64(con.Scalar(sql)); }

    long Kills(int species) => Count($"SELECT COALESCE(SUM(json_extract(stats, '$.data.animal.\"{species}\".kills')), 0) FROM expeditions WHERE account_id = $a");

    long Hunterscore() => state.Store.AccountJson(B)["hunterscore"] is { } h ? Py.L(h) : 0;

    void End() => state.Disconnect(B, "{}"u8.ToArray());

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
        using var con = state.Store.Open(B);
        Assert.Equal("38,0,38,1", con.Scalar("SELECT group_concat(json_extract(body, '$.species') ORDER BY id) FROM events WHERE account_id = $a AND event = 7"));
    }

    [Fact]
    public void TheCarcassSkinHasNoCoatNameAsAnElk()
    {
        var names = new Dictionary<long, string> { [6] = "blonde" };
        Assert.Equal("common", ScorePage.Texture(6, 38, names));
        Assert.Equal("blonde", ScorePage.Texture(6, 0, names));
    }

    [Fact]
    public void TheCommandTakesStoredCarcassesOutOnce()
    {
        var (connect, app) = (CONNECT, APP);
        connect["achievements"] = JsonNode.Parse("""[{"id": 25, "category": 1, "group": 0, "title": "Deer", "description": "%d", "value": "animal.0.kills", "triggers": [1, 5]}]""");
        state = new(Db, Py.DumpBytes(connect), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: Ranks);
        Join();
        Play([.. Carcass(0, "before.dds", population: 1), .. Doe(1)]);
        End();
        using (var con = state.Store.Open(B))  // as a server from before #2175 stored it
        {
            foreach (var (table, column) in new[] { ("kills", "harvest"), ("events", "body"), ("harvests", "body") })
                con.Exec($"UPDATE {table} SET {column} = replace({column}, 'before.dds', '{Skin}') WHERE account_id = $a");
            con.Exec("UPDATE events SET body = json_set(body, '$.population', 0) WHERE account_id = $a AND event = 7 AND json_extract(body, '$.texture') = 6");
        }
        const string Achievement = "SELECT value FROM achievements WHERE account_id = $a AND id = 25";
        Assert.Equal((2L, 2L, 2L), (Kills(0), Hunterscore(), Count(Achievement)));

        static string Text(IEnumerable<JsonObject> lines) => string.Join("\n", lines.Select(l => l.ToJsonString()));
        var dry = state.CorrectCarcasses(apply: false);
        Assert.Equal(State.CarcassChanges.Order(), dry.Select(l => (string)l["change"]!).Order());
        Assert.Equal((2L, 2L, 2L), (Kills(0), Hunterscore(), Count(Achievement)));
        Assert.Equal(Text(dry), Text(state.CorrectCarcasses(apply: true)));
        Assert.Equal((1L, 1L, 1L), (Kills(0), Hunterscore(), Count(Achievement)));
        Assert.Empty(state.CorrectCarcasses(apply: true));
    }
}
