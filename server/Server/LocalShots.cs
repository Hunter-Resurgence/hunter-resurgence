// Local trophy shots (#637): the pictures the game saved on the player's own PC, sent back to put the kill pictures on the profile again. Nothing in a file proves the game made it: the fingerprint of
// <see cref="ShotJpeg"/> is a filter that keeps other programs' pictures out, not a proof. So no file is ever shown on its own: every accepted file waits for an operator (or an agent working for one),
// who approves it for a kill or, with no kill, for the player's gallery as an imported picture (`review shots`). A file whose name fits exactly one of the account's own kills (its animal, its reserve and a time that fits the kill's under some time zone) that has no picture
// yet is kept with that kill as the proposal; any other is kept without one. A kill that has a picture is never given another. docs/server.md#local-trophy-shots.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Restore;

namespace Resurgence.Server;

/// <summary>The one picture the game saves, recognised by what its encoder always writes: the segments in one order (a JFIF 1.1 header at 72 dpi with no thumbnail, two quantization tables, the frame, four Huffman tables, the scan), the
/// quantization tables of one quality (75), 8-bit 4:2:0 samples, the tables' ids and layout, well-formed entropy-coded data and nothing after the end marker: no Exif, no comment, no other application segment, no restart interval.
/// **It is a filter, not a proof of origin.** Every picture the game wrote that was checked, a trophy shot or a camera photo, a folder of them and thousands of gallery pictures that backups held, has it; the pictures of a camera, a phone, a paint
/// program, a browser or a screenshot tool do not. But a picture, of the game or not, that any program saves again at quality 75 with a 72 dpi JFIF header and 4:2:0 samples passes it too (the encoder's settings are common), and the scan's data is not
/// decoded (the server never decodes an uploaded shot). A file that has it is stored as it is: no byte lies outside the encoder's segments and the scan's data, so there is no metadata to strip. What keeps a picture that is not a trophy shot off the site is the
/// operator's approval, never this check. The pixels are not decoded.</summary>
public static class ShotJpeg
{
    /// <summary>The window sizes the game's pictures have (the ones found are 640x480 to 1920x1080, 4:3 to 16:9): width 640 to 7680, height 360 to 4320, from 6:5 to 12:5.</summary>
    public const int MinWidth = 640, MinHeight = 360, MaxWidth = 7680, MaxHeight = 4320;
    const string NotGame = "It is not a trophy shot picture of the game.";

    static readonly byte[] Jfif = [0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 1, 0, 72, 0, 72, 0, 0];  // JFIF 1.1, dots per inch, 72 x 72, no thumbnail
    internal static readonly byte[] Luma = [0, 8, 6, 6, 7, 6, 5, 8, 7, 7, 7, 9, 9, 8, 10, 12, 20, 13, 12, 11, 11, 12, 25, 18, 19, 15, 20, 29, 26, 31, 30, 29, 26, 28, 28, 32, 36, 46, 39, 32, 34, 44, 35, 28, 28, 40, 55, 41, 44, 48, 49, 52, 52, 52, 31, 39, 57, 61, 56, 50, 60, 46, 51, 52, 50];
    internal static readonly byte[] Chroma = [1, 9, 9, 9, 12, 11, 12, 24, 13, 13, 24, 50, 33, 28, 33, 50, .. Enumerable.Repeat((byte)50, 49)];
    static readonly byte[] Components = [3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1];  // three components: Y 2x2 with table 0, Cb and Cr 1x1 with table 1
    static readonly byte[] Scan = [3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0];  // the three components, DC and AC tables 0, 1 and 1, the whole spectrum
    static readonly byte[] Order = [0xE0, 0xDB, 0xDB, 0xC0, 0xC4, 0xC4, 0xC4, 0xC4, 0xDA];
    static readonly byte[] HuffmanIds = [0x00, 0x10, 0x01, 0x11];  // DC and AC of the luma, DC and AC of the chroma

    /// <summary>Null when `b` is a picture the game wrote; else why not.</summary>
    public static string? Refuse(byte[] b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return NotGame;
        var pos = 2;
        for (var n = 0; n < Order.Length; n++)
        {
            if (!Segment(b, pos, out var marker, out var body) || marker != Order[n]) return NotGame;
            if (n switch
            {
                0 => !body.SequenceEqual(Jfif),
                1 => !body.SequenceEqual(Luma),
                2 => !body.SequenceEqual(Chroma),
                3 => body.Length != 15 || body[0] != 8 || !body[5..].SequenceEqual(Components),
                < 8 => body.Length < 17 || body[0] != HuffmanIds[n - 4] || body.Length != 17 + body[1..17].ToArray().Sum(c => c),
                _ => !body.SequenceEqual(Scan),
            }) return NotGame;
            if (n == 3)
            {
                int height = body[1] << 8 | body[2], width = body[3] << 8 | body[4];
                if (width is < MinWidth or > MaxWidth || height is < MinHeight or > MaxHeight || width * 5 < height * 6 || width * 5 > height * 12)
                    return $"The picture is {width} x {height}: a trophy shot has the size of a game window.";
            }
            pos += 4 + body.Length;
        }
        // the entropy-coded data of the scan, then the end marker as the file's last two bytes
        var start = pos;
        while (pos < b.Length)
        {
            if (b[pos] != 0xFF) { pos++; continue; }
            var next = pos + 1 < b.Length ? b[pos + 1] : -1;
            if (next == 0 || next is >= 0xD0 and <= 0xD7) pos += 2;
            else if (next == 0xFF) pos++;
            else break;
        }
        return pos > start && pos + 2 == b.Length && b[pos + 1] == 0xD9 ? null : NotGame;
    }

    /// <summary>The width and height of a baseline, extended or progressive JPEG: its frame's (the first start-of-frame segment, reached through the segments after the start of image and before the scan); null when `b` is not one, or has another kind of frame. Nothing else is checked.</summary>
    public static (int Width, int Height)? Size(byte[] b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return null;
        var pos = 2;
        while (Segment(b, pos, out var marker, out var body))
        {
            // fill bytes and the markers without a segment (and an end of image) would put the walk out of step with a decoder's, which could then find another frame
            if (marker is 0xFF or 0x00 or 0x01 or >= 0xD0 and <= 0xD9) return null;
            if (marker is >= 192 and <= 194)  // SOF0 baseline, SOF1 extended, SOF2 progressive: the game writes SOF0; hierarchical, lossless and arithmetic frames are not read
                return body.Length >= 5 ? (body[3] << 8 | body[4], body[1] << 8 | body[2]) : null;
            if (marker == 0xDA) return null;  // the scan, and no frame before it
            pos += 4 + body.Length;
        }
        return null;
    }

    /// <summary>The segment at `pos`: its marker and its body (after the two length bytes); false when there is none there (no marker, or a length past the end).</summary>
    static bool Segment(byte[] b, int pos, out byte marker, out ReadOnlySpan<byte> body)
    {
        marker = 0;
        body = default;
        if (pos + 4 > b.Length || b[pos] != 0xFF) return false;
        var len = b[pos + 2] << 8 | b[pos + 3];
        if (len < 2 || pos + 2 + len > b.Length) return false;
        marker = b[pos + 1];
        body = b.AsSpan(pos + 4, len - 2);
        return true;
    }
}

