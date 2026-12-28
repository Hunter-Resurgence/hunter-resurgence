// The share link of a trophy shot with the owner's harvest card on it (#1962), the card version of the plain share link (<see cref="State.DisplayLink"/>, #1573): `/photos/<account>/card-<photo id>-<mac>-<language>-<settings>.jpg`.
// The server draws it the first time the link is read (<see cref="HarvestCardPainter"/>) and keeps the JPEG in the photo store, in a folder of its own (`-<account>`), named by the picture, language, settings and the account's card token (<see cref="Store.CardToken"/>): a drop of the copies (<see cref="State.DropCardCopies"/>) replaces the token, so the copies of before are never asked for again, and sweeps them.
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

    // `<photo id>` and `<mac>` are the opaque part (<see cref="CardMac"/>): the id finds the picture's row, the MAC proves the link was made by this server for that picture; the language names the card's texts (`en` or a code of
    // <see cref="MissionTexts.Languages"/>); the last eight digits of the settings key (<see cref="CardKey"/>) change the link when the card does, so a chat that remembers a link's picture asks again; an old one is redirected to the current link.
    static readonly Regex CardName = new(@"\Acard-([1-9][0-9]{0,17})-([0-9a-f]{32})-([A-Za-z]{2}(?:-[A-Za-z]{2})?)-([0-9a-f]{8})\.jpg\z", RegexOptions.ECMAScript);

    /// <summary>The language of the card's texts a request asks for (`lang`: the launcher's code or the game's): a code of <see cref="MissionTexts.Languages"/>, else `en`.</summary>
    static string CardLanguage(string? tag) => MissionTexts.Code(tag) ?? "en";

    /// <summary>The opaque part of a picture's card link: 32 hex digits of an HMAC-SHA256 of the picture keyed with the server's secret, like <see cref="DisplayName"/>.</summary>
    string CardMac(long account, string file) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Store.JwtKey, Encoding.UTF8.GetBytes($"photo-card:{account}/{file}")))[..32];

    /// <summary>What the card of the account's pictures is made of besides the picture and its kill: its settings, the owner's handle, units, date format and time zone. One snapshot is taken per request and serves for both the key and the
    /// draw, so a card is never drawn from other inputs than the ones its name says.</summary>
    internal readonly record struct CardInputs(HarvestCardSettings Settings, string? Handle, bool Imperial, string DateFormat, string TimeZone, string Corrections);

    internal CardInputs CardInputsOf(long account) =>
        new(Store.HarvestCardOf(account), Store.HandleOf(account), Store.UsesImperial(account), Store.DateFormatOf(account), Store.TimeZoneOf(account), ItemTexts.CorrectionsStamp);

    /// <summary>The card's key: 16 hex digits over the inputs and the language. A change of any of them is a new key and so a new link; the copy of another key is retired when the new one is drawn (<see cref="Publish"/>), so a picture keeps
    /// one copy per language however the inputs change. What the kill's facts are is not in it: a command that changes them replaces the account's token (<see cref="DropCardCopies"/>).</summary>
    static string CardKey(CardInputs i, string lang) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{i.Settings.ToJson().ToJsonString()}|{lang}|{i.Handle}|{i.Imperial}|{i.DateFormat}|{i.TimeZone}|2{i.Corrections}")))[..16];  // the card shows the weapon's name

    static string CardLinkName(long photo, string mac, string lang, string key) => $"{CardPrefix}{photo}-{mac}-{lang}-{key[..8]}.jpg";

    /// <summary>The card link of a picture on the website's host `site`, in the language `lang` (<see cref="CardLanguage"/>); `key` is the account's <see cref="CardKey"/>.</summary>
    string CardLink(long account, long photo, string file, string site, string lang, string key) =>
        PhotoUrl(account, CardLinkName(photo, CardMac(account, file), lang, key), site);

    /// <summary>The drawn copies live in a folder of their own in the photo store, the account's id negated: no route of this server or of an older one serves a name from it (a stored name is looked up in the account's own folder),
    /// the account's name list never holds them, and nothing that lists, moves or sweeps the players' folders (`admin photos-move`, the evidence archive) sees them. Beside the name list: a copy's write or delete is no change of the account's pictures.</summary>
    internal IPhotoStore Cards => Photos is KnownNamesPhotoStore known ? known.Inner : Photos;

    /// <summary>The account's card folder. An account of id 0 (or below) has none: the folder is the negated id, which for 0 would be the account's own picture folder, so every caller tests <see cref="HasCards"/> first.</summary>
    static long CardFolder(long account) => account > 0 ? -account : throw new ArgumentOutOfRangeException(nameof(account), "an account of id 0 or below has no card folder");

    static bool HasCards(long account) => account > 0;

    /// <summary>What a share link answers (<see cref="CardPictureAsync"/>): 200 with the card, or with the plain picture of one that cannot be drawn (`Cache` false); 302 with the current link's path as the body when the key part of the name is
    /// not the current one; 404; 503 for a draw that could not run. `Cache`: the answer may be kept by anyone for a while (a card of the current settings); a redirect, a plain picture and a 503 never.</summary>
    internal readonly record struct CardReply(int Status, byte[]? Body, bool Cache = false);

    static readonly CardReply Busy = new(503, null);

    /// <summary>The store name of a drawn copy: the picture, the language, the settings key and the account's card token. The token is replaced when the copies are dropped, so a name of before is never asked for.</summary>
    static string CardCopyName(long photo, string lang, string key, string token) => $"{CardPrefix}{photo}-{lang}-{key}-{token}.jpg";

    // the copies being drawn now, by picture, language and key: a request for one of them waits for the draw that runs instead of drawing again
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<CardReply>> cardFills = new();

    /// <summary>The answer to a read of the card link `name` (the part after the account), see <see cref="CardReply"/>. The caller has checked the owner (<see cref="Store.Listed"/>). The route is public and uncounted, so the work a request costs is
    /// bounded by what it has proved: a name that is not a link of this server costs one row read and one HMAC; a link of an older key a redirect; a copy the store has one read. A copy that is not there is drawn, once however many ask at
    /// the same time, and only by a request that has a turn (<see cref="HarvestCardPainter.EnterAsync"/>: two at a time, a few waiting, the others 503 at once): the kill, the score sheet, the original and the draw are all behind it.
    /// What a copy was drawn from is in its name: the settings key and the account's card token, read before the facts the card shows. A drop of the copies (any process: the token is in the database) makes every name of before unasked for, and a
    /// draw that began before it is refused at its end (<see cref="Publish"/>), so no copy of old facts is served and none outlives its picture.</summary>
    internal async Task<CardReply> CardPictureAsync(long owner, string name)
    {
        if (!HasCards(owner) || CardName.Match(name) is not { Success: true } m) return new(404, null);
        var (mac, lang) = (m.Groups[2].Value, m.Groups[3].Value);
        if (lang != "en" && Array.IndexOf(MissionTexts.Languages, lang) < 0 || !long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return new(404, null);
        string file;
        using (var con = Con(owner))
        {
            if (con.Rows($"SELECT file FROM photos WHERE account_id = $a AND id = ? AND file IS NOT NULL AND (photo_type IN ({GalleryTypes}) OR saved IS NOT NULL)", id).FirstOrDefault() is not { } row
                || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(CardMac(owner, (string)row[0])), Encoding.ASCII.GetBytes(mac)))
                return new(404, null);
            file = (string)row[0];
        }
        if (Store.CardToken(owner) is not { } token) return new(404, null);  // before the settings and everything else the card is made of is read
        var inputs = CardInputsOf(owner);
        var key = CardKey(inputs, lang);
        if (m.Groups[4].Value != key[..8]) return new(302, Encoding.UTF8.GetBytes($"{PHOTO_PREFIX}{owner}/{CardLinkName(id, mac, lang, key)}"));
        var fill = $"{owner}/{id}/{lang}/{key}/{token}";
        var mine = new TaskCompletionSource<CardReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = cardFills.GetOrAdd(fill, mine.Task);
        if (!ReferenceEquals(running, mine.Task)) return await running;
        CardReply reply;
        try
        {
            // A copy is served as it was drawn, without a look at its kill: every command that writes the facts a card shows (the kill, its score, the picture's saved kill) must drop the copies (<see cref="DropCardCopies"/>).
            // The read of the copy is inside the shared fill too: any number of requests for one name make one read, and one draw if it is not there.
            reply = Cards.Read(CardFolder(owner), CardCopyName(id, lang, key, token)) is { } kept ? new(200, kept, true) : await FillCard(owner, id, file, lang, key, token, inputs);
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

    async Task<CardReply> FillCard(long owner, long id, string file, string lang, string key, string token, CardInputs inputs)
    {
        if (!await HarvestCardPainter.EnterAsync()) return Busy;
        try
        {
            // a picture whose kill is gone from the gallery (rescored out, disqualified) has no card
            if (OwnRows(owner, null, kills: true, details: false, only: [id]).FirstOrDefault().Row?["kill"] is not JsonValue killId) return new(404, null);
            if (PublicSheet(owner, (long)killId) is not { } sheet || Photos.Read(owner, file) is not { } original) return new(404, null);
            var (drawn, outcome) = HarvestCardPainter.Draw(original, inputs.Settings, CardLines(sheet, inputs, lang));
            return outcome switch
            {
                CardDraw.Retry => Busy,
                CardDraw.Plain => new(200, original),  // no JPEG this reads: the picture as it is, kept by nobody under the card's name
                _ => Publish(owner, id, lang, CardCopyName(id, lang, key, token), token, drawn!),
            };
        }
        finally
        {
            HarvestCardPainter.Leave();
        }
    }

    /// <summary>Store a drawn card and serve it only if it is still wanted: under <see cref="PhotoLock"/> (a delete of the picture holds it), the copy is written and then the picture's row and the account's token are read again. A drop of the copies
    /// (the token is new: this process or another's) or a delete of the picture that came before the check leaves the copy unasked for, and it is deleted here; one that comes after the check finds it, as its sweep lists the folder.
    /// The draw is 503 then, for the next request to draw again. A copy that stands is the picture's only one for the language: the copies of other keys (the settings, handle, units, date format or time zone changed) and tokens are deleted,
    /// so what the bucket keeps for a picture is bounded however the inputs change; a store that fails there leaves them for the next draw, a drop or the delete of the picture.</summary>
    CardReply Publish(long owner, long id, string lang, string copy, string token, byte[] drawn)
    {
        var folder = CardFolder(owner);
        using var held = PlayerHold(owner, PhotoLock(owner));
        if (held is null) return Busy;  // a restore or delete of the account is at work: no request waits for it (#1863)
        {
            Cards.Write(folder, copy, drawn);
            using var con = Con(owner);
            if (Store.CardToken(owner) != token || !con.Rows("SELECT 1 FROM photos WHERE account_id = $a AND id = ?", id).Any())
            {
                Cards.Delete(folder, copy);  // a store that fails here fails the request: the copy stays, asked for by nobody, and the account's sweep removes it
                return Busy;
            }
            try
            {
                foreach (var other in Cards.List(folder, $"{CardPrefix}{id}-{lang}-"))
                    if (other.Name != copy && CardOfLanguage(id, lang).IsMatch(other.Name))
                        Cards.Delete(folder, other.Name);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"card copies of picture {id} of account {owner} not retired: {e.Message}");  // the new copy stands; the next draw, a drop or the picture's delete tries again
            }
            return new(200, drawn, true);
        }
    }

    static Regex CardOfLanguage(long id, string lang) => new($@"\A{CardPrefix}{id}-{Regex.Escape(lang)}-[0-9a-f]{{16}}-[0-9a-f]{{1,16}}\.jpg\z", RegexOptions.ECMAScript);

    /// <summary>Drop what a command has already invalidated in the database (<see cref="Store.RotateCardToken(Db)"/>, in the transaction of the change) from the store: the account's card folder is swept. Cleanup only, nothing asks for the copies
    /// any more: a store failure is the message returned (null: swept), never an exception that stops the command or hides what it wrote.</summary>
    string? TrySweepCards(long account)
    {
        if (!HasCards(account)) return null;
        try
        {
            Cards.DeleteAccount(CardFolder(account));
            return null;
        }
        catch (Exception e)
        {
            return $"the card copies of account {account} could not be removed from the store: {e.Message} (no link asks for them any more; remove them with `admin card-copies --account {account}`)";
        }
    }

    /// <summary>Drop the card copies of an account's pictures (its card settings changed, an admin command changed its kills, its pictures were restored or moved): the account's card token is replaced, so from this moment no copy of before is asked for,
    /// by this process or another (the token is in the database), and a draw that began before is refused at its end; then the account's card folder is swept. The sweep fails with the store: what it left is asked for by nobody, and `admin card-copies`
    /// removes it. Returns how many copies the sweep removed. An account of id 0 has no card.
    /// The bucket is not rolled back with a restored database, which hands out picture ids again, so a card there can belong to another picture: `admin card-copies` runs after every database restore, before any traffic.</summary>
    public int DropCardCopies(long account)
    {
        if (!HasCards(account)) return 0;
        Store.RotateCardToken(account);
        return Cards.DeleteAccount(CardFolder(account));
    }

    /// <summary>Every picture of the account, its drawn card copies (the folder `-<account>`) first: a copy that fails to go refuses the deletion before an original is touched, and one that is drawn meanwhile is deleted by its draw (the account is not there at its end).</summary>
    internal int DeleteAllPictures(long account) => (HasCards(account) ? Cards.DeleteAccount(CardFolder(account)) : 0) + Photos.DeleteAccount(account);

    /// <summary>The copies of one picture, removed with it (<see cref="DeletePhoto"/>): a failure is thrown, before the picture's row is deleted, so the delete can be tried again.</summary>
    void DeleteCardCopies(long account, long photo)
    {
        if (!HasCards(account)) return;
        var folder = CardFolder(account);
        foreach (var copy in Cards.List(folder, $"{CardPrefix}{photo}-"))
            Cards.Delete(folder, copy.Name);
    }

    [GeneratedRegex(@"\s*\([^()]*\)\s*$")]
    private static partial Regex ShotCoordinates();

    // a sheet with no position ends in an empty pair: it names the reserve alone, the position asked for or not
    [GeneratedRegex(@"\s*\(\s*,\s*\)\s*$")]
    private static partial Regex NoShotCoordinates();

    /// <summary>The lines of a kill's sheet (<see cref="PublicSheet"/>), in the order of the settings' fields, in the owner's language and units: the website's `HarvestCardLines` (the viewer's card, #1961) with the same labels and value formats. A field the kill has
    /// nothing for (no score, no organ hit) is left out. The species and the labels are the website's texts in the language, the weapon, the ammunition and the reserve the sheet's English.</summary>
    internal List<CardLine> CardLines(JsonObject sheet, CardInputs inputs, string lang)
    {
        var (settings, imperial) = (inputs.Settings, inputs.Imperial);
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
                    return inputs.Handle;
                case "reserve":
                    return (settings.ReservePosition ? NoShotCoordinates() : ShotCoordinates()).Replace(Text("shotLocation"), "");  // "<reserve> (<x>, <z>)"
                case "date":
                    return Real("when") > 0 ? CardDate((long)Real("when"), inputs.TimeZone).ToString(inputs.DateFormat, CultureInfo.InvariantCulture) : null;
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
