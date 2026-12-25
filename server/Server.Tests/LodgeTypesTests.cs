using System.Text.Json;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A lodge reply sends every value the game reads with the type it reads (#1109); the stored rows stay as they are.</summary>
public class LodgeTypesTests : StateTestBase
{
    long player;

    public LodgeTypesTests() => state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);

    void Store(string lodge, string id = "3")
    {
        player = state.Store.NextServerId();
        state.CreateAccount(player, "types", "76561190000001109");
        using var con = state.Store.Open(player);
        foreach (var weapon in new[] { 5, 8, 9 })  // what the lodges here rack: the reply leaves out a weapon the account has no item of
            PlayerRows.AddItem(con, 9000 + weapon, weapon, 0, null, []);
        foreach (var source in new[] { "/game/user/lodges", "/game/user/lodge" })
            con.Exec("INSERT INTO lodges (account_id, source, id, node) VALUES ($a, ?, ?, ?)", source, id, lodge);
    }

    JsonNode[] Sent(long id) => [Reply(state.LodgesReply(player))[0]!, Reply(state.LodgeReply(player, id)!)];

    [Fact]
    public void ValuesOfTheWrongTypeAreConvertedOrLeftOutAndTheOtherSlotsStayAsStored()
    {
        Store("""
            {"id": 3, "name": "odd", "animal_slots": [
              {"slot_id": "7", "trophy_id": 5, "pose_id": "7", "rotation": 90, "base_texture": "",
               "trophy_details": {"species": "7", "gender": 1, "texture_id": -1, "timestamp": 1600000000, "scale": "x", "additional_data": 5, "weight": 12.5}},
              {"slot_id": 8, "trophy_id": 6, "pose_id": 2, "rotation": "x",
               "trophy_details": {"species": 2, "texture_id": 4, "timestamp": "2021-01-01T00:00:00Z", "scale": 1.5, "additional_data": {"tail_feather_scale": [1]}}}],
             "weapon_slots": [{"slot_id": 0, "weapon_id": "9", "rotation": 1.5}]}
            """);
        foreach (var lodge in Sent(3))
        {
            var (first, second) = (lodge["animal_slots"]![0]!, lodge["animal_slots"]![1]!);
            Assert.Equal((7, 7, 7), ((int)first["slot_id"]!, (int)first["pose_id"]!, (int)first["trophy_details"]!["species"]!));
            Assert.False(first["trophy_details"]!.AsObject().ContainsKey("texture_id"));
            Assert.Equal("2020-09-13T12:26:40Z", (string)first["trophy_details"]!["timestamp"]!);
            Assert.False(first["trophy_details"]!.AsObject().ContainsKey("scale"));
            Assert.False(first["trophy_details"]!.AsObject().ContainsKey("additional_data"));
            Assert.Equal(12.5, (double)first["trophy_details"]!["weight"]!);
            Assert.Equal(90, (int)first["rotation"]!);
            Assert.False(second.AsObject().ContainsKey("rotation"));
            Assert.False(second["trophy_details"]!["additional_data"]!.AsObject().ContainsKey("tail_feather_scale"));
            Assert.Equal(("2021-01-01T00:00:00Z", 1.5, 8), ((string)second["trophy_details"]!["timestamp"]!, (double)second["trophy_details"]!["scale"]!, (int)second["slot_id"]!));
            Assert.Equal(9, (int)lodge["weapon_slots"]![0]!["weapon_id"]!);
        }
        using var con = state.Store.Open(player);  // the stored rows are as they were
        Assert.Contains("\"slot_id\": \"7\"", (string)con.Scalar("SELECT node FROM lodges WHERE account_id = $a AND source = '/game/user/lodge'")!);
    }

    [Fact]
    public void AStoredTextLodgeIdIsSentAsTheRequestedInteger()
    {
        Store("""{"id": "3", "name": "text id", "animal_slots": [], "weapon_slots": []}""");
        foreach (var lodge in Sent(3))
            Assert.Equal(JsonValueKind.Number, ((JsonValue)lodge["id"]!).GetValueKind());
        Assert.Equal(3, (int)Sent(3)[1]["id"]!);
        Assert.Equal(3, (int)Sent(3)[0]["id"]!);
    }

    [Fact]
    public void AWellFormedLodgeIsSentByteForByteAsBefore()
    {
        const string lodge = """
            {"id": 3, "name": "fine", "lodge_type_id": 780, "lodge_engine_id": 2, "style_id": 1, "locked": false, "weapon_slots_unlocked": true,
             "animal_slots": [{"slot_id": 1, "trophy_id": 5, "pose_id": 2, "rotation": 90.5, "base_texture": "skull_01", "is_skull": false,
                               "trophy_details": {"id": 5, "species": 3, "gender": 1, "texture_id": 0, "holed": null, "antlers_seed": -7, "reserve_id": 2, "scale": 1.25, "score": 100, "weight": 80.5,
                                                  "timestamp": "2020-09-13T12:26:40Z", "base_texture": "", "fur_texture": null, "additional_data": {"tail_feather_scale": 0.5, "remove_skinned_props": true}}}],
             "weapon_slots": [{"slot_id": 0, "weapon_id": 5, "rotation": 1.5}]}
            """;
        Store(lodge);
        var expected = Py.DumpBytes(JsonNode.Parse(lodge));
        Assert.Equal(expected, state.LodgeReply(player, 3));
        Assert.Equal(Py.DumpBytes(new JsonArray(JsonNode.Parse(lodge))), state.LodgesReply(player));
    }

    [Fact]
    public void AWholeNumberStoredAsADecimalIsSentAsTheIntegerAndAFractionIsCut()
    {
        Store("""
            {"id": 3.0, "name": "decimals", "animal_slots": [{"slot_id": 2.0, "trophy_id": 5.0, "pose_id": 7.5, "rotation": 3, "trophy_details": {"species": 4.0, "reserve_id": -2.5, "gender": 4294967296.0, "antlers_seed": 2147483647.0}},
                                                             {"slot_id": 3, "trophy_id": 5.5, "pose_id": -2147483648.0, "trophy_details": {"id": 1}}],
             "weapon_slots": [{"slot_id": 1.0, "weapon_id": 8.0}]}
            """);
        foreach (var lodge in Sent(3))
        {
            var (first, second) = (lodge["animal_slots"]![0]!.AsObject(), lodge["animal_slots"]![1]!.AsObject());
            Assert.Equal("""{"slot_id": 2, "trophy_id": 5, "pose_id": 7, "rotation": 3, "trophy_details": {"species": 4, "reserve_id": -2, "antlers_seed": 31375}}""", Py.Dumps(first));
            Assert.Equal("""{"slot_id": 3, "pose_id": -2147483648, "trophy_details": {"id": 1, "antlers_seed": 31375}}""", Py.Dumps(second));
            Assert.Equal("""[{"slot_id": 1, "weapon_id": 8}]""", Py.Dumps(lodge["weapon_slots"]));
            Assert.Equal(3, (int)lodge["id"]!);
        }
    }

    [Fact]
    public void ACleanSlotIsSentWholeAndASlotWithoutDetailsGetsThePlayersTrophyRowAsItIs()
    {
        Store("""
            {"id": 3, "name": "mix", "animal_slots": [
              {"slot_id": 0, "trophy_id": 4, "pose_id": 1, "rotation": 2.5, "base_texture": "a", "is_skull": false, "trophy_details": {"species": 2, "gender": 0, "texture_id": 3, "timestamp": "2020-09-13T12:26:40Z", "additional_data": {}}},
              {"slot_id": 1, "trophy_id": 5, "pose_id": 2, "rotation": 0, "base_texture": "", "is_skull": false}], "weapon_slots": []}
            """);
        const string row = """{"id": 5, "hidden": false, "species": 3, "gender": 1, "scale": "x", "timestamp": 1600000000, "lodge_id": 3, "slot_id": 1, "pose_id": 2}""";
        using (var con = state.Store.Open(player))
            con.Exec("INSERT INTO trophies (account_id, source, id, node) VALUES ($a, '/game/user/trophies', '5', ?)", row);
        const string clean = """{"slot_id": 0, "trophy_id": 4, "pose_id": 1, "rotation": 2.5, "base_texture": "a", "is_skull": false, "trophy_details": {"species": 2, "gender": 0, "texture_id": 3, "timestamp": "2020-09-13T12:26:40Z", "additional_data": {}, "antlers_seed": 31375}}""";
        const string filled = """{"slot_id": 1, "trophy_id": 5, "pose_id": 2, "rotation": 0, "base_texture": "", "is_skull": false, "trophy_details": {"id": 5, "hidden": false, "species": 3, "gender": 1, "timestamp": "2020-09-13T12:26:40Z", "lodge_id": 3, "slot_id": 1, "pose_id": 2, "antlers_seed": 31375}}""";
        foreach (var lodge in Sent(3))
        {
            Assert.Equal(Py.Dumps(JsonNode.Parse(clean)), Py.Dumps(lodge["animal_slots"]![0]));
            Assert.Equal(Py.Dumps(JsonNode.Parse(filled)), Py.Dumps(lodge["animal_slots"]![1]));  // the row's text `scale` is left out, its numeric `timestamp` is a date
        }
    }
}
