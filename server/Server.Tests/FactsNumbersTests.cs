using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The ids and numbers of the items and the score ranges of the collectables are the facts file's (#1894); the install gives names and texts.</summary>
public class FactsNumbersTests : StateTestBase
{
    static readonly Facts Invented = Facts.Parse("""
        {"format": 1, "collectables": {"3": {"cat": "MUSHROOM", "score": {"min": 3, "max": 78}}},
         "items": {"TEST_RIFLE": {"id": 5, "cat": "WEAPON", "group": "G", "type": "WEAPON", "price": 150, "weight": 3000, "attachments": ["TEST_SLUG"], "parent": "TEST_BASE"},
                   "TEST_SLUG": {"id": 10, "cat": "AMMO", "group": "G", "type": "AMMO", "price": 4, "units": 10, "ammo": {"mass": 1.5}},
                   "#8": {"id": 8, "cat": "TEST", "group": "G", "type": "TEST", "price": 3}}}
        """);

    static JsonArray Install(string json) => (JsonArray)JsonNode.Parse(json)!;

    [Fact]
    public void ADefinitionTheFactsFileHoldsKeepsItsTextsAndTakesEveryNumberFromTheFile()
    {
        var merged = Invented.ItemDefinitions(Install("""
            [{"id": 99, "define": "TEST_RIFLE", "name": "Test Rifle", "variationname": "Wood", "unit_name": "u", "image": "pic", "price": 1, "silver_price": 7, "units": 3, "inventory": {"weight": 1, "capacity": 2}, "extra": {"weapon": {"attachments": ["OTHER"]}}},
             {"id": 98, "define": "TEST_SLUG", "name": "Test Slug", "extra": {"ammo": {"mass": 9}}},
             {"id": 7, "define": "TEST_NEW", "name": "New", "price": 2},
             {"id": 8, "define": "TEST_NAMED_ELSEWHERE", "name": "Keyed by id", "price": 9}]
            """));
        Eq("""
           [{"define": "TEST_RIFLE", "name": "Test Rifle", "variationname": "Wood", "unit_name": "u", "image": "pic", "id": 5, "cat": "WEAPON", "group": "G", "type": "WEAPON", "price": 150, "parent": "TEST_BASE",
             "inventory": {"weight": 3000}, "extra": {"weapon": {"attachments": ["TEST_SLUG"]}}},
            {"define": "TEST_SLUG", "name": "Test Slug", "id": 10, "cat": "AMMO", "group": "G", "type": "AMMO", "price": 4, "units": 10, "extra": {"ammo": {"mass": 1.5}}},
            {"id": 7, "define": "TEST_NEW", "name": "New", "price": 2},
            {"define": "TEST_NAMED_ELSEWHERE", "name": "Keyed by id", "id": 8, "cat": "TEST", "group": "G", "type": "TEST", "price": 3}]
           """, merged);
    }

    [Fact]
    public void TheCheckListsEveryDifferenceAndNothingElse()
    {
        var items = Install("""
            [{"id": 5, "define": "TEST_RIFLE", "cat": "WEAPON", "group": "G", "type": "WEAPON", "price": 160, "name": "Test Rifle", "inventory": {"weight": 3000}, "parent": "TEST_BASE", "extra": {"weapon": {"attachments": ["TEST_SLUG"]}}},
             {"id": 10, "define": "TEST_SLUG", "cat": "AMMO", "group": "G", "type": "AMMO", "price": 4, "units": 10, "extra": {"ammo": {"mass": 1.50}}},
             {"id": 7, "define": "TEST_NEW", "name": "New"},
             {"id": 8, "define": "TEST_NAMED_ELSEWHERE", "cat": "TEST", "group": "G", "type": "TEST", "price": 4}]
            """);
        var collectables = Install("""[{"id": 3, "cat": "MUSHROOM", "name": "x", "score": {"min": 3.0, "max": 78}}, {"id": 4, "cat": "MUSHROOM", "score": {"min": 1, "max": 2}}]""");
        Assert.Equal(["item TEST_RIFLE: price: facts 150, install 160", "item TEST_NEW: not in the facts file", "item #8: price: facts 3, install 4", "collectable 4: not in the facts file"],
                     FactsCheck.Differences(Invented, items, collectables));
    }

    [Fact]
    public void ACollectableOfTheFactsFileAloneIsNoDifferenceAndAnInstallWithoutTheFileScoresTheSame()
    {
        Assert.DoesNotContain(FactsCheck.Differences(Invented, [], Install("""[{"id": 3, "cat": "MUSHROOM", "score": {"min": 3, "max": 78}}]""")), d => d.StartsWith("collectable"));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, facts: Invented);  // no Collectables of an install
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        var update = Hb(O("""{"event": 24, "collectable_id": 1, "type": 3, "x": 1, "y": 2, "z": 3, "scale": 100}""")).Single(u => Py.Eq(u!["update"], 7));
        Eq("""{"collectable_id": 1, "score": "78g / 2.75oz", "update": 7}""", update);
    }
}
