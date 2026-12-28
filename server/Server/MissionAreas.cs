// The shapes of the places the game names: `mission_areas.json` beside the catalogue file (in `data_dir`). For some of its places the game never sends the event 101 that says the player
// entered, so a `place` condition also looks where the player stood (docs/server.md, "Mission areas"). The operator's data: the repository holds none of it.
// A bad entry stops the start with its number: nothing in the file is ignored.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    public const string MissionAreasFile = "mission_areas.json";

    /// <summary>Is the point (x, y, z in metres) in a shape? `y` is the height, null when the event has none.</summary>
    delegate bool Holds(double x, double? y, double z);

    // A name shared by several reserves needs no reserve in the file: the reserves lie at different coordinates, so a shape matches in its own only.
    readonly Dictionary<string, List<Holds>> missionAreas = [];  // by the place's name; a name with several shapes is all of them

    /// <summary>How many shapes the operator's file gives.</summary>
    public int MissionAreas => missionAreas.Values.Sum(a => a.Count);

    /// <summary>The places an objective asks for at a harvest, a spot or a clue. An arrival is met by the enter event only, whatever the shapes.</summary>
    static IEnumerable<string> PlacesOf(Objective o) => o.Rule.Kind == Kind.Arrive ? [] : (o.Rule.Tests ?? []).Select(t => t.Place).OfType<string>();

    /// <summary>Does an objective ask for a place at a harvest, a spot or a clue?</summary>
    public bool JudgesPlaces => missions.Values.Any(m => m.Objectives.Any(o => PlacesOf(o).Any()));

    /// <summary>The names of the shapes no such objective asks for, in order: a name written wrong is one.</summary>
    public string[] UnusedMissionAreas => [.. missionAreas.Keys.Except(missions.Values.SelectMany(m => m.Objectives).SelectMany(PlacesOf)).Order(StringComparer.Ordinal)];

    bool LacksShape(Objective o) => PlacesOf(o).Any(p => !missionAreas.ContainsKey(p));

    /// <summary>The file's list of shapes; `//` comments and trailing commas are allowed, a key twice is not. Not JSON or not a list: the start stops.</summary>
    public static JsonArray ReadMissionAreas(string path) => ReadRulesFile<JsonArray>(path, "a list of {\"define\", \"type\", ...} shapes");

    void LoadMissionAreas(JsonArray? file)
    {
        for (var i = 0; i < (file?.Count ?? 0); i++)
            try
            {
                var area = file![i] as JsonObject ?? throw new InvalidDataException("a shape is an object");
                if (area["define"] is not JsonValue define || !define.TryGetValue<string>(out var name) || !PlaceDefine.IsMatch(name))
                    throw new InvalidDataException("\"define\" is the place's name: capital letters, digits and _");
                if (!missionAreas.TryGetValue(name, out var shapes))
                    missionAreas[name] = shapes = [];
                shapes.Add(ShapeOf(area));
            }
            catch (InvalidDataException e)
            {
                throw new InvalidDataException($"{MissionAreasFile} shape {i + 1}: {e.Message}");
            }
    }

    /// <summary>A shape as the game's own list writes it: a `cube` between the corners `p1` and `p2`, a point on the lower side in it and one on the upper side not (`p1 &lt;= p &lt; p2` on each axis, the
    /// height too), or a `polygon` of `points` on the map, of any height.</summary>
    static Holds ShapeOf(JsonObject area)
    {
        static double[] Point(JsonNode? at, params string[] axes) =>
            at is JsonObject o && o.Count == axes.Length && axes.All(a => NumOf(o, a) is { } n && double.IsFinite(n)) ? [.. axes.Select(a => Py.D(o[a]))]
                : throw new InvalidDataException($"a point is {{{string.Join(", ", axes.Select(a => $"\"{a}\": <metres>"))}}}");
        var type = area["type"] is JsonValue v && v.TryGetValue<string>(out var word) ? word : null;
        if (type == "cube" && area.Count == 4)
        {
            var (low, high) = (Point(area["p1"], "x", "y", "z"), Point(area["p2"], "x", "y", "z"));
            if (low.Zip(high).Any(c => c.First >= c.Second))
                throw new InvalidDataException("p1 is the lower corner on every axis, p2 the upper one");
            return (x, y, z) => x >= low[0] && x < high[0] && y >= low[1] && y < high[1] && z >= low[2] && z < high[2];  // no height: never in a box
        }
        if (type == "polygon" && area.Count == 3 && area["points"] is JsonArray { Count: >= 3 } list)
        {
            var points = list.Select(p => Point(p, "x", "z")).ToArray();
            return (x, _, z) =>
            {
                var inside = false;  // how many edges a line from the point to the east crosses: odd is inside
                for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
                    if (points[i][1] > z != points[j][1] > z && x < points[i][0] + (points[j][0] - points[i][0]) * (z - points[i][1]) / (points[j][1] - points[i][1]))
                        inside = !inside;
                return inside;
            };
        }
        throw new InvalidDataException("a shape has \"define\", \"type\" and, for a \"cube\", \"p1\" and \"p2\", for a \"polygon\", \"points\" (3 or more), and nothing else");
    }
}
