using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The ids and numbers of the items and the score ranges of the collectables are the facts file's (#1894); the install gives names and texts.</summary>
public class FactsNumbersTests : StateTestBase
{
    static readonly Facts Invented = Facts.Parse("""
        {"format": 1, "collectables": {"3": {"cat": "MUSHROOM", "score": {"min": 5, "max": 66}}},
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
             {"id": 8, "define": "TEST_NAMED_ELSEWHERE", "cat": "TEST", "group": "G", "type": "TEST", "name": "Keyed by id", "price": 9}]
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
        var collectables = Install("""[{"id": 3, "cat": "MUSHROOM", "name": "x", "score": {"min": 5.0, "max": 66}}, {"id": 4, "cat": "MUSHROOM", "score": {"min": 1, "max": 2}}]""");
        Assert.Equal(["item TEST_RIFLE: price: facts 150, install 160", "item TEST_NEW: not in the facts file", "item #8: price: facts 3, install 4", "collectable 4: not in the facts file"],
                     FactsCheck.Differences(Invented, items, collectables));
    }

    [Fact]
    public void ACollectableOfTheFactsFileAloneIsNoDifferenceAndAnInstallWithoutTheFileScoresTheSame()
    {
        Assert.DoesNotContain(FactsCheck.Differences(Invented, [], []), d => d.StartsWith("collectable"));  // no install collectables: the facts file's type 3 is no difference
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, facts: Invented);  // no Collectables of an install
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        var update = Hb(O("""{"event": 24, "collectable_id": 1, "type": 3, "x": 1, "y": 2, "z": 3, "scale": 100}""")).Single(u => Py.Eq(u!["update"], 7));
        Eq("""{"collectable_id": 1, "score": "66g / 2.33oz", "update": 7}""", update);  // Invented's own range 5 to 66, not the shipped file's
    }

    [Fact]
    public void CheckFactsNamesTheAmmunitionThatDiffersFromTheSample()
    {
        var facts = Facts.Parse("""
            {"format": 1, "species_rules": {"0": {"ammo": [1, 2]}, "1": {"ammo": [3]}, "2": {"no_rule": "dog"}, "4": {"ammo": [9]}},
             "events": {"ev": {"ethical": {"ammo": [9], "species": [4]}, "creatures": [4]}}}
            """);
        // species 0 in another order, 1 changed, 2 with no rule, 3 unknown, 4 an event creature the sample lists nothing for
        Assert.Equal(["ammunition of species 1: only the facts file [3], only the install [5]", "ammunition of species 3: not in the facts file"],
                     FactsCheck.AmmoDifferences(facts, Install("[[2, 1], [5], [], [7], []]")));
    }

    [Fact]
    public void CheckFactsSkipsAnAddonsAnimalOnlyWhereTheSampleListsNothingForIt()
    {
        var table = Facts.Default.AmmoTable();
        (table[59], table[60]) = (new JsonArray(), new JsonArray(999999));
        Assert.StartsWith("ammunition of species 60: ", Assert.Single(FactsCheck.AmmoDifferences(Facts.Default, table)));
    }

    // a command that compared only a part must not say all is well
    [Theory]
    [InlineData("{}", "no connect sample with an `ethical` table")]
    [InlineData("""{"ethical": []}""", "the install has no item.json and no collectable.json")]
    public void CheckFactsFailsWhenItCouldNotCompare(string sample, string error)
    {
        var install = Directory.CreateTempSubdirectory("check-facts").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(install, "game"));
            File.WriteAllText(Path.Combine(install, "game", Resurgence.Server.Install.ConnectSample), sample);
            var output = new StringWriter();
            Assert.Equal(1, FactsCheck.Run(install, output));
            Assert.Contains(error, output.ToString());
        }
        finally { Directory.Delete(install, recursive: true); }
    }

    [Fact]
    public void ADefinitionWithAnotherIdentityThanTheOneKeyedByIdIsNotTakenForIt()
    {
        var other = Install("""[{"id": 8, "define": "TEST_SOMETHING_ELSE", "cat": "OTHER", "group": "G", "type": "TEST", "price": 4, "name": "x"}]""");
        Assert.Equal(["item TEST_SOMETHING_ELSE: not in the facts file", "item #8: not in the install", "item TEST_RIFLE: not in the install", "item TEST_SLUG: not in the install"],
                     FactsCheck.Differences(Invented, other, []).Where(d => !d.Contains("TEST_NEW")));
        Eq("""[{"id": 8, "define": "TEST_SOMETHING_ELSE", "cat": "OTHER", "group": "G", "type": "TEST", "price": 4, "name": "x"}]""", Invented.ItemDefinitions(other));
    }

    [Theory]
    [InlineData("""{"format": 1, "collectables": []}""", "`collectables` is not an object")]
    [InlineData("""{"format": 1, "collectables": {"3": {"score": {"min": 3}}}}""", "collectables.3.score")]
    [InlineData("""{"format": 1, "collectables": {"3": {"score": {"min": 9, "max": 3}}}}""", "collectables.3.score")]
    [InlineData("""{"format": 1, "collectables": {"3": {"score": {"min": "3", "max": 4}}}}""", "collectables.3.score")]
    [InlineData("""{"format": 1, "collectables": {"3": {"cat": 7, "score": {"min": 3, "max": 4}}}}""", "collectables.3.cat")]
    [InlineData("""{"format": 1, "collectables": {"3": {"cat": "MUSHROOM"}}}""", "collectables.3")]
    [InlineData("""{"format": 1, "collectables": {"x": {"score": {"min": 3, "max": 4}}}}""", "collectables.x")]
    [InlineData("""{"format": 1, "items": []}""", "`items` is not an object")]
    [InlineData("""{"format": 1, "items": {"A": {"id": 1.5}}}""", "items.A")]
    [InlineData("""{"format": 1, "items": {"A": {"id": -1}}}""", "items.A")]
    [InlineData("""{"format": 1, "items": {"A": {"id": "1"}}}""", "items.A")]
    [InlineData("""{"format": 1, "items": {"A": 5}}""", "items.A")]
    [InlineData("""{"format": 1, "items": {"#9": {"id": 8}}}""", "items.#9")]
    public void AMalformedNumberTableStopsTheStartNamingTheEntry(string json, string named)
    {
        var e = Assert.Throws<InvalidDataException>(() => Facts.Parse(json));
        Assert.Contains(named, e.Message);
    }

    [Theory]
    [InlineData("""{"format": 1, "items": {"A": {"id": 1}}}""")]
    [InlineData("""{"format": 1, "collectables": {"3": {"score": {"min": 3, "max": 4}}}}""")]
    [InlineData("""{"format": 1, "collectables": {}, "items": {}}""")]
    public void TheShippedFileMustHoldBothTablesButAPartialFixtureParses(string json)
    {
        Facts.Parse(json);
        var file = Path.Combine(Path.GetTempPath(), $"facts-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        try { Assert.Contains("missing or empty", Assert.Throws<InvalidDataException>(() => Facts.Load(file)).Message); }
        finally { File.Delete(file); }
    }
}
