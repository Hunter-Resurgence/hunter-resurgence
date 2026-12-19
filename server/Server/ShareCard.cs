// The share link of a trophy shot with the owner's harvest card on it (#1962), the card version of the plain share link (<see cref="State.DisplayLink"/>, #1573): `/photos/<account>/card-<mac>-<language>-<settings>.jpg`.
// The server draws it the first time the link is read (<see cref="HarvestCardPainter"/>) and keeps the JPEG in the photo store, `card-<photo id>-<language>-<key>.jpg` next to the picture, named in the picture's row (`photos.card`), where <see cref="State.DropCardCopies"/> and the picture's and the account's deletes remove it.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    const string CardPrefix = "card-";

    // `<mac>` is the opaque part (<see cref="CardMac"/>); the language names the card's texts (`en` or a code of <see cref="MissionTexts.Languages"/>); the last eight digits of the settings key (<see cref="CardKey"/>) change the link
    // when the card does, so a chat that remembers a link's picture asks again; an old one is redirected to the current link.
    static readonly Regex CardName = new(@"\Acard-([0-9a-f]{32})-([A-Za-z]{2}(?:-[A-Za-z]{2})?)-([0-9a-f]{8})\.jpg\z", RegexOptions.ECMAScript);

    /// <summary>The language of the card's texts a request asks for (`lang`: the launcher's code or the game's): a code of <see cref="MissionTexts.Languages"/>, else `en`.</summary>
    static string CardLanguage(string? tag) => MissionTexts.Code(tag) ?? "en";

    /// <summary>The opaque part of a picture's card link: 32 hex digits of an HMAC-SHA256 of the picture keyed with the server's secret, like <see cref="DisplayName"/>.</summary>
    string CardMac(long account, string file) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Store.JwtKey, Encoding.UTF8.GetBytes($"photo-card:{account}/{file}")))[..32];

    /// <summary>What the card of the account's pictures is made of besides the picture: its settings, the language, the owner's handle, units, time zone and date format. 16 hex digits; a change of any of them is a new key, so a copy
    /// made under the old one is never served.</summary>
    string CardKey(long account, string lang, HarvestCardSettings settings) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{settings.ToJson().ToJsonString()}|{lang}|{Store.HandleOf(account)}|{Store.UsesImperial(account)}|{Store.DateFormatOf(account)}|{Store.TimeZoneOf(account)}|2")))[..16];

    static string CardLinkName(string mac, string lang, string key) => $"{CardPrefix}{mac}-{lang}-{key[..8]}.jpg";

    /// <summary>The card link of a picture on the website's host `site`, in the language `lang` (<see cref="CardLanguage"/>); `key` is the account's <see cref="CardKey"/>.</summary>
    string CardLink(long account, string file, string site, string lang, string key) =>
        PhotoUrl(account, CardLinkName(CardMac(account, file), lang, key), site);

    /// <summary>The answer to a read of the card link `name` (the part after the account): 200 with the card, the copy in the photo store or else drawn now and stored; 301 with the current link's path as the body when the key part of the name is not the
    /// current one (the settings, the handle or the units changed since the link was made: the CDN keeps the redirect); 503 when the draw could not run (too many at once or waiting, no memory), nothing stored; 404 for a name that is no card link of one of
    /// the account's gallery pictures, and for a picture with no kill (it has no card version). A picture <see cref="HarvestCardPainter.DrawAsync"/> cannot read (no JPEG, too large) is served as it is, never stored. The caller has checked the owner
    /// (<see cref="Store.Listed"/>). One copy per picture and language: `card-&lt;photo id&gt;-&lt;lang&gt;-&lt;key&gt;.jpg`, named in the picture's row (`photos.card`). The route is public and uncounted: a name with a wrong key or no such picture
    /// costs database reads only, never a store call, and the kill is looked up for the one picture, after the key is right.</summary>
    async Task<(int Status, byte[]? Body)> CardPictureAsync(long owner, string name)
    {
        if (CardName.Match(name) is not { Success: true } m) return (404, null);
        var lang = m.Groups[2].Value;
        if (lang != "en" && Array.IndexOf(MissionTexts.Languages, lang) < 0) return (404, null);
        (long Id, string? File) hit;
        using (var con = Con(owner))
            hit = con.Rows($"SELECT id, file FROM photos WHERE account_id = $a AND file IS NOT NULL AND (photo_type IN ({GalleryTypes}) OR saved IS NOT NULL)")
                .Select(r => ((long)r[0], (string?)(string)r[1])).FirstOrDefault(r => CardMac(owner, r.Item2!) == m.Groups[1].Value);
        if (hit.File is not { } file) return (404, null);
        var id = hit.Id;
        var settings = Store.HarvestCardOf(owner);
        var key = CardKey(owner, lang, settings);
        if (m.Groups[3].Value != key[..8]) return (301, Encoding.UTF8.GetBytes($"{PHOTO_PREFIX}{owner}/{CardLinkName(m.Groups[1].Value, lang, key)}"));
        // a picture whose kill is gone from the gallery (rescored out, disqualified) has no card, whatever copy is stored
        if (OwnRows(owner, null, kills: true, thumbnails: false, only: id).FirstOrDefault().Row?["kill"] is not JsonValue killId) return (404, null);
        var copy = CardCopyName(id, lang, key);
        if (Photos.Read(owner, copy) is { } kept) return (200, kept);
        if (PublicSheet(owner, (long)killId) is not { } sheet || Photos.Read(owner, file) is not { } original) return (404, null);
        var (drawn, retry) = await HarvestCardPainter.DrawAsync(original, settings, CardLines(owner, sheet, settings, lang));
        if (retry) return (503, null);
        if (drawn is null) return (200, original);
        lock (PhotoLock(owner))  // a delete of the picture holds it: a copy is not written for a picture that is gone
        {
            using var con = Con(owner);
            if (con.Rows("SELECT card FROM photos WHERE account_id = $a AND id = ?", id).FirstOrDefault() is not { } row) return (200, drawn);
            var copies = CardCopies(row[0]);
            var older = copies[lang] is JsonValue v && v.TryGetValue<string>(out var was) && was != key ? CardCopyName(id, lang, was) : null;
            copies[lang] = key;
            con.Exec("UPDATE photos SET card = ? WHERE account_id = $a AND id = ?", copies.ToJsonString(), id);  // the row first: a copy is never in the store without the row naming it
            Photos.Write(owner, copy, drawn);
            if (older is not null) Photos.Delete(owner, older);  // one copy a picture and language: the one of other settings goes
        }
        return (200, drawn);
    }

    static string CardCopyName(long photo, string lang, string key) => $"{CardPrefix}{photo}-{lang}-{key}.jpg";

    /// <summary>The copies a picture's `card` column names: `{"<language>": "<key>"}`; none for NULL.</summary>
    internal static JsonObject CardCopies(object? column) => column is string s && JsonNode.Parse(s) is JsonObject o ? o : [];

    /// <summary>The store names of the copies <paramref name="copies"/> (<see cref="CardCopies"/>) names for the picture `photo`.</summary>
    internal static IEnumerable<string> CardNames(long photo, JsonObject copies) =>
        copies.Select(c => c.Value is JsonValue v && v.TryGetValue<string>(out var key) ? CardCopyName(photo, c.Key, key) : null).OfType<string>();

    /// <summary><see cref="DropCardCopies"/> after an operator command has committed: a store failure is the message returned (null: dropped), never an exception that stops the command or hides what it wrote.</summary>
    string? TryDropCardCopies(long account)
    {
        try
        {
            DropCardCopies(account);
            return null;
        }
        catch (Exception e)
        {
            return $"the card copies of account {account} were not dropped: {e.Message} (run the command again, or change the card's settings)";
        }
    }

    /// <summary>Remove the card copies of the account's pictures (its card settings changed, an admin command changed its kills). The copies are named in the rows (`photos.card`): no store listing, and no store call when there is none.
    /// The delete of a picture removes its own (<see cref="DeletePhoto"/>), a restore its restored pictures' (<see cref="StaleNames"/>).</summary>
    public void DropCardCopies(long account)
    {
        lock (PhotoLock(account))  // a draw writing a copy holds it
        {
            using var con = Con(account);
            foreach (var r in con.Rows("SELECT id, card FROM photos WHERE account_id = $a AND card IS NOT NULL"))
            {
                foreach (var name in CardNames((long)r[0], CardCopies(r[1])))
                    Photos.Delete(account, name);
                con.Exec("UPDATE photos SET card = NULL WHERE account_id = $a AND id = ?", (long)r[0]);
            }
        }
    }

    [GeneratedRegex(@"\s*\([^()]*\)\s*$")]
    private static partial Regex ShotCoordinates();

    /// <summary>The lines of a kill's sheet (<see cref="PublicSheet"/>), in the order of the settings' fields, in the owner's language and units: the website's `HarvestCardLines` (the viewer's card, #1961) with the same labels and value formats. A field the kill has
    /// nothing for (no score, no organ hit) is left out. The species and the labels are the website's texts in the language, the weapon, the ammunition and the reserve the sheet's English.</summary>
    internal List<CardLine> CardLines(long owner, JsonObject sheet, HarvestCardSettings settings, string lang)
    {
        var imperial = Store.UsesImperial(owner);
        static string N(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        double Real(string key) => Py.IsNum(sheet[key]) ? Py.D(sheet[key]) : 0;
        string Text(string key) => sheet[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        string? Value(string field)
        {
            switch (field)
            {
                case "species":
                    return CardTexts.Species(lang, Text("species")) + (Text("gender") switch { "male" => " (M)", "female" => " (F)", _ => "" });
                case "score":
                    return sheet["hasScore"]?.GetValue<bool>() == true ? Real("score").ToString("0.0000", CultureInfo.InvariantCulture) : null;
                case "weapon":
                    return Text("weapon") is { Length: > 0 } weapon ? Text("ammo") is { Length: > 0 } ammo ? $"{weapon} / {ammo}" : weapon : null;
                case "distance":
                    var m = Real("distanceM");
                    return m <= 0 ? null : imperial ? $"{N(m * Yards)} yd" : $"{N(m)} m";
                case "organs":
                    var organs = (sheet["shotRows"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(r => r["organKeys"] as JsonArray ?? []).Select(k => (string)k!).Distinct()
                        .Select(k => CardTexts.Organ(lang, k)).Where(t => t is not null).ToList();
                    return organs.Count == 0 ? null : string.Join(", ", organs);
                case "shooter":
                    return Store.HandleOf(owner);
                case "reserve":
                    return ShotCoordinates().Replace(Text("shotLocation"), "");  // "<reserve> (<x>, <z>)"
                case "date":
                    return Real("when") > 0 ? CardDate((long)Real("when"), Store.TimeZoneOf(owner)).ToString(Store.DateFormatOf(owner), CultureInfo.InvariantCulture) : null;
                case "weight":
                    var kg = Real("weightKg");
                    return kg <= 0 ? null : imperial ? $"{N(kg * Pounds)} lbs" : $"{N(kg)} kg";
                default:
                    return null;
            }
        }
        return [.. settings.Fields.Select(k => new CardLine(k, CardTexts.Label(lang, k), Value(k) ?? "")).Where(l => l.Value.Length > 0)];
    }

    // the client's conversions (`Fmt.Yards`, `Fmt.Pounds`)
    const double Yards = 1.09361, Pounds = 2.20462;

    /// <summary>The moment in the owner's time zone; UTC for the browser's (empty) and for a name this machine has no zone for.</summary>
    static DateTime CardDate(long unix, string zone)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
        try
        {
            return zone == "" ? utc : TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.FindSystemTimeZoneById(zone));
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return utc;
        }
    }
}

/// <summary>The words of the card the server has in the owner's language: the field labels, the species and the organs, as the website's `src/Ui/Strings*.resx` texts under their keys (`card-texts.json`; a test keeps them equal).</summary>
static class CardTexts
{
    static readonly Lazy<Dictionary<string, Dictionary<string, string>>> All = new(() =>
    {
        using var stream = typeof(CardTexts).Assembly.GetManifestResourceStream("card-texts.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream)!;
    });

    // the species' English name -> its key, like the website's `Terms.Term(english)`
    static readonly Lazy<Dictionary<string, string>> SpeciesKeys = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, text) in All.Value["en"])
            if (key.StartsWith("Term.species.", StringComparison.Ordinal)) map.TryAdd(text, key);  // two species can share a name: the first wins, as the website's
        return map;
    });

    internal static Dictionary<string, Dictionary<string, string>> Table => All.Value;

    // English where the language has none, as the website's localizer
    static string? Get(string lang, string key) => All.Value.GetValueOrDefault(lang)?.GetValueOrDefault(key) ?? All.Value["en"].GetValueOrDefault(key);

    /// <summary>The species in the language, as the sheet's English when it is no known species.</summary>
    public static string Species(string lang, string english) => SpeciesKeys.Value.TryGetValue(english, out var key) ? Get(lang, key)! : english;

    /// <summary>The name of a card field in the language (the card draws none before the species); the sheet's labels without their closing colon.</summary>
    public static string Label(string lang, string field) => field switch
    {
        "species" => Get(lang, "Stat.Species")!,
        "score" => Bare(Get(lang, "Sheet.trophy_score")!),
        "weapon" => Get(lang, "Stat.Weapon")!,
        "distance" => Get(lang, "Card.Distance")!,
        "organs" => Get(lang, "Card.Organs")!,
        "shooter" => Bare(Get(lang, "Sheet.score_hunter")!),
        "reserve" => Get(lang, "Stat.Reserve")!,
        "date" => Bare(Get(lang, "Sheet.score_harvest_time")!),
        _ => Get(lang, "Stat.Weight")!,
    };

    static string Bare(string label) => label.TrimEnd(':', '\uFF1A', ' ', '\u00A0');

    /// <summary>The text of an organ key of the score sheet (`animal_organ_heart`; `animal_organ_spine:3` puts its number in the text) in the language, English where the language has none; null for a key that is none.</summary>
    public static string? Organ(string lang, string key)
    {
        var parts = key.Split(':');
        var text = Get(lang, "Sheet." + parts[0]);
        return text is null ? null : parts.Length > 1 ? text.Replace("{0}", parts[1], StringComparison.Ordinal) : text;
    }
}
