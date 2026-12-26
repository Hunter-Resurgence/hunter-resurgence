// Named mission animals: the animal a title names is no animal the game marks, so the server places it. When a hunt starts, the reply's `spawn` gets one entry (one animal of the
// objective's species, gender and coat, at its coordinates) for each open named-animal objective of the account's active missions in that reserve; the harvest or the spot of an animal
// of that population meets the objective, whatever its distance (docs/server.md#missions). An operator's `spawn <n> <species> near (<x>, <z>) m` places a group the same way
// for a rule of any kind and judges nothing. Only with the setting `spawn_named_animals`.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    // a reserve's population ids are `index * 100 + n`: the game's rows use 0 to 14 (the events' too), the dog templates are 996, 998 and 999, the admin spawner takes 80 and up (<see cref="Spawner"/>)
    const int NamedFirst = 60, NamedSlots = 20;
    // ponytail: a fixed spread for a placed group; an operator's word for it (`within N m`) when one group needs another
    const int GroupRadius = 10;
    // seconds a placed group is drawn to its own point (`interest_time`): without it the animals drift (the hogs of one stored hunt were up to 570 m away after 88 minutes)
    const int InterestSeconds = 21600;

    /// <summary>What a named animal is: the reserve (the catalogue's number), its species, gender (0 male, 1 female), the coat to force (null: any) and where it is (x, z in metres).</summary>
    sealed record NamedAnimal(long Reserve, long Species, long Gender, long? Coat, double X, double Z, long Count = 1);

    readonly bool placesNamedAnimals;  // the setting `spawn_named_animals`
    readonly Dictionary<NamedAnimal, long> namedPopulations = [];  // each named animal's population id; objectives that name the same animal share it
    // the populations only `spawn` rules ask for, with their rule's weights: a group takes them, and an event may draw it as its kind (<see cref="AddClientSpecies"/>)
    readonly Dictionary<long, (long Min, long Max)> spawnGroups = [];
    readonly Dictionary<long, (long Min, long Max)> namedWeights = [];  // the weights of the `named animal` groups that have a range

    /// <summary>The named animal an objective's rule asks for, or null when the server cannot place it and the 1000 m guess stays: not a harvest or a spot, no title place, no single species,
    /// a coat that is refused or that several coats could be, no single reserve (the rule's: the title's, else the mission's, <see cref="InReserves"/>), or a place the client reads as none or outside its map.
    /// A rule with a `spawn` test gives its group (the test's species and count, the rule's gender, no coat) whatever its kind and species, and still needs its single reserve.
    /// ponytail: a coat word shared by several coats (`dark`, `piebald`) is not forced, as the species' own id is not known; the operator's file states one (`coat 32`).</summary>
    NamedAnimal? NamedAnimalOf(Rule rule)
    {
        var tests = rule.Tests ?? [];
        var named = tests.Where(t => t.Check is Check.Named or Check.Spawn).ToArray();  // a rule has one of them (<see cref="RuleIn"/>)
        var reservesNamed = tests.Where(t => t.Check == Check.Reserve).ToArray();
        var coats = tests.Where(t => t.Check == Check.Coat).ToArray();
        var reserve = reservesNamed.Length == 1 && reservesNamed[0].Ids!.Count == 1 ? reservesNamed[0].Ids!.Single() : -1;
        var group = named.Length == 1 && named[0].Check == Check.Spawn;
        if (rule.Unknown || named.Length != 1 || double.IsInfinity(named[0].X) || reserve < 1 || (group ? named[0].Ids!.Single() : rule.Species) is not { } speciesId || speciesId >= facts.Animals.Length
            || !group && (rule.Kind is not (Kind.Harvest or Kind.Spot) || coats.Length > 1 || tests.Any(t => t.Check == Check.NotCoat) || coats.Length == 1 && coats[0].Ids!.Count != 1))
            return null;
        var (x, z) = (Math.Round(named[0].X), Math.Round(named[0].Z));
        return Math.Abs(x) > Spawner.Limit || Math.Abs(z) > Spawner.Limit || x == 0 && z == 0 ? null  // (0, 0) means no position to the client
            : new(reserve, speciesId, rule.Gender ?? 0, !group && coats.Length == 1 ? coats[0].Ids!.Single() : null, x, z, named[0].Herd);
    }

    /// <summary>Give every objective that names an animal the server can place its population: the rule's named condition then holds for an animal of that population only. Called at the start,
    /// after the operator's rules are in. An animal takes the next free place of its reserve the first time it is placed and keeps it in `file` (`named_animals.json` in the data folder), so
    /// an id never moves when a rule or the catalogue changes: harvests already stored stay judged by it, and an animal that is no longer named still holds its place. A reserve has
    /// <see cref="NamedSlots"/> places; an objective past them keeps the guess.
    /// Keep the file with the database, `backup` copies only state.db. Without it, or with a line deleted, ids are given again, and harvests already stored could then count for another animal.</summary>
    void PlaceNamedAnimals(string file, bool write = true)
    {
        var given = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(file)) ?? [] : [];
        var changed = false;
        Dictionary<long, (long Min, long Max)> named = [];  // the populations a `named animal` rule asks for, with its weights
        foreach (var m in missions.Values.OrderBy(m => m.Id))
            for (var i = 0; i < m.Objectives.Length; i++)
            {
                var o = m.Objectives[i];
                if (NamedAnimalOf(o.Rule) is not { } animal)
                    continue;
                if (!namedPopulations.TryGetValue(animal, out var population))
                {
                    var key = FormattableString.Invariant($"{animal.Reserve}|{animal.Species}|{animal.Gender}|{animal.Coat}|{animal.X}|{animal.Z}") + (animal.Count > 1 ? FormattableString.Invariant($"|{animal.Count}") : "");
                    if (!given.TryGetValue(key, out population))
                    {
                        var free = Enumerable.Range(NamedFirst, NamedSlots).Select(n => (long?)((animal.Reserve - 1) * 100 + n)).FirstOrDefault(id => !given.ContainsValue(id!.Value));
                        if (free is not { } place)
                            continue;
                        given[key] = population = place;
                        changed = true;
                    }
                    namedPopulations[animal] = population;
                }
                if (o.Rule.Tests!.FirstOrDefault(t => t.Check == Check.Spawn) is not { } spawn)
                    Weigh(named, o.Rule.Tests!.First(t => t.Check == Check.Named).Kg);
                else
                    Weigh(spawnGroups, spawn.Kg);
                void Weigh(Dictionary<long, (long Min, long Max)> groups, (long Min, long Max) kg)
                {
                    if (!groups.TryAdd(population, kg) && groups[population] != kg)
                        throw new InvalidDataException($"mission_rules.json \"{m.Id}/{o.Id}\": the same group as an earlier entry's with other weights");
                }
                m.Objectives[i] = o with { Rule = o.Rule with { Tests = [.. o.Rule.Tests!.Select(t => t.Check == Check.Named ? t with { Ids = [population] } : t)] } };
            }
        foreach (var (population, kg) in named)
        {
            spawnGroups.Remove(population);  // no event's kind: see AddClientSpecies
            if (kg != default)
                namedWeights[population] = kg;
        }
        if (changed && write)  // a dry run (`admin missions-recheck`) gives the same ids in memory and keeps the file as it is
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            File.WriteAllText(file, JsonSerializer.Serialize(given));
        }
    }

    /// <summary>The client's group record of an animal: `x` and `z` 0 mean no position, a `texture_id` of -1 and features of -1 a random one (a missing key reads as 0). A group of several
    /// animals spreads up to <see cref="GroupRadius"/> m from the point (the client puts the first on it, each other at a random distance up to `radius`; with 0 they would share the point). A real group is drawn to its own point for <see cref="InterestSeconds"/>.</summary>
    static JsonObject NamedGroup(long males, long females, double x, double z, long coat, (long Min, long Max) kg = default) => new()
    {
        ["radius"] = males + females > 1 ? GroupRadius : 0, ["male_count"] = males, ["female_count"] = females, ["min_weight"] = kg.Min, ["max_weight"] = kg.Max, ["min_feature"] = -1, ["max_feature"] = -1,
        ["x"] = (long)x, ["z"] = (long)z, ["interest_x"] = (long)x, ["interest_z"] = (long)z, ["interest_time"] = males + females > 0 ? InterestSeconds : 0, ["wounded_state"] = 0, ["texture_id"] = coat, ["active"] = 1,
    };

    /// <summary>The animals the server places for the open objectives of an active mission that has `done`: an objective is open when it is not finished and, when ordered, every one before it is.</summary>
    IEnumerable<(NamedAnimal Animal, long Population)> OpenNamedAnimals(MissionDef m, List<long> done)
    {
        for (var i = 0; i < m.Objectives.Length; i++)
            if (m.Objectives[i] is var o && !done.Contains(o.Id) && !(o.Rule.Ordered && Before(m, i).Any(p => !done.Contains(p.Id)))
                && NamedAnimalOf(o.Rule) is { } animal && namedPopulations.TryGetValue(animal, out var population))
                yield return (animal, population);
    }

    /// <summary>The named animals that the account's open objectives ask for on the reserve and a game of content version <paramref name="version"/> can show, with their populations.</summary>
    List<(NamedAnimal Animal, long Population)> OpenNamedPopulations(Db con, long reserve, int version)
    {
        var (missionRows, _) = ReadMissions(con);
        var wanted = new SortedSet<long>();
        var hidden = HiddenMissions();
        foreach (var (id, (state, done)) in missionRows)
            if (state == 2 && !hidden.Contains(id) && missions.TryGetValue(id, out var m))
                wanted.UnionWith(OpenNamedAnimals(m, done).Select(a => a.Population));
        return [.. namedPopulations.Where(p => wanted.Contains(p.Value) && p.Key.Reserve == reserve && (version == 0 || facts.NeededVersion(p.Key.Species, p.Key.Coat) <= version)).OrderBy(p => p.Value).Select(p => (p.Key, p.Value))];
    }

    /// <summary>Add to the reply of a hunt in `reserve` (the catalogue's number) a `spawn` entry for each named animal of an open objective of the account's active missions there
    /// (<see cref="OpenNamedAnimals"/>). The entry is a new population of the reserve (its id is the objective's, <see cref="PlaceNamedAnimals"/>) of one
    /// animal after the client's dummy record 0 (it never applies that one); its species must live on the reserve (its population row names the density map the client loads), and
    /// not be unlicensed (2): the game drops a `spawn` entry of such a species. Nothing is added, and the reply stays as it was, when there is none.
    /// The missions that place an animal are single-player ones, so a multiplayer harvest does not finish them (#2000).</summary>
    // In a multiplayer hunt a guest gets a mission's named animal only if the host has that mission open, because the host's game creates the animals.
    void AddNamedAnimals(long account, long reserve, JsonObject reply, int version)
    {
        if (namedPopulations.Count == 0 || reply["populations"] is not JsonArray rows)
            return;
        List<(NamedAnimal, long)> open;
        using (var con = Con(account))
            open = OpenNamedPopulations(con, reserve, version);
        List<JsonObject> entries = [];
        foreach (var (animal, population) in open)
        {
            var name = facts.Animals[animal.Species];
            var home = rows.OfType<JsonObject>().FirstOrDefault(p => Py.L(p["index"]) / 100 == reserve - 1 && Py.Str(p["animal"]) == name);
            var map = home is null ? -1 : Array.IndexOf(facts.Animals, Py.Str(home["density_map"]));
            if (map < 0 || rows.OfType<JsonObject>().Any(p => Py.L(p["index"]) == population)  // a row of that id would be replaced by the entry
                || reply["spawn_licenses"] is JsonArray licenses && (animal.Species >= licenses.Count || Py.L(licenses[(int)animal.Species]) == 2))
                continue;
            entries.Add(new JsonObject
            {
                ["population_id"] = population, ["species"] = animal.Species, ["spawn_map_id"] = map,
                ["group"] = new JsonArray(NamedGroup(0, 0, 0, 0, -1),
                    NamedGroup(animal.Gender == 0 ? animal.Count : 0, animal.Gender == 1 ? animal.Count : 0, animal.X, animal.Z, animal.Coat ?? -1, namedWeights.GetValueOrDefault(population, spawnGroups.GetValueOrDefault(population)))),
            });
        }
        if (entries.Count == 0)
            return;
        if (reply["spawn"] is not JsonArray spawn)
            reply["spawn"] = spawn = [];
        foreach (var entry in entries)
            spawn.Add(entry);
    }
}
