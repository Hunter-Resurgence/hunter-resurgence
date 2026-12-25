using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#1291: the event objectives that asked for a harvest from less than 3 m ask for less than 4 m, in the judging and in the titles. Invented catalogue and events; a Halloween coat is texture 57.</summary>
public class MissionNearerTests : MissionTestBase
{
    const string Hog = "Harvest any charging Halloween Test Deer on any map from less than 3m (approx. 10ft) at 100% harvest value.",
                 Bunny = "Harvest any charging Halloween Test Rabbit on any map from less than 3m (approx. 10ft) while standing upright.";

    static string Event() =>
        "{\"missions\": [{\"id\": 1201, \"title\": \"Progressive Pursuits\", \"dependencies\": [], \"rewards\": [{\"text\": \"10 gm$\"}], \"objectives\": ["
        + $"{{\"id\": 16, \"title\": \"Harvest any charging Halloween Test Rabbit on any map from less than 5m (approx. 16ft) at 100% harvest value.\"}}, {{\"id\": 17, \"title\": \"{Hog}\"}}, {{\"id\": 26, \"title\": \"{Bunny}\"}}]}}]}}";

    /// <summary>A server with the event running: its mission 1201 is there only then.</summary>
    State Running(string file)
    {
        var s = New(file, Event());
        s.SetSeasonal(new("halloween_2026", "HALLOWEEN", [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200)));
        return s;
    }

    string Done() => string.Join(",", Reply(state.MissionsReply(ME)!)["states"]!["1201"]!["objectives"]!.AsArray().Select(i => (long)i!));

    [Fact]
    public void TestTheNearerObjectivesAreMetFromUnderFourMetresAndNotFromFarther()
    {
        state = Running("nearer.db");
        ActivateAll();
        Hb(Shot(1, species: 17, animalState: 9, texture: 57, distance: 450));  // 4.5 m: not 26 (16 asks 5 m and finishes)
        Assert.Equal("16", Done());
        Hb(Shot(2, species: 17, animalState: 9, texture: 57, distance: 450));  // 16 is done: 26 alone judges this one, and refuses it
        Assert.Equal("16", Done());
        Hb(Shot(6, species: 17, animalState: 9, texture: 57, distance: 350));
        Assert.Equal("16,26", Done());
        Hb(Shot(3, species: 1, animalState: 9, texture: 57, distance: 450));
        Assert.Equal("16,26", Done());
        Hb(Shot(4, species: 1, animalState: 9, texture: 57, distance: 350, value: 90000));  // 3.5 m, but not at 100 % harvest value
        Assert.Equal("16,26", Done());
        Hb(Shot(5, species: 1, animalState: 9, texture: 57, distance: 350));
        Assert.Equal("1201", Completed());
        var rules = state.MissionCoverage(rules: true).Where(l => l.StartsWith("mission 1201 objective 17:", StringComparison.Ordinal) || l.StartsWith("mission 1201 objective 26:", StringComparison.Ordinal)).ToList();
        Assert.All(rules, l => Assert.Contains("distance: <4 m", l));
        Assert.Equal(2, rules.Count);
    }

    [Fact]
    public void TestTheStartDoesNotFinishANearerObjectiveFromAnEarlierHarvest()
    {
        var before = Event().Replace("less than 3m", "less than 3m while whistling");  // what the old rules left open: not understood
        state = New("earlier.db", before);
        state.SetSeasonal(new("halloween_2026", "HALLOWEEN", [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200)));
        ActivateAll();
        Hb(Shot(1, species: 1, animalState: 9, texture: 57, distance: 350));  // 3.5 m, at the old judging nothing met it
        Hb(Shot(2, species: 17, animalState: 9, texture: 57, distance: 150));  // 1.5 m: finishes 16
        Hb(Shot(3, species: 17, animalState: 9, texture: 57, distance: 350));  // 3.5 m, standing: 16 is done, so only 26 could take it
        var later = Running("earlier.db");
        Assert.Equal(0, later.ConfirmMissions());
        Assert.Equal("16", string.Join(",", Reply(later.MissionsReply(ME)!)["states"]!["1201"]!["objectives"]!.AsArray().Select(i => (long)i!)));  // 16 was met then and is still
    }

    [Fact]
    public void TestTheTitlesAreFourMetresInEveryLanguageAndTheOtherTitlesAreLeftAlone()
    {
        var texts = new MissionTexts(new() { ["de"] = new() { ["m1201.o17"] = "Erlege aus weniger als 3 m (ca. 10 ft) mit 100 % Erntewert.", ["m1201.o16"] = "Aus weniger als 5 m (ca. 16 ft)." } },
                                     new() { ["tr"] = new() { ["m1201.o26"] = "3m'den (yaklaşık 10ft) yakın mesafeden." } });
        var recorded = Encoding.UTF8.GetBytes(Event());
        string Title(string? lang, int objective)
        {
            var catalogue = JsonNode.Parse(recorded)!.AsObject();
            texts.Apply(catalogue, lang);
            return Py.Str(catalogue["missions"]![0]!["objectives"]!.AsArray().Single(o => (long)o!["id"]! == objective)!["title"]);
        }
        Assert.Equal(("Erlege aus weniger als 4 m (ca. 13 ft) mit 100 % Erntewert.", "Aus weniger als 5 m (ca. 16 ft)."), (Title("de", 17), Title("de", 16)));
        Assert.Equal("3m'den (yaklaşık 13ft) yakın mesafeden.".Replace("3m", "4m"), Title("tr", 26));
        Assert.Equal("Harvest any charging Halloween Test Rabbit on any map from less than 4m (approx. 13ft) while standing upright.", Title(null, 26));
        Assert.Equal("Harvest any charging Halloween Test Deer on any map from less than 4m (approx. 13ft) at 100% harvest value.", texts.Text("fr", "m1201.o17", Hog));
    }
}