public sealed partial class State
{
    /// <summary>The largest file taken: the game's pictures are a few hundred KB, a 4K one under 2 MB.</summary>
    public const int ShotMaxBytes = 6 << 20;
    /// <summary>The files one account may send in a day, whatever became of them (in memory: <see cref="ShotAllowed"/>), the files it may have waiting for the operator, and the files it may be sending at the same moment.
    /// Why low: the operator looks at every file by hand, and the files restore what a player lost, so sending them over a few days is fine. 100 waiting files of at most 6 MB are at most 600 MB per account (in practice a few tens).</summary>
    public const int ShotsPerDay = 50, ShotReviewMax = 100, ShotsAtOnce = 2;
    /// <summary>No file is taken while the data volume has less than this free (with the file); nor is a game photo (<see cref="UploadReply"/>).</summary>
    public const long ShotMinFreeBytes = 2L << 30;

    /// <summary>The free bytes of the data volume; the tests replace it.</summary>
    internal Func<long>? ShotFreeBytes { get; set; }

    long ShotFree() => ShotFreeBytes?.Invoke() ?? new DriveInfo(Path.GetFullPath(dataFolder.Length > 0 ? dataFolder : ".")).AvailableFreeSpace;

    /// <summary>Whether the data volume can take a file of `add` bytes and still keep <see cref="ShotMinFreeBytes"/> free: the shots' route asks before it reads the body, with the most a body can be; the writes (<see cref="Keep"/>, and <see cref="SavePhoto"/> while the pictures are on this disk) ask again with the file, under <see cref="DiskRoom"/>, which makes the check and the write one step, so two writers never both fit in what is left.</summary>
    public bool ShotDiskRoom(long add) => ShotFree() - add >= ShotMinFreeBytes;

    readonly object diskRoom = new();

    /// <summary>What a writer into the data volume holds from its room check to the end of its write (<see cref="ShotDiskRoom"/>). Whoever holds it never waits for the database's write lock (<see cref="SavePhoto"/> takes it with none held, <see cref="Keep"/> takes it inside that lock),
    /// so the two cannot deadlock. An object store has no room to share: its writers get a lock of their own and never wait for each other.</summary>
    object DiskRoom => Photos is DiskPhotoStore ? diskRoom : new();

    // the time of a file's name (the PC's clock) against the kill's (UTC): the file is named when the player accepts the picture, a few minutes at most after the kill, and the kill's own time can be
    // a little later than the picture's; the zone is any a PC can have (whole hours, and the half and three-quarter hours of a few countries), which is all the time tells apart
    const int ShotBefore = 180, ShotAfter = 600;
    static readonly int[] ShotZones = [.. Enumerable.Range(-12, 27).Select(h => h * 60), -570, -210, 210, 270, 330, 345, 390, 525, 570, 630, 765];
    static readonly TimeSpan ShotCacheFor = TimeSpan.FromSeconds(60);

    /// <summary>What a file's name says: `YYYY-MM-DD HHMM - &lt;reserve&gt; - &lt;species&gt; (&lt;score&gt;).jpg`, the PC's local time to the minute. `Label` is the score text of the name, at most <see cref="ShotLabelMax"/> characters with no control
    /// character: saved with an imported picture but never sent or shown, never parsed and never compared (it is a figure of the game's, not the kill's trophy score).</summary>
    public sealed record ShotName(DateTime Local, string Reserve, string Species, string Label);

    const int ShotLabelMax = 20;

    static readonly Regex ShotFile = new(@"\A([0-9]{4}-[0-9]{2}-[0-9]{2}) ([0-9]{2})([0-9]{2}) - ([^\\/:*?""<>|\p{Cc}]+?) - ([^\\/:*?""<>|\p{Cc}]+) \(([^()]*)\)\.jpe?g\z",
                                         RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The name as the game's file API wrote it, read back (#1564, #1828): the game writes its file names from UTF-8 text through the ANSI file API, so on a PC with a single-byte code page the file is named with the UTF-8 bytes read in it
    /// (`Élan` is `Ã‰lan` in Windows-1252, `Дикий кабан` is `Р”РёРєРёР№ РєР°Р±Р°РЅ` in Windows-1251). For each of <see cref="GarbleCodePages"/> in turn: the name encodes strictly in it and those bytes are strictly UTF-8 text, and that text differs from the name:
    /// the first such text wins; any other name (already correct, or no such bytes) unchanged.</summary>
    internal static string RepairShotName(string name)
    {
        foreach (var page in GarbleCodePages)
            try
            {
                var text = new UTF8Encoding(false, true).GetString(page.GetBytes(name));
                if (text != name) return text;
            }
            catch (Exception e) when (e is EncoderFallbackException or DecoderFallbackException) { }
        return name;
    }

    /// <summary>A stored name as `admin shot-names` repairs it, as a new file's name is (<see cref="CleanShotName"/>: read back, then without format characters, so a hidden character the garbled bytes held
    /// never reaches the stored text). A name that then has a control character (a repair can make U+0080) stays as it is: nothing that parsed is made to fail.
    /// Known limit: a name that lost a byte or a soft hyphen before it was stored cannot be repaired (a single `Ã`, `Ă` or `Р` can be part of a real name, `SÃO PAULO`); the row has to be edited by hand in the database.</summary>
    internal static string RepairStoredName(string name) => CleanShotName(name) is var cleaned && !cleaned.Any(char.IsControl) ? cleaned : name;

    /// <summary>The single-byte code pages of the game's languages, in the order they are tried: 1252 (Western), 1250 (Czech, Hungarian, Polish, Romanian, Slovenian), 1251 (Russian), 1254 (Turkish: byte 9E hex is undefined in 1254, so the garble of `Ş` and `Ğ` holds U+009E, which no earlier page encodes; every other Turkish letter garbles as in 1252). A real garble holds characters of its own code page that an earlier one cannot encode, so the order does not matter for real text.
    /// Known limit: a code page that is not tried (the Baltic 1257, for one) is not repaired, and its garble can come out as a wrong name through 1250. No code page is guessed from the uploader's language and no double-byte one is tried.</summary>
    static readonly Encoding[] GarbleCodePages = new[] { 1252, 1250, 1251, 1254 }.Select(n => CodePagesEncodingProvider.Instance.GetEncoding(n, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!).ToArray();

    /// <summary>The name repaired (<see cref="RepairShotName"/>, before anything is removed: a soft hyphen of the bytes is a format character) without its format characters (zero width and direction marks, which can make a name read as another) and line or paragraph separators; letters, digits and the rest stay.</summary>
    internal static string CleanShotName(string name) => string.Concat(RepairShotName(name).Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)));

