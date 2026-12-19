// The share link of a trophy shot with the owner's harvest card on it (#1962), the card version of the plain share link (<see cref="State.DisplayLink"/>, #1573): `/photos/<account>/card-<mac>-<language>-<settings>.jpg`.
// The server draws it the first time the link is read (<see cref="HarvestCardPainter"/>) and keeps the JPEG in the photo store, `card-<photo id>-<language>-<key>.jpg` next to the picture, named in the picture's row (`photos.card`), where <see cref="State.DropCardCopies"/> and the picture's and the account's deletes remove it.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    const string CardPrefix = "card-";

    // `<photo id>` and `<mac>` are the opaque part (<see cref="CardMac"/>): the id finds the picture's row, the MAC proves the link was made by this server for that picture; the language names the card's texts (`en` or a code of
    // <see cref="MissionTexts.Languages"/>); the last eight digits of the settings key (<see cref="CardKey"/>) change the link when the card does, so a chat that remembers a link's picture asks again; an old one is redirected to the current link.
    static readonly Regex CardName = new(@"\Acard-([0-9]{1,18})-([0-9a-f]{32})-([A-Za-z]{2}(?:-[A-Za-z]{2})?)-([0-9a-f]{8})\.jpg\z", RegexOptions.ECMAScript);

    /// <summary>The language of the card's texts a request asks for (`lang`: the launcher's code or the game's): a code of <see cref="MissionTexts.Languages"/>, else `en`.</summary>
    static string CardLanguage(string? tag) => MissionTexts.Code(tag) ?? "en";

    /// <summary>The opaque part of a picture's card link: 32 hex digits of an HMAC-SHA256 of the picture keyed with the server's secret, like <see cref="DisplayName"/>.</summary>
    string CardMac(long account, string file) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Store.JwtKey, Encoding.UTF8.GetBytes($"photo-card:{account}/{file}")))[..32];

    /// <summary>What the card of the account's pictures is made of besides the picture: its settings, the language, the owner's handle, units, time zone and date format. 16 hex digits; a change of any of them is a new key, so a copy
    /// made under the old one is never served. What the kill's facts are is not in it: a command that changes them drops the copies (<see cref="DropCardCopies"/>).</summary>
    string CardKey(long account, string lang, HarvestCardSettings settings) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{settings.ToJson().ToJsonString()}|{lang}|{Store.HandleOf(account)}|{Store.UsesImperial(account)}|{Store.DateFormatOf(account)}|{Store.TimeZoneOf(account)}|2")))[..16];

    static string CardLinkName(long photo, string mac, string lang, string key) => $"{CardPrefix}{photo}-{mac}-{lang}-{key[..8]}.jpg";

    /// <summary>The card link of a picture on the website's host `site`, in the language `lang` (<see cref="CardLanguage"/>); `key` is the account's <see cref="CardKey"/>.</summary>
    string CardLink(long account, long photo, string file, string site, string lang, string key) =>
        PhotoUrl(account, CardLinkName(photo, CardMac(account, file), lang, key), site);

    /// <summary>The drawn copies live in a folder of their own in the photo store, the account's id negated: no route of this server or of an older one serves a name from it (a stored name is looked up in the account's own folder),
    /// the account's name list never holds them, and nothing that lists, moves or sweeps the players' folders (`admin photos-move`, the evidence archive) sees them. Beside the name list: a copy's write or delete is no change of the account's pictures.</summary>
    internal IPhotoStore Cards => Photos is KnownNamesPhotoStore known ? known.Inner : Photos;

    internal static long CardFolder(long account) => -account;

    /// <summary>What a share link answers (<see cref="CardPictureAsync"/>): 200 with the card, or with the plain picture of one that cannot be drawn (`Cache` false); 302 with the current link's path as the body when the key part of the name is
    /// not the current one; 404; 503 for a draw that could not run. `Cache`: the answer may be kept by anyone for a while (a card of the current settings); a redirect, a plain picture and a 503 never.</summary>
    internal readonly record struct CardReply(int Status, byte[]? Body, bool Cache = false);

    static readonly CardReply Busy = new(503, null);

    /// <summary>The names of a picture's drawn copies, as its row (`photos.card`) keeps them: `Live`, the copy of each language that is served, by its key; `Gone`, the store names of copies that are not served any more and whose delete failed, tried again
    /// by the next draw, drop or delete of the picture.</summary>
    internal sealed class CardRow
    {
        public readonly Dictionary<string, string> Live = [];
        public readonly List<string> Gone = [];

        public static CardRow Parse(object? column)
        {
            var row = new CardRow();
            if (column is string s && JsonNode.Parse(s) is JsonObject o)
            {
                if (o["c"] is JsonObject c)
                    foreach (var (lang, key) in c)
                        if (key is JsonValue k && k.TryGetValue<string>(out var text)) row.Live[lang] = text;
                if (o["x"] is JsonArray x)
                    foreach (var n in x)
                        if (n is JsonValue v && v.TryGetValue<string>(out var name)) row.Gone.Add(name);
            }
            return row;
        }

        /// <summary>The column's value; null when there is nothing to keep.</summary>
        public string? ToColumn() => Live.Count == 0 && Gone.Count == 0 ? null
            : new JsonObject { ["c"] = new JsonObject(Live.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value))), ["x"] = new JsonArray([.. Gone.Select(n => (JsonNode?)n)]) }.ToJsonString();

        /// <summary>Every store name the row holds for the picture `photo`, served or not.</summary>
        public List<string> Names(long photo) => [.. Live.Select(c => CardCopyName(photo, c.Key, c.Value)).Concat(Gone)];
    }

    static string CardCopyName(long photo, string lang, string key) => $"{CardPrefix}{photo}-{lang}-{key}.jpg";

    // the copies being drawn now, by picture, language and key: a request for one of them waits for the draw that runs instead of drawing again
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<CardReply>> cardFills = new();

    /// <summary>The answer to a read of the card link `name` (the part after the account), see <see cref="CardReply"/>. The caller has checked the owner (<see cref="Store.Listed"/>). The route is public and uncounted, so the work a request costs is
    /// bounded by what it has proved: a name that is not a link of this server costs one row read and one HMAC; a link of an older key a redirect; a copy the row names one read of the store. A copy that is not there is drawn, once however many ask at
    /// the same time, and only by a request that has a turn (<see cref="HarvestCardPainter.EnterAsync"/>: two at a time, a few waiting, the others 503 at once): the kill, the score sheet, the original and the draw are all behind it.
    /// A draw is published only if the account's card generation (<see cref="Store.CardGeneration"/>) is still the one it began under: a rescore, a settings change or an admin command that dropped the copies meanwhile makes it 503, never a copy.</summary>
    async Task<CardReply> CardPictureAsync(long owner, string name)
    {
        if (CardName.Match(name) is not { Success: true } m) return new(404, null);
        var (mac, lang) = (m.Groups[2].Value, m.Groups[3].Value);
        if (lang != "en" && Array.IndexOf(MissionTexts.Languages, lang) < 0 || !long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return new(404, null);
        string file;
        CardRow copies;
        using (var con = Con(owner))
        {
            if (con.Rows($"SELECT file, card FROM photos WHERE account_id = $a AND id = ? AND file IS NOT NULL AND (photo_type IN ({GalleryTypes}) OR saved IS NOT NULL)", id).FirstOrDefault() is not { } row
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(CardMac(owner, (string)row[0])), Encoding.ASCII.GetBytes(mac)))
                return new(404, null);
            (file, copies) = ((string)row[0], CardRow.Parse(row[1]));
        }
        var generation = Store.CardGeneration(owner);  // before the settings and everything else the card is made of is read
        var settings = Store.HarvestCardOf(owner);
        var key = CardKey(owner, lang, settings);
        if (m.Groups[4].Value != key[..8]) return new(302, Encoding.UTF8.GetBytes($"{PHOTO_PREFIX}{owner}/{CardLinkName(id, mac, lang, key)}"));
        if (Served(owner, id, lang, key, copies) is { } kept) return new(200, kept, true);
        var fill = $"{owner}/{id}/{lang}/{key}";
        var mine = new TaskCompletionSource<CardReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = cardFills.GetOrAdd(fill, mine.Task);
        if (!ReferenceEquals(running, mine.Task)) return await running;
        CardReply reply;
        try
        {
            reply = await FillCard(owner, id, file, lang, key, settings, generation);
        }
        catch (Exception e)
        {
            cardFills.TryRemove(fill, out _);
            mine.SetException(e);
            _ = mine.Task.Exception;  // seen, whether or not another request waited
            throw;
        }
        cardFills.TryRemove(fill, out _);
        mine.SetResult(reply);
        return reply;
    }

    /// <summary>The stored copy the row names for the language under exactly this key; null when the row names another or the store has none.</summary>
    byte[]? Served(long owner, long photo, string lang, string key, CardRow copies) =>
        copies.Live.GetValueOrDefault(lang) == key ? Cards.Read(CardFolder(owner), CardCopyName(photo, lang, key)) : null;

    async Task<CardReply> FillCard(long owner, long id, string file, string lang, string key, HarvestCardSettings settings, long generation)
    {
        if (!await HarvestCardPainter.EnterAsync()) return Busy;
        try
        {
            using (var con = Con(owner))
            {
                if (con.Rows("SELECT card FROM photos WHERE account_id = $a AND id = ?", id).FirstOrDefault() is not { } row) return new(404, null);  // deleted while this waited
                if (Served(owner, id, lang, key, CardRow.Parse(row[0])) is { } appeared) return new(200, appeared, true);  // made while this waited
            }
            // a picture whose kill is gone from the gallery (rescored out, disqualified) has no card
            if (OwnRows(owner, null, kills: true, thumbnails: false, only: id).FirstOrDefault().Row?["kill"] is not JsonValue killId) return new(404, null);
            if (PublicSheet(owner, (long)killId) is not { } sheet || Photos.Read(owner, file) is not { } original) return new(404, null);
            var (drawn, outcome) = HarvestCardPainter.Draw(original, settings, CardLines(owner, sheet, settings, lang));
            return outcome switch
            {
                CardDraw.Retry => Busy,
                CardDraw.Plain => new(200, original),  // no JPEG this reads: the picture as it is, kept by nobody under the card's name
                _ => Publish(owner, id, lang, key, generation, drawn!),
            };
        }
        finally
        {
            HarvestCardPainter.Leave();
        }
    }

    /// <summary>Store a drawn card and name it in the picture's row, in this order: the row names the copy before the store has it, so a drop finds it whenever it exists. Under <see cref="PhotoLock"/> (a delete of the picture and a drop hold it); the account's card
    /// generation is read again before the row changes and after the copy is written, so a drop in this process or in an admin command's, at any point of it, leaves no copy behind: one that came between is deleted here and the draw is 503.</summary>
    CardReply Publish(long owner, long id, string lang, string key, long generation, byte[] drawn)
    {
        var (folder, copy) = (CardFolder(owner), CardCopyName(id, lang, key));
        lock (PhotoLock(owner))
        {
            using var con = Con(owner);
            if (con.Rows("SELECT card FROM photos WHERE account_id = $a AND id = ?", id).FirstOrDefault() is not { } row) return new(404, null);
            if (Store.CardGeneration(owner) != generation) return Busy;
            var copies = CardRow.Parse(row[0]);
            if (copies.Live.TryGetValue(lang, out var was) && was != key) copies.Gone.Add(CardCopyName(id, lang, was));  // one copy a picture and language: the one of other settings goes
            copies.Live[lang] = key;
            con.Exec("UPDATE photos SET card = ? WHERE account_id = $a AND id = ?", copies.ToColumn(), id);
            Cards.Write(folder, copy, drawn);
            if (copies.Gone.Count > 0)
            {
                DeleteCards(folder, copies.Gone);  // a failure leaves the names in the row: the next draw, drop or delete of the picture tries again
                con.Exec("UPDATE photos SET card = ? WHERE account_id = $a AND id = ?", copies.ToColumn(), id);
            }
            if (Store.CardGeneration(owner) == generation) return new(200, drawn, true);
            Cards.Delete(folder, copy);
            return Busy;
        }
    }

    /// <summary>Delete the copies `names` from the account's card folder, taking each name that is gone out of the list; the first failure (the store is down) is returned after every name was tried, the names it left stay in the list.</summary>
    Exception? DeleteCards(long folder, List<string> names)
    {
        Exception? failed = null;
        for (var i = names.Count - 1; i >= 0; i--)
            try
            {
                Cards.Delete(folder, names[i]);
                names.RemoveAt(i);
            }
            catch (Exception e)
            {
                failed ??= e;
            }
        return failed;
    }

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
            return $"the card copies of account {account} were not dropped: {e.Message} (run the command again, or `admin card-copies --account {account}`)";
        }
    }

    /// <summary>Remove the card copies of the account's pictures (its card settings changed, an admin command changed its kills) and make every draw that is running publish nothing (<see cref="Store.BumpCardGeneration"/>). The copies are named in the rows
    /// (`photos.card`): no store listing, and no store call when there is none. A copy that cannot be deleted stays named in its row, no longer served, and is tried again; the failure is thrown after every row was handled.
    /// The delete of a picture removes its own (<see cref="DeletePhoto"/>), a restore its restored pictures' (<see cref="StaleNames"/>).</summary>
    public void DropCardCopies(long account)
    {
        lock (PhotoLock(account))  // a draw publishing a copy holds it
        {
            Store.BumpCardGeneration(account);
            using var con = Con(account);
            Exception? failed = null;
            foreach (var r in con.Rows("SELECT id, card FROM photos WHERE account_id = $a AND card IS NOT NULL"))
            {
                var names = CardRow.Parse(r[1]).Names((long)r[0]);
                var failure = DeleteCards(CardFolder(account), names);
                failed ??= failure;
                var left = new CardRow();
                left.Gone.AddRange(names);
                con.Exec("UPDATE photos SET card = ? WHERE account_id = $a AND id = ?", left.ToColumn(), (long)r[0]);
            }
            if (failed is not null) ExceptionDispatchInfo.Throw(failed);
        }
    }

    /// <summary>Every picture of the account, the drawn card copies' folder included: what an account's deletion removes.</summary>
    internal int DeleteAllPictures(long account) => Photos.DeleteAccount(account) + Cards.DeleteAccount(CardFolder(account));

    /// <summary>`admin card-copies`: delete everything in the account's card folder, whether a row names it or not (copies a failed delete, an older server's delete or a restored database lost the names of), and clear the rows' names. How many were removed.</summary>
    public int PurgeCardCopies(long account)
    {
        lock (PhotoLock(account))
        {
            Store.BumpCardGeneration(account);
            var removed = Cards.DeleteAccount(CardFolder(account));
            using var con = Con(account);
            con.Exec("UPDATE photos SET card = NULL WHERE account_id = $a AND card IS NOT NULL");
            return removed;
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
