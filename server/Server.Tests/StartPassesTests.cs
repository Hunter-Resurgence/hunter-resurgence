using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The start's recount and missions check run only when something they read changed (#1308), and the marker is written only after they ran to the end.</summary>
public class StartPassesTests : MissionTestBase
{
    const string Settings = "False|False";

    string Stamp(State of, string? rulesFile = null, string settings = Settings) => StartPasses.Stamp(of, rulesFile, settings);

    [Fact]
    public void TestTheStampChangesWithEveryInputItHoldsAndNotWithAnotherStart()
    {
        var rules = Path.Combine(tmp, "mission_rules.json");
        File.WriteAllText(rules, "{}");
        state = New("stamp.db", Catalogue(["Harvest a Test Deer"]));
        var stamp = Stamp(state, rules);

        Assert.Equal(stamp, Stamp(New("stamp-again.db", Catalogue(["Harvest a Test Deer"])), rules));  // the same inputs on another start
        File.WriteAllText(rules, "{ }");
        Assert.NotEqual(stamp, Stamp(state, rules));  // the operator's file
        File.WriteAllText(rules, "{}");
        Assert.NotEqual(stamp, Stamp(state, rules, "True|False"));  // a setting
        Assert.NotEqual(stamp, Stamp(New("stamp-text.db", Catalogue(["Harvest a Test Fox"])), rules));  // the catalogue's text
    }

    [Fact]
    public void TestTheStampChangesWithTheBuildOfTheServerAndNotWithTheSameBuildAgain()
    {
        state = New("stamp-build.db", Catalogue(["Harvest a Test Deer"]));
        var stamp = Stamp(state);

        Assert.Equal(stamp, StartPasses.Stamp(state, null, Settings, StartPasses.Build));  // this assembly's own id, as a start reads it
        Assert.NotEqual(stamp, StartPasses.Stamp(state, null, Settings, "another-build"));  // a release that changed the code
    }

    [Fact]
    public void TestTheStampChangesWhenAnObjectiveIsReadDifferentlyAndTheCatalogueAndTheFileAreTheSame()
    {
        var catalogue = Catalogue(["Harvest a Test Deer"]);
        var rules = Path.Combine(tmp, "mission_rules.json");
        File.WriteAllText(rules, "{}");
        var plain = Stamp(New("read-plain.db", catalogue), rules);

        // the reader's output differs (the objective now asks for a carbine), nothing the stamp holds as text does: the file's bytes are the ones above, the objects are what the reader got
        var other = Stamp(New("read-other.db", catalogue, rules: Rules(("1/0", "harvest; species: Test Deer; weapon: Test Carbine"))), rules);

        Assert.NotEqual(plain, other);
    }

    [Fact]
    public void TestThePassesRunOnceAndAgainOnlyWhenTheStampChanged()
    {
        state = New("stamp-run.db", Catalogue(["Harvest a Test Deer"]));
        var cfg = new JsonObject { ["data_dir"] = tmp };

        Assert.True(StartPasses.RunIfChanged(state, tmp, cfg));  // no marker yet
        Assert.False(StartPasses.RunIfChanged(state, tmp, cfg));  // nothing changed
        cfg["spawn_named_animals"] = true;
        Assert.True(StartPasses.RunIfChanged(state, tmp, cfg));  // a setting did
        File.WriteAllText(Path.Combine(tmp, "mission_rules.json"), "{}");
        Assert.True(StartPasses.RunIfChanged(state, tmp, cfg));  // the rules file appeared
        File.WriteAllText(Path.Combine(tmp, "mission_areas.json"), "[]");
        Assert.True(StartPasses.RunIfChanged(state, tmp, cfg));  // the shapes file did
        Assert.False(StartPasses.RunIfChanged(state, tmp, cfg));
    }

    [Fact]
    public void TestTheRecountFixesAStoredHunterscoreAndTheMarkerComesAfterIt()
    {
        state = New("stamp-score.db", Catalogue(["Harvest a Test Deer"]));
        const long other = 4242;  // the recorded account (ME) keeps the recorded score: another account's is counted
        state.CreateAccount(other, "Other", "76561190000004242");
        using (var con = state.Store.Open())
        {
            con.Begin();
            con.Exec("UPDATE accounts SET account = json_set(account, '$.hunterscore', 12345) WHERE id = ?", other);
            con.Commit();
        }
        double Score()
        {
            using var con = state.Store.Open();
            return Convert.ToDouble(con.Scalar("SELECT json_extract(account, '$.hunterscore') FROM accounts WHERE id = ?", other));
        }
        Assert.Equal(12345, Score());
        var stamp = Stamp(state);

        StartPasses.Run(state, tmp, stamp);

        Assert.Equal(0, Score());  // no hunt: nothing counted
        Assert.True(StartPasses.Done(tmp, stamp));
    }
}
