using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The permitted ammunition of every species is the facts file's (#2247): the install's sample changes neither a kill's verdict nor the table the game is told.</summary>
public class AmmoTableTests : StateTestBase
{
    static readonly Facts F = Facts.Default;

    /// <summary>A sample as an install older than the event carries it: the facts file's lists, none for the two creatures. Made from the facts, so it proves only that the sample is not read
    /// (<see cref="TheTableIsTheListOfAnInstallsConnectSample"/> pins the rows).</summary>
    static JsonArray SampleTable()
    {
        var table = Told();
        (table[50], table[58]) = (new JsonArray(), new JsonArray());
        return table;
    }

    /// <summary>The facts' lists as a connect without add-ons tells them: the add-on animals have the highest ids.</summary>
    static JsonArray Told()
    {
        var table = F.AmmoTable();
        while (!F.HasSpecies(table.Count - 1, [])) table.RemoveAt(table.Count - 1);
        return table;
    }

    State Server(JsonNode? sample)
    {
        var connect = CONNECT;
        if (sample is null) connect.Remove("ethical");
        else connect["ethical"] = sample;
        return new State(Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".db"), Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: F);
    }

    [Theory]
    [InlineData("present")]
    [InlineData("empty")]
    [InlineData("missing")]
    [InlineData("another install's")]
    public void EverySpeciesAndAmmunitionPairIsJudgedByTheFactsWhateverTheSample(string sample)
    {
        var s = Server(sample switch
        {
            "present" => SampleTable(),
            "empty" => new JsonArray(),
            "missing" => null,
            _ => new JsonArray([.. Enumerable.Range(0, 59).Select(_ => (JsonNode?)new JsonArray(999999))]),
        });
        // the species no ammunition is judged for, by design: the dogs, the sasquatch and the Tyrannosaurus
        Assert.Equal([22, 31, 32, 48, 56], F.SpeciesAmmo.Where(r => r.Value.Length == 0).Select(r => r.Key).Order());
        var event_ = F.EventEthical("halloween_2026")!.Value;
        var silver = event_.Ammo.Select(a => Py.L(a)).ToArray();
        long[] all = [.. F.SpeciesAmmo.Values.SelectMany(a => a).Concat(silver).Append(999999).Distinct()];
        var wrong = new List<string>();
        // a non-typical id takes its typical species' list
        foreach (var (id, row) in Enumerable.Range(0, F.Animals.Length).Select(i => (i, i)).Append((100, 0)).Append((101, 1)).Append((106, 6)))
            foreach (var ammo in all)
            {
                var hit = new JsonObject { ["ammunition_id"] = ammo };
                var permitted = F.SpeciesAmmo[row];
                if ((s.AmmoCheck(hit, id, null, default) is null) != (permitted.Length == 0 || permitted.Contains(ammo)))
                    wrong.Add($"species {id}, ammunition {ammo}");
                // a possessed animal (and the event's creatures) permit the event's list only
                if (event_.Species.Contains(row) && (s.AmmoCheck(hit, id, null, new State.HuntRule("halloween_2026")) is null) != silver.Contains(ammo))
                    wrong.Add($"possessed species {id}, ammunition {ammo}");
            }
        Assert.Empty(wrong);
        // the game is told the same table: the sample's lists in their order, the creatures' silver added
        Assert.Equal(Told().ToJsonString(), Reply(s.ConnectReply(ME))["ethical"]!.ToJsonString());
    }

    [Fact]
    public void ASpeciesWithoutARowPermitsNothing()  // a gap in the file refuses, it never permits everything
    {
        var s = Server(SampleTable());
        foreach (var ammo in F.SpeciesAmmo.Values.SelectMany(a => a).Distinct())
            Assert.NotNull(s.AmmoCheck(new JsonObject { ["ammunition_id"] = ammo }, 99, null, default));
    }

    [Fact]
    public void TheInGameCatalogueShowsTheFactsListNotTheRecordedOne()
    {
        var app = APP;  // a catalogue recorded during the event: silver (962) permitted on normal animals
        app["species"] = new JsonArray([.. new long[] { 0, 100, 22, 99 }.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["name"] = "x", ["ethicalAmmo"] = new JsonArray(962) })]);
        var s = new State(Path.Combine(tmp, "catalogue.db"), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: F);
        var shown = JsonNode.Parse(s.ClientApplicationReply())!["species"]!.AsArray().Select(sp => sp!["ethicalAmmo"]!.AsArray().Select(a => Py.L(a)).ToArray()).ToList();
        Assert.Equal([F.SpeciesAmmo[0], F.SpeciesAmmo[0], [], []], shown);
    }

    /// <summary>The first 128 bits of the SHA-256 of `ethical` as compact JSON in the connect sample of a developer's install, taken when the rows were written: a changed or wrong id fails here, without game data in
    /// the repository. `check-facts` compares the sample of the install a server runs on.</summary>
    [Fact]
    public void TheTableIsTheListOfAnInstallsConnectSample() =>
        Assert.Equal("52ff13deaee1dec47b3c87d801dcad73", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Told().ToJsonString())), 0, 16));

    [Fact]
    public void EverySpeciesThatCanBeScoredHasARow()  // a species without a row must score nothing
    {
        Assert.Empty(F.Families.Keys.Concat(F.Variants.Keys).Select(id => id % 100).Where(id => !F.SpeciesAmmo.ContainsKey(id)));
    }
}
