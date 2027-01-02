using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The shipped Christmas daily missions that #2561 made easier: what meets each and what just misses, and a player who has one open when the text changes.</summary>
public class ChristmasDailyTests : MissionTestBase
{
    const int Hirschfelden = 5, Hemmeldal = 6, ValDesBois = 8, Whiterime = 10;
    const int Moose = 8, Roe = 11, RedFox = 14, Reindeer = 18, Lynx = 49;
    const int Call = 9, Tracks = 2, Droppings = 1;

    // coats of the event's content: the red fox's Hearth, Evergreen, Solstice and a rare one (a Grey Solstice), and the rime moose
    const int Hearth = 87, Evergreen = 88, Solstice = 89, GreySolstice = 100, Rime = 92;

    int individual = 100;

    JsonNode[] Spotted(int species, int gender = 0, int coat = 0) => Spot(++individual, species, gender, texture: coat);

    JsonNode[] Track(int trackType, int species) => Clue(++individual, trackType, species);

    JsonNode[] Harvested(int species, int gender = 0, int coat = 0) => Shot(++individual, species: species, gender: gender, texture: coat);

    /// <summary>The shipped facts with this template alone, on every day of the cycle; `before`: its objectives as they were.</summary>
    static Facts FactsWith(long template, string[]? before = null)
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")))!;
        var daily = root["daily_missions"]!;
        var one = daily["templates"]!.AsArray().Single(t => (long)t!["id"]! == template)!.DeepClone();
        if (before is not null)
            one["objectives"] = new JsonArray([.. before.Select(o => (JsonNode?)o)]);
        daily["templates"] = new JsonArray(one);
        daily["cycle"] = new JsonArray(one["difficulty"]!.DeepClone());
        return Facts.Parse(root.ToJsonString());
    }

    /// <summary>A server on a day of the event, the account's game reporting the event's content.</summary>
    void Start(Facts facts)
    {
        var app = APP;
        foreach (var (id, name) in new[] { (Moose, "Moose"), (Roe, "Roe Deer"), (RedFox, "Red Fox"), (Reindeer, "Reindeer"), (Lynx, "Eurasian Lynx") })
            app["species"]!.AsArray().Add(O($$"""{"id": {{id}}, "name": "{{name}}", "define": "{{name.ToUpperInvariant().Replace(' ', '_')}}"}"""));
        foreach (var (id, name) in new[] { (Hirschfelden, "Hirschfelden"), (Hemmeldal, "Hemmeldal"), (ValDesBois, "Val-des-Bois"), (Whiterime, "Whiterime Ridge") })
            app["reserves"]!.AsArray().Add(O($$"""{"id": {{id}}, "name": "{{name}}"}"""));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: facts,
                          seasonal: new("christmas", "CHRISTMAS", [Hirschfelden], new(2026, 12, 20, 13, 0, 0, TimeSpan.Zero), new(2027, 1, 10, 23, 0, 0, TimeSpan.Zero)));
        state.Clock = () => new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        state.SetSpeciesContent(ME, state.Store.CreateToken(ME, launch: "launch"), true);
    }

    JsonNode Today() => Reply(state.DailyCalendarReply(ME)!)["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!;

    JsonNode[] Objectives() => [.. JsonNode.Parse((string)Today()["objectives"]!)!.AsArray().Select(o => o!["objective_data"]!)];

    bool[] Done() => [.. Objectives().Select(o => o["completed"] is not null)];

    /// <summary>Is the one-objective template met by these events in a hunt on the reserve?</summary>
    bool Meets(long template, int reserve, JsonNode[] events)
    {
        Start(FactsWith(template));
        Assert.Equal(template, (long)Today()["mission"]!["id"]!);
        Launch(reserve);
        Hb(events);
        return Done().Single();
    }

    [Theory]
    [InlineData(Tracks, RedFox, true)]
    [InlineData(Droppings, RedFox, true)]
    [InlineData(Call, RedFox, true)]
    [InlineData(Tracks, Reindeer, false)]
    public void TestFoxSignsTakesAnyClueOfARedFox(int trackType, int species, bool met) => Assert.Equal(met, Meets(2106, Hemmeldal, Track(trackType, species)));

    [Theory]
    [InlineData(Hemmeldal, Tracks, Lynx, true)]
    [InlineData(Hemmeldal, Droppings, Lynx, true)]
    [InlineData(Hemmeldal, Call, Lynx, true)]
    [InlineData(Hemmeldal, null, Lynx, true)]  // a spot
    [InlineData(Hemmeldal, Tracks, RedFox, false)]
    [InlineData(Hemmeldal, null, RedFox, false)]
    [InlineData(ValDesBois, Tracks, Lynx, false)]
    [InlineData(ValDesBois, null, Lynx, false)]
    public void TestCatEyesTakesAClueOfALynxOrASpot(int reserve, int? trackType, int species, bool met) => Assert.Equal(met, Meets(2107, reserve, trackType is { } type ? Track(type, species) : Spotted(species)));

    [Theory]
    [InlineData(2112, Hemmeldal, Hearth, true)]
    [InlineData(2112, Hemmeldal, Evergreen, true)]
    [InlineData(2112, Hemmeldal, GreySolstice, true)]
    [InlineData(2112, Hemmeldal, 0, false)]  // a common coat
    [InlineData(2112, ValDesBois, Hearth, false)]
    [InlineData(2129, ValDesBois, Solstice, true)]
    [InlineData(2129, ValDesBois, Hearth, true)]
    [InlineData(2129, ValDesBois, 12, false)]  // a grey fox without a Christmas coat
    [InlineData(2129, Hemmeldal, Solstice, false)]
    public void TestAChristmasRedFoxIsOneInAnyChristmasCoat(long template, int reserve, int coat, bool met) => Assert.Equal(met, Meets(template, reserve, Spotted(RedFox, coat: coat)));

    [Theory]
    [InlineData(Roe, 0, true)]
    [InlineData(Roe, 1, true)]
    [InlineData(Moose, 0, false)]
    public void TestWinterRoeTakesAnyRoeDeer(int species, int gender, bool met) => Assert.Equal(met, Meets(2128, Hirschfelden, Spotted(species, gender)));

    [Theory]
    [InlineData(Hemmeldal, Rime, true)]
    [InlineData(Whiterime, Rime, true)]
    [InlineData(Hemmeldal, 0, false)]
    public void TestFrostedMooseTakesARimeMooseOnAnyMap(int reserve, int coat, bool met) => Assert.Equal(met, Meets(2130, reserve, Spotted(Moose, coat: coat)));

    [Theory]
    [InlineData(2130, "Hemmeldal, Whiterime Ridge")]  // moose also live on Redfeather Falls, where no event moose is placed
    [InlineData(2134, "Hirschfelden, Hemmeldal, Val-des-Bois, Bushrangers Run")]  // the Christmas coats are on every red fox reserve
    public void TestTheReservesLineOfACoatMissionNamesOnlyReservesWithTheCoat(long template, string reserves)
    {
        Start(FactsWith(template));
        Assert.Equal(reserves, (string)Today()["mission"]!["reserves"]!);
    }

    [Fact]
    public void TestTheFoxInTheHatTakesAnyChristmasFoxBetweenTheCallAndTheHarvest()
    {
        Start(FactsWith(2117));
        Today();
        Launch(Hemmeldal);
        Hb([.. Track(Call, RedFox), .. Spotted(RedFox)]);
        Assert.Equal([true, false, false], Done());
        Hb([.. Spotted(RedFox, coat: Hearth), .. Harvested(RedFox)]);
        Assert.Equal([true, true, true], Done());
    }

    [Fact]
    public void TestWinterBuckTakesAnyMaleRoeDeer()
    {
        Start(FactsWith(2133));
        Today();
        Launch(ValDesBois);
        Hb(Spotted(Roe, gender: 1));
        Assert.Equal([false, false], Done());
        Hb([.. Spotted(Roe), .. Harvested(Roe)]);
        Assert.Equal([true, true], Done());
    }

    [Fact]
    public void TestChristmasNightTakesAnyChristmasFoxAndAnyFoxHarvestedOnAnyMap()
    {
        Start(FactsWith(2134));
        Today();
        Launch(ValDesBois);
        Hb([.. Spotted(RedFox), .. Harvested(RedFox)]);
        Assert.Equal([false, false], Done());
        Hb(Spotted(RedFox, coat: Evergreen));
        Launch(Hemmeldal);
        Hb(Harvested(RedFox));
        Assert.Equal([true, true], Done());
    }

    [Fact]
    public void TestCatEyesDoesNotTakeALynxThatOnlyCameNear() => Assert.False(Meets(2107, Hemmeldal, [Spotted(Lynx)[0]]));

    [Theory]
    [InlineData("Harvest a Eurasian Lynx in Hemmeldal, or spot one")]
    [InlineData("Identify 2 clues of a Eurasian Lynx, or spot one, in Hemmeldal")]
    public void TestOrSpotOneOnAHarvestOrACountIsNotUnderstood(string title)
    {
        Start(FactsWith(2107, [title]));
        Today();
        Launch(Hemmeldal);
        Hb([.. Track(Tracks, Lynx), .. Spotted(Lynx), .. Harvested(Lynx)]);
        Assert.False(Done().Single());
    }

    /// <summary>A mission begun under the old text keeps what was done, reads the new text and finishes by it.</summary>
    [Theory]
    [InlineData(2107, Hemmeldal, "Spot a Eurasian Lynx in Hemmeldal")]
    [InlineData(2117, Hemmeldal, "ID an audio clue from a Red Fox in Hemmeldal|Then spot an Evergreen Red Fox in Hemmeldal|Then harvest a Red Fox in Hemmeldal")]
    [InlineData(2133, ValDesBois, "Spot a Snowy Spruce Roe Deer in Val-des-Bois|Then harvest a male Roe Deer in Val-des-Bois")]
    [InlineData(2134, Hirschfelden, "Spot a Solstice Red Fox in Hirschfelden|Then harvest a Red Fox in Hirschfelden")]
    public void TestAMissionOpenWhenItsTextChangedKeepsItsProgressAndCanBeFinished(long template, int reserve, string before)
    {
        Start(FactsWith(template, before.Split('|')));
        Today();
        Launch(reserve);
        if (template != 2107)  // its one objective: nothing is done before the change
        {
            Hb(template switch { 2117 => Track(Call, RedFox), 2133 => Spotted(Roe, coat: 94), _ => Spotted(RedFox, coat: Solstice) });
            Assert.True(Done()[0]);
        }

        Start(FactsWith(template));  // the new version on the same database, the same day
        Assert.Equal(template, (long)Today()["mission"]!["id"]!);
        Assert.Equal(template != 2107, Done()[0]);
        Assert.Contains(false, Done());
        Launch(reserve);
        Hb(template switch
        {
            2107 => Track(Tracks, Lynx),
            2117 => [.. Spotted(RedFox, coat: Hearth), .. Harvested(RedFox)],
            2133 => Harvested(Roe),
            _ => Harvested(RedFox),
        });
        Assert.All(Done(), Assert.True);
    }
}
