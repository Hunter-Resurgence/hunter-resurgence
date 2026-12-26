using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

public class FactsTests
{
    [Fact]
    // The lone Canada geese (population row 405) are doubled on purpose, this server's own value and not the original's: flocks only recruit lone birds, so without it they stop coming in long hunts (#1780).
    public void AHirschfeldenConnectSendsTheDoubledLoneCanadaGeese()
    {
        var facts = Facts.Load(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json"));
        var reply = JsonNode.Parse(facts.ReserveConnect(5, facts.AmmoTable())!)!;
        var goose = Assert.Single(reply["populations"]!.AsArray(), p => (string?)p!["animal"] == "canada_goose")!;
        var lone = Assert.Single(goose["groups"]!.AsArray())!;
        var ground = goose["random_groups"]!;
        long[] sent = [Py.L(lone["males"]), Py.L(lone["females"]), Py.L(ground["males"]), Py.L(ground["females"]), Py.L(ground["min_group_size"]), Py.L(ground["max_group_size"])];
        Assert.Equal([68L, 102, 6, 9, 2, 7], sent);
    }

    [Fact]
    public void TheReservesAreListedInIdOrderWithTheirSpecies() =>
        Assert.Equal(["2 B 3,1", "5 A "], Facts.Parse("""{"format": 1, "reserves": [{"id": 5, "name": "A", "species": []}, {"id": 2, "name": "B", "species": [3, 1]}]}""").ReserveSpecies.Select(r => $"{r.Id} {r.Name} {string.Join(",", r.Species)}"));

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"format":2}""")]
    [InlineData("""{"format":"1"}""")]
    [InlineData("""{"format":1,"ranks":{"cap":1,"rows":[{"category":"x"}]}}""")]
    public void AFileOfTheWrongShapeIsRefusedWithItsMessage(string json) =>
        Assert.Throws<InvalidDataException>(() => Facts.Parse(json));

    [Theory]
    [InlineData("""{"0": {"ammo": [9]}}""", "species_rules: no row for species 1 (b)")]
    [InlineData("""{"0": {"ammo": [9]}, "1": {"ammo": []}}""", "species_rules.1: ")]  // an empty list is no rule: only `no_rule` says that
    [InlineData("""{"0": {"ammo": [9]}, "1": {}}""", "species_rules.1: ")]
    [InlineData("""{"0": {"ammo": [9]}, "1": {"ammo": [9], "no_rule": "dog"}}""", "species_rules.1: ")]
    public void ASpeciesWithoutAPermittedAmmunitionRowIsRefusedAtLoad(string rows, string message) =>
        Assert.Contains(message, Assert.Throws<InvalidDataException>(() => Facts.Parse($$"""{"format": 1, "animals": ["a", "b"], "species_rules": {{rows}}}""")).Message);

    const string Rule = """
        {"format": 1, "animals": ["a", "b", "c", "d"],
         "species_rules": {"3": {"no_rule": "n"}, "2": {"no_rule": "n"}, "1": {"no_rule": "n"}, "0": {"no_rule": "n"}},
         "events": {"ev": {"ethical": {"ammo": [9], "species": [0, 1, 2]}, "creatures": [2], "coats": {"0": {"possessed": [5], "normal": [1]}, "1": {"normal": [3]}}}}}
        """;

    [Fact]
    public void TheRuleDataOfAnEventIsReadWhenItIsWellFormed() =>  // a missing list is an empty one
        Assert.Equal("ev", Facts.Parse(Rule).Proves(System.Text.Json.Nodes.JsonValue.Create(0), System.Text.Json.Nodes.JsonValue.Create(5), out _));

    [Theory]
    [InlineData("\"normal\": [1]", "\"normal\": [1, 5]", "events.ev.coats.0: coat 5 is in both lists")]
    [InlineData("\"species\": [0, 1, 2]", "\"species\": [1, 2]", "events.ev.coats.0: a species with a possessed version")]  // a coat entry for a species not in the event's list
    [InlineData("\"coats\": {", "\"coats\": {\"2\": {\"possessed\": [1], \"normal\": []}, ", "events.ev.coats.2: a species with a possessed version")]  // a creature has no coats
    [InlineData("\"creatures\": [2]", "\"creatures\": [\"x\"]", "events.ev.creatures: a list of whole ids")]
    [InlineData("\"creatures\": [2]", "\"creatures\": [7]", "events.ev.creatures: 7 is no species of `animals`")]
    [InlineData("\"species\": [0, 1, 2]", "\"species\": [0, 1, 2, 9]", "events.ev.ethical.species: 9 is no species of `animals`")]
    [InlineData("\"creatures\": [2]", "\"creatures\": [3]", "events.ev.creatures: 3 is not in ethical.species")]
    [InlineData("\"normal\": [3]", "\"normal\": []", "events.ev.coats.1: both lists empty")]
    [InlineData("\"ammo\": [9]", "\"ammo\": []", "events.ev.ethical.ammo: empty")]
    [InlineData("\"normal\": [1]", "\"normal\": [1.5]", "events.ev.coats.0.normal: a list of whole ids")]
    [InlineData("{\"0\": {", "{\"zero\": {", "events.ev.coats.zero: not a species id")]
    [InlineData("{\"0\": {", "{\"00\": {", "events.ev.coats.00: not a species id")]  // read as 0, but no lookup would find it
    [InlineData("\"1\": {\"normal\": [3]}", "\"1\": [3]", "events.ev.coats.1: an object")]
    public void ABadRuleEntryIsRefusedAtLoadNamingTheEntry(string from, string to, string message)
    {
        Assert.Contains(from, Rule);
        var e = Assert.Throws<InvalidDataException>(() => Facts.Parse(Rule.Replace(from, to)));
        Assert.Contains(message, e.Message);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("\"\"")]
    [InlineData("\"christmas-2026-mission\"")]
    public void AMissionTrophyPictureNameTheRouteCannotAnswerIsRefusedAtLoad(string image) =>
        Assert.Contains("events.ev.mission_trophy_image", Assert.Throws<InvalidDataException>(() => Facts.Parse(Rule.Replace("\"creatures\": [2]", $"\"creatures\": [2], \"mission_trophy_image\": {image}"))).Message);

    // a skull never gets an accessory model (the game would look up features no type has and crash): the model's own species instead; a reindeer coat's clone model stays
    [Theory]
    [InlineData(18, 90, 62, 1062)]   // Clarice's collar model 1062
    [InlineData(14, 87, 14, 1014)]   // the fox's hat model 1014
    [InlineData(49, 109, 49, 1049)]  // the Yule lynx model 1049
    [InlineData(18, 83, 62, 62)]   // the Christmas reindeer, no accessory
    public void ASkullMountGetsNoAccessoryModel(int species, int coat, long shown, long mounted)
    {
        var details = new System.Text.Json.Nodes.JsonObject { ["species"] = species, ["texture_id"] = coat };
        Facts.Default.ForViewer(details, content: true, skull: true);
        Assert.Equal(shown, (long)details["species"]!);
        var mount = new System.Text.Json.Nodes.JsonObject { ["species"] = species, ["texture_id"] = coat };
        Facts.Default.ForViewer(mount, content: true);
        Assert.Equal(mounted, (long)mount["species"]!);
    }

    // the trophy feed skips the reindeer's commonest Christmas coats (Midnight, Nordic), which are most of its Christmas harvests, and keeps its scarce ones
    [Fact]
    public void TheReindeersCommonestChristmasCoatsAreNotRare()
    {
        var facts = Facts.Default;
        Assert.False(facts.IsRareCoat(18, 83));
        Assert.False(facts.IsRareCoat(18, 84));
        Assert.True(facts.IsRareCoat(18, 85));
        Assert.True(facts.IsRareCoat(18, 90));
    }

    // the community server's own coats (83 to 94) are named in the kill page's tables and belong to no event's rules: no event of the shipped facts calls them possessed or normal
    [Fact]
    public void TheCommunityCoatsAreNamedAndProveNothingAboutAnyShippedEvent()
    {
        var facts = Facts.Default;
        long[] coats = [.. Enumerable.Range(83, 8), 92, 94];
        foreach (var coat in coats)
        {
            Assert.True(facts.Textures.TryGetValue((int)coat, out var texture));
            Assert.True(facts.Labels.ContainsKey("animal_texture_" + texture));
            foreach (var species in new long[] { 8, 11, 14, 18 })
                Assert.Null(facts.Proves(System.Text.Json.Nodes.JsonValue.Create(species), System.Text.Json.Nodes.JsonValue.Create(coat), out _));
        }
        Assert.Equal(["midnight", "nordic", "frost", "royal", "hearth", "evergreen", "solstice", "clarice", "rime", "snowy_spruce"], coats.Select(c => facts.Textures[(int)c]));
        // the rare Christmas looks (95 to 111) are named too, each with a label that is the game's name of the coat, which the missions match
        foreach (var coat in Enumerable.Range(95, 17))
            Assert.Equal(State.CoatName(coat), ((string)facts.Labels["animal_texture_" + facts.Textures[coat]]!).ToLowerInvariant());
        Assert.Equal(["Clarice", "Rime", "Snowy Spruce"], new[] { 90, 92, 94 }.Select(c => (string)facts.Labels["animal_texture_" + facts.Textures[c]]!));
    }

    // a game without the event's content sees a content coat as the species' plain one; the moose has a body per gender, so the plain texture is the gender's
    [Fact]
    public void AViewerWithoutTheContentGetsTheSpeciesPlainTextureOfTheAnimalsGender()
    {
        string Plain(int species, int coat, int gender)
        {
            var details = new System.Text.Json.Nodes.JsonObject { ["species"] = species, ["texture_id"] = coat, ["gender"] = gender, ["base_texture"] = "coat.dds", ["fur_texture"] = "fur.dds" };
            Facts.Default.ForViewer(details, content: false);
            return $"{details["texture_id"]} {details["base_texture"]} {details["fur_texture"]}".TrimEnd();
        }
        Assert.Equal("0 moose_male_dif.dds", Plain(8, 92, 0));
        Assert.Equal("0 moose_female_dif.dds", Plain(8, 92, 1));
        Assert.Equal("0 roe_deer_male_DIF.dds", Plain(11, 94, 0));
        Assert.Equal("0 reindeer_01_DIF.dds", Plain(18, 90, 1));
        Assert.Equal("92 coat.dds fur.dds", Plain(11, 92, 0));  // a coat of another species is no content coat of this one
    }

    [Fact]
    public void TheShippedRankTableIsUsable()
    {
        var facts = Facts.Default;
        Assert.True(facts.RankCap > 0);
        Assert.NotEmpty(facts.Ranks);
        foreach (var r in facts.Ranks)
        {
            Assert.NotEmpty(r.Ids);
            if (r.Category == "animal")
                Assert.True(r.Ids[0] < facts.Animals.Length);
        }
    }
}
