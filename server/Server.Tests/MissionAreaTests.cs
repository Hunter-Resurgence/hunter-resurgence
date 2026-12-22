using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The operator's `mission_areas.json` (#2122): a place the game sends no enter event for is judged by where the player stood at the killing hit. Invented places, shapes and events.</summary>
public class MissionAreaTests : MissionTestBase
{
    const string Marsh = "TEST_MARSH";
    const string Box = """{"define": "TEST_MARSH", "type": "cube", "p1": {"x": 100, "y": 10, "z": 200}, "p2": {"x": 200, "y": 50, "z": 300}}""";

    static JsonArray Areas(params string[] shapes) => JsonNode.Parse("[" + string.Join(",", shapes) + "]")!.AsArray();

    /// <summary>A mission to harvest a deer in the marsh, active, in a hunt.</summary>
    void Start(string file, JsonArray? areas)
    {
        state = Marshes(file, areas);
        ActivateAll();
        Launch();
    }

    State Marshes(string file, JsonArray? areas) => New(file, Catalogue(["Harvest a Test Deer in the marsh"]), rules: Rules(("1/0", $"harvest; species: Test Deer; place: {Marsh}")), areas: areas);

    /// <summary>The same events with the player at this place in each hit, spot and clue (null: the event has no such key).</summary>
    static JsonNode[] At(JsonNode[] events, double? x, double? y, double? z)
    {
        foreach (var e in events.Where(e => (int)e["event"]! is 1 or 11 or 12))
            foreach (var (key, value) in new[] { ("player_x", x), ("player_y", y), ("player_z", z) })
                if (value is { } v)
                    e[key] = v;
        return events;
    }

    static JsonNode[] Inside(int individual) => At(Shot(individual), 150, 20, 250);
    static JsonNode[] Outside(int individual) => At(Shot(individual), 250, 20, 250);

    [Theory]
    [InlineData(150.0, 20.0, 250.0, true)]
    [InlineData(100.0, 10.0, 200.0, true)]  // the lower corner is in the box
    [InlineData(200.0, 20.0, 250.0, false)]  // the upper side of each axis is not
    [InlineData(150.0, 50.0, 250.0, false)]
    [InlineData(150.0, 20.0, 300.0, false)]
    [InlineData(99.0, 20.0, 250.0, false)]
    [InlineData(150.0, 9.0, 250.0, false)]  // below it: a valley under the area
    [InlineData(150.0, 20.0, 199.0, false)]
    [InlineData(150.0, null, 250.0, false)]  // no height: nothing says it is in the box
    [InlineData(null, 20.0, 250.0, false)]
    [InlineData(null, null, null, false)]
    public void TestWithNoEnterEventThePositionAtTheKillingHitDecides(double? x, double? y, double? z, bool counts)
    {
        Start("box.db", Areas(Box));
        Hb(At(Shot(1), x, y, z));
        Assert.Equal(counts ? "1" : "", Completed());
    }

