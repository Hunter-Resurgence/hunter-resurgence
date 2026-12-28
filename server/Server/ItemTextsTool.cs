// `item-texts <folder> build|todo|check`: builds and checks the item text files of the setting `item_texts_dir` (docs/server.md, "Item texts"). It needs no settings file; the folder is not in the repository (game text).
// The files and the commands are the mission texts' (MissionTextsTool); only the keys, the catalogue they come from and what `check` demands of a translation differ.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public static partial class ItemTextsTool
{
    // What a translator keeps as it is: brand and model names, calibres and bullet designations, numbers, units and the figures of the `Characteristics` lines; translate the generic words
    // and the labels. The tool checks only part of this.
    public const string Usage = """
        Usage (repo root): dotnet run --project server/Server -- item-texts <folder> build <english catalogue.json> <folder of app-<locale>.json> [install folder]
                           dotnet run --project server/Server -- item-texts <folder> todo
                           dotnet run --project server/Server -- item-texts <folder> check
        <folder> is the setting `item_texts_dir` (default <data_dir>/item-texts); build creates it. build reads the English Application/application reply and, in the second folder, the same reply
        for each language (app-de_DE.json, app-pt_BR.json, ...), and writes en.json (the name, variant and description of every item, the name and description of every bundle and the name of every species, reserve and place, by key; with the
        install folder (the game's, `install_dir`) also those of its items the catalogue lacks, which the game shows in its inventory: no reply in another language has them),
        <lang>.original.json (the original's texts that differ from the English one), names/<lang>.json (the names the texts mention, as the game shows them) and, where missing, an empty <lang>.mt.json;
        then it does todo. When the second folder also holds app-en_US.json, a text of the original counts only where that English reply says what the catalogue says (a changed English text is not
        the original's translation any more). todo writes todo/<lang>.json: the English texts the original does not translate, all of them to translate (the file does not shrink as <lang>.mt.json fills; the names of species, reserves and places are not among them: the original's or English). check lists every such text that neither the original nor <lang>.mt.json has (`no translation`) and verifies every <lang>.mt.json (keys that exist, texts
        that are not empty and name no species, reserve or place, the lines and tags of the English text kept, its calibre figures (`.308`, `9.3x62`) kept, protected names kept); it prints one line per problem and exits 1 when there is one.
        """;

    /// <summary>Runs the command (the words after `item-texts`: the folder, the command and its arguments); 0 when it did what was asked.</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            switch (args)
            {
                case [var dir, "build", var english, var folder, .. var install] when install.Length <= 1:
                    Build(dir, english, folder, install.FirstOrDefault(), output);
                    return 0;
                case [var dir, "todo"]:
                    Todo(dir, output);
                    return 0;
                case [var dir, "check"]:
                    var problems = Check(dir);
                    foreach (var p in problems) output.WriteLine(p);
                    output.WriteLine(problems.Count == 0 ? "item texts: ok" : $"item texts: {problems.Count} problem(s)");
                    return problems.Count == 0 ? 0 : 1;
                default:
                    error.WriteLine(Usage);
                    return 1;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    /// <summary>Writes <c>todo/&lt;lang&gt;.json</c>: the English texts the original's reply does not translate, the whole set to translate whatever <c>&lt;lang&gt;.mt.json</c> already holds (it does not shrink as
    /// texts get done: <see cref="Check"/> reports the ones still missing).</summary>
    static void Todo(string dir, TextWriter output)
    {
        var english = MissionTexts.ReadFile(Path.Combine(dir, MissionTextsTool.English));
        foreach (var lang in MissionTexts.Languages)
        {
            var original = MissionTextsTool.ReadOrEmpty(MissionTextsTool.FileOf(dir, lang, "original"));
            var all = english.Where(e => !original.ContainsKey(e.Key) && !NameOnly(e.Key)).ToList();
            MissionTextsTool.WriteFlat(Path.Combine(dir, "todo", $"{lang}.json"), all);
            output.WriteLine($"todo/{lang}.json: {all.Count} texts");
        }
    }

    // a species', reserve's or place's name: translated by the original only, never asked for
    static bool NameOnly(string key) => key.EndsWith(".name", StringComparison.Ordinal) && ItemTexts.NamedSections.Any(s => key.StartsWith(s.Kind, StringComparison.Ordinal));

    /// <summary>The catalogue's texts by key, in the order of the catalogue: `i&lt;id&gt;.name`, `.variant`, `.desc` of each item, then `b&lt;id&gt;.name` and `.desc` of each bundle, then the `.name` of each
    /// species (`s&lt;id&gt;`), reserve (`r&lt;id&gt;`) and place (`l&lt;id&gt;`), and each place's `.desc`. A text that is empty is left out.</summary>
    public static List<KeyValuePair<string, string>> CatalogueTexts(JsonObject catalogue)
    {
        List<KeyValuePair<string, string>> texts = [];
        void Add(string kind, JsonNode? owner, (string Field, string Key)[] fields)
        {
            if (owner is not JsonObject o || !Py.IsNum(o["id"])) return;
            foreach (var (field, key) in fields)
                if (o[field] is JsonValue v && v.TryGetValue<string>(out var text) && !MissionTextsTool.Blank(text))
                    texts.Add(new($"{kind}{Py.L(o["id"])}.{key}", text));
        }
        foreach (var i in catalogue["items"] as JsonArray ?? [])
            Add("i", i, [("name", "name"), ("variationname", "variant"), ("description", "desc")]);
        foreach (var b in catalogue["bundles"] as JsonArray ?? [])
            Add("b", b, [("name", "name"), ("description", "desc")]);
        foreach (var (section, kind, fields) in ItemTexts.NamedSections)
            foreach (var entry in catalogue[section] as JsonArray ?? [])
                Add(kind, entry, fields);
        return texts;
    }

    /// <summary>The texts of the items in the install's definitions that the catalogue lacks (an item the game knows and the store never listed): the same keys, after the catalogue's.</summary>
    public static List<KeyValuePair<string, string>> MissingTexts(JsonObject catalogue, JsonArray definitions)
    {
        var known = (catalogue["items"] as JsonArray ?? []).OfType<JsonObject>().Where(i => Py.IsNum(i["id"])).Select(i => Py.L(i["id"])).ToHashSet();
        var missing = new JsonArray([.. Facts.Default.ApplicationItems(definitions).OfType<JsonObject>().Where(i => !known.Contains(Py.L(i["id"]))).Select(i => (JsonNode?)i.DeepClone())]);
        return CatalogueTexts(new JsonObject { ["items"] = missing });
    }

    static void Build(string dir, string englishFile, string folder, string? install, TextWriter output)
    {
        var catalogue = MissionTextsTool.ReadCatalogue(englishFile);
        var english = CatalogueTexts(catalogue);
        if (install is not null)
            english.AddRange(MissingTexts(catalogue, Install.ItemDefinitions(install)));
        MissionTextsTool.WriteFlat(Path.Combine(dir, MissionTextsTool.English), english);
        output.WriteLine($"{MissionTextsTool.English}: {english.Count} texts");
        var source = Path.Combine(folder, "app-en_US.json");
        var said = File.Exists(source) ? CatalogueTexts(MissionTextsTool.ReadCatalogue(source)).ToDictionary(e => e.Key, e => e.Value) : null;
        var replies = Directory.GetFiles(folder, "app-*.json").Order().Select(file => (Locale: Path.GetFileNameWithoutExtension(file)["app-".Length..], Reply: MissionTextsTool.ReadCatalogue(file)))
            .Where(r => MissionTexts.Code(r.Locale) is not null).ToList();  // English, or a file that is no language of the launcher, is left out
        var actions = ActionWords.From(catalogue, replies.Select(r => r.Reply));
        foreach (var (locale, theirs) in replies)
        {
            var lang = MissionTexts.Code(locale)!;
            var translated = CatalogueTexts(theirs).ToDictionary(e => e.Key, e => e.Value);
            var original = english.Where(e => translated.TryGetValue(e.Key, out var t) && t != e.Value && (said is null || said.GetValueOrDefault(e.Key) == e.Value))
                .Select(e => new KeyValuePair<string, string>(e.Key, translated[e.Key])).ToList();
            MissionTextsTool.WriteFlat(MissionTextsTool.FileOf(dir, lang, "original"), original);
            if (!File.Exists(MissionTextsTool.FileOf(dir, lang, "mt")))
                MissionTextsTool.WriteFlat(MissionTextsTool.FileOf(dir, lang, "mt"), []);
            var names = MissionTextsTool.NamesOf(catalogue, theirs, english.Where(e => !NameOnly(e.Key)).Select(e => e.Value), actions);
            MissionTextsTool.WriteFlat(Path.Combine(dir, "names", $"{lang}.json"), names.OrderBy(n => n.Key, StringComparer.Ordinal));
            output.WriteLine($"{lang}: {original.Count} original texts, {names.Count} names");
        }
        Todo(dir, output);
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    // what a translation keeps of its English text: the number of lines (real and written `\n`) and the tags, in order
    static string Shape(string text) => $"{text.Count(c => c == '\n')}|{text.Split("\\n").Length}|{string.Concat(Tag().Matches(text).Select(m => m.Value))}";

    /// <summary>Every problem of the <c>&lt;lang&gt;.mt.json</c> files: a text of <c>en.json</c> that neither <c>&lt;lang&gt;.original.json</c> nor the file has (`no translation`: the check passes only when every text is translated), a key the English texts lack, an empty text, lines or tags that differ from the English text's, calibre figures that differ (<see cref="Calibres"/>), a protected name that is not kept.
    /// Every text, a name too, keeps the protected names of <c>names/&lt;lang&gt;.json</c> its English text holds, as the mission texts do (<see cref="MissionTextsTool.NameMatcher"/>): species, reserves and places, weapons and
    /// ammunition and an item the language's own catalogue translates are the game's word (unchanged where the game left it English); any other item is the translator's to name.</summary>
    public static List<string> Check(string dir)
    {
        var english = MissionTexts.ReadFile(Path.Combine(dir, MissionTextsTool.English));
        List<string> problems = [];
        try
        {
            foreach (var (key, text) in MissionTextsTool.ReadOrEmpty(Path.Combine(dir, "en.fix.json")))
                if (!english.ContainsKey(key)) problems.Add($"en.fix {key}: no such text");
                else if (MissionTextsTool.Blank(text)) problems.Add($"en.fix {key}: empty");
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"en.fix: {e.Message}");  // the server would keep the catalogue's texts
        }
        foreach (var lang in MissionTexts.Languages)
        {
            Dictionary<string, string> ours;
            MissionTextsTool.NameMatcher matcher;
            try
            {
                ours = MissionTextsTool.ReadOrEmpty(MissionTextsTool.FileOf(dir, lang, "mt"));
                var original = MissionTextsTool.ReadOrEmpty(MissionTextsTool.FileOf(dir, lang, "original"));
                problems.AddRange(english.Keys.Where(k => !original.ContainsKey(k) && !ours.ContainsKey(k) && !NameOnly(k)).Select(k => $"{lang} {k}: no translation"));
                if (ours.Count == 0)
                    continue;
                var namesFile = Path.Combine(dir, "names", $"{lang}.json");
                matcher = new(File.Exists(namesFile) ? MissionTexts.ReadFile(namesFile) : throw new InvalidDataException($"{namesFile}: missing, but {lang}.mt.json has texts"));
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{lang}: {e.Message}");  // a file that cannot be read (broken JSON, a duplicate key): the server would show English for the language
                continue;
            }
            foreach (var (key, text) in ours)
                if (!english.TryGetValue(key, out var source)) problems.Add($"{lang} {key}: no such text");
                else if (NameOnly(key)) problems.Add($"{lang} {key}: a species, reserve or place name is the original's only");
                else if (MissionTextsTool.Blank(text)) problems.Add($"{lang} {key}: empty");
                else if (Shape(text) != Shape(source)) problems.Add($"{lang} {key}: lines or tags differ from the English text's");
                else if (!Calibres.Of(text).SetEquals(Calibres.Of(source))) problems.Add($"{lang} {key}: calibre figures differ from the English text's: {string.Join(" ", Calibres.Of(source).Order())} / {string.Join(" ", Calibres.Of(text).Order())}");
                else if (matcher.Missing(source, text) is { Count: > 0 } lost) problems.Add($"{lang} {key}: protected name lost: {string.Join(", ", lost)}");
        }
        return problems;
    }
}
