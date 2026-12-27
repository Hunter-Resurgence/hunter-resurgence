// Page texts in the player's language (docs/server.md, "Page texts"): the in-game pages' words are the locale scripts `locale/<code>.js` the server serves, the original's own files. Where the original left a text
// English (or has none), the operator's machine translation (`<lang>.mt.json`) fills it; the original's own translation wins over that one, and the operator's corrections (`<lang>.fix.json`) win over both.
// This reaches the in-game web pages only: menus and HUD lines are the game's own files, which the server cannot change.
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed class PageTexts
{
    /// <summary>No texts at all: every script is served as recorded.</summary>
    public static PageTexts None => new([], [], []);

    public const string Opening = "hunterSetLocale({";

    // one entry a line, as the recorded scripts are written: `"key": "text",`
    static readonly Regex Entry = new(@"\A(""(?:[^""\\]|\\.)*""): (""(?:[^""\\]|\\.)*"")(,?)\z", RegexOptions.CultureInvariant);
    // a line's entries followed by text that starts no further one: no JavaScript, so the browser would reject the whole script
    static readonly Regex Stray = new(@"^((?:""(?:[^""\\\n]|\\.)*"": ""(?:[^""\\\n]|\\.)*"",[ \t]*)+)[^"" \t\r\n}].*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>A script with the stray text after the last entry of a line dropped (further entries and a closing brace stay); the same string when no line has any.</summary>
    public static string Repaired(string script) => Stray.Replace(script, "$1");

    readonly Dictionary<string, string> english;
    readonly Dictionary<string, Dictionary<string, string>> ours;
    // only texts that are not blank, of keys `en.json` has, with its placeholders and tags
    readonly Dictionary<string, Dictionary<string, string>> fixes;

    PageTexts(Dictionary<string, string> english, Dictionary<string, Dictionary<string, string>> ours, Dictionary<string, Dictionary<string, string>> fixes) => (this.english, this.ours, this.fixes) = (english, ours, fixes);

    /// <summary>The locale file code of a launcher language: `fr` is `fr_fr`, `pt-BR` is `pt_br`.</summary>
    public static string FileCode(string lang) => GameTokens.GameLanguageOf(lang)?.ToLowerInvariant() ?? throw new ArgumentException($"no page file for {lang}");

    /// <summary>`en.json` and the `&lt;lang&gt;.mt.json` and `&lt;lang&gt;.fix.json` files of <paramref name="dir"/> (setting `page_texts_dir`, which is not in the repository: it is game text). A missing folder, `en.json` or file, or one that is not a flat JSON object of texts,
    /// means no texts for it (the scripts as recorded), never an error; <paramref name="log"/> gets one line for each, one for the corrections of a file that are left out for their placeholders or tags, and one for what was loaded.</summary>
    public static PageTexts Load(string dir, TextWriter? log = null)
    {
        if (!Directory.Exists(dir))
        {
            log?.WriteLine($"page texts: no folder {dir}: the pages keep the original's words");
            return None;
        }
        Dictionary<string, string> english;
        try { english = MissionTexts.ReadFile(Path.Combine(dir, MissionTextsTool.English)); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log?.WriteLine($"page texts: {e.Message}: the pages keep the original's words");
            return None;
        }
        Dictionary<string, Dictionary<string, string>> ours = [], fixes = [];
        foreach (var lang in MissionTexts.Languages)
        {
            if (Read(MissionTextsTool.FileOf(dir, lang, "mt"))?.Where(t => t.Value.Length > 0).ToDictionary() is { Count: > 0 } texts)  // an empty text is a missing one, never a blank label
                ours[FileCode(lang)] = texts;
            var path = MissionTextsTool.FileOf(dir, lang, "fix");
            if (Read(path) is not { } corrections)
                continue;
            var known = corrections.Where(t => !MissionTextsTool.Blank(t.Value) && english.ContainsKey(t.Key)).ToList();  // `check` reports the others
            var broken = known.Where(t => !PageTextsTool.SameMarkup(english[t.Key], t.Value)).Select(t => t.Key).ToHashSet();
            if (broken.Count > 0)
                log?.WriteLine($"page texts: {path}: left out, placeholders or markup differ from the English text's: {string.Join(", ", broken)}");
            if (known.Where(t => !broken.Contains(t.Key)).ToDictionary() is { Count: > 0 } good)
                fixes[FileCode(lang)] = good;
        }
        log?.WriteLine($"page texts: {dir}: {string.Join(", ", ours.Keys.Union(fixes.Keys).Order())}");
        return new(english, ours, fixes);

        Dictionary<string, string>? Read(string path)
        {
            if (!File.Exists(path))
                return null;
            try { return MissionTexts.ReadFile(path); }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                log?.WriteLine($"page texts: {path} is not read ({e.Message}): the original's words for it");
                return null;
            }
        }
    }

    /// <summary>The script with our texts: each key with a correction gets it in place, else each key whose text is the English one (<c>en.json</c>) gets our translation; each of either the script lacks (and <c>en.json</c> has)
    /// is added after the opening line. Any other text is the original's and stays, and so do the keys, their order and the wrapper. The script itself (the same string) when nothing changes: no texts for the language, or a
    /// script that is not one line an entry.</summary>
    public string Merge(string code, string script)
    {
        var mine = ours.GetValueOrDefault(code);
        var fix = fixes.GetValueOrDefault(code);
        if (mine is null && fix is null || !script.StartsWith(Opening + "\n", StringComparison.Ordinal))
            return script;
        var lines = script.Split('\n');
        HashSet<string> seen = [];
        var changed = false;
        for (var i = 1; i < lines.Length; i++)
        {
            if (Entry.Match(lines[i]) is not { Success: true } m)
                continue;
            var key = JsonSerializer.Deserialize<string>(m.Groups[1].Value)!;
            seen.Add(key);
            var corrected = fix?.GetValueOrDefault(key);
            var text = corrected ?? mine?.GetValueOrDefault(key);
            if (text is null)
                continue;
            var now = JsonSerializer.Deserialize<string>(m.Groups[2].Value);
            if (text != now && (corrected is not null || english.TryGetValue(key, out var en) && now == en))
                (lines[i], changed) = ($"{m.Groups[1].Value}: {Quote(text)}{m.Groups[3].Value}", true);
        }
        var added = (mine?.Keys ?? Enumerable.Empty<string>()).Union(fix?.Keys ?? Enumerable.Empty<string>()).Where(k => !seen.Contains(k) && english.ContainsKey(k))
            .Select(k => $"{Quote(k)}: {Quote(fix?.GetValueOrDefault(k) ?? mine![k])},").ToList();
        if (!changed && added.Count == 0)
            return script;
        return string.Join('\n', [lines[0], .. added, .. lines[1..]]);
    }

    /// <summary>The script with each key of <paramref name="needed"/> that it lacks added after the opening line: our text of the language, else the English one of `en.json`, else the one given; never an empty one.
    /// The same string when it lacks none, or is not one line an entry.</summary>
    public string Fill(string code, string script, IEnumerable<(string Key, string English)> needed)
    {
        if (!script.StartsWith(Opening + "\n", StringComparison.Ordinal))
            return script;
        var mine = ours.GetValueOrDefault(code);
        var add = new StringBuilder();
        foreach (var (key, given) in needed)
        {
            var name = Quote(key) + ":";
            if (script.Contains(name, StringComparison.Ordinal))
                continue;
            var text = mine?.GetValueOrDefault(key) ?? (english.GetValueOrDefault(key) is { Length: > 0 } en ? en : given);
            add.Append(name).Append(' ').Append(Quote(text)).Append(",\n");
        }
        return add.Length == 0 ? script : script.Insert(Opening.Length + 1, add.ToString());
    }

    readonly ConcurrentDictionary<string, (byte[] From, byte[]? To)> served = [];

    /// <summary>The bytes <paramref name="make"/> gives for the language's recorded script <paramref name="body"/>, null for the script as it is. Kept for the next request of that language while its body is the same bytes, so the merge
    /// runs once, not for every request of the page.</summary>
    public byte[]? Serve(string code, byte[] body, Func<byte[], byte[]?> make)
    {
        if (served.TryGetValue(code, out var s) && s.From.AsSpan().SequenceEqual(body))
            return s.To;
        var to = make(body);
        served[code] = (body, to);
        return to;
    }

    /// <summary>A JSON string with every character outside printable ASCII as a `\uXXXX` escape: the scripts are served as Latin-1 bytes.</summary>
    public static string Quote(string text)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in text)
            sb.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", < ' ' or > '~' => $"\\u{(int)c:x4}", _ => c.ToString() });
        return sb.Append('"').ToString();
    }

    /// <summary>The texts of a served script by key; <see cref="InvalidDataException"/> when it is not `hunterSetLocale({ … });` around a JSON object of texts (a duplicate key included).</summary>
    public static Dictionary<string, string> ReadScript(string script)
    {
        const string Closing = "});";
        var trimmed = script.TrimEnd('\n');
        if (!trimmed.StartsWith(Opening, StringComparison.Ordinal) || !trimmed.EndsWith(Closing, StringComparison.Ordinal))
            throw new InvalidDataException("not a locale script: hunterSetLocale({ … });");
        try
        {
            if (JsonNode.Parse(trimmed[(Opening.Length - 1)..^2]) is JsonObject o && o.All(p => p.Value is JsonValue v && v.TryGetValue<string>(out _)))
                return o.ToDictionary(p => p.Key, p => (string)p.Value!);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException(e.Message, e);
        }
        throw new InvalidDataException("not a flat JSON object of texts");
    }
}