    [Fact]
    public void TestWithoutTheFileOrTheShapeOnlyTheEnterEventCounts()
    {
        Start("no-file.db", null);
        Hb(Inside(1));
        Assert.Equal("", Completed());
        Start("no-shape.db", Areas(Box.Replace(Marsh, "TEST_OTHER_MARSH")));
        Hb(Inside(1));
        Assert.Equal("", Completed());
        Hb([Enter(Marsh), .. Inside(2)]);
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestTheLastHitOnTheAnimalIsTheKillingHit()
    {
        Start("hits.db", Areas(Box));
        var left = Shot(1, hits: 2);  // wounded in the marsh, killed outside
        At([left[1]], 150, 20, 250);
        At([left[2]], 250, 20, 250);
        Hb(left);
        Hb(Inside(2)[..^1]);  // another animal's hit in the marsh, its harvest not made
        Hb(Outside(3));
        var found = Shot(4);  // a harvest without a hit of the player's own (another player's kill)
        Hb(found[0], found[^1]);
        Assert.Equal("", Completed());
        var right = Shot(5, hits: 2);  // wounded outside, killed in the marsh
        At([right[1]], 250, 20, 250);
        At([right[2]], 150, 20, 250);
        Hb(right);
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestAnEnterEventInTheHuntDecidesBeforeThePosition()
    {
        Start("left.db", Areas(Box));
        Hb([Enter(Marsh), Enter(Marsh, "leave"), .. Inside(1)]);  // the game tells of the place and says the player had left it
        Assert.Equal("", Completed());
        Hb([Enter(Marsh), .. Outside(2)]);  // it says the player is in it, whatever the shape
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestALeaveWithoutAnEnterAndTheHuntBeforeLeaveThePositionToDecide()
    {
        Start("leave.db", Areas(Box));
        Hb([Enter(Marsh), Enter(Marsh, "leave")]);
        Launch();  // the enter was in the hunt before
        Hb([Enter(Marsh, "leave"), .. Outside(1)]);
        Assert.Equal("", Completed());
        Hb(Inside(2));
        Assert.Equal("1", Completed());
    }

    [Fact]
    public void TestAPolygonHasNoHeightAndANameWithTwoShapesIsBoth()
    {
        const string Hook = """{"define": "TEST_MARSH", "type": "polygon", "points": [{"x": 1000, "z": 0}, {"x": 1100, "z": 0}, {"x": 1100, "z": 100}, {"x": 1050, "z": 20}, {"x": 1000, "z": 100}]}""";
        foreach (var (n, x, z, counts) in new[] { (1, 1010.0, 50.0, true), (2, 1050.0, 50.0, false), (3, 1100.0, 50.0, false), (4, 1000.0, 0.0, true), (5, 1050.0, 101.0, false), (6, 150.0, 250.0, true) })  // 2: in the notch; 6: the box
        {
            Start($"polygon-{n}.db", Areas(Hook, Box));
            Assert.Equal(2, state.MissionAreas);
            Hb(At(Shot(1), x, n == 6 ? 20 : null, z));
            Assert.Equal(counts ? "1" : "", Completed());
        }
    }

    [Fact]
    public void TestASpotAndAClueAreJudgedByThePlayersPlaceAtTheEventItself()
    {
        state = New("spot.db", Catalogue(["Spot a Test Deer in the marsh", "Find a Test Deer track in the marsh"]),
            rules: Rules(("1/0", $"spot; species: Test Deer; place: {Marsh}"), ("2/0", $"track; species: Test Deer; clues: footprints x1; place: {Marsh}")), areas: Areas(Box));
        ActivateAll();
        Launch();
        Hb(Inside(1)[..^1]);  // a hit in the marsh is not where the next spot is made
        Hb(At(Spot(1), 250, 20, 250));
        Hb(At(Clue(2, 2), 250, 20, 250));
        Assert.Equal("", Completed());
        Hb(At(Spot(3), 150, 20, 250));
        Hb(At(Clue(4, 2), 150, 20, 250));
        Assert.Equal("1,2", Completed());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TestTheStartFinishesAStoredHarvestInTheShapeOnceAndNothingTakesItAway()
    {
        Start("recheck.db", null);
        Hb(Outside(1));
        Hb(Inside(2));
        Hb([Enter(Marsh), Enter(Marsh, "leave")]);  // an enter after the kill changes nothing about it
        Assert.Equal("", Completed());
        Assert.Equal(0, Marshes("recheck.db", null).ConfirmMissions());  // without the file the check finds nothing

        var later = Marshes("recheck.db", Areas(Box));
        var gm = Gm(later);
        Assert.StartsWith("would finish 1 objectives in 1 accounts, complete 1 missions and pay 10 gm$", later.RecheckMissions().Last());
        Assert.Equal(1, later.ConfirmMissions());
        Assert.Equal(("1", gm + 10), (Completed(of: later), Gm(later)));
        Assert.Equal(0, later.ConfirmMissions());
        Assert.StartsWith("would finish 0 objectives in 0 accounts", later.RecheckMissions().Last());
        Assert.StartsWith("would reopen 0 objectives in 0 missions", later.RollbackMissions(apply: false).Last());  // the same shapes confirm it

        var without = Marshes("recheck.db", null);  // a start that lost the file
        Assert.Equal(0, without.ConfirmMissions());
        Assert.Equal(("1", gm + 10), (Completed(of: without), Gm(without)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TestTheStartLeavesAStoredHarvestOutsideTheShapeOpen()
    {
        Start("outside.db", null);
        Hb(Outside(1));
        Hb(Shot(2));  // no position
        var later = Marshes("outside.db", Areas(Box));
        Assert.Equal(0, later.ConfirmMissions());
        Assert.Equal("", Completed(of: later));
    }

    [Fact]
    public void TestAShapeThatIsNoShapeStopsTheStartWithItsNumber()
    {
        const string Keys = "a shape has \"define\", \"type\" and", Define = "\"define\" is the place's name", Point = "a point is {";
        foreach (var (shape, says) in new[]
        {
            ("7", "a shape is an object"),
            (Box.Replace("TEST_MARSH", "the marsh"), Define),
            (Box.Replace("\"TEST_MARSH\"", "5"), Define),
            (Box.Replace("cube", "sphere"), Keys),
            (Box.Replace("\"type\"", "\"note\": 1, \"type\""), Keys),
            (Box.Replace("\"y\": 10, ", ""), Point),
            (Box.Replace("\"x\": 100", "\"x\": \"100\""), Point),
            (Box.Replace("\"x\": 100", "\"x\": 200"), "p1 is the lower corner"),
            ("""{"define": "TEST_MARSH", "type": "polygon", "points": [{"x": 0, "z": 0}, {"x": 1, "z": 1}]}""", Keys),
            ("""{"define": "TEST_MARSH", "type": "polygon", "points": [{"x": 0, "z": 0}, {"x": 1, "z": 1}, {"x": 1}]}""", Point),
        })
            Assert.StartsWith($"mission_areas.json shape 2: {says}", Assert.Throws<InvalidDataException>(() => Marshes("bad.db", Areas(Box, shape))).Message);
        var file = Path.Combine(tmp, "mission_areas.json");
        foreach (var bad in new[] { "{}", "null", "[1,", "[{\"define\": \"A\", \"define\": \"B\"}]" })
        {
            File.WriteAllText(file, bad);
            Assert.StartsWith(file, Assert.Throws<InvalidDataException>(() => State.ReadMissionAreas(file)).Message);
        }
        File.WriteAllText(file, "[\n  // where it comes from\n  " + Box + ",\n]");
        Assert.Single(State.ReadMissionAreas(file));
    }
}
