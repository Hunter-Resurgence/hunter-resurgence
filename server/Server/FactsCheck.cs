// `check-facts`: the facts file's item numbers and collectable score ranges against the install's item.json and collectable.json, for when the operator updates the install
// (docs/server.md#the-facts-file). One line per difference, then a count; exit 1 when there is any. A collectable type only the facts file holds is no difference: it is a type the install does not define.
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

    public static int Run(string installDir, TextWriter output)
    {
        var items = Install.ArchiveJson(installDir, "item.json");
        var collectables = Install.ArchiveJson(installDir, "collectable.json");
        if (items is null && collectables is null) { output.WriteLine("check-facts: the install has no item.json and no collectable.json"); return 1; }
        var found = Differences(Facts.Default, items ?? [], collectables ?? []);
        foreach (var line in found) output.WriteLine(line);
        output.WriteLine($"check-facts: {found.Count} differences");
        return found.Count == 0 ? 0 : 1;
    }
}
