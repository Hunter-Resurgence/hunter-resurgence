using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.Data.Sqlite;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

// Test classes run in parallel (one collection per class). A test that sets process-wide state (an environment variable, the current directory, the console,
// Scoring's config) is in this collection instead: xUnit runs it alone, after all the parallel ones, and it puts back what it changed. A test that only reads the lines its own
// code writes (a direct call, not a request to a `Loopback` server) does not need it: `ConsoleLines` captures the lines of the calling test alone.
[CollectionDefinition("ProcessState", DisableParallelization = true)]
public sealed class ProcessStateCollection;

/// <summary>`Console.Out` for the whole run: a line goes to the console the run started with, unless the writing test has a capture open (`Fixtures.ConsoleLines`), which then takes it. The test is
/// found by its execution context, which the tasks it starts inherit. A `Loopback` server's request threads do not inherit it: their lines go to the real console, never into a capture, so a test
/// that reads what a server writes swaps `Console.Out` and is in `ProcessState`. A parallel test's lines never reach another test's capture.</summary>
sealed class ConsoleRouter(TextWriter real) : TextWriter
{
    /// <summary>A test's capture: its lines while one is open.</summary>
    internal sealed class Sink
    {
        StringBuilder? lines;
        public void Open() { lock (this) lines = new(); }
        public string Close() { lock (this) { var text = lines!.ToString(); lines = null; return text; } }
        public bool TryAdd(string? text) { lock (this) { lines?.Append(text); return lines is not null; } }
    }

    /// <summary>The calling test's capture, made by its first `ConsoleText`.</summary>
    internal static readonly AsyncLocal<Sink?> Slot = new();

    /// <summary>How many routers were put in place: one for the run, however often `PinScoring` runs.</summary>
    internal static int Installed;

    /// <summary>Put the router in place, once for the run (a second one would write every line through the first).</summary>
    internal static void Install()
    {
        if (Interlocked.Exchange(ref Installed, 1) == 0)
            Console.SetOut(new ConsoleRouter(Console.Out));
    }

    void Out(string? text)
    {
        if (Slot.Value?.TryAdd(text) != true)
            real.Write(text);
    }

    public override Encoding Encoding => real.Encoding;
    public override void Write(char value) => Out(value.ToString());
    public override void Write(string? value) => Out(value);
    public override void Write(char[] buffer, int index, int count) => Out(new string(buffer, index, count));
    public override void Write(ReadOnlySpan<char> buffer) => Out(new string(buffer));
    public override void WriteLine() => Out(NewLine);
    public override void WriteLine(string? value) => Out(value + NewLine);
    public override void WriteLine(ReadOnlySpan<char> buffer) => Out(new string(buffer) + NewLine);
    public override void Flush() => real.Flush();
}

/// <summary>Player-state test fixtures; fresh nodes on every access (a node has one parent).</summary>
public static class Fixtures
{
    public const string BASE = "https://gameserver.test";
    public const string ICON = "https://static.test/icon.png";
    public const long ME = 7;  // the user id of CONNECT's account: the local account of a State built from it

    /// <summary>The least the game's photo upload takes (<see cref="State.UploadReply"/>): a JPEG's start, a baseline frame of `width` x `height`, `fill` as its scan and its end. `fill` tells two pictures apart.</summary>
    public static byte[] PhotoJpeg(int width = 640, int height = 480, byte fill = 0) =>
        [0xFF, 0xD8, 0xFF, 0xC0, 0, 17, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1, fill, 0xFF, 0xD9];

    /// <summary>A settings.json of <paramref name="json"/>'s keys and, where it lacks them, the least the start's check needs (the two required hosts, `install_dir`, a listener): a file <see cref="GmBonusWatch"/> reads whole.
    /// Text that is no JSON object is kept as it is (a wrong file).</summary>
    public static string SettingsJson(string json)
    {
        JsonObject o;
        try { if (JsonNode.Parse(json) is JsonObject parsed) o = parsed; else return json; }
        catch (System.Text.Json.JsonException) { return json; }
        foreach (var (key, value) in new JsonObject { ["web_host"] = "site.test", ["game_web_host"] = "gameserver.test", ["install_dir"] = ".", ["listeners"] = new JsonArray(new JsonObject { ["address"] = "127.0.0.1", ["port"] = 80 }) })
            if (!o.ContainsKey(key)) o[key] = value!.DeepClone();
        return o.ToJsonString();
    }

