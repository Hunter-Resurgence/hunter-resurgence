// Admin spawner: groups added to the `populations` of the next connect reply. Entries live in spawn.json in the data
// folder (read on every use, so the CLI and the server share them).
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed class Spawner(string path)
{
    /// <summary>The game's animal ids in id order (the facts file); the index is the catalogue id (emote_id) and the index of spawn_licenses.</summary>
    public static string[] Animals => Facts.Default.Animals;

    public const int MaxAnimals = 200, MaxRadius = 200, Limit = 16384;

    public sealed record Request(int? Reserve, string? Animal, int? Males, int? Females, int? X, int? Z, int? Radius,
                                 int? MinWeight, int? MaxWeight, bool? Wounded, bool? Dormant);

    public sealed record Entry(int Id, int Reserve, string Animal, int Males, int Females, int? X, int? Z, int Radius,
                               int MinWeight, int MaxWeight, bool Wounded, bool Dormant);

    /// <summary>Where the last connect put each entry: the population id and group record index (1-based, the `group` of update 5).</summary>
    public sealed record Applied(int Id, long PopulationId, int Group);

    readonly ConcurrentDictionary<long, List<Applied>> lastApplied = new();

    /// <summary>Where the account's last connect put each entry; per account, so another player's connect does not replace it.</summary>
    public List<Applied> AppliedOf(long account) => lastApplied.TryGetValue(account, out var a) ? a : [];

    public List<Entry> List() => File.Exists(path) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [] : [];

    void Save(List<Entry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(entries));
    }

    /// <summary>Field errors (empty when valid). The client enforces: weights both > 0 or both unset; position inside the map.</summary>
    public static Dictionary<string, string[]> Validate(Request r)
    {
        var e = new Dictionary<string, string[]>();
        if (r.Reserve is not (>= 1 and <= 13)) e["reserve"] = ["1 to 13 (the `reserve` of the populations rows)"];
        if (r.Animal is null || Array.IndexOf(Animals, r.Animal) < 0) e["animal"] = ["an animal_types name, e.g. mule_deer"];
        var (m, f) = (r.Males ?? 0, r.Females ?? 0);
        if (m < 0 || f < 0 || m + f is < 1 or > MaxAnimals) e["males"] = [$"males + females: 1 to {MaxAnimals}"];
        if (r.Radius is < 0 or > MaxRadius) e["radius"] = [$"0 to {MaxRadius}"];
        if (r.X is not null != (r.Z is not null)) e["x"] = ["x and z together"];
        else if (r.X is { } x && r.Z is { } z && (Math.Abs(x) > Limit || Math.Abs(z) > Limit || (x == 0 && z == 0)))
            e["x"] = [$"x and z within ±{Limit}, not both 0 (0, 0 means no position to the client)"];
        var (lo, hi) = (r.MinWeight ?? 0, r.MaxWeight ?? 0);
        if (lo < 0 || hi < 0 || (lo > 0) != (hi > 0) || lo > hi) e["minWeight"] = ["minWeight <= maxWeight, both > 0 (integer kg) or both unset"];
        return e;
    }

    public Entry Add(Request r)
    {
        var all = List();
        var entry = new Entry(all.Count == 0 ? 1 : all.Max(x => x.Id) + 1, r.Reserve!.Value, r.Animal!, r.Males ?? 0, r.Females ?? 0, r.X, r.Z,
                              r.Radius ?? 15, r.MinWeight ?? 0, r.MaxWeight ?? 0, r.Wounded ?? false, r.Dormant ?? false);
        all.Add(entry);
        Save(all);
        return entry;
    }

    /// <summary>Remove one entry (or all); how many went.</summary>
    public int Remove(int? id)
    {
        var all = List();
        var n = all.RemoveAll(e => id is null || e.Id == id);
        Save(all);
        return n;
    }

    /// <summary>Add the entries of the reply's reserve to its `populations` and release their species in `spawn_licenses`; the account's
    /// <see cref="AppliedOf"/> says where they went.
    /// launched: the reserve of Launch/start (null after a direct launch: the reserve the populations rows carry). An entry whose animal `sends` refuses (an add-on the hunt does not have) is left out.</summary>
    public void Apply(long account, JsonObject reply, long? launched, Func<string, bool>? sends = null)
    {
        lastApplied[account] = [];
        var entries = List();
        if (entries.Count == 0 || reply["populations"] is not JsonArray pops)
            return;
        var reserve = launched ?? pops.OfType<JsonObject>().Select(p => Py.L(p["reserve"])).Where(r => r >= 0)
            .GroupBy(r => r).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var (sx, sz) = reply["expedition"] is JsonObject ex ? ((int)Py.D(ex["x"]), (int)Py.D(ex["z"])) : (0, 0);
        var applied = new List<Applied>();
        foreach (var e in entries.Where(e => e.Reserve == reserve && sends?.Invoke(e.Animal) != false))
        {
            var (r0, id) = (e.Reserve - 1, Array.IndexOf(Animals, e.Animal));
            var row = pops.OfType<JsonObject>().FirstOrDefault(p => (string?)p["animal"] == e.Animal && Py.L(p["index"]) / 100 == r0);
            if (row is null)
            {
                var free = Enumerable.Range(r0 * 100 + 80, 20).Where(i => !pops.OfType<JsonObject>().Any(p => Py.L(p["index"]) == i)).Select(i => (int?)i).FirstOrDefault();
                if (free is not { } index)
                    continue;  // the reserve's 20 free slots are taken
                row = new JsonObject
                {
                    ["key"] = $"spawner-{index}", ["index"] = index, ["animal"] = e.Animal, ["density_map"] = e.Animal,
                    ["endangered"] = false, ["spawn_license"] = 1, ["active_start"] = null, ["active_end"] = null,
                    ["reserve"] = e.Reserve, ["random_groups"] = null, ["groups"] = new JsonArray(),
                };
                pops.Add(row);
                // the game has no shed-antler placement data for a species the reserve lacks, and reading it for the species'
                // antler collectable (2000 + id) crashes the hunt seconds in. No shed of a species without a population is placed.
                foreach (var c in (reply["collectables"] as JsonArray ?? []).OfType<JsonObject>())
                    if (Py.IsNum(c["id"]) && Py.L(c["id"]) == 2000 + id && c["extra"] is JsonObject x)
                        x["count_per_area"] = 0;
            }
            var groups = (JsonArray)row["groups"]!;
            if (groups.Count == 0)  // the client never applies record 0 (its counts become loners): a 0 / 0 dummy keeps the real group at >= 1
                groups.Add(Group(0, 0, 0, 0, 0, 0, 0, false, true));
            groups.Add(Group(e.X ?? sx, e.Z ?? sz, e.Radius, e.Males, e.Females, e.MinWeight, e.MaxWeight, e.Wounded, !e.Dormant));
            applied.Add(new(e.Id, Py.L(row["index"]), groups.Count - 1));
            if (reply["spawn_licenses"] is JsonArray lic)
            {
                while (lic.Count <= id) lic.Add(2);
                lic[id] = 1;
            }
        }
        lastApplied[account] = applied;
    }

    // exact keys of the client's group rows; no health / sense scales / texture_id (a present null reads as 0)
    internal static JsonObject Group(int x, int z, int radius, int males, int females, int lo, int hi, bool wounded, bool enabled)
    {
        var g = new JsonObject
        {
            ["pos_x"] = x, ["pos_z"] = z, ["radius"] = radius, ["males"] = males, ["females"] = females,
            ["wounded"] = wounded ? 1 : 0, ["enabled"] = enabled ? 1 : 0, ["feature"] = -1,
        };
        if (lo > 0)
        {
            g["min_weight"] = lo;
            g["max_weight"] = hi;
        }
        return g;
    }
}
