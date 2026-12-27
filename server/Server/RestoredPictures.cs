// Restore layer B, pictures: the gallery pictures, kill photos, score sheet pages and avatar and background pictures of a backup zip are unpacked into the
// account's pictures in `State.Photos` (the ones of the photos taken here, served at the same links), and a restored hunt's kill is linked to its
// picture and its saved score sheet page. Layer A only names them (<see cref="MediaFile"/>); the bytes are read from the zip here.
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Resurgence.Restore;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>What a restore puts on disk once its rows are committed: Files (stored name, entry, and whether the entry is in the zip of fetched pictures (<see cref="PictureLinks"/>) instead of the backup zip),
    /// Stale (the gallery files of the pictures an earlier restore unpacked), the report line, and Replace: a restore replaces the account's earlier pictures, `import pictures` only adds what is missing.</summary>
    internal sealed record Unpacking(List<(string Name, string Entry, bool Linked)> Files, List<string> Stale, string Report, bool Replace);

    // a saved file is stored under its path in the zip with every `/` and other odd character as `_` (`kills/score_5.html` is `kills_score_5.html`): Importer.CleanName

    static readonly string[] StoredFolders = ["kills", "images"];

    /// <summary>The saved `Gallery/list` and `Gallery/list_all` entries with a link, once per link, oldest first (so the newest gets the highest id). An entry is an object with the details
    /// (`type`, `label`, `animal`, `kill_id`) or, in a `Gallery/list_all` of another save format, a plain link; a link no detailed entry names comes after the detailed ones (it is the older).</summary>
    static List<JsonObject> GalleryEntries(Restored read)
    {
        static long Page(string key) => Regex.Match(key, @"__offset=(\d+)").Groups[1] is { Length: > 0 } g && long.TryParse(g.Value, out var n) ? n : 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = read.Model.Extras.Where(e => e.Key.StartsWith("Gallery_list", StringComparison.Ordinal) && e.Value?["photos"] is JsonArray)
                      .OrderBy(e => Page(e.Key)).SelectMany(e => e.Value!["photos"]!.AsArray()).ToList();
        return [.. all.OfType<JsonObject>().Concat(all.Where(Py.IsStr).Select(n => new JsonObject { ["url"] = (string)n! }))
                     .Where(p => Py.IsStr(p["url"]) && seen.Add((string)p["url"]!)).Reverse()];
    }

    static Dictionary<string, MediaFile> MediaByPath(Restored read)
    {
        var media = new Dictionary<string, MediaFile>(StringComparer.Ordinal);
        foreach (var m in read.Media) media.TryAdd(m.Path, m);
        return media;
    }

    /// <summary>The zip's picture of a gallery link; a zip of backup tool 0.9.0 held a listed gallery picture only under `kills/`.</summary>
    static MediaFile? ZipPicture(Dictionary<string, MediaFile> media, string url) =>
        Importer.MediaPath("photos", url) is { } path && (media.TryGetValue(path, out var file) || media.TryGetValue("kills/" + path["photos/".Length..], out file)) ? file : null;

    /// <summary>The player's own avatar when the zip lacks it (<see cref="UploadedAvatarLink"/>), then the links of the gallery entries whose picture the zip lacks: what <see cref="PictureLinks"/> fetches.
    /// The avatar comes first: a save with hundreds of gallery links can use up the fetch's time budget, and what is last is what is skipped.</summary>
    internal List<string> MissingPictures(Restored read)
    {
        var media = MediaByPath(read);
        List<string> missing = [.. GalleryEntries(read).Select(p => (string)p["url"]!).Where(url => ZipPicture(media, url) is null)];
        if (UploadedAvatarLink(read) is { } avatar) missing.Insert(0, avatar);
        return missing;
    }

    /// <summary>The SHA-256 of what is not stored yet and of what the account has, read before the restore's transaction opens (the files can be many and large): Have, the hashes of the account's
    /// pictures that stay (with `replace`, those of an earlier restore go); Entries, the hash of every gallery picture the backup zip or the fetched pictures hold, by entry name;
    /// Stored, the names the account's pictures have (listed here, outside the transaction, for <see cref="PreparePictures"/>' `keepFiles`); Empty, the file names of rows whose picture the store does not have.</summary>
    internal sealed record PictureHashes(HashSet<string> Have, Dictionary<string, string> Entries, HashSet<string> Stored, HashSet<string> Empty);

    // ponytail: one Read (a GET on R2) per picture the account has, hashed here: a restore is rare and a few hundred GETs take seconds, but an account with tens of thousands
    // would take minutes; then compare the stores' `Md5` against the zip entries' MD5 instead. The automatic shot screenshots (type 14) are not read: no backup holds one.
    internal PictureHashes HashPictures(Restored read, long account, string? zipPath, string? linksPath, bool replace)
    {
        List<string> names;
        using (var con = Con(account))
            names = [.. con.Rows($"SELECT file FROM photos WHERE account_id = $a AND file IS NOT NULL AND photo_type IS NOT {SHOT_EVIDENCE}" + (replace ? " AND saved IS NULL" : "")).Select(r => (string)r[0])];
        var have = new HashSet<string>(StringComparer.Ordinal);
        var empty = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in names)
            if (Photos.Read(account, n) is { } bytes) have.Add(Convert.ToHexStringLower(SHA256.HashData(bytes)));
            else empty.Add(n);
        var media = MediaByPath(read);
        using var zip = zipPath is not null && File.Exists(zipPath) ? ZipFile.OpenRead(zipPath) : null;
        using var linked = linksPath is not null && File.Exists(linksPath) ? ZipFile.OpenRead(linksPath) : null;
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var url in GalleryEntries(read).Select(p => (string)p["url"]!))
        {
            var inZip = ZipPicture(media, url);
            var entry = inZip?.Entry ?? PictureLinks.EntryName(url);
            if ((inZip is not null ? zip : linked)?.GetEntry(entry) is not { } found) continue;
            using var content = found.Open();
            entries[entry] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
        }
        if (linked is not null && UploadedAvatarLink(read) is { } avatar && linked.GetEntry(PictureLinks.EntryName(avatar)) is { } picture)
        {
            using var content = picture.Open();
            entries[picture.Name] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
        }
        return new(have, entries, Photos.List(account).Select(p => p.Name).ToHashSet(StringComparer.Ordinal), empty);
    }

    /// <summary>The files <see cref="DropRestoredPictures"/> and <see cref="Unpack"/> remove: the restored gallery pictures and their thumbnails, the kill and image files and the imported avatar that exist in the account's pictures.</summary>
    internal long RestoredFiles(Db con, long account)
    {
        var have = Photos.List(account).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var names = con.Rows("SELECT file FROM photos WHERE account_id = $a AND saved IS NOT NULL AND file IS NOT NULL").Select(r => (string)r[0]).SelectMany(f => new[] { f, ThumbName(f) }).ToHashSet();
        names.UnionWith(have.Where(f => StoredFolders.Any(s => f.StartsWith(s + "_", StringComparison.Ordinal))));
        names.Add(ImportedAvatar);
        return names.Count(have.Contains);
    }

    /// <summary>Inside the caller's transaction (an operator's revoke of a restore): delete the account's restored gallery rows. What <see cref="Unpack"/> then removes from disk once the transaction has committed
    /// is the returned value: the restored pictures, the kill and image files and the imported avatar. The photos taken here stay.</summary>
    internal Unpacking DropRestoredPictures(Db con)
    {
        var stale = StaleNames(con);
        con.Exec("DELETE FROM photos WHERE account_id = $a AND saved IS NOT NULL");
        Store.RotateCardToken(con);  // the cards of the pictures that went (and of the kills a revoke takes) are asked for no more, from this commit on
        return new([], stale, "", true);
    }

    /// <summary>Inside the restore's transaction: with `replace`, delete the account's restored gallery rows; then add one per saved gallery entry whose picture the zip holds, or the fetched pictures
    /// hold under its link (oldest first; its `type`, `label`, `animal` and `kill_id` as saved). A picture the account already has (the same file hash, from <see cref="HashPictures"/>) is not added again.
    /// The kill photos, score pages and images need no row: they are named by their zip path.
    /// Nothing is stored here: <see cref="Unpack"/> does that once the transaction has committed. `keepFiles`: a stored file the account's pictures have already is not written again (an archive claim over a backup restore).
    /// `import` (`import pictures`): the card token is replaced only when a gallery row is added, filled or removed. `repair` (its zip is one of the account's restores): a restored row whose picture the store does not have
    /// (the store failed during a restore) takes the zip's picture of the same type and details, oldest row first; once every picture the zip lists for those is in the gallery, the rows of them left without one are removed,
    /// whichever save they came from. Rows of details the zip has no entry for, or lacks a picture of, stay.</summary>
    internal Unpacking PreparePictures(Db con, Restored read, PictureHashes hashes, bool replace, bool keepFiles = false, bool import = false, bool repair = false)
    {
        var stale = replace ? StaleNames(con) : [];
        if (replace) con.Exec("DELETE FROM photos WHERE account_id = $a AND saved IS NOT NULL");
        var have = hashes.Have;
        var media = MediaByPath(read);
        var files = new List<(string, string, bool)>();
        int missing = 0, fetched = 0, gallery = 0, already = 0, filled = 0, removed = 0;
        var empty = new Dictionary<(long?, string), Queue<(long Id, string File)>>();
        if (repair && hashes.Empty.Count > 0)
            foreach (var r in con.Rows("SELECT id, photo_type, saved, file FROM photos WHERE account_id = $a AND saved IS NOT NULL AND file IS NOT NULL ORDER BY id"))
                if (hashes.Empty.Contains((string)r[3]))
                {
                    var key = (r[1] as long?, (string)r[2]);
                    if (!empty.TryGetValue(key, out var rows)) empty[key] = rows = new();
                    rows.Enqueue(((long)r[0], (string)r[3]));
                }
        // for the leftover rows: the details the zip has an entry for, and those it lacks a picture of
        var listed = new HashSet<(long?, string)>();
        var unknown = new HashSet<(long?, string)>();
        foreach (var p in GalleryEntries(read))
        {
            var url = (string)p["url"]!;
            var inZip = ZipPicture(media, url);
            if (inZip is null) missing++;
            var entry = inZip?.Entry ?? PictureLinks.EntryName(url);
            long? type = Py.IsNum(p["type"]) ? Py.L(p["type"]) : Py.IsStr(p["type"]) && long.TryParse((string)p["type"]!, out var t) ? t : null;
            var saved = Py.Dumps(SavedDetails(p));
            listed.Add((type, saved));
            if (!hashes.Entries.TryGetValue(entry, out var hash))
            {
                unknown.Add((type, saved));
                continue;
            }
            if (inZip is null) fetched++;
            if (!have.Add(hash))
            {
                already++;
                continue;
            }
            if (empty.TryGetValue((type, saved), out var waiting) && waiting.TryDequeue(out var row))
            {
                files.Add((row.File, entry, inZip is null));
                filled++;
                continue;
            }
            var id = con.Insert($"INSERT INTO photos (id, account_id, photo_type, saved, ts) VALUES ({NextPhotoId(con)}, $a, ?, ?, ?)", type, saved, Clock());
            var name = PhotoName(con.Account!.Value, id, $"{type ?? 0}");
            con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", name, id);
            files.Add((name, entry, inZip is null));
            gallery++;
        }
        foreach (var (key, rows) in empty)
            if (listed.Contains(key) && !unknown.Contains(key))
                while (rows.TryDequeue(out var row))
                    removed += con.Exec("DELETE FROM photos WHERE account_id = $a AND id = ?", row.Id);
        // a zip's path can make a name the store refuses (ending `.tmp`): it is not stored (nor counted), instead of failing the restore after its commit
        var others = media.Values.Where(m => StoredFolders.Any(f => m.Path.StartsWith(f + "/", StringComparison.Ordinal)) && PhotoStores.ValidName(Importer.CleanName(m.Path))).ToList();
        files.AddRange(others.Select(m => (Importer.CleanName(m.Path), m.Entry, false)));
        if (ImportedAvatarOf(read) is { } avatar) files.Add((ImportedAvatar, avatar.Entry, false));  // the player's own picture, again at its stable link
        else if (UploadedAvatarLink(read) is { } link && hashes.Entries.ContainsKey(PictureLinks.EntryName(link))) files.Add((ImportedAvatar, PictureLinks.EntryName(link), true));  // or the one fetched for it
        var report = $"pictures stored: gallery {gallery}, kill photos and score pages {others.Count(m => m.Path.StartsWith("kills/", StringComparison.Ordinal))}, "
                     + $"avatar and background pictures {others.Count(m => m.Path.StartsWith("images/", StringComparison.Ordinal))}"
                     + (missing > 0 ? $"; pictures from links: {fetched} of {missing}" : "")
                     + (already > 0 ? $"; {already} gallery picture{(already == 1 ? "" : "s")} already in the gallery" : "")
                     + (filled > 0 ? $"; empty gallery entries filled: {filled}" : "")
                     + (removed > 0 ? $"; empty gallery entries removed: {removed}" : "");
        if (keepFiles) files.RemoveAll(f => hashes.Stored.Contains(f.Item1));  // listed before the transaction: no store call under the write lock
        // a restore changes the pictures and the kills a card is made of: the copies of before are asked for no more, from this commit on. An import changes only gallery rows
        if (!import || gallery + filled + removed > 0) Store.RotateCardToken(con);
        return new(files, stale, report, replace);
    }

    /// <summary>What a gallery entry keeps in `photos.saved`: `animal` the species, `label` the entry's label else its kill's score (as saved, text), `kill_id` the entry's else its kill's id. In a real `Gallery/list` the entry's
    /// `animal` is the kill, `{scoreType, species_id, score, id, species}` (null for a camera photo) and its `label` null; another save format has the species as text.</summary>
    static JsonObject SavedDetails(JsonObject p)
    {
        static string Text(JsonNode? n) => Py.IsStr(n) ? (string)n! : Py.IsNum(n) ? Py.Str(n) : "";
        var kill = p["animal"] as JsonObject;
        var saved = new JsonObject { ["label"] = Text(p["label"]) is { Length: > 0 } label ? label : Text(kill?["score"]), ["animal"] = kill is null ? Text(p["animal"]) : Text(kill["species"]) };
        if ((Text(p["kill_id"]) is { Length: > 0 } id ? id : Text(kill?["id"])) is { Length: > 0 } killId) saved["kill_id"] = killId;
        return saved;
    }

    /// <summary>`admin gallery-details`: for each account that has kept zips (`restores/&lt;account&gt;/*.zip`, newest first; `only` limits it to one), set the details of every restored gallery picture (`photos.saved`: species, score, kill id)
    /// from the zip's entry for the same picture (the same file hash). It reads the zips and the pictures already on disk, and neither fetches, adds nor removes a picture. One line per account: id, handle, rows updated of rows restored.
    /// It is for accounts restored before the server read the gallery entry's `animal` object; it may be run again, a second run changes nothing.</summary>
    public List<string> SweepGalleryDetails(string dataDir, long? only)
    {
        var lines = new List<string>();
        var root = Path.Combine(dataDir, "restores");
        foreach (var dir in Directory.Exists(root) ? Directory.GetDirectories(root).Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            if (!long.TryParse(Path.GetFileName(dir), out var account) || (only is not null && only != account) || !Store.AccountExists(account)) continue;
            var zips = Directory.GetFiles(dir, "*.zip").Where(f => !f.EndsWith(".pictures.zip", StringComparison.Ordinal)).OrderByDescending(File.GetLastWriteTimeUtc).ToList();
            Dictionary<string, long> rows = [];  // the file hash of each restored picture the account has, and its row
            List<(long Id, string File)> restored;
            using (var con = Con(account))
                restored = [.. con.Rows("SELECT id, file FROM photos WHERE account_id = $a AND saved IS NOT NULL AND file IS NOT NULL").Select(r => ((long)r[0], (string)r[1]))];
            foreach (var (id, file) in restored)
                if (Photos.Read(account, file) is { } bytes) rows.TryAdd(Convert.ToHexStringLower(SHA256.HashData(bytes)), id);
            var total = rows.Count;
            var updates = new List<(long Id, string Saved)>();
            (string Path, JsonNode? Body)? profile = null;  // the saved v2 profile (`game_user_<uid>_profile.json`: background and ribbon) the account lacks, from the newest zip that has it
            bool needProfile;
            using (var con = Con(account))
                needProfile = RestoredProfile(con) is null;
            foreach (var zip in zips.TakeWhile(_ => rows.Count > 0 || (needProfile && profile is null)))
            {
                var read = Importer.Read(zip, Catalogue);
                var linked = Restorer.PicturesZip(zip);
                var hashes = HashPictures(read, account, zip, File.Exists(linked) ? linked : null, replace: false);
                var media = MediaByPath(read);
                foreach (var p in GalleryEntries(read))
                    if (hashes.Entries.TryGetValue(ZipPicture(media, (string)p["url"]!)?.Entry ?? PictureLinks.EntryName((string)p["url"]!), out var hash) && rows.Remove(hash, out var id))
                        updates.Add((id, Py.Dumps(SavedDetails(p))));
                if (needProfile && profile is null && read.Model.Extras.FirstOrDefault(e => Regex.IsMatch(e.Key, @"^game_user_\d+_profile\.json$")) is { Key: not null } saved)
                    profile = (saved.Key, saved.Value);
            }
            using (var con = Con(account))
            {
                con.Begin();
                foreach (var (id, saved) in updates) con.Exec("UPDATE photos SET saved = ? WHERE account_id = $a AND id = ?", saved, id);
                if (updates.Count > 0) Store.RotateCardToken(con);  // a picture's saved kill decides whether it has a card and what it shows: the copies of before are asked for no more, from this commit on
                if (profile is { } p) PlayerRows.SetExtra(con, p.Path, p.Body);
                con.Commit();
            }
            var sweepFailure = updates.Count > 0 ? TrySweepCards(account) : null;  // the drawn copies (#1962) of before are cleaned from the store
            lines.Add($"{account} {(string)Store.AccountJson(account)["handle"]!} {updates.Count} of {total} gallery pictures updated" + (profile is null ? "" : ", profile background restored") + (sweepFailure is null ? "" : $"; {sweepFailure}"));
        }
        return lines;
    }

    /// <summary>After the restore's commit: with Replace, remove the pictures of the restore before (the stale gallery files, every kill and image file); then read each stored file from the backup zip, or from
    /// the zip of fetched pictures beside it (<see cref="Restorer.PicturesZip"/>), into the account's pictures; without Replace nothing of the account's is removed.
    /// One entry at a time is held in memory (the store takes whole byte arrays), read from the stream and capped at <see cref="Limits.EntryBytes"/> of real bytes: the size the entry's header
    /// declares is the uploader's and is never used to size a buffer. An entry over the cap throws <see cref="InvalidDataException"/> (the reader refused such a zip already). Returns a warning when the drawn card copies (#1962) of the account could not be swept from the store (the restore itself went through; null: swept).</summary>
    internal string? Unpack(long account, string? zipPath, string? linksPath, Unpacking u)
    {
        // the account's picture lock is held for one store call at a time, so that the game's uploads get in between (#1863). The restore lock keeps a delete and another restore out for the whole (the callers hold it already)
        using var one = RestoreLock(account).Enter();
        if (!Store.AccountExists(account)) return null;  // deleted since the restore committed: nothing is written for it
        string? cleanup = null;
        var pauses = 20;  // for held uploads (OfPictures), in all: 3 s at most, however many uploads the player keeps waiting
        // a name that is written again below is overwritten, not deleted first: `admin photos-move` takes an upload back when the folder's file is gone, and would take this write back with it (#1863)
        var coming = u.Files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        if (u.Replace)
        {
            cleanup = TrySweepCards(account);  // the drawn copies (#1962): their token was replaced in the restore's transaction, so this is cleanup only and never stops the restore
            foreach (var name in u.Stale.SelectMany(f => new[] { f, ThumbName(f) }).Where(n => !coming.Contains(n)))
                OfPictures(account, () => Photos.Delete(account, name), ref pauses);
            foreach (var folder in StoredFolders)
                foreach (var p in Photos.List(account, folder + "_").Where(p => !coming.Contains(p.Name)))
                    OfPictures(account, () => Photos.Delete(account, p.Name), ref pauses);
            if (!coming.Contains(ImportedAvatar)) OfPictures(account, () => Photos.Delete(account, ImportedAvatar), ref pauses);
        }
        if (u.Files.Count == 0)
            return cleanup;
        using var zip = u.Files.Any(f => !f.Linked) ? ZipFile.OpenRead(zipPath!) : null;
        using var linked = u.Files.Any(f => f.Linked) ? ZipFile.OpenRead(linksPath!) : null;
        foreach (var (name, entry, link) in u.Files)
        {
            var found = (link ? linked! : zip!).GetEntry(entry) ?? throw new InvalidDataException($"{entry} is not in the zip");
            using var from = found.Open();
            using var held = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            while ((n = from.Read(buffer)) > 0)
            {
                if (held.Length + n > EntryCap) throw new InvalidDataException($"{entry} is over {EntryCap} bytes");
                held.Write(buffer, 0, n);
            }
            var bytes = held.ToArray();
            OfPictures(account, () => Photos.Write(account, name, bytes), ref pauses);
        }
        return cleanup;
    }

    /// <summary>One call of the picture store that changes the account's pictures, under its picture lock.</summary>
    void OfPictures(long account, Action write, ref int pauses)
    {
        lock (PhotoLock(account))
            write();
        if (pauses == 0 || !UploadHeld(account)) return;
        pauses--;
        Thread.Sleep(150);  // a held upload tries about every 120 ms and waits on no thread in between: this lets it in
    }

    /// <summary>A restore that adopted another user id: move the pictures of `from` to `to`, replacing one of the same name there. Each name is read, written under the new id and only then deleted from the old:
    /// nothing is removed that was not copied. A picture that is gone by the time it is read is skipped. Returns a note when the drawn copies (#1962) of either id could not be removed (null: removed). A failure throws an <see cref="IOException"/> naming both ids and the picture: the ones before it are moved,
    /// that one may be under both ids, the rest are still under `from`. The restore's rows are committed by then and nothing moves the rest later (the account has its new id, so a later restore does not call this):
    /// the error reaches the operator, and `from` holds pictures no link serves. The rows hold file names only, so the links (built from the account id) follow.</summary>
    public string? MovePhotos(long from, long to)
    {
        string? cardNote = null;
        Store.RotateCardToken(to);  // the pictures that arrive change what its cards are of (the other id has no account any more)
        try
        {
            Move(from, to);
        }
        finally
        {
            // the drawn copies (#1962) are not moved: both folders are swept, whether the move went through or not; a store failure is the note returned, it never stops the restore
            cardNote = string.Join(" ", new[] { TrySweepCards(from), TrySweepCards(to) }.OfType<string>()) is { Length: > 0 } note ? note : null;
        }
        return cardNote;
    }

    /// <summary>The picture locks of both ids are held for one picture at a time, as in <see cref="Unpack"/>.</summary>
    void Move(long from, long to)
    {
        IReadOnlyList<PhotoInfo> names;
        try
        {
            names = Photos.List(from);
        }
        catch (Exception e) when (e is not ArgumentException)
        {
            throw new IOException($"the pictures of account {from} could not be listed to move them to {to}: {e.Message}", e);
        }
        foreach (var p in names)
        {
            try
            {
                lock (PhotoLock(Math.Min(from, to)))
                    lock (PhotoLock(Math.Max(from, to)))  // lower id first: two moves in opposite directions cannot wait on each other
                    {
                        if (Photos.Read(from, p.Name) is not { } bytes) continue;
                        Photos.Write(to, p.Name, bytes);
                        Photos.Delete(from, p.Name);
                    }
            }
            catch (Exception e) when (e is not ArgumentException)
            {
                throw new IOException($"the pictures of account {from} could not all be moved to {to}: {p.Name}: {e.Message}", e);
            }
        }
    }

    /// <summary>The most real bytes of one unpacked picture (<see cref="Limits.EntryBytes"/>'s default, which the reader enforces on the zip).</summary>
    static readonly int EntryCap = new Limits().EntryBytes;

    /// <summary>The saved score sheet page of a restored kill (`kills/score_&lt;id&gt;.html` of the zip) among the account's pictures; null without one.</summary>
    PhotoInfo? SavedPage(long account, long killId) => Photos.Stat(account, SavedPageName(killId));

    static string SavedPageName(long killId) => Importer.CleanName($"kills/score_{killId}.html");

    /// <summary>The names of the account's saved score sheet pages (<see cref="SavedPageName"/>), from the account's name list (<see cref="PhotoNames"/>: one listing an hour, no store call after it): a page that shows many restored kills asks the store once, not once per kill
    /// (a bucket answers each lookup in about 120 ms, so a gallery of 64 restored pictures took 8 s). Test a kill with <c>.Contains(SavedPageName(killId))</c>.</summary>
    HashSet<string> SavedPages(long account) => [.. PhotoNames(account, Importer.CleanName("kills/score_"))];

    /// <summary>The files of the account's restored pictures (their rows are about to be deleted), which `Unpack` removes.</summary>
    static List<string> StaleNames(Db con) =>
        [.. con.Rows("SELECT file FROM photos WHERE account_id = $a AND saved IS NOT NULL AND file IS NOT NULL").Select(r => (string)r[0])];

    /// <summary>The page the game's score sheet link of a restored kill opens: the page its backup saved, as saved; null for a kill made here (<see cref="ScorePageReply"/> renders that) or without a saved page.
    /// The page comes from a zip: the caller sends it with a sandbox policy, so no script in it runs.</summary>
    public byte[]? SavedScorePage(long account, long killId) =>
        LoadKill(account, killId) is null ? Photos.Read(account, SavedPageName(killId)) : null;

    /// <summary>The saved hunt with each kill's `photo` (a link on the official host) replaced by the link of the stored picture, where the zip had it; else by the link of the restored trophy shot (type 2) whose saved
    /// `kill_id` is the kill's id (the newest). A kill with neither keeps its photo as saved.
    /// Newest by photo id, not by `photos.ts` as the gallery sorts: an imported picture's time is the file's old date.</summary>
    JsonNode LinkPhotos(Db con, long account, JsonNode hunt)
    {
        HashSet<string>? stored = null;  // the account's `kills_*` names, listed once and only when a kill has a photo link
        var shots = new Dictionary<string, string>(StringComparer.Ordinal);  // kill id -> file of its newest trophy shot
        foreach (var r in con.Rows("SELECT json_extract(saved, '$.kill_id'), file FROM photos WHERE account_id = $a AND saved IS NOT NULL AND file IS NOT NULL AND photo_type = 2 ORDER BY id DESC"))
            if (r[0] is not DBNull) shots.TryAdd(Py.Str(Py.FromSql(r[0])), (string)r[1]);
        foreach (var k in ((hunt as JsonObject)?["kills"] as JsonArray ?? []).OfType<JsonObject>())
            if (k["kill"] is JsonObject info)
                if (Py.IsStr(info["photo"]) && Importer.MediaPath("kills", (string)info["photo"]!) is { } path
                    && (stored ??= [.. PhotoNames(account, "kills_")]).Contains(Importer.CleanName(path)))
                    info["photo"] = PhotoUrl(account, Importer.CleanName(path));
                else if (Py.IsNum(k["id"]) && shots.TryGetValue(Py.Str(k["id"]), out var file)) info["photo"] = PhotoUrl(account, file);
        return hunt;
    }

    /// <summary>The kill as a saved hunt lists it, its `photo` linked as <see cref="LinkPhotos"/> does; null when no saved hunt has it.</summary>
    JsonObject? RestoredKill(long account, long killId)
    {
        using var con = Con(account);
        if (PlayerRows.RestoredKill(con, killId) is not { } kill)
            return null;
        var linked = (JsonObject)kill.DeepClone();  // the saved one belongs to its hunt's array
        LinkPhotos(con, account, new JsonObject { ["kills"] = new JsonArray(linked) });
        return linked;
    }
}