    /// <summary>Scoring's config is process-wide: pinned here once for every test class, so no test reads files and the parallel ones only read it.</summary>
    [ModuleInitializer]
    internal static void PinScoring()
    {
        Scoring.StaticHost = "static.test";
        Scoring.OwnLogo = "testlogo";
        Scoring.Variants = new() { [1] = (30, 260, 1.1), [6] = (15, 200, 1.2), [101] = (70, 355, 1.5), [17] = (600, 1800, 0.9), [40] = (15, 450, 1.3), [54] = (25, 180, 1.1) };
        ConsoleRouter.Install();
    }

    /// <summary>Delete a test folder: the pooled connections to its database files go first, or Windows keeps them locked.</summary>
    public static void DeleteDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(dir, true);
    }

    /// <summary>What the calling test's own code (and the tasks it starts) writes to the console while `act` runs; other tests' lines are not in it. A `Loopback` server's lines are not either, so an
    /// empty capture fails the test: a check that a line is absent would pass without having looked. `mayBeEmpty`: the test calls the code directly (no server) and asserts that a line is absent.</summary>
    public static string ConsoleText(Action act, bool mayBeEmpty = false)
    {
        var sink = ConsoleRouter.Slot.Value ??= new();
        string text;
        sink.Open();
        try { act(); }
        finally { text = sink.Close(); }
        return text.Length > 0 || mayBeEmpty ? text : throw new InvalidOperationException("the capture holds no line: what a Loopback server writes never reaches it (a test of those lines swaps Console.Out and is in the \"ProcessState\" collection)");
    }

    public static List<string> ConsoleLines(Action act, bool mayBeEmpty = false) => Lines(ConsoleText(act, mayBeEmpty));

    static List<string> Lines(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'))];

    public static JsonObject TEST_LURE => O("""
        {"id": 19, "name": "Test Lure", "description": "Draws deer.", "define": "TEST_LURE",
         "type": 4, "group": 13, "cat": 4, "client_type": 4, "image": "caller_test_lure", "variationname": null,
         "units": null, "fit": {}, "inventory": {"slots": [0, 1, 11], "capacity": 0, "weight": 500},
         "price": 170, "silver_price": 1900, "notbuyable": 0}
        """);

    public static JsonObject APP
    {
        get
        {
            var app = O("""
                {"species": [{"id": 0, "name": "Test Dog", "define": "DOG"}, {"id": 58, "name": "Test Dog 2", "define": "DOG_02"}, {"id": 59, "name": "Test Dog 3", "define": "DOG_03"}, {"id": 56, "name": "Test Wolf", "define": "WOLF"}, {"id": 1, "name": "Test Deer (Typical)", "define": "MULE_DEER"},
                             {"id": 17, "name": "Test Rabbit", "define": "COTTONTAIL_RABBIT"}, {"id": 31, "name": "Werewolf", "define": "SASQUATCH"}, {"id": 50, "name": "Werewolf", "define": "WEREWOLF"}],
                 "items": [{"id": 5, "name": "Test Rifle"}, {"id": 2, "name": "Test Scope"},
                           {"id": 10, "name": "Test Bullet", "sponsor_image": "testbrand_logo.jpg"},
                           {"id": 14, "name": "Test Shot A", "fit": {}, "inventory": {"slots": [0, 1, 8], "capacity": 0, "weight": 1}}, {"id": 241, "name": "Test Shot B"},
                           {"id": 700, "name": "Test Hound", "cat": 12, "type": 25}, {"id": 701, "name": "Test Collar", "cat": 12, "type": 26},
                           {"id": 501, "name": "Test Retriever", "variationname": "Black", "cat": 12, "type": 25}],
                 "reserves": [{"id": 2, "name": "Test Reserve"}],
                 "locations": [{"id": 101, "pos": {"y": 150, "x": -6420, "z": 3310}, "type": "LODGE", "reserve": 2}]}
                """);
            app["tutorials"] = JsonNode.Parse("""
                [{"id": 1, "name": "Test One", "reserve_id": 2, "url": "https://files.test/one.scn", "crc32": 1, "x": -1010, "y": 11, "z": 1020, "is_demo": 0},
                 {"id": 2, "name": "Test Two", "reserve_id": 4, "url": "https://files.test/two.scn", "crc32": 2, "x": -2020, "y": 12, "z": -2030, "is_demo": 0},
                 {"id": 3, "name": "Test Three", "reserve_id": 1, "url": "https://files.test/three.scn", "crc32": 3, "x": -3030.5, "y": 13.25, "z": 3040.75, "is_demo": 0},
                 {"id": 4, "name": "Test Four", "reserve_id": 10, "url": "https://files.test/four.scn", "crc32": 4, "x": -4040.5, "y": 14.5, "z": -4050.25, "is_demo": 0},
                 {"id": 5, "name": "Test Five", "reserve_id": 2, "url": "https://files.test/five.scn", "crc32": 5, "x": -5050.75, "y": 15.5, "z": 5060.5, "is_demo": 0}]
                """);
            app["items"]!.AsArray().Add(TEST_LURE);
            return app;
        }
    }

    /// <summary>A `store_sales` list of one fixed sale that runs for ever: `percent` off the em$ price of item `item` (or in `currencies`, a JSON list), as `settings.json` has it.</summary>
    public static JsonArray SALES(long item, int percent, string currencies = "[\"em\"]") => (JsonArray)JsonNode.Parse(
        $$"""[{"name": "Test sale", "from": "2020-01-01T00:00:00Z", "until": "2100-01-01T00:00:00Z", "percent": {{percent}}, "currencies": {{currencies}}, "items": [{{item}}]}]""")!;

    public static JsonObject LOCALE => O("""
        {"pose_stand": "Standing", "pose_crouch": "Crouching", "pose_prone": "Prone",
         "animal_state_sleeping": "Sleeping", "animal_state_lying_down": "Lying down", "animal_state_idle": "Idle",
         "animal_body_part_head": "Head", "animal_body_part_neck": "Neck", "animal_body_part_body": "Body",
         "animal_organ_heart": "Heart",
         "animal_organ_rightlung": "Right Lung", "animal_organ_shoulder_blade": "Shoulder Blade",
         "animal_organ_skull": "Skull", "animal_texture_common": "Common",
         "animal_texture_albino": "Albino", "animal_texture_tset13_evergreen": "Cross Evergreen"}
        """);

    public static Dictionary<long, string> TEXTURES => new() { [2] = "albino", [4] = "tset13_evergreen", [6] = "tset6_blonde" };

    static readonly Lazy<string> shippedFacts = new(() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "facts", "facts.json")));

    public static Facts FactsNotJudgingAmmo(string json)  // synthetic facts for a test of something else: `no_rule` for every species they have no row for, else its kills are refused for that gap
    {
        var root = JsonNode.Parse(json)!.AsObject();
        if (root["species_rules"] is not JsonObject rows)
            root["species_rules"] = rows = new JsonObject();
        foreach (var species in Facts.Default.SpeciesAmmo.Keys)
            if (!rows.ContainsKey(species.ToString()))
                rows[species.ToString()] = new JsonObject { ["no_rule"] = "test" };
        return Facts.Parse(root.ToJsonString());
    }

    /// <summary>The shipped facts, or <paramref name="json"/>, with the permitted ammunition of <paramref name="connect"/>'s `ethical`, for a test that judges by lists of its own (a server takes none from the
    /// sample, #2247): a list per species id, an empty one no rule; an event creature the lists lack keeps the file's row.</summary>
    public static Facts FactsWithLists(JsonObject connect, string? json = null)
    {
        var root = JsonNode.Parse(json ?? shippedFacts.Value)!.AsObject();
        if (root["species_rules"] is not JsonObject rows)
            root["species_rules"] = rows = new JsonObject();
        var lists = connect["ethical"] as JsonArray ?? [];
        var species = Math.Max(lists.Count, (root["animals"] as JsonArray)?.Count ?? 0);
        for (var i = 0; i < species; i++)
            if (i < lists.Count && lists[i] is JsonArray { Count: > 0 } list)
                rows[i.ToString()] = new JsonObject { ["ammo"] = list.DeepClone() };
            else if (i is not (50 or 58) && Facts.Default.HasSpecies(i, []))  // the event creatures and the add-on animals keep the file's rows
                rows[i.ToString()] = new JsonObject { ["no_rule"] = "test" };
        return Facts.Parse(root.ToJsonString());
    }

    public static JsonObject CONNECT
    {
        get
        {
            var connect = O("""
                {"err": 0, "inventory": {
                    "items": [{"item_id": 512, "slot": 0, "guid": "100", "metadata": {}, "units": null},
                              {"item_id": 10, "slot": 1, "guid": "200", "metadata": {}, "units": 10}],
                    "infos": [{"item_id": 10, "units": 10}, {"item_id": 512, "units": null}],
                    "active_services": {}},
                 "expedition": {"expedition_id": 730218845, "lodge": 100, "x": -9150.0, "y": 140.0, "z": 4875.0},
                 "account": {"handle": "hunter", "user_id": 7, "gender": 0, "avatar_url": "https://avatar.test/256/1.png"},
                 "wallet": {"em": 182.0, "gm": 33.0},
                 "dog_skills": [{"id": 1, "lvl": 1, "xp": 0, "unlocks": [{"type": "loyalty", "skill": "DOG_SKILL_LOYALTY_ONE"}]},
                                {"id": 2, "lvl": 2, "xp": 100, "unlocks": [{"type": "pointing", "skill": "DOG_SKILL_POINT_TWO"}, {"type": "trophy", "define": "RIBBON"}]},
                                {"id": 3, "lvl": 3, "xp": 300, "unlocks": [{"type": "rewards", "data": [{"type": "SILVER", "amount": 100}]}]},
                                {"id": 4, "lvl": 5, "xp": 600, "unlocks": [{"type": "rewards", "data": [{"type": "SILVER", "amount": 300}]}]}]}
                """);
            connect["species"] = new JsonArray(Enumerable.Range(0, 55)
                .Select(i => (JsonNode?)new JsonObject { ["scale_factor"] = i == 1 ? 0.8 : 1.0, ["variant_id"] = i }).ToArray());
            // permitted ammo per species id; 17 = Test Rabbit
            connect["ethical"] = new JsonArray(Enumerable.Range(0, 17).Select(_ => (JsonNode?)new JsonArray())
                .Append(new JsonArray(241, 14)).ToArray());
            return connect;
        }
    }

    // a variant item has a parent: variant and parent share one weapon skill; the shotgun is its own family
    public static JsonArray ITEM_DEFS => (JsonArray)JsonNode.Parse("""
        [{"id": 5, "define": "TEST_RIFLE"},
         {"id": 706, "define": "TEST_RIFLE_VARIANT", "parent": "TEST_RIFLE"},
         {"id": 391, "define": "TEST_SHOTGUN"}]
        """)!;

    public static JsonObject LEVELS => new()
    {
        ["weapon"] = O("""{"5": 1, "706": 1, "391": 1}"""),
        ["tracking"] = new JsonArray(Enumerable.Repeat(1, 18).Select(n => (JsonNode?)n).ToArray()),
        ["spotting"] = new JsonArray(Enumerable.Repeat(1, 17).Append(2).Select(n => (JsonNode?)n).ToArray()),
    };

    // skill list older than the connect: the rabbit (17) spotting level 2 is not in it yet
    public static JsonObject NUMBERS => new()
    {
        ["weapon"] = O("""{"5": 1.14, "706": 1.14, "391": 1.007}"""),
        ["tracking"] = new JsonArray(Enumerable.Repeat(1.007, 18).Select(n => (JsonNode?)n).ToArray()),
        ["spotting"] = new JsonArray(Enumerable.Repeat(1.007, 18).Select(n => (JsonNode?)n).ToArray()),
    };

    public static byte[] Form(JsonNode mapping, JsonNode? cloned = null) => Encoding.ASCII.GetBytes(
        $"mapping={HttpUtility.UrlEncode(Py.Dumps(mapping))}&clonedItems={HttpUtility.UrlEncode(Py.Dumps(cloned ?? new JsonArray()))}"
        + "&oauth_access_token=x");

    public static JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>Equality of parsed JSON values, with the actual value in the failure message.</summary>
    public static void Eq(string expected, JsonNode? actual) => Eq(JsonNode.Parse(expected), actual);

    public static void Eq(JsonNode? expected, JsonNode? actual) =>
        Assert.True(Py.Eq(expected, actual), $"expected {Py.Dumps(expected)}\n  actual {Py.Dumps(actual)}");

    /// <summary>A tuple of JSON values (cloned) for one Eq.</summary>
    public static JsonArray T(params JsonNode?[] xs) => new(xs.Select(x => x?.DeepClone()).ToArray());
}
