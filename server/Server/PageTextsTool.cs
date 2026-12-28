// `page-texts <folder> build|todo|check`: builds and checks the page text files of the setting `page_texts_dir` (docs/server.md, "Page texts"). It needs no settings file; the folder is not in the repository (game text).
// It shares the files, the protected names and the name matcher with the mission texts (MissionTextsTool).
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public static class PageTextsTool
{
    public const string Usage = """
        Usage (repo root): dotnet run --project server/Server -- page-texts <folder> build <locale folder> [<english catalogue.json> <folder of app-<locale>.json>]
                           dotnet run --project server/Server -- page-texts <folder> todo
                           dotnet run --project server/Server -- page-texts <folder> check
        <folder> is the setting `page_texts_dir` (default <data_dir>/page-texts); build creates it. build reads the served locale scripts of <locale folder> (en_us.js, fr_fr.js, ... as the server serves them, the labels it adds included)
        and writes en.json (every English text by key), <lang>.original.json (the original's texts that differ from the English one) and, where missing, an empty <lang>.mt.json; with the two catalogue arguments (the
        English Application/application reply and the same reply per language, as for mission-texts) also names/<lang>.json (the names that stay as the game shows them); then it does todo. todo writes todo/<lang>.json: the English
        texts with a letter that neither the original nor <lang>.mt.json has. check verifies every <lang>.mt.json (keys that exist, texts that are not empty, protected names kept, placeholders and markup as in English) and every
        <lang>.fix.json (the operator's corrections: the same but for the names); it prints one line per problem and exits 1 when there is one.
        """;

    // what a translation must keep as it is: `%s`, `%1$s`, `{name}`, tags with their attributes (one left open too: it would swallow what follows it)
    static readonly Regex Keep = new(@"%(?:\d+\$)?[sd]|\{\w+\}|</?[A-Za-z][^>]*>?", RegexOptions.CultureInvariant);

    /// <summary>Runs the command (the words after `page-texts`: the folder, the command and its arguments); 0 when it did what was asked.</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            switch (args)
            {
                case [var dir, "build", var locales, .. var catalogues] when catalogues.Length is 0 or 2:
                    Build(dir, locales, catalogues, output);
                    return 0;
                case [var dir, "todo"]:
                    Todo(dir, output);
                    return 0;
                case [var dir, "check"]:
                    var problems = Check(dir);
                    foreach (var p in problems) output.WriteLine(p);
                    output.WriteLine(problems.Count == 0 ? "page texts: ok" : $"page texts: {problems.Count} problem(s)");
                    return problems.Count == 0 ? 0 : 1;
                default:
                    error.WriteLine(Usage);
                    return 1;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }

    static bool HasLetter(string text) => text.Any(char.IsLetter);

    static List<string> Kept(string text) => Keep.Matches(text).Select(m => m.Value).Order(StringComparer.Ordinal).ToList();

    /// <summary>Whether <paramref name="text"/> has the placeholders and tags of <paramref name="source"/>, in any order.</summary>
    internal static bool SameMarkup(string source, string text) => Kept(source).SequenceEqual(Kept(text));

    static string MarkupProblem(string source, string text) => $"placeholders or markup differ: expected {string.Join(" ", Kept(source))}, found {string.Join(" ", Kept(text))}";

    /// <summary>The texts the server serves for a language's script: the recorded file with the labels it adds.</summary>
    static Dictionary<string, string> Served(string folder, string code)
    {
        var path = Path.Combine(folder, code + ".js");
        try { return PageTexts.ReadScript(Replay.TimerFix.Labelled(code, Replay.TimerFix.ShowFixed(File.ReadAllText(path, System.Text.Encoding.UTF8)))); }  // not all ASCII: the Russian script holds UTF-8 text
        catch (InvalidDataException e) { throw new InvalidDataException($"{path}: {e.Message}", e); }
    }

    static void Build(string dir, string locales, string[] catalogues, TextWriter output)
    {
        var english = Served(locales, "en_us");
        // the words the pages' scripts hold as English, which no locale script has (FixedTexts): translated like the others
        foreach (var word in FixedTexts.Words.Where(w => w.Key.StartsWith("hr_ui_", StringComparison.Ordinal))) english[word.Key] = word.English;
        MissionTextsTool.WriteFlat(Path.Combine(dir, MissionTextsTool.English), english);
        output.WriteLine($"{MissionTextsTool.English}: {english.Count} texts");
        var catalogue = catalogues.Length == 2 ? MissionTextsTool.ReadCatalogue(catalogues[0]) : null;
        var apps = (catalogues.Length == 2 ? Directory.GetFiles(catalogues[1], "app-*.json") : []).Select(a => (Lang: MissionTexts.Code(Path.GetFileNameWithoutExtension(a)["app-".Length..]), Reply: MissionTextsTool.ReadCatalogue(a))).Where(a => a.Lang is not null).ToList();
        var actions = catalogue is null ? null : ActionWords.From(catalogue, apps.Select(a => a.Reply));
        foreach (var lang in MissionTexts.Languages)
        {
            var code = PageTexts.FileCode(lang);
            if (!File.Exists(Path.Combine(locales, code + ".js")))
                continue;
            var served = Served(locales, code);
            var original = english.Where(e => served.TryGetValue(e.Key, out var t) && t != e.Value).Select(e => KeyValuePair.Create(e.Key, served[e.Key])).ToList();
            MissionTextsTool.WriteFlat(MissionTextsTool.FileOf(dir, lang, "original"), original);
            if (!File.Exists(MissionTextsTool.FileOf(dir, lang, "mt")))
                MissionTextsTool.WriteFlat(MissionTextsTool.FileOf(dir, lang, "mt"), []);
            var names = "";
            if (catalogue is not null && apps.FirstOrDefault(a => a.Lang == lang) is { Reply: { } app })
            {
                var found = MissionTextsTool.NamesOf(catalogue, app, english.Values.Where(HasLetter), actions);
                MissionTextsTool.WriteFlat(Path.Combine(dir, "names", $"{lang}.json"), found.OrderBy(n => n.Key, StringComparer.Ordinal));
                names = $", {found.Count} names";
            }
            output.WriteLine($"{lang}: {original.Count} original texts{names}");
        }
        Todo(dir, output);
    }

    // A page text the original left identical to the English on purpose (a name, "OK") stays listed until the translator puts the same text into `<lang>.mt.json`.
    static void Todo(string dir, TextWriter output)
    {
        var english = MissionTexts.ReadFile(Path.Combine(dir, MissionTextsTool.English));
        foreach (var lang in MissionTexts.Languages)
        {
            if (!File.Exists(MissionTextsTool.FileOf(dir, lang, "original")))
                continue;  // not built: no locale script for it
            var original = MissionTextsTool.ReadOrEmpty(MissionTextsTool.FileOf(dir, lang, "original"));
            var ours = MissionTextsTool.ReadOrEmpty(MissionTextsTool.FileOf(dir, lang, "mt"));
            var missing = english.Where(e => HasLetter(e.Value) && !original.ContainsKey(e.Key) && !ours.ContainsKey(e.Key)).ToList();
            MissionTextsTool.WriteFlat(Path.Combine(dir, "todo", $"{lang}.json"), missing);
            output.WriteLine($"todo/{lang}.json: {missing.Count} texts");
        }
    }

    /// <summary>Every problem of the <c>&lt;lang&gt;.mt.json</c> and <c>&lt;lang&gt;.fix.json</c> files: a key the English texts lack, an empty text, a placeholder or markup that differs from the English text's, and in
    /// <c>mt.json</c> a protected name that is not kept.</summary>
    public static List<string> Check(string dir)
    {
        var english = MissionTexts.ReadFile(Path.Combine(dir, MissionTextsTool.English));
        List<string> problems = [];
        foreach (var lang in MissionTexts.Languages)
        {
            try
            {
                foreach (var (key, text) in MissionTextsTool.ReadOrEmpty(MissionTextsTool.FileOf(dir, lang, "fix")))
                    if (!english.TryGetValue(key, out var source)) problems.Add($"{lang}.fix {key}: no such text");
                    else if (MissionTextsTool.Blank(text)) problems.Add($"{lang}.fix {key}: empty");
                    else if (!SameMarkup(source, text)) problems.Add($"{lang}.fix {key}: {MarkupProblem(source, text)}");
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{lang}.fix: {e.Message}");
            }
            Dictionary<string, string> ours;
            MissionTextsTool.NameMatcher matcher;
            try
            {
                ours = MissionTextsTool.ReadOrEmpty(MissionTextsTool.FileOf(dir, lang, "mt"));
                if (ours.Count == 0)
                    continue;
                var namesFile = Path.Combine(dir, "names", $"{lang}.json");
                matcher = new(File.Exists(namesFile) ? MissionTexts.ReadFile(namesFile) : throw new InvalidDataException($"{namesFile}: missing, but {lang}.mt.json has texts"));
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{lang}: {e.Message}");  // a file that cannot be read: the server would keep the original's words for the language
                continue;
            }
            foreach (var (key, text) in ours)
                if (!english.TryGetValue(key, out var source)) problems.Add($"{lang} {key}: no such text");
                else if (MissionTextsTool.Blank(text)) problems.Add($"{lang} {key}: empty");
                else
                {
                    if (matcher.Missing(source, text) is { Count: > 0 } lost) problems.Add($"{lang} {key}: protected name lost: {string.Join(", ", lost)}");
                    if (!SameMarkup(source, text)) problems.Add($"{lang} {key}: {MarkupProblem(source, text)}");
                }
        }
        return problems;
    }
}
