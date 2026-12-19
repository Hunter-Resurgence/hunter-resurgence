// The share link of a trophy shot with the owner's harvest card on it (#1962), the card version of the plain share link (<see cref="State.DisplayLink"/>, #1573): `/photos/<account>/card-<mac>-<language>-<settings>.jpg`.
// The server draws it the first time the link is read (<see cref="HarvestCardPainter"/>) and keeps the JPEG in the photo store, `card-<photo id>-<language>-<key>.jpg` next to the picture, where <see cref="State.DropCardCopies"/> and the picture's and the account's deletes remove it.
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

    /// <summary>The settings of the owner's card. ponytail: the default card until #1961's `Store.HarvestCardOf` replaces this.</summary>
    internal Func<long, HarvestCardSettings> CardSettingsOf { get; set; } = _ => HarvestCardSettings.Default;

    /// <summary>The language of the card's texts a request asks for (`lang`: the launcher's code or the game's): a code of <see cref="MissionTexts.Languages"/>, else `en`.</summary>
    static string CardLanguage(string? tag) => MissionTexts.Code(tag) ?? "en";

    /// <summary>The opaque part of a picture's card link: 32 hex digits of an HMAC-SHA256 of the picture keyed with the server's secret, like <see cref="DisplayName"/>.</summary>
    string CardMac(long account, string file) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Store.JwtKey, Encoding.UTF8.GetBytes($"photo-card:{account}/{file}")))[..32];

    /// <summary>What the card of the account's pictures is made of besides the picture: its settings, the language, the owner's handle, units, time zone and date format. 16 hex digits; a change of any of them is a new key, so a copy
    /// made under the old one is never served.</summary>
    string CardKey(long account, string lang) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{CardSettingsOf(account).ToJson().ToJsonString()}|{lang}|{Store.HandleOf(account)}|{Store.UsesImperial(account)}|{Store.DateFormatOf(account)}|{Store.TimeZoneOf(account)}|1")))[..16];

    static string CardLinkName(string mac, string lang, string key) => $"{CardPrefix}{mac}-{lang}-{key[..8]}.jpg";

    /// <summary>The card link of a picture on the website's host `site`, in the language `lang` (<see cref="CardLanguage"/>); `key` is the account's <see cref="CardKey"/>.</summary>
    string CardLink(long account, string file, string site, string lang, string key) =>
        PhotoUrl(account, CardLinkName(CardMac(account, file), lang, key), site);

    /// <summary>The answer to a read of the card link `name` (the part after the account): 200 with the card, the copy in the photo store or else drawn now and stored; 301 with the current link's path as the body when the key part of the name is not the
    /// current one (the settings, the handle or the units changed since the link was made: the CDN keeps the redirect); 503 when the draw could not run (too many at once, no memory), nothing stored; 404 for a name that is no card link of one of
    /// the account's gallery pictures, and for a picture with no kill (it has no card version). A picture <see cref="HarvestCardPainter.Draw"/> cannot read (no JPEG, too large) is served as it is, never stored. The caller has checked the owner
    /// (<see cref="Store.Listed"/>). One copy per picture and language: `card-&lt;photo id&gt;-&lt;lang&gt;-&lt;key&gt;.jpg`.</summary>
    (int Status, byte[]? Body) CardPicture(long owner, string name)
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
        // a picture whose kill is gone from the gallery (rescored out, disqualified) has no card, whatever copy is stored
        if (OwnRows(owner, null, kills: true, thumbnails: false).FirstOrDefault(r => (long)r.Row["id"]! == id).Row?["kill"] is not JsonValue killId) return (404, null);
        var key = CardKey(owner, lang);
        if (m.Groups[3].Value != key[..8]) return (301, Encoding.UTF8.GetBytes($"{PHOTO_PREFIX}{owner}/{CardLinkName(m.Groups[1].Value, lang, key)}"));
        var copy = $"{CardPrefix}{id}-{lang}-{key}.jpg";
        if (Photos.Read(owner, copy) is { } kept) return (200, kept);
        if (PublicSheet(owner, (long)killId) is not { } sheet || Photos.Read(owner, file) is not { } original) return (404, null);
        var settings = CardSettingsOf(owner);
        var drawn = HarvestCardPainter.Draw(original, settings, CardLines(owner, sheet, settings, lang), out var retry);
        if (retry) return (503, null);
        if (drawn is null) return (200, original);
        lock (PhotoLock(owner))  // a delete of the picture holds it: a copy is not written for a picture that is gone
        {
            using var con = Con(owner);
            if (con.Scalar("SELECT 1 FROM photos WHERE account_id = $a AND id = ?", id) is null) return (200, drawn);
            DropCardCopies(owner, id, lang);  // one copy a picture and language: the ones of other settings go
            Photos.Write(owner, copy, drawn);
        }
        return (200, drawn);
    }

    /// <summary>Remove the card copies of one picture (and one language of it), or, without `photo`, of the account (its card settings changed, or a restore replaced its pictures). Listed from the name list of the store
    /// (<see cref="PhotoNames"/>), so a bucket is not asked.</summary>
    public void DropCardCopies(long account, long? photo = null, string? lang = null)
    {
        foreach (var name in PhotoNames(account, photo is { } id ? $"{CardPrefix}{id}-{(lang is null ? "" : lang + "-")}" : CardPrefix).ToList())
            Photos.Delete(account, name);
    }

    /// <summary>The card's texts of a kill's sheet (<see cref="PublicSheet"/>), in the order of the settings' fields, in the owner's language and units; a field the kill has nothing for (no score, no organ hit) is left out. The words are the website's: the species, the reserve and
    /// the items in English as the sheet has them, the organs in the language.</summary>
    internal List<string> CardLines(long owner, JsonObject sheet, HarvestCardSettings settings, string lang)
    {
        var imperial = Store.UsesImperial(owner);
        string Number(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);
        double Real(string key) => Py.IsNum(sheet[key]) ? Py.D(sheet[key]) : 0;
        string Text(string key) => sheet[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        string? Field(string field)
        {
            switch (field)
            {
                case "species":
                    return Text("species") + (Text("gender") switch { "male" => " (M)", "female" => " (F)", _ => "" });
                case "score":
                    return sheet["hasScore"]?.GetValue<bool>() == true ? Number(Real("score"), "0.0000") : null;
                case "weapon":
                    return Text("weapon") is { Length: > 0 } weapon ? weapon + (Text("ammo") is { Length: > 0 } ammo ? " · " + ammo : "") : null;
                case "distance":
                    var m = Real("distanceM");
                    return m <= 0 ? null : imperial ? $"{Number(m * 1.09361, "0.00")}yd ({Number(m, "0.00")}m)" : $"{Number(m, "0.00")}m ({Number(m * 3.28084, "0.00")}ft)";
                case "organs":
                    var organs = (sheet["shotRows"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(r => r["organKeys"] as JsonArray ?? []).Select(k => (string)k!).Distinct()
                        .Select(k => CardTexts.Organ(lang, k)).Where(t => t is not null).ToList();
                    return organs.Count == 0 ? null : string.Join(", ", organs);
                case "shooter":
                    return Store.HandleOf(owner);
                case "reserve":
                    var place = Text("shotLocation");  // "<reserve> (<x>, <z>)"
                    return place.LastIndexOf(" (", StringComparison.Ordinal) is > 0 and var at ? place[..at] : place is "" ? null : place;
                case "date":
                    return Real("when") > 0 ? CardDate((long)Real("when"), Store.TimeZoneOf(owner)).ToString(Store.DateFormatOf(owner), CultureInfo.InvariantCulture) : null;
                case "weight":
                    var kg = Real("weightKg");
                    return kg <= 0 ? null : imperial ? $"{Number(kg * 2.20462, "0.0")} lbs ({Number(kg, "0.000")} kg)" : $"{Number(kg, "0.000")} kg ({Number(kg * 2.20462, "0.0")} lbs)";
                default:
                    return null;
            }
        }
        return [.. settings.Fields.Select(Field).OfType<string>().Where(t => t != "")];
    }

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

/// <summary>The words of the card the server has in the owner's language: the organs, as the website's `Sheet.animal_organ_*` texts (`card-organs.json`, made from `src/Ui/Strings*.resx`; a test keeps them equal).</summary>
static class CardTexts
{
    static readonly Lazy<Dictionary<string, Dictionary<string, string>>> All = new(() =>
    {
        using var stream = typeof(CardTexts).Assembly.GetManifestResourceStream("card-organs.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream)!;
    });

    internal static Dictionary<string, Dictionary<string, string>> Table => All.Value;

    /// <summary>The text of an organ key of the score sheet (`animal_organ_heart`; `animal_organ_spine:3` puts its number in the text) in the language, English where the language has none; null for a key that is none.</summary>
    public static string? Organ(string lang, string key)
    {
        var parts = key.Split(':');
        var text = All.Value.GetValueOrDefault(lang)?.GetValueOrDefault(parts[0]) ?? All.Value["en"].GetValueOrDefault(parts[0]);
        return text is null ? null : parts.Length > 1 ? text.Replace("{0}", parts[1], StringComparison.Ordinal) : text;
    }
}
