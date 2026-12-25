// `check-facts`: the facts file's item numbers, collectable score ranges and permitted ammunition against the install's item.json, collectable.json and connect sample, for when the operator updates the install
// (docs/server.md#the-facts-file). One line per difference, then a count; exit 1 when there is any. A collectable type only the facts file holds is no difference: it is a type the install does not define.
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public static class FactsCheck
{
    /// <summary>The differences of <paramref name="facts"/> from the install's definitions, in item and collectable id order. A field the install has and the facts file lacks (or holds otherwise) is `field: facts X, install Y`.</summary>
    public static List<string> Differences(Facts facts, JsonArray itemDefinitions, JsonArray collectableDefinitions)
    {
        var found = new List<string>();
        var seen = new HashSet<string>();
        foreach (var d in itemDefinitions.OfType<JsonObject>().Where(d => Py.IsStr(d["define"])).OrderBy(d => Py.D(d["id"])))
        {
            var define = (string)d["define"]!;
            var theirs = Facts.ItemNumbers(d);
            if (facts.ItemKey(d) is not { } at) { found.Add($"item {define}: not in the facts file"); continue; }
            seen.Add(at);
            var ours = facts.Items[at];
            foreach (var key in ours.Select(p => p.Key).Union(theirs.Select(p => p.Key)).Order(StringComparer.Ordinal))
                if (!Py.Eq(ours[key], theirs[key]))
                    found.Add($"item {at}: {key}: facts {ours[key]?.ToJsonString() ?? "-"}, install {theirs[key]?.ToJsonString() ?? "-"}");
        }
        found.AddRange(facts.Items.Keys.Where(k => !seen.Contains(k)).Order(StringComparer.Ordinal).Select(k => $"item {k}: not in the install"));
        foreach (var c in collectableDefinitions.OfType<JsonObject>().Where(c => Py.IsNum(c["id"])).OrderBy(c => Py.L(c["id"])))
        {
            var id = Py.L(c["id"]);
            if (!facts.Collectables.TryGetValue(id, out var ours)) { found.Add($"collectable {id}: not in the facts file"); continue; }
            if (!Py.Eq(ours["cat"], c["cat"])) found.Add($"collectable {id}: cat: facts {ours["cat"]?.ToJsonString() ?? "-"}, install {c["cat"]?.ToJsonString() ?? "-"}");
            if (!Py.Eq(ours["score"], c["score"])) found.Add($"collectable {id}: score: facts {ours["score"]?.ToJsonString() ?? "-"}, install {c["score"]?.ToJsonString() ?? "-"}");
        }
        return found;
    }

    /// <summary>Where the facts file's permitted ammunition (`species_rules`) and the `ethical` of the install's connect sample differ, one line per species, in id order. A sample that lists no ammunition for an
    /// event's creature is no difference: it is from before that event.</summary>
    public static List<string> AmmoDifferences(Facts facts, JsonArray ethical)
    {
        var found = new List<string>();
        foreach (var id in facts.SpeciesAmmo.Keys.Union(Enumerable.Range(0, ethical.Count)).Order())
        {
            long[] theirs = id < ethical.Count && ethical[id] is JsonArray list ? [.. list.Select(Py.L)] : [];
            if (!facts.SpeciesAmmo.TryGetValue(id, out var ours)) { found.Add($"ammunition of species {id}: not in the facts file"); continue; }
            facts.Proves(JsonValue.Create(id), null, out var creature);
            if (theirs.Length == 0 && (creature || !facts.HasSpecies(id, []))) continue;  // nor for an add-on's animal: an install without the add-on lists nothing
            var (mine, install) = (ours.Except(theirs).Order().ToArray(), theirs.Except(ours).Order().ToArray());
            if (mine.Length > 0 || install.Length > 0)
                found.Add($"ammunition of species {id}: only the facts file [{string.Join(", ", mine)}], only the install [{string.Join(", ", install)}]");
        }
        return found;
    }

    public static int Run(string installDir, TextWriter output)
    {
        var items = Install.ArchiveJson(installDir, "item.json");
        var collectables = Install.ArchiveJson(installDir, "collectable.json");
        var sample = Path.Combine(installDir, "game", Install.ConnectSample);
        var ethical = File.Exists(sample) ? JsonNode.Parse(File.ReadAllText(sample, Encoding.UTF8))?["ethical"] as JsonArray : null;
        // what cannot be compared is an error, not zero differences
        var missing = string.Join(" and no ", new[] { items is null ? "item.json" : null, collectables is null ? "collectable.json" : null }.OfType<string>());
        if (missing.Length > 0) output.WriteLine($"check-facts: error: the install has no {missing}: those numbers are not compared");
        if (ethical is null) output.WriteLine("check-facts: error: no connect sample with an `ethical` table: the permitted ammunition is not compared");
        var found = items is null && collectables is null ? [] : Differences(Facts.Default, items ?? [], collectables ?? []);
        if (ethical is not null) found.AddRange(AmmoDifferences(Facts.Default, ethical));
        foreach (var line in found) output.WriteLine(line);
        output.WriteLine($"check-facts: {found.Count} differences");
        return found.Count == 0 && missing.Length == 0 && ethical is not null ? 0 : 1;
    }
}