    public static ShotName? ParseShotName(string name) =>
        name.Length <= 200 && ShotFile.Match(name) is { Success: true } m
        && DateTime.TryParseExact($"{m.Groups[1].Value} {m.Groups[2].Value}:{m.Groups[3].Value}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? new(local, m.Groups[4].Value.Trim(), m.Groups[5].Value.Trim(), string.Concat(m.Groups[6].Value.Trim().Where(c => !char.IsControl(c) && !char.IsSurrogate(c)).Take(ShotLabelMax))) : null;

    /// <summary>A name as the two sides are compared: its letters and digits, lower case (an apostrophe or a space of the file may differ from the catalogue's).</summary>
    internal static string ShotKey(string s) => string.Concat(s.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>The species a name can mean: all of it, and without a trailing bracket ("Mule Deer (Typical)" is "Mule Deer" in a file's name).</summary>
    static string[] ShotSpecies(string name) => name.IndexOf('(') is > 0 and var cut && ShotKey(name[..cut]) is { Length: > 0 } plain ? [ShotKey(name), plain] : [ShotKey(name)];

    /// <summary>The names of the species and reserves in every language, from the locale scripts (`mirror_dir`): a file named in any of them fits the kills of that species and reserve (<see cref="FittingKills"/>). None: only English names match.</summary>
    public SpeciesNames LocaleSpecies { get; init; } = Resurgence.Server.SpeciesNames.None;

    /// <summary>The species (define, lower case) a kill's name says in some language, as <see cref="SpeciesNames.Define"/> takes it (the name, or without a trailing bracket: both racks of a deer are the locale scripts' one species); null for none.</summary>
    string? ShotDefine(string name) => ShotSpecies(name).Select(LocaleSpecies.Define).FirstOrDefault(d => d is not null);

    const string NonTypical = "_non_typical";

    static string? CatalogueDefine(JsonObject s) => s["define"] is JsonValue v && v.TryGetValue<string>(out var d) ? d.ToLowerInvariant() : null;

    /// <summary>The locale scripts' species a kill is: the catalogue's own define (without the non-typical suffix: the locale scripts have one species for both racks of a deer) and the species its English name is in the scripts (their define may differ
    /// from the catalogue's). Both, so either one matches a file's species.</summary>
    string[] ShotDefines(JsonObject? catalogued, string name) => [.. new[] { catalogued is null ? null : CatalogueDefine(catalogued)?.Replace(NonTypical, ""), ShotDefine(name) }.OfType<string>().Distinct()];

    /// <summary>The species' catalogue name (the one the pages translate) for a define of an imported picture; null for none, and for a define that two catalogue species have (a deer's two racks: a file's name does not say which rack the picture
    /// shows, so the picture keeps the uploader's text).</summary>
    string? ShotSpeciesName(string? define)
    {
        if (define is null) return null;
        var of = species.Where(s => ShotDefines(s.Value, BoardName(JsonValue.Create(s.Key))).Contains(define) || CatalogueDefine(s.Value) == define).Select(s => s.Key).Take(2).ToList();
        return of.Count == 1 ? BoardName(JsonValue.Create(of[0])) : null;
    }

    /// <summary>The names of the catalogue's species the locale scripts do not name (by define, nor by their English name): a file names them in English only. Empty without scripts. Logged at the start.</summary>
    public List<string> SpeciesWithoutLocaleName() =>
        LocaleSpecies == Resurgence.Server.SpeciesNames.None ? [] : [.. species.OrderBy(s => s.Key).Select(s => (Name: BoardName(JsonValue.Create(s.Key)), s.Value)).Where(t => !ShotDefines(t.Value, t.Name).Any(LocaleSpecies.Has)).Select(t => t.Name)];

    /// <summary>A file's date, `local` as the file's name writes it (the PC's local time, no zone), read as UTC at that minute: Unix seconds. ponytail: the real time is up to about 14 hours off (the zone is unknown), so pictures of one day,
    /// or a picture taken here that day, can swap places in the gallery; `saved.date` keeps the text, so a better rule can recompute `photos.ts` later.</summary>
    internal static long ShotUnix(DateTime local) => new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Utc)).ToUnixTimeSeconds();

    /// <summary>The seconds from a kill (Unix seconds, UTC) to the picture of a file named `local`, when the two fit under a time zone; null when they fit under none.</summary>
    internal static long? ShotDelay(DateTime local, long killTs)
    {
        var secs = ShotUnix(local) - killTs;
        foreach (var zone in ShotZones)
            if (secs - zone * 60L is var d and >= -ShotBefore and <= ShotAfter) return d;
        return null;
    }

    /// <summary>A kill the account has: made here (`Played`, its `individual` and harvest as <see cref="KillPhoto"/> takes them) or saved in a restored hunt (`Photo` as saved, `Label` its score).</summary>
    sealed record ShotKill(long Id, string Name, string[] Species, string[] Defines, string Reserve, long Ts, bool Played, object? Individual, string Harvest, string? Photo, string Label, string ReserveText);

    readonly Dictionary<long, (double At, string Sig, List<ShotKill> Kills)> shotKills = [];
    readonly Dictionary<long, object> shotLocks = [];

    object ShotLock(long account)
    {
        lock (shotLocks)
            return shotLocks.TryGetValue(account, out var l) ? l : shotLocks[account] = new();
    }

    string ShotsDir => Path.Combine(dataFolder, "shots");

    /// <summary>Count one file of the account: false, nothing counted, past <see cref="ShotsPerDay"/> in the last day.</summary>
    public bool ShotAllowed(long account) => Take(account, Cap.Shot, ShotsPerDay, 86400);

    /// <summary>The kills the account has with their times and names, made here (the harvests) and saved in the hunts a restore stored (the kill of a hunt the backup did not save is not here). A kill made here wins over a saved one of the same id.</summary>
    List<ShotKill> ShotKills(Db con, long account)
    {
        // read again when the minute has passed or the account has another number of kills or saved hunts (a game played, a restore)
        var counts = con.Rows("SELECT (SELECT COUNT(*) FROM kills WHERE account_id = $a), (SELECT COUNT(*) FROM extras WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%' ESCAPE '!')")[0];
        var sig = $"{counts[0]}/{counts[1]}";
        lock (shotKills)
        {
            var now = Clock();
            foreach (var old in shotKills.Where(e => now - e.Value.At >= ShotCacheFor.TotalSeconds).Select(e => e.Key).ToList()) shotKills.Remove(old);
            if (shotKills.TryGetValue(account, out var cached) && cached.Sig == sig) return cached.Kills;
        }
        var kills = new List<ShotKill>();
        var reserves = con.Rows("SELECT id, reserve FROM expeditions WHERE account_id = $a AND reserve IS NOT NULL").ToDictionary(r => (long)r[0], r => Convert.ToInt64(r[1]));
        foreach (var r in con.Rows("SELECT k.kill_id, k.individual, k.harvest, h.body FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id WHERE k.account_id = $a"))
        {
            var (e3, page) = (Parse(r[2]), Parse(r[3]));
            if (!Py.IsStr(page["timestamp"]) || !DateTime.TryParseExact((string)page["timestamp"]!, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                                                                         DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) continue;
            var kind = Py.IsNum(e3["extended_species"]) ? e3["extended_species"] : page["species"];
            var name = BoardName(kind);
            var reserve = page["reserve_id"];
            if (reserve is null && Py.IsNum(page["expedition_id"]) && reserves.TryGetValue(Py.L(page["expedition_id"]), out var rid)) reserve = JsonValue.Create(rid);
            kills.Add(new((long)r[0], name, ShotSpecies(name), ShotDefines(Lookup(species, kind), name), ShotKey(ReserveName(reserve)), new DateTimeOffset(at).ToUnixTimeSeconds(), true, Py.FromSql(r[1]), (string)r[2], null, Py.Str(page["score"]), ReserveName(reserve)));
        }
        var seen = kills.Select(k => k.Id).ToHashSet();
        foreach (var body in con.Rows("SELECT body FROM extras WHERE account_id = $a AND path LIKE 'Public!_user!_expedition%' ESCAPE '!'"))
        {
            if (TryParse((string)body[0]) is not JsonObject reply || reply["kills"] is not JsonArray saved) continue;  // a saved reply that cannot be read has no kill to offer
            foreach (var k in saved.OfType<JsonObject>())
            {
                var info = k["kill"] as JsonObject;
                var (id, ts) = (Integer(k["id"]), Integer(info?["confirmTs"]));
                if (id <= 0 || ts <= 0 || !Py.IsStr(k["speciesName"]) || !seen.Add(id)) continue;
                var hunt = (k["expedition"] as JsonArray)?.FirstOrDefault() as JsonObject ?? reply["expedition"] as JsonObject;
                var name = (string)k["speciesName"]!;
                kills.Add(new(id, name, ShotSpecies(name), ShotDefines(null, name), ShotKey(ReserveName(hunt?["reserve"])), ts > 100_000_000_000 ? ts / 1000 : ts, false, null, "",
                              Py.IsStr(info?["photo"]) ? (string)info!["photo"]! : null, Py.IsNum(info?["score"]) ? Py.Str(info!["score"]) : "", ReserveName(hunt?["reserve"])));
            }
        }
        lock (shotKills)
            shotKills[account] = (Clock(), sig, kills);
        return kills;
    }

    static JsonNode? TryParse(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Whether the kill shows a picture now: a trophy shot of this account (made here, or restored with the kill's id), or a kill photo the backup brought. Read at each decision, never cached.</summary>
    bool HasShotPicture(Db con, long account, ShotKill k) => HasShotRow(con, account, k) || HasBackupPicture(account, k);

    /// <summary>The database's half of <see cref="HasShotPicture"/>: no store call, so a transaction may ask it.</summary>
    bool HasShotRow(Db con, long account, ShotKill k) =>
        k.Played ? KillPhoto(con, account, k.Individual, k.Harvest, k.Id) is not null
        : con.Scalar($"SELECT 1 FROM photos WHERE account_id = $a AND file IS NOT NULL AND photo_type = {TrophyShot} AND CAST(json_extract(saved, '$.kill_id') AS TEXT) = ?", k.Id.ToString(CultureInfo.InvariantCulture)) is not null;

    /// <summary>The store's half: a saved kill whose photo the backup brought is a picture in the store (one Stat, never inside a transaction).</summary>
    bool HasBackupPicture(long account, ShotKill k) =>
        !k.Played && k.Photo is not null && Importer.MediaPath("kills", k.Photo) is { } path && Importer.CleanName(path) is var stored && PhotoStores.ValidName(stored) && Photos.Stat(account, stored) is not null;

    /// <summary>The photo a record `attached` names, when it is still that picture: the row exists and its file is the very bytes the record holds (the SHA-256). A photo id never comes back (`photo_counter`), but a restore can
    /// replace the picture under it, so the bytes are checked. Null for a photo that is gone or replaced by a restore.</summary>
    long? ShotPhoto(Db con, long account, object? photo, string sha)
    {
        if (photo is not long id || con.Scalar("SELECT file FROM photos WHERE account_id = $a AND id = ?", id) is not string file) return null;
        return Photos.Read(account, file) is { } bytes && Convert.ToHexStringLower(SHA256.HashData(bytes)) == sha ? id : null;
    }

    /// <summary>The kill a file named `shot` is proposed for: the one of the account's kills that fits (the same animal, the same reserve, a time that fits under a time zone) and has no picture, when it is the only such kill (the others it fits
    /// show a picture already). Kill is null with the reason in Why otherwise: it fits none, or more than one without a picture; `HasPicture` is true when every kill it fits already has a picture (nothing to propose, nothing to keep).</summary>
    (ShotKill? Kill, bool HasPicture, string Why) FitShot(Db con, long account, ShotName shot)
    {
        var fits = FittingKills(con, account, shot);
        var free = fits.Where(k => !HasShotPicture(con, account, k)).ToList();
        if (fits.Count > 0 && free.Count == 0) return (null, true, "");
        if (free.Count == 1) return (free[0], false, "");
        return (null, false, free.Count > 1 ? "It fits more than one of your kills." : "It fits none of your kills.");
    }

    /// <summary>Every kill of the account a file named `shot` fits: the same animal, the same reserve, a time that fits under a time zone, whether it has a picture or not.</summary>
    List<ShotKill> FittingKills(Db con, long account, ShotName shot)
    {
        var wanted = ShotSpecies(shot.Species);
        var defines = wanted.SelectMany(LocaleSpecies.Defines).ToHashSet();  // the file may name the species in any language
        var reserve = ShotKey(shot.Reserve);
        var reserves = LocaleSpecies.ReserveIds(reserve).Select(id => ShotKey(ReserveName(JsonValue.Create(id)))).Append(reserve).ToHashSet();  // the file may name the reserve in any language too
        return [.. ShotKills(con, account).Where(k => ShotDelay(shot.Local, k.Ts) is not null && reserves.Contains(k.Reserve) && (k.Species.Intersect(wanted).Any() || k.Defines.Intersect(defines).Any()))];
    }

    /// <summary>Whether the account already has this very picture among its stored photos (same bytes): one listing of its pictures, and only those of the size of the file are read, so it costs a few reads however many photos there are.</summary>
    bool HasStoredPicture(Db con, long account, int length, string sha)
    {
        var sizes = Photos.List(account).ToDictionary(p => p.Name, p => p.Length);
        foreach (var r in con.Rows("SELECT file FROM photos WHERE account_id = $a AND file IS NOT NULL"))
            if (sizes.TryGetValue((string)r[0], out var size) && size == length && Photos.Read(account, (string)r[0]) is { } bytes && Convert.ToHexStringLower(SHA256.HashData(bytes)) == sha) return true;
        return false;
    }

    /// <summary>The room for one more file today, without counting it: the route asks before it reads the body.</summary>
    public bool ShotRoom(long account) => Room(account, Cap.Shot, ShotsPerDay, 86400);

    readonly Dictionary<long, int> shotsInFlight = [];

    /// <summary>One more file of the account is being received: false at <see cref="ShotsAtOnce"/>. <see cref="LeaveShot"/> ends it.</summary>
    public bool EnterShot(long account)
    {
        lock (shotsInFlight)
        {
            var n = shotsInFlight.GetValueOrDefault(account);
            if (n >= ShotsAtOnce) return false;
            shotsInFlight[account] = n + 1;
            return true;
        }
    }

    public void LeaveShot(long account)
    {
        lock (shotsInFlight)
            if (shotsInFlight.GetValueOrDefault(account) is var n and > 1) shotsInFlight[account] = n - 1;
            else shotsInFlight.Remove(account);
    }

    /// <summary>One file of the player's folder: its name and its bytes. The answer is the outcome of that file, kind `review` (accepted and kept for an operator, with a proposed kill or without one: never shown before it is approved),
    /// `has_picture` (the kill it names has one: nothing is kept), `already` (the same picture was sent before), `invalid` (not a name or a picture the game makes), `too_large`, `full` (too many files wait for the operator),
    /// `limit` (too many files today) or `paused` (the data volume is nearly full).</summary>
    public UploadOutcome AddLocalShot(long account, string name, byte[] data)
    {
        if (!ShotAllowed(account)) return new(429, "limit", $"At most {ShotsPerDay} files a day. Send the rest tomorrow.");
        if (data.Length > ShotMaxBytes) return new(413, "too_large", $"A trophy shot is at most {ShotMaxBytes >> 20} MB.");
        name = CleanShotName(name);  // the name is shown to the operator: no character that hides or reorders text
        if (ParseShotName(name) is not { } shot) return new(400, "invalid", "The file name is not a trophy shot's: `date time - reserve - animal (score).jpg`.");
        if (ShotJpeg.Refuse(data) is { } why) return new(400, "invalid", why);
        var sha = Convert.ToHexStringLower(SHA256.HashData(data));  // its segments are the game's encoder's: it is stored as it is
        using var shots = PlayerHold(account, ShotLock(account));
        if (shots is null) return AccountBusy;
        {
            using var con = Con(account);
            // the same picture twice is one; a picture whose photo is gone (deleted, or replaced by a restore) is sent again like a new one, but not one the operator removed
            var known = con.Rows("SELECT state, photo_id FROM local_shots WHERE account_id = ? AND sha256 = ?", account, sha).FirstOrDefault(r => (string)r[0] != "attached" || ShotPhoto(con, account, r[1], sha) is not null);
            if (known is not null)
                return (string)known[0] == "removed" ? new(400, "invalid", "The operator removed this picture.") : new(200, "already", "This picture was sent already.");
            con.Exec("DELETE FROM local_shots WHERE account_id = ? AND sha256 = ? AND state = 'attached'", account, sha);
            if (HasStoredPicture(con, account, data.Length, sha)) return new(200, "has_picture", "You have this picture already.");  // a restore or the game brought it: nothing to keep, however its name reads
            var (kill, hasPicture, reason) = FitShot(con, account, shot);
            return hasPicture ? new(200, "has_picture", "The kill this picture shows has a picture already.") : Keep(con, account, data, sha, name, kill, reason);
        }
    }

    static readonly UploadOutcome AccountBusy = new(429, "busy", AccountBusyException.Text);
    internal static readonly UploadOutcome ShotPaused = new(503, "paused", "The server takes no trophy shots for now, try again later.");

    /// <summary>After a restore or a claim (the account has kills now it had not): the proposal of each file kept for the operator is made again. Nothing is attached and no file is read: only an operator approves a picture.
    /// It runs after the restore has committed, so a failure is logged and never makes the restore fail.</summary>
    public void RematchShots(long account)
    {
        try
        {
            lock (ShotLock(account))
            {
                lock (shotKills) shotKills.Remove(account);
                using var con = Con(account);
                foreach (var r in con.Rows("SELECT id, name FROM local_shots WHERE account_id = ? AND state = 'review' ORDER BY id", account))
                {
                    var proposed = ParseShotName((string)r[1]) is { } shot && FitShot(con, account, shot) is { Kill: { } kill } ? (long?)kill.Id : null;
                    con.Exec("UPDATE local_shots SET proposed = ? WHERE id = ?", proposed, r[0]);
                }
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"local shots of account {account}: the proposals are not made again: {e.Message}");
        }
    }

    /// <summary>What an imported picture stores of its file's name: the animal as the uploader's text with, when it names one species in some language (<see cref="SpeciesNames"/>), that species' define (`species`: the gallery shows the visitor's
    /// language for it, <see cref="ShotSpeciesName"/>), the reserve, the local date and the score text.
    /// The score text is stored (as `label`) and never sent: it is neither the kill's score nor the harvest value, and players who read it as the score were misled (#1475).</summary>
    JsonObject ImportedSaved(ShotName name)
    {
        var saved = new JsonObject { ["imported"] = true, ["animal"] = name.Species, ["reserve"] = name.Reserve, ["date"] = name.Local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), ["label"] = name.Label };
        if (LocaleSpecies.Define(ShotKey(name.Species)) is { } define) saved["species"] = define;
        return saved;
    }

    /// <summary>Tests: runs after a row of <see cref="RepairShotNames"/> is judged and before it is written (the live server is another process and can change the row in between).</summary>
    internal Action? ShotRepairBeforeWrite { get; set; }

    /// <summary>`admin shot-names` (#1564): repairs, for every account (or `only`), the names the game's ANSI file API garbled (<see cref="RepairStoredName"/>) in the kept files' `local_shots.name` and in the `animal` and `reserve` of the imported gallery
    /// pictures, adds to an imported picture the `species` its animal names in some language (so the gallery shows it in the visitor's language), and gives a file waiting for review that had no proposed kill the one its name fits now (the species in
    /// any language, a repaired name); a proposal that is set is never changed unless its name was repaired. One JSON line per changed row, ascending by account then id: {account, shot, name: {from, to}, proposed: {from, to}} or
    /// {account, photo, animal, reserve, species}; then a total line {shots, photos, skipped, applied}. Without `apply` nothing is written (and no write lock taken); `apply` changes each row in one statement that holds only while the row is as judged
    /// (a row that changed meanwhile gets a {account, skipped} line). A second run changes nothing.</summary>
    public List<string> RepairShotNames(bool apply, out int skipped, long? only = null)
    {
        var (lines, shots, photos, skips) = (new List<string>(), 0, 0, 0);
        foreach (var account in only is { } one ? [one] : Store.AccountIds().Order().ToList())
            lock (ShotLock(account))
            {
                using var con = Con(account);
                lock (shotKills) shotKills.Remove(account);
                void Skip(string what, long id)
                {
                    skips++;
                    lines.Add(new JsonObject { ["account"] = account, [what] = id, ["skipped"] = "the row changed since it was judged" }.ToJsonString(LineJson));
                }
                foreach (var r in con.Rows("SELECT id, name, state, proposed FROM local_shots WHERE account_id = $a ORDER BY id"))
                {
                    var (id, name, was) = ((long)r[0], (string)r[1], r[3] as long?);
                    var (repaired, state) = (RepairStoredName(name), (string)r[2]);
                    if (ParseShotName(repaired) is null) repaired = name;  // a name that parsed keeps parsing
                    var now = was;
                    if ((repaired != name || was is null) && state == "review")
                        now = ParseShotName(repaired) is { } shot && FitShot(con, account, shot) is { Kill: { } kill } ? kill.Id : null;
                    if (repaired == name && now == was) continue;
                    if (apply) ShotRepairBeforeWrite?.Invoke();
                    if (apply && con.Exec("UPDATE local_shots SET name = ?, proposed = ? WHERE id = ? AND name = ? AND proposed IS ? AND state = ?", repaired, now, id, name, was, state) == 0) { Skip("shot", id); continue; }
                    var line = new JsonObject { ["account"] = account, ["shot"] = id };
                    if (repaired != name) line["name"] = new JsonObject { ["from"] = name, ["to"] = repaired };
                    if (now != was) line["proposed"] = new JsonObject { ["from"] = was, ["to"] = now };
                    lines.Add(line.ToJsonString(LineJson));
                    shots++;
                }
                foreach (var r in con.Rows("SELECT id, saved FROM photos WHERE account_id = $a AND json_extract(saved, '$.imported') = 1 ORDER BY id"))
                {
                    var (id, text) = ((long)r[0], (string)r[1]);
                    if (JsonNode.Parse(text) is not JsonObject saved) continue;
                    var line = new JsonObject { ["account"] = account, ["photo"] = id };
                    foreach (var key in new[] { "animal", "reserve" })
                        if (saved[key] is JsonValue v && v.TryGetValue<string>(out var was) && RepairStoredName(was) is var repaired && repaired != was)
                        {
                            line[key] = new JsonObject { ["from"] = was, ["to"] = repaired };
                            saved[key] = repaired;
                        }
                    if (saved["species"] is null && saved["animal"] is JsonValue a && a.TryGetValue<string>(out var animal) && LocaleSpecies.Define(ShotKey(animal)) is { } define)
                    {
                        line["species"] = define;
                        saved["species"] = define;
                    }
                    if (line.Count == 2) continue;
                    if (apply) ShotRepairBeforeWrite?.Invoke();
                    if (apply && con.Exec("UPDATE photos SET saved = ? WHERE account_id = $a AND id = ? AND saved = ?", Py.Dumps(saved), id, text) == 0) { Skip("photo", id); continue; }
                    lines.Add(line.ToJsonString(LineJson));
                    photos++;
                }
            }
        lines.Add(new JsonObject { ["shots"] = shots, ["photos"] = photos, ["skipped"] = skips, ["applied"] = apply }.ToJsonString(LineJson));
        skipped = skips;
        return lines;
    }

    /// <summary>Make `clean` the trophy shot of the kill, in one transaction that sees the kill has none yet; the row `at` (a kept file) becomes the record of it. False: the kill has one, or the file was approved or rejected meanwhile.
    /// With no kill, a gallery picture of what the file's name says (`imported`): a photo with no `kill_id`, its `saved` holding `imported`, the animal, reserve, local date and score text, so nothing counts it and no kill shows it.
    /// No store call is made inside a transaction (`review shots` approves up to 10 000 files in a row from its own process, and a slow store would hold the database's write lock against every player): the photo's id is taken in a short transaction
    /// of its own (a burnt id is harmless, ids never come back), the object is written with none open, then the transaction that checks the kill and the record inserts the row and commits.
    /// An object written for a transaction that does not commit is deleted again, under <see cref="PhotoLock"/> (the account's deletion waits for it): a refusal whose delete fails fails the approval, since an object of a deleted account must not be left unnoticed;
    /// after a failure the one that got here is the one reported (at worst an unlinked object stays, under an id nothing uses again).</summary>
    bool Attach(Db con, long account, ShotKill? kill, ShotName? imported, byte[] clean, string sha, long at)
    {
        lock (PhotoLock(account))
        {
            if (!Store.AccountExists(account))  // deleted: nothing is written for it
                return false;
            var backup = kill is not null && HasBackupPicture(account, kill);  // the store's half of the check, asked before the transaction
            con.Begin();
            var photo = NextPhotoId(con);
            con.Commit();
            var file = PhotoName(account, photo, TrophyShot.ToString(CultureInfo.InvariantCulture));
            bool done;
            try { done = AttachRow(con, account, kill, imported, clean, file, photo, at, backup); }
            catch
            {
                try { Photos.Delete(account, file); }
                catch (Exception) { }  // the failure that got here is the one reported
                throw;
            }
            if (!done)
                Photos.Delete(account, file);
            return done;
        }
    }

    /// <summary>The write and the transaction of <see cref="Attach"/>: false (the object stays written; the caller deletes it) when the account is gone, the kill has a picture or the record was decided meanwhile.</summary>
    bool AttachRow(Db con, long account, ShotKill? kill, ShotName? imported, byte[] clean, string file, long photo, long at, bool backup)
    {
        try
        {
            Photos.Write(account, file, clean);
            con.Begin();
            if (!Store.AccountExists(account))  // deleted meanwhile (its rows are gone): no row for it; the object goes in the end
            {
                con.Rollback();
                return false;
            }
            if (kill is not null && (backup || HasShotRow(con, account, kill)))
            {
                con.Rollback();
                return false;
            }
            var saved = kill is null ? Py.Dumps(ImportedSaved(imported!))
                      : kill.Played ? null : Py.Dumps(new JsonObject { ["label"] = kill.Label, ["animal"] = kill.Name, ["kill_id"] = kill.Id.ToString(CultureInfo.InvariantCulture) });
            con.Exec("INSERT INTO photos (id, account_id, photo_type, kill_id, saved, ts, file) VALUES (?, $a, ?, ?, ?, ?, ?)", photo, TrophyShot, kill is { Played: true } ? (long?)kill.Id : null, saved, kill is null ? ShotUnix(imported!.Local) : Clock(), file);
            if (con.Exec("UPDATE local_shots SET state = 'attached', photo_id = ?, proposed = NULL WHERE id = ? AND state = 'review'", photo, at) == 0)
            {
                con.Rollback();  // approved or rejected meanwhile: this approval adds no second picture
                return false;
            }
            con.Commit();
            return true;
        }
        catch
        {
            try { con.Rollback(); }  // the object is deleted by the caller with no transaction open
            catch (Microsoft.Data.Sqlite.SqliteException) { }  // none was open (the write failed)
            throw;
        }
    }

    /// <summary>Keep an accepted file for the operator: `shots/&lt;sha&gt;.jpg` and a `review` row with the proposed kill, if any. The same picture of two accounts is one file.
    /// Under the account's picture lock: a delete of the account takes the file and its row, or comes first (#1863).</summary>
    UploadOutcome Keep(Db con, long account, byte[] clean, string sha, string name, ShotKill? proposal, string why)
    {
        using var pictures = PlayerHold(account, PhotoLock(account));
        return pictures is null ? AccountBusy : KeepLocked(con, account, clean, sha, name, proposal, why);
    }

    UploadOutcome KeepLocked(Db con, long account, byte[] clean, string sha, string name, ShotKill? proposal, string why)
    {
        if ((long)con.Scalar("SELECT COUNT(*) FROM local_shots WHERE account_id = ? AND state = 'review'", account)! >= ShotReviewMax)
            return new(429, "full", $"{ShotReviewMax} of your files wait for the operator already. Send more once he has looked at them.");
        if (!Store.AccountExists(account)) return new(404, "invalid", "The account is gone.");  // the account was deleted while the file came in
        con.Begin();  // the write lock: the record and the file are one step; a refusal or a failed write rolls the record back
        long row;
        try
        {
            lock (diskRoom)  // the room check and the file are one step with every other writer into the volume (see ShotDiskRoom)
            {
                if (!ShotDiskRoom(clean.Length + (Photos is DiskPhotoStore ? PhotoReservedBytes() : 0)))  // the room kept for game pictures is the volume's only when they are written to it
                {
                    con.Rollback();
                    return ShotPaused;
                }
                row = con.Insert("INSERT INTO local_shots (account_id, ts, sha256, name, state, size, proposed) VALUES (?, ?, ?, ?, 'review', ?, ?)", account, (long)Clock(), sha, name, clean.Length, proposal?.Id);
                Directory.CreateDirectory(ShotsDir);
                File.WriteAllBytes(Path.Combine(ShotsDir, sha + ".jpg"), clean);
            }
            con.Commit();
        }
        catch
        {
            con.Rollback();  // a file that cannot be written takes its record with it
            DropShotFile(sha);  // and a record that does not commit takes the file, unless another record names it
            throw;
        }
        if (!Store.AccountExists(account))  // deleted after the check: its record and file go (Uploads.Delete had passed this file already)
        {
            con.Begin();  // the file first, under the write lock, then the record: a file that cannot be deleted fails the request (the transaction rolls back; the record may stay, for an account that is gone) rather than the file staying with no record
            if (con.Scalar("SELECT 1 FROM local_shots WHERE sha256 = ? AND state = 'review' AND id <> ?", sha, row) is null)
                DeleteKept(sha);
            con.Exec("DELETE FROM local_shots WHERE id = ?", row);
            con.Commit();
            return new(404, "invalid", "The account is gone.");
        }
        return new(200, "review", proposal is null ? $"{why} It is kept for the operator: once he has looked at it, it can go to your gallery without a score. It is not shown before." : $"Sent for review. It looks like the picture of your {proposal.Name} kill; it shows once an operator approves it.");
    }

    /// <summary>The kill a kept file is proposed for, as the operator reads it: its id, animal, reserve, time (Unix seconds, UTC), score as saved, and whether it shows a picture now (then approving it is refused).</summary>
    public sealed record ShotProposal(long Kill, string Animal, string Reserve, long Time, string Score, bool HasPicture);

    /// <summary>A file kept for the operator, or a picture the operator can remove (`State`: review, attached or removed); `Path` is the kept file (review only), `Proposed` the kill it is proposed for, `Candidates` every kill its name fits (with whether each shows a picture), so an approval by hand is informed.
    /// `Imported`: an attached picture that is in the gallery with no kill (`photos.saved` says so).</summary>
    public sealed record ShotRow(long Id, long Account, string? Handle, long Ts, string Name, string State, long Size, string? Path, ShotProposal? Proposed, List<ShotProposal> Candidates, bool Imported);

    /// <summary>The files waiting for review of every account, oldest first; with `account` all its rows, whatever their state.</summary>
    public List<ShotRow> ListShots(long? account)
    {
        using var all = Store.Open();
        object?[] args = account is { } a ? [a] : [];
        var rows = all.Rows($"SELECT s.id, s.account_id, a.handle, s.ts, s.name, s.state, s.size, s.sha256, s.proposed, s.photo_id FROM local_shots s JOIN accounts a ON a.id = s.account_id WHERE {(account is null ? "s.state = 'review'" : "s.account_id = ?1")} ORDER BY s.id", args);
        var list = new List<ShotRow>();
        foreach (var r in rows)
        {
            var (who, state) = ((long)r[1], (string)r[5]);
            ShotProposal? proposal = null;
            List<ShotProposal> candidates = [];
            var imported = false;
            if (state == "review")
            {
                using var con = Con(who);
                ShotProposal Of(ShotKill k) => new(k.Id, k.Name, k.ReserveText, k.Ts, k.Label, HasShotPicture(con, who, k));
                if (r[8] is long kill && ShotKills(con, who).FirstOrDefault(k => k.Id == kill) is { } k) proposal = Of(k);
                if (ParseShotName((string)r[4]) is { } shot) candidates = [.. FittingKills(con, who, shot).Select(Of)];
            }
            else if (state == "attached")
            {
                using var con = Con(who);
                imported = ShotPhoto(con, who, r[9], (string)r[7]) is { } photo && IsImported(con, photo);
            }
            var path = Path.Combine(ShotsDir, (string)r[7] + ".jpg");
            list.Add(new((long)r[0], who, (string)r[2], (long)r[3], (string)r[4], state, (long)r[6], state == "review" && File.Exists(path) ? path : null, proposal, candidates, imported));
        }
        return list;
    }

    /// <summary>The rows as `review shots --json` prints them, for a script or an agent: each with the kept file's path, the proposed kill's animal, reserve and time, and the arguments (after `review`) of the commands that approve
    /// (`approve`: null without a proposed kill, or when it shows a picture now; `approveGallery`: a kept file's way to the gallery with no kill), and `candidates`, every kill the name fits (the proposal is the one without a picture when it is the only one),
    /// and reject it (null once rejected); `imported` on an attached row says it is a gallery picture with no kill.</summary>
    public static JsonArray ShotsJson(IEnumerable<ShotRow> rows)
    {
        static string Time(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u");
        return new JsonArray([.. rows.Select(r => (JsonNode?)new JsonObject
        {
            ["id"] = r.Id, ["account"] = r.Account, ["handle"] = r.Handle, ["ts"] = r.Ts, ["time"] = Time(r.Ts), ["name"] = r.Name, ["state"] = r.State, ["size"] = r.Size, ["path"] = r.Path, ["imported"] = r.State == "attached" ? r.Imported : null,
            ["proposed"] = r.Proposed is { } p ? new JsonObject { ["kill"] = p.Kill, ["animal"] = p.Animal, ["reserve"] = p.Reserve, ["ts"] = p.Time, ["time"] = Time(p.Time), ["score"] = p.Score, ["hasPicture"] = p.HasPicture } : null,
            ["candidates"] = new JsonArray([.. r.Candidates.Select(c => (JsonNode?)new JsonObject { ["kill"] = c.Kill, ["animal"] = c.Animal, ["reserve"] = c.Reserve, ["ts"] = c.Time, ["time"] = Time(c.Time), ["score"] = c.Score, ["hasPicture"] = c.HasPicture })]),
            ["approve"] = r.State == "review" && r.Proposed is { HasPicture: false } ? $"shots {r.Id} approve" : null,
            ["approveGallery"] = r.State == "review" ? $"shots {r.Id} approve --gallery" : null,
            ["reject"] = r.State == "removed" ? null : $"shots {r.Id} reject",
        })]);
    }

    /// <summary>The operator approves a kept file: for a kill of its account (`killId`, else the proposed one: a kill the account has that shows no picture), or with `gallery` (no kill id) for the player's gallery as an imported picture of no kill,
    /// with what the file's name says. The picture is published at once. Null: done; else the reason it is not.</summary>
    public string? AttachShot(long id, long? killId, bool gallery)
    {
        if (gallery && killId is not null) return "--gallery is for a picture of no kill: give no kill id with it";
        using var row = Store.Open();
        if (row.Rows("SELECT account_id, sha256, name, proposed FROM local_shots WHERE id = ? AND state = 'review'", id).FirstOrDefault() is not { } r) return $"no file waits for review as {id}";
        var account = (long)r[0];
        var wanted = killId ?? r[3] as long?;
        if (!gallery && wanted is null) return "no kill is proposed for it: say which kill it is the picture of, or use --gallery to put it in the player's gallery as an imported picture";
        var path = Path.Combine(ShotsDir, (string)r[1] + ".jpg");
        if (!File.Exists(path)) return "the kept file is gone";
        ShotName? name = null;
        if (gallery && (name = ParseShotName((string)r[2])) is null) return "its file name is not a trophy shot's";
        lock (ShotLock(account))
        {
            using var con = Con(account);
            lock (shotKills) shotKills.Remove(account);
            ShotKill? kill = null;
            if (!gallery && (kill = ShotKills(con, account).FirstOrDefault(k => k.Id == wanted)) is null) return $"account {account} has no kill {wanted}";
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return "the kept file is gone"; }  // approved or rejected at the same moment: its file went
            if (!Attach(con, account, kill, name, bytes, (string)r[1], id)) return gallery ? $"file {id} was approved or rejected meanwhile" : $"kill {wanted} has a picture already";
            DropShotFile((string)r[1]);  // under the lock a second approval in this process reads the file under: on Windows a file open for reading cannot be deleted (on Linux it can)
        }
        return null;
    }

    /// <summary>The operator rejects a file: a kept one is deleted, a published one is deleted from the gallery too; the row stays as `removed`, so the same picture is not sent again. The row of an imported picture (approved to the gallery with no kill)
    /// stays `attached` with its photo cleared (as when its owner deletes the picture), so the player can send the file again and it is reviewed again; its id is never freed for another account's file. An attached row whose picture is gone already (its owner deleted it,
    /// a restore replaced the gallery, or it was rejected before) is left as it is: the player can send the file again. The row is changed only while it is in the state read, so a reject racing an approval leaves the approved picture and its record alone.
    /// Null: done; else why it was not.</summary>
    public string? RemoveShot(long id)
    {
        using var row = Store.Open();
        if (row.Rows("SELECT account_id, sha256, state, photo_id FROM local_shots WHERE id = ? AND state <> 'removed'", id).FirstOrDefault() is not { } r) return $"no picture {id}, or it is rejected already";
        var (account, sha, state) = ((long)r[0], (string)r[1], (string)r[2]);
        var imported = false;
        if (state == "attached")
        {
            using var mine = Con(account);
            if (ShotPhoto(mine, account, r[3], sha) is not { } photo) return $"the picture of {id} is gone already (its owner deleted it, a restore replaced it, or it was rejected): nothing to reject, the player can send it again";  // the picture the record holds, never another one a restore put under its id
            imported = IsImported(mine, photo);
            DeletePhoto(account, photo);
        }
        if ((imported ? row.Exec("UPDATE local_shots SET photo_id = NULL WHERE id = ? AND state = 'attached'", id) : row.Exec("UPDATE local_shots SET state = 'removed', photo_id = NULL WHERE id = ? AND state = ?", id, state)) == 0)
            return $"the record of {id} changed at the same moment (an approval came first): list it again with `review shots account <user id>`";
        lock (ShotLock(account)) DropShotFile(sha);  // never while an approval of the same file in this process reads it
        return null;
    }

    /// <summary>The ids of `review shots <ids>`: one id, a comma list and/or ranges (`226-275`, `226,230,240-245`), in the order written. Null: malformed, a reversed range or more than 10000 ids.</summary>
    public static long[]? ParseShotIds(string text)
    {
        List<long> ids = [];
        foreach (var part in text.Split(','))
        {
            var (lo, hi) = part.Split('-') switch { [var one] => (one, one), [var from, var to] => (from, to), _ => ("", "") };
            if (!long.TryParse(lo, NumberStyles.None, CultureInfo.InvariantCulture, out var first) || !long.TryParse(hi, NumberStyles.None, CultureInfo.InvariantCulture, out var last)
                || last < first || last - first >= MaxShotIds - ids.Count) return null;
            for (var i = 0L; i <= last - first; i++) ids.Add(first + i);
        }
        return [.. ids];
    }

    const int MaxShotIds = 10000;

    /// <summary>`review shots <ids> approve|reject` in one process: each id in turn through <see cref="AttachShot"/> (`killId`, `gallery`) or <see cref="RemoveShot"/>, one refusal never stopping the others. `report` gets each id and the
    /// reason it was refused (null: done) as it is done. Returns how many were refused.</summary>
    public int ReviewShots(IEnumerable<long> ids, bool approve, long? killId, bool gallery, Action<long, string?> report)
    {
        var refused = 0;
        foreach (var id in ids)
        {
            var why = OperatorCommand.StopHere() ? $"the server is stopping: {id} is not done, run it again" : approve ? AttachShot(id, killId, gallery) : RemoveShot(id);
            if (why is not null) refused++;
            report(id, why);
        }
        return refused;
    }

    /// <summary>Whether the photo is an imported picture: `saved` says so (a gallery picture of no kill).</summary>
    static bool IsImported(Db con, long photo) => con.Scalar("SELECT json_extract(saved, '$.imported') FROM photos WHERE account_id = $a AND id = ?", photo) is 1L;

    /// <summary>Tests: runs between the check and the delete of a kept file (a throw is a failed delete), and receives the line a failed cleanup logs.</summary>
    internal Action? ShotBeforeDelete { get; set; }
    internal Action<string> ShotLog { get; set; } = Console.Error.WriteLine;

    /// <summary>After an approval or a reject has committed: the kept file of a picture no review row names any more is deleted. The check and the delete are one write transaction (`BEGIN IMMEDIATE`, the database's own lock, which every
    /// process sharing `state.db` honours: the database is the lock every writer of it shares), so an upload of the same file, whose `review` row is inserted before its file is written, either commits first (the check sees it,
    /// nothing is deleted) or waits until the delete is done (and then writes the file again). An in-process lock could not promise that. The decision is committed already, so a cleanup that fails (the file is open elsewhere on Windows, a permission,
    /// the write lock not got in time) is logged and goes on: a batch of `review shots` must not stop on it; the file stays behind, named by no row.</summary>
    void DropShotFile(string sha)
    {
        try
        {
            using var con = Store.Open();
            con.Begin();
            if (con.Scalar("SELECT 1 FROM local_shots WHERE sha256 = ? AND state = 'review'", sha) is null)
                DeleteKept(sha);
            con.Commit();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            ShotLog($"local shots: the kept file {sha}.jpg is not cleaned up: {e.Message}");
        }
    }

    /// <summary>Delete the kept file of a picture; none, or no `shots/` folder yet, is nothing to delete. Any other failure throws: the caller decides (the file is deleted, never first looked up with File.Exists, which says false for a file
    /// it cannot reach).</summary>
    void DeleteKept(string sha)
    {
        ShotBeforeDelete?.Invoke();
        try { File.Delete(Path.Combine(ShotsDir, sha + ".jpg")); }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>A kept file of the operator's for `review shots <id> <file>`: its path; null for none.</summary>
    public string? ShotPath(long id)
    {
        using var con = Store.Open();
        return con.Scalar("SELECT sha256 FROM local_shots WHERE id = ? AND state = 'review'", id) is string sha && Path.Combine(ShotsDir, sha + ".jpg") is var path && File.Exists(path) ? path : null;
    }

    /// <summary>With the account (<see cref="Uploads.Delete"/>, before its rows go): the kept files only it had are deleted. A file that cannot be deleted throws and the account stays, with its records, so the erasure can be tried again:
    /// a private picture is not left behind with nothing naming it: each file goes in one transaction with the account's `review` rows that name it. The files of its decided shots go too (one whose removal failed is still there).</summary>
    internal void DropShotFiles(long account)
    {
        using var con = Store.Open();
        var mine = con.Rows("SELECT DISTINCT sha256 FROM local_shots WHERE account_id = ?", account).Select(r => (string)r[0]).ToList();
        foreach (var sha in mine)
        {
            con.Begin();  // check and delete under the write lock, as in DropShotFile
            if (con.Scalar("SELECT 1 FROM local_shots WHERE sha256 = ? AND state = 'review' AND account_id <> ?", sha, account) is null)
                DeleteKept(sha);
            con.Exec("DELETE FROM local_shots WHERE account_id = ? AND sha256 = ? AND state = 'review'", account, sha);  // in the same transaction: no other account's decision can leave the file with no row naming it
            con.Commit();
        }
    }
}
