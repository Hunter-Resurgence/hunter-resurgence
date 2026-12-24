using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#1946: as a precaution (not confirmed in the game), no new kill's page stores and no reply sends an antler seed that is a multiple of 2147483647.</summary>
public class AntlerSeedTests : StateTestBase
{
    const long P = 8;
    const long Fallback = 31375;

    /// <summary>The seed as JSON (null: no key) and whether the game can use it as it is.</summary>
    static readonly (string? Seed, bool Usable)[] Seeds =
        [("0", false), (null, false), ("null", false), ("\"rack\"", false), ("2147483647", false), ("-2147483647", false), ("57342", true), ("-57342", true)];

    static string Field(string? seed) => seed is null ? "" : $", \"antlers_seed\": {seed}";

    static long Sent(JsonNode? trophy) => (long)trophy!["antlers_seed"]!;

    public AntlerSeedTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(P, "p8", "76561190000001946");
    }

    [Fact]
    public void TestANewKillsPageIsStoredWithAUsableSeedAndItsEventAsSent()
    {
        for (var i = 0; i < Seeds.Length; i++)
        {
            var (seed, usable) = Seeds[i];
            var events = AccountIsolationTests.Harvest(100 + i, 50000);
            var harvest = events[^1].AsObject();
            harvest.Remove("antlers_seed");
            if (seed is not null) harvest["antlers_seed"] = JsonNode.Parse(seed);
            var raw = harvest["antlers_seed"]?.ToJsonString();
            state.HeartbeatReply(P, Events(events));
            using var con = state.Store.Open(P);
            var row = con.Rows("SELECT h.body, k.harvest FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id WHERE k.account_id = $a ORDER BY k.kill_id DESC LIMIT 1").Single();
            Assert.Equal(usable ? long.Parse(seed!) : Fallback, Sent(JsonNode.Parse((string)row[0])));
            Assert.Equal(raw, JsonNode.Parse((string)row[1])!["antlers_seed"]?.ToJsonString());
        }
    }

    [Fact]
    public void TestStoredAndRestoredTrophiesAreSentWithAUsableSeed()
    {
        using (var con = state.Store.Open(P))
        {
            con.Begin();
            var slots = new JsonArray();
            var restored = new JsonArray();
            for (var i = 0; i < Seeds.Length; i++)
            {
                var (seed, _) = Seeds[i];
                // a harvest of this server, a restored trophy, a restored harvest record and a restored slot that carries its own details
                con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", 40 + i, $$"""{"species": 1, "taxidermized": true{{Field(seed)}}}""");
                PlayerRows.AddTrophy(con, "/game/user/trophies", $"{60 + i}", O($$"""{"id": {{60 + i}}, "species": 1, "hidden": false{{Field(seed)}}}"""));
                PlayerRows.AddTrophy(con, "/game/user/harvest", $"{80 + i}", O($$"""{"species": 1{{Field(seed)}}}"""));
                slots.Add(O($$"""{"slot_id": {{i}}, "trophy_id": {{40 + i}}}"""));
                restored.Add(O($$$"""{"slot_id": {{{i}}}, "trophy_id": {{{100 + i}}}, "trophy_details": {"species": 1{{{Field(seed)}}}}}"""));
            }
            foreach (var (id, animals) in new[] { (1, slots), (2, restored) })
            {
                var lodge = new JsonObject { ["id"] = id, ["name"] = "cabin", ["animal_slots"] = animals, ["weapon_slots"] = new JsonArray() };
                PlayerRows.AddLodge(con, "/game/user/lodges", id.ToString(), lodge);
                PlayerRows.AddLodge(con, "/game/user/lodge", id.ToString(), lodge.DeepClone());
            }
            con.Commit();
        }
        var listed = Reply(state.TrophiesReply(P)).AsArray().ToDictionary(t => (long)t!["id"]!);
        foreach (var (lodge, shared) in new[] { (1, false), (1, true), (2, false), (2, true) })
        {
            var slots = Reply(state.LodgeReply(P, lodge, shared, out _)!)["animal_slots"]!.AsArray();
            var inList = Reply(state.LodgesReply(P, shared)).AsArray().Single(l => (long)l!["id"]! == lodge)!["animal_slots"]!.AsArray();
            for (var i = 0; i < Seeds.Length; i++)
            {
                var expected = Seeds[i].Usable ? long.Parse(Seeds[i].Seed!) : Fallback;
                Assert.Equal(expected, Sent(slots[i]!["trophy_details"]));
                Assert.Equal(expected, Sent(inList[i]!["trophy_details"]));
            }
        }
        for (var i = 0; i < Seeds.Length; i++)
        {
            var expected = Seeds[i].Usable ? long.Parse(Seeds[i].Seed!) : Fallback;
            Assert.Equal(expected, Sent(listed[40 + i]));
            Assert.Equal(expected, Sent(listed[60 + i]));
            Assert.Equal(expected, Sent(Reply(state.HarvestReply(P, 40 + i)!)));
            Assert.Equal(expected, Sent(Reply(state.HarvestReply(P, 80 + i)!)));
        }
    }

    [Fact]
    public void TestOnlySlotsWithAKnownTrophyAreInTheLodgeReplies()
    {
        using (var con = state.Store.Open(P))
        {
            PlayerRows.AddTrophy(con, "/game/user/trophies", "61", O("""{"id": 61, "species": 1, "antlers_seed": 7062}"""));
            foreach (var source in new[] { "/game/user/lodges", "/game/user/lodge" })
                con.Exec("INSERT INTO lodges (account_id, source, id, node) VALUES ($a, ?, '5', ?)", source,
                         """{"id": 5, "animal_slots": [{"slot_id": 1, "trophy_id": 999}, {"slot_id": 2, "trophy_id": null}, {"slot_id": 3}, {"slot_id": 4, "trophy_id": 61}, {"slot_id": 5, "trophy_id": 61, "trophy_details": "x"}, {"slot_id": 6, "trophy_id": 61, "trophy_details": []}]}""");
            foreach (var source in new[] { "/game/user/lodges", "/game/user/lodge" })
                con.Exec("INSERT INTO lodges (account_id, source, id, node) VALUES ($a, ?, '7', ?)", source, """{"id": 7, "animal_slots": {"0": {"slot_id": 1, "trophy_id": 61}}}""");
        }
        foreach (var shared in new[] { false, true })  // the owner and a visitor
        {
            var list = JsonNode.Parse(state.LodgesReply(P, shared))!;
            foreach (var lodge in new[] { list[0]!, JsonNode.Parse(state.LodgeReply(P, 5, shared, out _)!)! })
            {
                var slots = lodge["animal_slots"]!.AsArray();
                Assert.Equal([4, 5, 6], slots.Select(s => (int)s!["slot_id"]!));
                Assert.All(slots, s => Assert.Equal(7062, Sent(s!["trophy_details"])));
            }
            foreach (var lodge in new[] { list[1]!, JsonNode.Parse(state.LodgeReply(P, 7, shared, out _)!)! })
                Assert.False(lodge.AsObject().ContainsKey("animal_slots"));
        }
    }
}
