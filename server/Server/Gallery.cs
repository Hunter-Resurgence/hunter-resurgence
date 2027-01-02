// The account's gallery: the photos the game uploaded (Heartbeat event 4, UploadReply), listed by Gallery/list and the website's gallery tab,
// deleted by their owner, and the picture a kill links. Only a camera photo and a trophy shot (GalleryTypes), and a picture a restore unpacked (a saved gallery entry,
// whatever its saved type), are gallery pictures; the game's other photos (its automatic screenshots, the avatar picture) are stored and never listed or linked, and every file name carries a token nobody can guess.
// On the website's host a picture's link (its opaque display name) opens for anyone who has it, signed in or not (<see cref="WebPhoto"/>, #1573); the original file names are served to a signed-in player only.
// The served `client.js` also holds `profile/gallery`, `profile/galleryDownload` and `profile/profileLayout` templates that no route renders: the game has no gallery screen.
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    public const int GalleryPageSize = 24;

    const string GalleryTypes = "1, 2";  // photo_type of a camera photo and of a trophy shot
    const long TrophyShot = 2;

    string PhotoUrl(long account, string file, string? site = null) => $"{site ?? baseUrl}{PHOTO_PREFIX}{account}/{file}";

    /// <summary>The id of a new photo (#1573): above every id ever handed out (`photo_counter`) and every photo there is, so a deleted photo's id, and the name made of it, never comes back. Every insert into `photos` takes its id here.
    /// Call on the connection of the insert, inside its transaction when it has one.</summary>
    static long NextPhotoId(Db con)
    {
        var next = Math.Max((long)con.Scalar("SELECT last FROM photo_counter")!, con.Scalar("SELECT MAX(id) FROM main.photos") as long? ?? 0) + 1;
        con.Exec("UPDATE photo_counter SET last = ?", next);
        return next;
    }

    static string ThumbName(string file) => file[..^".jpg".Length] + "-thumb.jpg";

    /// <summary>The stored name of a photo, `&lt;id&gt;-&lt;photo_type&gt;-&lt;token&gt;[-&lt;part&gt;].jpg`. The token is the first 32 hex digits of an HMAC-SHA256 of the account and the photo id,
    /// keyed with the server's secret: nobody can guess a link from the sequential ids, and a picture and its thumbnail (uploaded in either order) share it without any stored state.</summary>
    public string PhotoName(long account, long photoId, string type, string part = "") =>
        $"{photoId}-{type}-{Convert.ToHexStringLower(HMACSHA256.HashData(Store.JwtKey, Encoding.ASCII.GetBytes($"photo:{account}:{photoId}")))[..32]}{(part != "" ? "-" + part : "")}.jpg";

    static readonly Regex OldPhotoName = new(@"\A[0-9]+-([0-9]+)\.jpg\z", RegexOptions.ECMAScript);

    /// <summary>Once, at start: every photo stored as `&lt;id&gt;-&lt;photo_type&gt;.jpg` (the names before <see cref="PhotoName"/>, which anyone could guess) is renamed to its new name,
    /// its thumbnail with it, and its row follows; a file that is gone just updates the row. Files of every type are renamed (the automatic screenshots stay stored, only unlinked). A second start changes nothing, and asks the store nothing:
    /// only a row with an old name does. A picture is copied to its new name before the old one is deleted, so a stop in between leaves both and the next start finishes.</summary>
    public void MigratePhotoNames()
    {
        // one query over every account's rows, as nearly none has an old name (a query of each account was nearly all this cost at a start); `OldPhotoName` decides
        List<(long Account, long Id, string File)> rows;
        using (var all = Store.Open())
            rows = [.. all.UncheckedRows("SELECT account_id, id, file FROM photos WHERE file GLOB '[0-9]*-[0-9]*.jpg' AND file NOT GLOB '*-*-*'").Select(r => ((long)r[0], (long)r[1], (string)r[2]))];
        foreach (var (account, id, old) in rows)
        {
            if (OldPhotoName.Match(old) is not { Success: true } m)
                continue;
            using var con = Con(account);
            var name = PhotoName(account, id, m.Groups[1].Value);
            lock (PhotoLock(account))
            {
                foreach (var (from, to) in new[] { (old, name), (ThumbName(old), ThumbName(name)) })
                    if (Photos.Read(account, from) is { } bytes)
                    {
                        Photos.Write(account, to, bytes);
                        Photos.Delete(account, from);
                    }
                con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", name, id);
            }
        }
    }

    /// <summary>`photos.ts`, the time a picture is ordered by (Unix seconds, UTC; #1458), made at every start (Store.Migrate, in its transaction; not guarded by the schema version, an older server ignores the column): added when missing, then every row
    /// without one gets it: an imported picture its file's date (`saved.date`, read as UTC: <see cref="ShotUnix"/>), a picture taken here the receive time of the event 4 that uploaded it (same `hash`, in the account whose game took it), any other the `ts` of the
    /// row with the nearest lower id of its account that has one (restored pictures keep their order), else 0. A start that finds no row without `ts` changes nothing. Returns the rows set, and how many of them were imported.</summary>
    internal static (long Set, long Imported) FillPhotoTimes(Db con)
    {
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('photos') WHERE name = 'ts'")! == 0)
            con.Script("ALTER TABLE photos ADD COLUMN ts REAL");
        // one existence check for every start after the first (`main.` keeps the per-account guard of Db, which wants `$a`, out of a read that returns no row of anyone)
        if (con.Scalar("SELECT 1 FROM main.photos WHERE ts IS NULL LIMIT 1") is null)
            return (0, 0);
        long set = 0, imported = 0;
        var uploads = new Dictionary<long, Dictionary<long, double>>();  // per account: the receive time of its first event 4 of each hash
        Dictionary<long, double> UploadsOf(long account) => uploads.TryGetValue(account, out var u) ? u : uploads[account] = con.Sharing(account)
            .Rows("SELECT json_extract(body, '$.hash'), MIN(ts) FROM events WHERE account_id = $a AND event = 4 AND ts IS NOT NULL GROUP BY 1").Where(r => r[0] is long && r[1] is double).ToDictionary(r => (long)r[0], r => (double)r[1]);
        foreach (var account in con.Rows("SELECT id FROM accounts").Select(r => (long)r[0]).ToList())
        {
            var mine = con.Sharing(account);
            if ((long)mine.Scalar("SELECT COUNT(*) FROM photos WHERE account_id = $a AND ts IS NULL")! == 0)
                continue;
            double last = 0;
            foreach (var r in mine.Rows("SELECT id, hash, taker, ts, json_extract(saved, '$.imported'), json_extract(saved, '$.date') FROM photos WHERE account_id = $a ORDER BY id").ToList())
            {
                if (r[3] is double have)
                {
                    last = have;
                    continue;
                }
                double? ts = null;
                if (r[4] is 1L && r[5] is string date && DateTime.TryParseExact(date, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
                {
                    ts = ShotUnix(local);
                    imported++;
                }
                else if (r[1] is long hash && UploadsOf(r[2] is long taker ? taker : account).TryGetValue(hash, out var at))
                    ts = at;
                mine.Exec("UPDATE photos SET ts = ? WHERE account_id = $a AND id = ?", ts ?? last, r[0]);
                last = ts ?? last;
                set++;
            }
        }
        return (set, imported);
    }

    /// <summary>The account's gallery pictures, newest first (by `photos.ts`, then `id`; a NULL `ts` last), each `{id, type, url, thumbnail, label, animal}` with the account whose picture it is (`Owner`): its own (<see cref="OwnRows"/>), and the trophy shots
    /// its game took of other members' kills (`taker`), which are theirs, but not those of a banned member (hidden like everywhere else, <see cref="Store.Listed"/>); with `kills` such a row also has `hunter`, the handle of the member whose kill it shows.
    /// A `viewer` other than the account and the picture's owner does not get the trophy shot of a harvest the stored decisions withhold (<see cref="Withheld"/>); null is the account itself.</summary>
    List<(long Owner, JsonObject Row, double? Ts)> GalleryRows(long account, string? site = null, bool kills = false, long? viewer = null)
    {
        var others = viewer is { } seen && seen != account;
        var rows = OwnRows(account, site, kills, others: others).Select(r => (Owner: account, r.Ts, r.Row)).ToList();
        List<object[]> taken;
        using (var con = Con(account))
            taken = con.Rows("SELECT account_id, id FROM photos WHERE taker = $a AND file IS NOT NULL");
        foreach (var owner in taken.GroupBy(r => (long)r[0], r => (long)r[1]))
        {
            if (Store.Listed(owner.Key, null) is null)
                continue;
            var handle = Store.HandleOf(owner.Key);
            foreach (var row in OwnRows(owner.Key, site, kills, only: owner, others: others && viewer != owner.Key))  // only the shots taken: a row not shown costs no store call
            {
                if (kills) row.Row["hunter"] = handle;
                rows.Add((owner.Key, row.Ts, row.Row));
            }
        }
        return [.. rows.OrderByDescending(r => r.Ts ?? double.MinValue).ThenByDescending(r => (long)r.Row["id"]!).Select(r => (r.Owner, r.Row, r.Ts))];
    }

    /// <summary>The account's own gallery pictures, newest first (`photos.ts`, then `id`; a NULL `ts` last), each with its `Ts` and `{id, type, url, thumbnail, label, animal}`: an uploaded camera photo or trophy shot (<see cref="GalleryTypes"/>), or a picture a restore unpacked;
    /// `animal` is the species of the kill the photo shows (its `kill_id`, a trophy shot another member took of the kill, else the kill <see cref="ShotKillSql"/> picks; "" without one), `label` that kill's score ("" without one); an imported picture
    /// (an operator put a kept trophy shot here with no kill, <see cref="AttachShot"/>) has no kill: its `animal`, `reserve` and local `date` are as saved, its `label` is "" (the number in its file's name is not its score; the saved `label` is never sent), and the row says `imported` (true); `thumbnail` is the
    /// picture's own link: the game's thumbnail costs a store call, so only <see cref="GalleryListReply"/> looks for it, and for its page's rows alone;
    /// with `kills`, `kill` is the id of the kill whose score sheet page the website has (<see cref="PublicSheet"/>), else null. The links are on the game's host, or on `site` (the website's) when given. `only` keeps the rows with these photo ids. ponytail: the whole gallery is read; page it in SQL if galleries grow past a few hundred photos.</summary>
    List<(double? Ts, JsonObject Row)> OwnRows(long account, string? site, bool kills, IEnumerable<long>? only = null, bool others = false)
    {
        var pages = new Lazy<HashSet<string>>(() => SavedPages(account));  // listed only for a restored picture whose kill is not here
        using var con = Con(account);
        var withheld = others && Withholds(con) ? $" AND NOT (h.kill_id IS NOT NULL AND {Withheld})" : "";
        return [.. con.Rows("SELECT p.id, p.photo_type, p.file, k.species, json_extract(h.body, '$.score'), p.saved, k.kill_id, p.ts FROM photos p"
                            + " LEFT JOIN kills k ON k.account_id = $a AND k.kill_id = " + ShotKillSql
                            + " LEFT JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id"
                            + $" WHERE p.account_id = $a AND p.file IS NOT NULL AND (p.photo_type IN ({GalleryTypes}) OR p.saved IS NOT NULL){(only is null ? "" : $" AND p.id IN ({string.Join(',', only)})")}{withheld} ORDER BY p.ts DESC, p.id DESC")
            .Select(r =>
            {
                var file = (string)r[2];
                var url = PhotoUrl(account, file, site);
                var saved = r[5] is string s ? JsonNode.Parse(s) : null;  // a restored picture has no kill here: its saved label and animal
                var row = new JsonObject
                {
                    ["id"] = (long)r[0], ["type"] = Py.FromSql(r[1]), ["url"] = url,
                    ["thumbnail"] = url,
                    ["label"] = r[4] is DBNull ? C(saved?["label"]) ?? "" : Py.Str(Py.FromSql(r[4])),
                    ["animal"] = r[3] is DBNull ? C(saved?["animal"]) ?? "" : BoardName(Py.FromSql(r[3])),
                };
                if (Py.Truthy(saved?["imported"]))
                {
                    row["imported"] = true;
                    row["label"] = "";
                    if (Py.IsStr(saved?["species"]) && ShotSpeciesName((string)saved!["species"]!) is { } english) row["animal"] = english;  // the species' name the pages translate; else the uploader's text as stored
                    row["reserve"] = C(saved?["reserve"]) ?? "";
                    row["date"] = C(saved?["date"]) ?? "";
                }
                if (kills)
                    row["kill"] = r[6] is not DBNull ? (long?)(long)r[6] : long.TryParse((string?)saved?["kill_id"], out var kill) && pages.Value.Contains(SavedPageName(kill)) ? kill : (long?)null;
                return (r[7] is double ts ? ts : (double?)null, row);
            })];
    }

    /// <summary>Gallery/list of the form's user_id (the player's own without one): nothing current calls it (the website and the launcher read `GET /hunters/<handle>/gallery`); one page (`offset`, `limit`) of the gallery, `{total, photos}`; any other
    /// account the player may see is listed too (<see cref="SeenAccount"/>); null for anyone else.</summary>
    public byte[]? GalleryListReply(long account, byte[] formBody)
    {
        var form = Py.ParseQs(Encoding.UTF8.GetString(formBody));
        long Number(string key) => long.TryParse(Form1(form, key), out var n) && n > 0 ? n : 0;
        var caller = account;
        if (!IsOwn(account, formBody))
        {
            if (!long.TryParse(Form1(form, "user_id"), out var id) || SeenAccount(account, id) is not { } other)
                return null;
            account = other;
        }
        var all = GalleryRows(account, viewer: caller);
        var page = all.Skip((int)Math.Min(Number("offset"), int.MaxValue));
        var limit = Number("limit");
        if (limit > 0) page = page.Take((int)Math.Min(limit, int.MaxValue));
        var rows = page.ToList();
        foreach (var owned in rows.GroupBy(r => r.Owner, r => r.Row))
        {
            // a page of up to a website page's rows: a lookup each, whatever the folder holds; a longer one (a whole gallery, without a `limit`) costs fewer calls as one listing of the folder
            var listed = rows.Count > GalleryPageSize ? Photos.List(owned.Key).Select(p => p.Name).ToHashSet() : null;
            foreach (var row in owned)
            {
                var thumb = ThumbName(Path.GetFileName((string)row["url"]!));
                if (listed?.Contains(thumb) ?? Photos.Stat(owned.Key, thumb) is not null)
                    row["thumbnail"] = PhotoUrl(owned.Key, thumb);
            }
        }
        return Py.DumpBytes(new JsonObject { ["total"] = all.Count, ["photos"] = new JsonArray([.. rows.Select(r => (JsonNode?)r.Row)]) });
    }

    /// <summary>What a profile page's gallery tab shows of an account to `viewer`: one page of its gallery, `{page, pages, total, rows: [{id, type, url, thumbnail, label, animal, kill, hunter, share}]}`; `url` and `thumbnail` are both
    /// the picture's link (<see cref="DisplayLink"/>): the original under its opaque name, which anyone who has it opens (#1573). `hunter` (a trophy shot of another member's kill only) is that member's handle. `share` (the owner's rows only) is the same link, for the Share window,
    /// and `cardShare` (an owner's row with a kill only) the link of the picture with the owner's harvest card on it (<see cref="CardLink"/>, #1962), its texts in `lang` (<see cref="CardLanguage"/>).</summary>
    public JsonObject PublicGallery(long account, int page, string site, long viewer, string? lang = null)
    {
        var all = GalleryRows(account, site, kills: true, viewer: viewer);
        var pages = Math.Max(1, (all.Count + GalleryPageSize - 1) / GalleryPageSize);
        page = Math.Clamp(page, 1, pages);
        var rows = all.Skip((page - 1) * GalleryPageSize).Take(GalleryPageSize).ToList();
        string? cardLang = null, cardKey = null;  // made for the first row that has a card
        var sheets = new Dictionary<long, HashSet<long>>();  // by owner: the kills of the page's rows that have a score sheet
        foreach (var (owner, r, _) in rows)  // the game's square crop is not the tile: the page scales the picture, as for a restored one
        {
            var file = Path.GetFileName((string)r["url"]!);
            var link = DisplayLink(owner, file, site);
            r["url"] = link;
            r["thumbnail"] = link;
            if (viewer != owner) continue;
            r["share"] = link;
            if (HasCards(owner) && r["kill"] is JsonValue kill && (sheets.TryGetValue(owner, out var have) ? have : sheets[owner] = KillsWithSheet(owner, rows.Where(x => x.Owner == owner && x.Row["kill"] is JsonValue).Select(x => (long)x.Row["kill"]!))).Contains((long)kill))
                r["cardShare"] = CardLink(owner, (long)r["id"]!, file, site, cardLang ??= CardLanguage(lang), cardKey ??= CardKey(CardInputsOf(owner), cardLang));
        }
        return new JsonObject { ["page"] = page, ["pages"] = pages, ["total"] = all.Count, ["rows"] = new JsonArray([.. rows.Select(r => (JsonNode?)r.Row)]) };
    }

    /// <summary>Of the kills `ids` of an account's gallery rows, those that have a score sheet to draw a card from: a kill made here (its harvest is stored), or one of a saved hunt of a restore (<see cref="PlayerRows.RestoredKillIds"/>). A restored picture's `kill` is
    /// that of its saved score page, which does not say a saved hunt has it. Two reads for the whole page, never one per tile.</summary>
    HashSet<long> KillsWithSheet(long account, IEnumerable<long> ids)
    {
        var wanted = ids.Distinct().ToList();
        using var con = Con(account);
        var have = wanted.Count == 0 ? [] : con.Rows($"SELECT k.kill_id FROM kills k JOIN harvests h ON h.account_id = $a AND h.kill_id = k.kill_id WHERE k.account_id = $a AND k.kill_id IN ({string.Join(',', wanted)})").Select(r => (long)r[0]).ToHashSet();
        have.UnionWith(PlayerRows.RestoredKillIds(con, wanted.Where(k => !have.Contains(k))));
        return have;
    }

    /// <summary>Delete the account's photo (its row and files): true, false for an id that is not one of the account's photos. On the player's own `request` only gallery pictures can be deleted (a camera photo, a trophy shot, a picture the gallery lists)
    /// and look-at-self pictures; any other id answers false too. Under <see cref="PhotoLock"/>, so an upload of its parts is not in flight: one that comes after finds no row and writes nothing,
    /// and its name is never served other bytes.</summary>
    public bool DeletePhoto(long account, long photoId, bool request = false)
    {
        var gate = PhotoLock(account);
        if (!request) Monitor.Enter(gate);
        using var pictures = !request ? new Hold(gate) : PlayerHold(account, gate) ?? throw new AccountBusyException();
        {
            using var con = Con(account);
            var row = con.Rows($"SELECT file, photo_type, COALESCE(file IS NOT NULL AND (photo_type IN ({GalleryTypes}) OR saved IS NOT NULL), 0) FROM photos WHERE account_id = $a AND id = ?", photoId).FirstOrDefault();
            if (request && row is not null && (long)row[2] != 1 && row[1] is not (1L or TrophyShot or LookAtSelf)) return false;
            if (row is not null && (long)row[2] == 1) DeleteCardCopies(account, photoId);  // only a picture that can have a card has copies (no listing for the others)  // the drawn copies (#1962) go first: a store that fails here fails the request with the row still there, so the delete can be tried again
            con.Begin();
            var found = con.Exec("DELETE FROM photos WHERE account_id = $a AND id = ?", photoId) > 0;
            con.Commit();
            if (found) DeleteTrophyPost(account, photoId);  // #2053: a posted trophy shot's Discord message goes with the picture
            if (row is null) return found;
            // a row the picture never arrived for (file NULL) can still have its thumbnail, or a picture written and not linked: found by the row's id and type, not by a token (an adoption by another user id moved the files under their old token)
            string[] names = row[0] is string file ? [file, ThumbName(file)]
                : row[1] is long type ? [.. Photos.List(account, $"{photoId}-{type}-").Select(p => p.Name).Where(n => new Regex($@"\A{photoId}-{type}-[0-9a-f]{{32}}(-thumb)?\.jpg\z", RegexOptions.ECMAScript).IsMatch(n))] : [];
            foreach (var name in names)
                Photos.Delete(account, name);  // the row is gone already: a store that fails here fails the request and leaves unreferenced pictures, which the account's deletion removes
            return found;
        }
    }

    /// <summary>Zips being sent at once: each holds its place until its file has left or the client is gone.</summary>
    public const int ZipsAtOnce = 4;

    /// <summary>Pictures of one zip asked from the store at once, the next one to send among them: a remote store answers each after a round trip.</summary>
    public const int ZipReadsAhead = 3;

    /// <summary>A client that takes its zip slower than this is cut off, or it would hold one of the places for hours: after the grace time
    /// the whole file so far counts, not each picture for itself (each would get the grace anew, and a crawling client would stay).</summary>
    public (TimeSpan Grace, int BytesPerSecond) ZipPace { get; set; } = (TimeSpan.FromMinutes(1), 64 * 1024);

    readonly HashSet<long> zipping = [];  // the accounts with a zip that is not sent yet

    /// <summary>A zip of the account's gallery is to be sent: false while one of this account is, or <see cref="ZipsAtOnce"/> are.
    /// <see cref="LeaveZip"/> frees the place once the file has been sent or the client is gone.</summary>
    public bool EnterZip(long account)
    {
        lock (zipping)
            return zipping.Count < ZipsAtOnce && zipping.Add(account);
    }

    public void LeaveZip(long account)
    {
        lock (zipping)
            zipping.Remove(account);
    }

    /// <summary>Writes the account's gallery to `into` as a zip of its pictures, one picture at a time: memory holds the one being sent and the
    /// two read behind it (<see cref="ZipReadsAhead"/>), whatever the gallery's size. Nothing is written before the first picture is read, so a store that fails
    /// at once still answers with an error; a later failure throws and leaves the zip without its directory.
    /// False, and no directory either, when the zip is given up: `cancel` (the request is gone, or the server stops) or a client under <see cref="ZipPace"/>.
    /// No further picture is read then, and it is no failure to report.</summary>
    public async Task<bool> WriteGalleryZip(long account, Stream into, CancellationToken cancel = default)
    {
        PictureReads.TurnWait.Value = TimeSpan.FromSeconds(30);  // one refused picture fails the whole zip: it rather waits for a busy moment to pass
        using var cut = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var rows = GalleryRows(account).GetEnumerator();
        var reads = new Queue<(string Name, double? Ts, Task<byte[]?> Bytes)>();
        void ReadAhead()
        {
            while (reads.Count < ZipReadsAhead && !cut.IsCancellationRequested && rows.MoveNext())
            {
                var (owner, row, ts) = rows.Current;
                var name = Path.GetFileName((string)row["url"]!);
                reads.Enqueue((name, ts, Task.Run(() => PhotoBytes($"{PHOTO_PREFIX}{owner}/{name}"))));
            }
        }

        using var ready = new ZipOutbox(ZipPace.Grace, ZipPace.BytesPerSecond);
        ZipArchive? zip = null;
        try
        {
            for (ReadAhead(); reads.TryDequeue(out var read); ReadAhead())
            {
                var bytes = await read.Bytes;
                cut.Token.ThrowIfCancellationRequested();
                if (bytes is null) continue;  // a picture that is not there is left out
                zip ??= new ZipArchive(ready, ZipArchiveMode.Create, true);
                var entry = zip.CreateEntry(read.Name, CompressionLevel.NoCompression);  // a JPEG does not compress
                // dated by the picture's own time (`photos.ts`), as the file's date was before the store: the store's modification time is a copy's once the pictures moved. A zip holds 1980 to 2107 only; a picture without a time keeps the download's
                if (read.Ts is { } at && DateTimeOffset.FromUnixTimeSeconds((long)at).ToLocalTime() is { Year: >= 1980 and <= 2107 } taken)
                    entry.LastWriteTime = taken;
                using (var stream = entry.Open())
                    stream.Write(bytes);
                await ready.Send(into, cut);
            }
            (zip ?? new ZipArchive(ready, ZipArchiveMode.Create, true)).Dispose();  // the directory: only a whole zip has it
            await ready.Send(into, cut);
            return true;
        }
        catch (OperationCanceledException) when (cut.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            // the reads still under way end before the account's place is free again; their outcome goes to nobody
            await ((Task)Task.WhenAll(reads.Select(r => r.Bytes))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>What <see cref="ZipArchive"/> has written and the client has not been sent. The archive writes synchronously, which a response refuses; it cannot seek, so sizes follow each entry.</summary>
    sealed class ZipOutbox(TimeSpan grace, int bytesPerSecond) : Stream
    {
        readonly MemoryStream held = new();
        long sent;
        TimeSpan taken;  // what the client needed to take it in; the time the store needs is not held against it

        /// <summary>Sends what is held, cancelling `cut` when the client's time runs out: the grace time and, at the floor, the time of all it was sent, this included.</summary>
        public async Task Send(Stream into, CancellationTokenSource cut)
        {
            sent += held.Length;
            var left = grace + TimeSpan.FromSeconds((double)sent / bytesPerSecond) - taken;
            cut.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            var from = Stopwatch.GetTimestamp();
            await into.WriteAsync(held.GetBuffer().AsMemory(0, (int)held.Length), cut.Token);
            taken += Stopwatch.GetElapsedTime(from);
            cut.CancelAfter(Timeout.InfiniteTimeSpan);
            held.SetLength(0);
        }

        public override void Write(byte[] buffer, int offset, int count) => held.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => held.Write(buffer);
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>The website's link of a picture: the original under its opaque name (<see cref="DisplayName"/>), which anyone who has it opens (#1573).</summary>
    string DisplayLink(long account, string file, string site) => PhotoUrl(account, DisplayName(account, file), site);

    /// <summary>The website's name of a picture: `display-&lt;32 hex digits&gt;.jpg`, an HMAC-SHA256 of the picture keyed with the server's secret, so a link given to a player never tells the original's name
    /// (the game's host serves the original by its name, without a session or a read limit).</summary>
    string DisplayName(long account, string file) =>
        "display-" + Convert.ToHexStringLower(HMACSHA256.HashData(Store.JwtKey, Encoding.UTF8.GetBytes($"photo-display:{account}/{file}")))[..32] + ".jpg";

    /// <summary>GET of the website's `/photos/&lt;account&gt;/&lt;name&gt;` by `viewer` (the session's account, if any): the status and the picture's bytes to send. `Public` says anyone may keep the answer. A gallery picture's display name (<see cref="DisplayName"/>) opens for anyone who has the link, signed in or not (#1573): 404 for a deleted picture, a wrong name
    /// or a banned owner. The stored file names need a viewer (401 without) and every read of another player's counts in <see cref="PictureAllowed"/> (429 past it); a display-link read is not counted (the gallery and hunt reads that hand the names out are limited, and a signed-out read has no account).
    /// The imported avatar stays everyone's; the in-game one (`avatar-game-<photo id>.jpg`, #1782) is everyone's while it is the avatar, else its owner's only (<see cref="PhotoRef"/>). 404 for no such picture, and for a banned or locked owner's (<see cref="PhotoRef"/>).
    /// A store that fails throws (a 500), never a 404.</summary>
    public async Task<(int Status, byte[]? Body, bool Public)> WebPhotoAsync(string name, long? viewer)
    {
        // the card version of a trophy shot (#1962): the same rules as the display link; its draw waits for its turn without holding a thread
        if (name.IndexOf('/') is var slash and >= 0 && long.TryParse(name[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) && name.AsSpan(slash + 1).StartsWith(CardPrefix, StringComparison.Ordinal))
        {
            if (name[..slash] != owner.ToString(CultureInfo.InvariantCulture)) return (404, null, false);  // the account without leading zeros: one picture, one cached path
            var reply = Store.Listed(owner, null) is not null ? await CardPictureAsync(owner, name[(slash + 1)..]) : new CardReply(404, null);
            return (reply.Status, reply.Body, reply.Cache);  // 302: the body is the current link's path
        }
        return WebPhoto(name, viewer);
    }

    /// <summary>Every other name of <see cref="WebPhotoAsync"/>.</summary>
    public (int Status, byte[]? Body, bool Public) WebPhoto(string name, long? viewer)
    {
        var picture = PhotoRef(PHOTO_PREFIX + name, viewer);
        var slash = name.IndexOf('/');
        long owner = 0;
        var parsed = slash >= 0 && long.TryParse(name[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out owner);
        if (picture is var (account, file) && IsOwnPicture(file) && Photos.Read(account, file) is { } own) return (200, own, file == ImportedAvatar || IsCurrentAvatar(owner, file));
        if (parsed && name.AsSpan(slash + 1).StartsWith("display-", StringComparison.Ordinal))
        {
            return Store.Listed(owner, null) is not null && DisplayedPicture(owner, name[(slash + 1)..]) is { } original ? (200, original, true) : (404, null, false);
        }
        if (viewer is not { } v) return (401, null, false);
        if (!parsed) return (404, null, false);
        if (owner != v && !PictureAllowed(v)) return (429, null, false);  // a refused or missing one counts too
        return picture is var (a, n) && !IsOwnPicture(n) && Photos.Read(a, n) is { } bytes ? (200, bytes, false) : (404, null, false);  // an own picture was read above
    }

    /// <summary>The bytes of the gallery picture, or of the restored kill photo (`kills_*`, which has no row: <see cref="LinkPhotos"/>), whose opaque name is `name`; null for none. A kill photo is found in the account's name list (<see cref="PhotoNames"/>), which a bucket lists once an hour
    /// however many wrong names are asked, so a signed-out walk of them costs the store nothing (#1876). ponytail: one HMAC per gallery picture per request; keep a name column if galleries grow past a few thousand. The lookup is open to anyone (#1573); the 128-bit name stops a guess.</summary>
    byte[]? DisplayedPicture(long account, string name)
    {
        if (!name.StartsWith("display-", StringComparison.Ordinal)) return null;
        using var con = Con(account);
        var file = con.Rows($"SELECT file FROM photos WHERE account_id = $a AND file IS NOT NULL AND (photo_type IN ({GalleryTypes}) OR saved IS NOT NULL)").Select(r => (string)r[0]).FirstOrDefault(f => DisplayName(account, f) == name)
            ?? PhotoNames(account, "kills_").Where(f => Path.GetExtension(f).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp").FirstOrDefault(f => DisplayName(account, f) == name);
        return file is null ? null : PhotoBytes($"{PHOTO_PREFIX}{account}/{file}");
    }

    /// <summary>The names of the account's pictures that start with `prefix`: from the name list of <see cref="KnownNamesPhotoStore"/> (no store call once it is made), else one listing.</summary>
    IEnumerable<string> PhotoNames(long account, string prefix) =>
        Photos is KnownNamesPhotoStore known ? known.Names(account, prefix) : Photos.List(account, prefix).Select(p => p.Name);

    /// <summary>Whether `name` may be read from the store for a request that no session limits. A name of a `photos` row (or its thumbnail) is: the database accounts for it, and the list is not asked, so the game's own reads cost no listing.
    /// Any other name is looked for in the name list (<see cref="KnownNamesPhotoStore"/>): false for a picture the account has none of, and for an account that does not exist (a listing a walk of ids could repeat).
    /// True when the store keeps no name list (the disk answers a miss for free).</summary>
    bool PhotoKnown(long account, string name)
    {
        if (Photos is not KnownNamesPhotoStore known) return true;
        using (var con = Con(account))
            if (con.Scalar("SELECT 1 FROM photos WHERE account_id = $a AND file = ?", name.EndsWith("-thumb.jpg", StringComparison.Ordinal) ? name[..^"-thumb.jpg".Length] + ".jpg" : name) is not null) return true;
        return Store.Listed(account, null) is not null && known.Has(account, name);
    }

    /// <summary>The website link of a kill's photo (<see cref="DisplayLink"/>) for a signed-in `viewer`; null without a viewer, and for a photo that is not one of this account's stored pictures (a restored kill's picture the zip did not hold keeps its link on the official host).</summary>
    string? KillPhotoLink(JsonNode? photo, long account, long viewer, string site) =>
        viewer != 0 && Py.IsStr(photo) && ((string)photo!).Contains($"{PHOTO_PREFIX}{account}/", StringComparison.Ordinal)
            ? DisplayLink(account, Path.GetFileName((string)photo!), site) : null;

    /// <summary>SQL of the spawn (event 7) of a kill's animal: the latest of its individual before the kill's event 3, as <see cref="KillHits"/> bounds its hits.</summary>
    static string KillSpawn(string individual, string harvest) =>
        $"(SELECT MAX(s.id) FROM events s WHERE s.account_id = $a AND s.event = 7 AND s.individual = +{individual}"
        + $" AND s.id < (SELECT MAX(t.id) FROM events t WHERE t.account_id = $a AND t.event = 3 AND t.individual = +{individual} AND t.body = {harvest}))";

    /// <summary>The kills of the animal of a picture (a `photos` row `p`): its `individual` and spawn. Two kills can share both.</summary>
    static readonly string MatchingKills = "FROM kills m WHERE m.account_id = $a AND m.individual = p.individual AND p.spawn = " + KillSpawn("m.individual", "m.harvest");

    // The `+` in the rule's SQL keeps it on the indexes: `events.individual` has no type and `kills.individual` is INTEGER, so comparing them bare converts the events side and `events_individual`
    // is not used (`+` drops the column's affinity); ordering by `+m.kill_id` keeps SQLite on `kills_individual` instead of walking every kill by id.

    /// <summary>SQL of when the server received the harvest of a kill `m` (`events.ts`); 0, older than any picture, for one from before events had a time.</summary>
    const string HarvestTime = "COALESCE((SELECT e.ts FROM events e WHERE e.account_id = $a AND e.event = 3 AND e.individual = +m.individual AND e.body = m.harvest ORDER BY e.id DESC LIMIT 1), 0)";

    /// <summary>SQL of the id of the kill a picture (a `photos` row `p`) shows, the one rule of the gallery, a kill's picture and the trophy feed (#2226): its `kill_id` (another member took the shot of the owner's kill: no spawn, the other game's
    /// animal number); else, of the kills of its animal (<see cref="MatchingKills"/>), the newest that is not newer than the picture, by when the server received the harvest (`events.ts`, the clock and unit of `photos.ts`; a harvest from before events
    /// had a time counts as not newer); else, when each is newer (the picture arrived before its kill), the oldest. Time first, the kill id only between equal times: a kill `admin mp-harvests` moved has a new id and its old time. NULL without one.
    /// Known limit: a shot has only the time of its heartbeat, so when one heartbeat brings the harvests and shots of two animals with the same animal number, both shots show the newer kill.</summary>
    static readonly string ShotKillSql = $"COALESCE(p.kill_id, (SELECT m.kill_id {MatchingKills} AND {HarvestTime} <= p.ts ORDER BY {HarvestTime} DESC, +m.kill_id DESC LIMIT 1),"
        + $" (SELECT m.kill_id {MatchingKills} ORDER BY {HarvestTime}, +m.kill_id LIMIT 1))";

    /// <summary>The link of the picture of a kill (`killId`): the newest trophy shot that shows it (<see cref="ShotKillSql"/>) among the photos asked for while its animal was the individual, or that another member took of the kill (`kill_id`); null without one. No other photo type is a kill's picture.
    /// Newest by id, on purpose, not by `photos.ts` like the gallery: only trophy shots that have a kill are read, and an imported picture (whose time is the file's old date) has none.</summary>
    string? KillPhoto(Db con, long account, object? individual, string harvest, long killId) =>
        con.Scalar($"SELECT p.file FROM photos p WHERE p.account_id = $a AND p.file IS NOT NULL AND p.photo_type = {TrophyShot} AND (p.individual = ?1 AND p.spawn = {KillSpawn("?1", "?2")} OR p.kill_id = ?3)"
                   + $" AND {ShotKillSql} = ?3 ORDER BY p.id DESC LIMIT 1", individual, harvest, killId) is string file
            ? PhotoUrl(account, file) : null;

    /// <summary>A harvest <see cref="TryCredit"/> gave the member who shot the animal (`theirs`, after <see cref="CreditHarvest"/> stored his kill `killId` of it) is noted on the harvester's side (`con`), by the animal's
    /// individual and latest spawn there, so the trophy shot the harvester's game takes of it next (<see cref="Heartbeat"/>, event 4) is that kill's.</summary>
    static void LinkHarvest(Db con, Db theirs, JsonObject e3, long killId) =>
        con.Exec("INSERT INTO harvest_links (account_id, individual, spawn, owner, kill_id)"
                 + " VALUES ($a, ?1, (SELECT MAX(id) FROM events WHERE account_id = $a AND event = 7 AND individual = ?1), ?2, ?3)",
                 e3["individual"], theirs.Account, killId);
}
