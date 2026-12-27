using System.Globalization;
using System.Text.Json;

namespace Resurgence.Server;

/// <summary>The server's own inbox messages (and the "challenge completed" toast) in the 18 languages and English (`inbox-texts.json`, one table per language). A message is written in the receiver's language when it is
/// sent (<see cref="Uploads.Notify(Db, Func{string?, string}, string?)"/>) and stays as written. The Messages pages are web pages: no font limit, unlike the toasts.
/// Text an operator types (a message, the reason of a rejection) and the detail after "This backup cannot be restored:" are sent as typed, in no other language: write in a language the player reads.</summary>
static class InboxTexts
{
    static readonly Lazy<Dictionary<string, Dictionary<string, string>>> All = new(() =>
    {
        using var stream = typeof(InboxTexts).Assembly.GetManifestResourceStream("inbox-texts.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream)!;
    });

    internal static Dictionary<string, Dictionary<string, string>> Table => All.Value;

    /// <summary>The text of <paramref name="key"/> in the language (a launcher's or a game's code; English for none and for any other), `{0}`.. filled with <paramref name="args"/>.</summary>
    public static string Say(string? lang, string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, All.Value[MissionTexts.Code(lang) ?? "en"][key], args);

    /// <summary>The message of a competition's prize: the sentence of the place (1 to 3), then what it pays. The trophy is named by its medal, which its picture's name ends in (gold, silver, bronze); any other is "a trophy".</summary>
    public static string Prize(string? lang, int place, string competition, long em, long gm, string? trophy)
    {
        var parts = new List<string>(3);
        if (em > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{em} em$"));
        if (gm > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{gm} gm$"));
        if (trophy is not null) parts.Add(Say(lang, trophy[(trophy.LastIndexOf('_') + 1)..] is "gold" or "silver" or "bronze" ? "prize_" + trophy[(trophy.LastIndexOf('_') + 1)..] : "prize_trophy"));
        var sentence = Say(lang, $"prize_{place}", competition);
        return parts.Count == 0 ? sentence : $"{sentence} {Say(lang, "prize_what", List(lang, parts))}";
    }

    /// <summary>"a", "a and b", "a, b and c" in the language; empty for no part.</summary>
    public static string List(string? lang, IReadOnlyList<string> parts) =>
        parts.Count < 2 ? string.Concat(parts) : $"{string.Join(", ", parts.Take(parts.Count - 1))} {Say(lang, "and")} {parts[^1]}";
}
