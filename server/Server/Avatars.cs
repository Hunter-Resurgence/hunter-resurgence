// Player avatars: the picture of an account is one of the game's avatars (`avatar_url` is this server's `<game host>/media/avatar/256/<id>.png`, `face` the 3D head of the same number: <see cref="FaceOf"/>), the one imported from its backup
// (`photos/<account>/avatar.jpg`, served at the photo link) or the one the player took in game (`photos/<account>/avatar-game-<photo id>.jpg`, #1782). What a page is told of it, and the player's own choice.
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Resurgence.Restore;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The picture imported from a backup, in the account's photo folder: a stable name, so the link does not depend on where the picture came from.</summary>
    public const string ImportedAvatar = "avatar.jpg";

    /// <summary>The game's look-at-self picture (F2, Space, use key): its `photo_type`. Its 242 x 242 thumbnail becomes the player's avatar (<see cref="AdoptGamePicture"/>); the picture itself (256 x 341) is stored and never listed.</summary>
    // Client limit: the game saves this picture only while post effects are on in its graphics settings, and only on foot; otherwise no upload reaches the server.
    const long LookAtSelf = 9;

    /// <summary>The in-game picture, `avatar-game-&lt;photo id&gt;.jpg` in the account's photo folder: the photo's id is in the name so that a new picture is a new link, which no browser or CDN has kept (the imported avatar's link is kept 4 hours).</summary>
    const string GameAvatarPrefix = "avatar-game-";

    static readonly Regex GameAvatarName = new(@"\Aavatar-game-([0-9]{1,18})\.jpg\z", RegexOptions.ECMAScript);

    /// <summary>The least time between two avatar changes by in-game pictures of one account; a picture taken sooner is stored as any other and does not change the avatar.</summary>
    public static readonly TimeSpan GameAvatarEvery = TimeSpan.FromMinutes(5);

    /// <summary>The account's in-game picture: its file name, the id of the photo it was made from (the newest when a crash left two) and when it was stored; null without one.</summary>
    (string Name, long Photo, DateTime At)? GameAvatar(long account)
    {
        (string Name, long Photo, DateTime At)? best = null;
        foreach (var file in Photos.List(account, GameAvatarPrefix))
            if (GameAvatarName.Match(file.Name) is { Success: true } m && long.Parse(m.Groups[1].Value) is var photo && photo > (best?.Photo ?? -1))
                best = (m.Value, photo, file.ModifiedUtc);
        return best;
    }

    /// <summary>The name of the account's own picture `url` is (the imported one or the in-game one), null for any other address.</summary>
    static string? OwnPictureName(long account, string url)
    {
        var prefix = $"{PHOTO_PREFIX}{account}/";
        return url.LastIndexOf(prefix, StringComparison.Ordinal) is var i and >= 0 && url[(i + prefix.Length)..] is var name && IsOwnPicture(name) ? name : null;
    }

    /// <summary>The file `admin avatar reset` leaves in the account's photo folder: <see cref="SweepAvatars"/> leaves the account alone (its saved data still names the picture the reset removed).</summary>
    const string ResetMarker = "avatar-reset";

    /// <summary>Is the own picture `name` the account's avatar now?</summary>
    bool IsCurrentAvatar(long account, string name) => Store.AvatarUrl(account) is { } url && OwnPictureName(account, url) == name;

    static bool IsOwnPicture(string name) => name == ImportedAvatar || GameAvatarName.IsMatch(name);

    /// <summary>When the in-game picture was taken (Unix seconds, the time of its photo); null when the row is gone.</summary>
    long? GameAvatarTime(long account, long photo)
    {
        using var con = Con(account);
        return con.Scalar("SELECT ts FROM photos WHERE account_id = $a AND id = ?", photo) is double ts ? (long)ts : null;
    }

    /// <summary>The game's `gender` of the male body (`m` of the avatar list): the original's default, and the body of an archive restore, which has no gender.</summary>
    internal const long MaleBody = 1;

    /// <summary>The ids of the game's avatars, in the order of the `avatars.json` list (empty without one).</summary>
    public List<long> AvatarIds => [.. avatars.OfType<JsonObject>().Select(a => a["id"]).Where(n => Py.IsNum(n)).Select(n => Py.L(n))];

    /// <summary>The avatars of the list: id, the catalogue item that unlocks it (null: free) and name.</summary>
    List<(long Id, long? Item, string? Name)> AvatarEntries => [.. avatars.OfType<JsonObject>().Where(a => Py.IsNum(a["id"]))
        .Select(a => (Py.L(a["id"]), Py.IsNum(a["unlock_item_id"]) ? Py.L(a["unlock_item_id"]) : (long?)null, a["name"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : null))];

    /// <summary>The ids of the catalogue items the account owns.</summary>
    HashSet<long> OwnedItemIds(long account)
    {
        using var con = Con(account);
        return [.. con.Rows("SELECT DISTINCT item_id FROM items WHERE account_id = $a").Select(r => (long)r[0]!)];
    }

    /// <summary>The game's `gender` of a listed avatar (`m` is 1, `f` is 0); null for an avatar the list lacks or gives none.</summary>
    long? AvatarGender(long id) => avatars.OfType<JsonObject>().FirstOrDefault(a => a["id"] is JsonValue v && v.TryGetValue<long>(out var n) && n == id)?["gender"] is JsonValue g
        && g.TryGetValue<string>(out var s) ? s switch { "m" => 1, "f" => 0, _ => null } : null;

    bool IsListedAvatar(string? url) => new ItemCatalogue(items, avatars).AvatarId(url) is not null;

    /// <summary>The game's pictures next to the avatars (the notice icon, the notice sender's avatar) and the stock avatars: on this server's own game host, never the original's.</summary>
    string MediaUrl(string path) => $"{baseUrl}/media/avatar/{path}";

    /// <summary>The id of the notice sender's picture: not an avatar of the list, but served beside them (`/media/avatar/256/10000000.png`).</summary>
    public const long SenderAvatar = 10000000;

    string ListedAvatarUrl(long id) => MediaUrl($"256/{id}.png");

    bool HasImportedAvatar(long account) => Photos.Stat(account, ImportedAvatar) is not null;

    /// <summary>How the name of the backup's copy of the player's own picture ends (<see cref="Importer.MediaPath"/>). An uploaded picture has two addresses on different hosts
    /// (the profile's and the friends lists'), and the backup tool saved it under one of them: for such an address only its path from `/uploads/` on counts.</summary>
    static string? ImportedAvatarEnd(string url) => Importer.MediaPath("images", url) is { } path
        ? path.IndexOf("_uploads_", StringComparison.Ordinal) is var i and >= 0 ? path[i..] : path : null;

    /// <summary>The picture of the zip's avatar when it is the player's own (an address that is no avatar of the game's list) and the zip holds it; null otherwise.</summary>
    internal MediaFile? ImportedAvatarOf(Restored read) =>
        read.Model.Profile.AvatarUrl is { } url && !IsListedAvatar(url) && ImportedAvatarEnd(url) is { } end
            ? read.Media.FirstOrDefault(m => m.Path.StartsWith("images/", StringComparison.Ordinal) && m.Path.EndsWith(end, StringComparison.Ordinal)) : null;

    /// <summary>The numeric user id an uploaded-avatar link names (`.../uploads/thumb/242x242/<uid>.jpg?<hash>`); null for any other address.</summary>
    static string? UploadUid(string url) => Regex.Match(url.Split('?')[0], @"/uploads/(?:.*/)?(\d+)\.[A-Za-z]+$") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>Where the player's uploaded avatar still is: the avatar host (`avatar_uploads`, else the game's avatar list's own base) serves it by user id, whatever host the saved link named.</summary>
    /// <summary>The settings' `avatar_uploads`: the base the uploaded avatars are fetched from; null: the avatar list's own base.</summary>
    public string? AvatarUploads { get; set; }

    /// <summary>The website's base, `https://<web_host>` (a community server; null: the connect reply keeps the stored link). The game sends its own `avatar_url` to the other players of a hunt and their Teams page draws
    /// the picture from it: a player on the hosts file sends a link on the game's host, which a viewer on direct mode cannot reach, so the connect reply names the website's copy, which every PC reaches (<see cref="AvatarUrl"/>).</summary>
    // Trade-off: the website's static copy of a listed avatar takes no operator override (`avatar-<id>.png` in `images_dir` is not read there), has no default picture for an id without a
    // file and is cached `immutable` for a year, while the game host's copy is read at each request. So another player may still see the old picture.
    public string? AvatarSite { get; init; }

    string AvatarFetchUrl(string uid) => $"{AvatarUploads ?? avatarBase}/uploads/thumb/242x242/{uid}.jpg";

    /// <summary>The address to fetch the player's own avatar from when the zip has none of it: the saved link is an uploaded-avatar one (its uid), or the save has no avatar at all (the zip's user id);
    /// null when the zip holds the picture, or the save names a stock avatar or anything else (the player chose it).</summary>
    internal string? UploadedAvatarLink(Restored read)
    {
        if (ImportedAvatarOf(read) is not null) return null;
        var url = read.Model.Profile.AvatarUrl;
        var uid = url is null ? read.Model.Identity.Uid : !IsListedAvatar(url) ? UploadUid(url) : null;
        return uid is null ? null : AvatarFetchUrl(uid);
    }

    /// <summary>Was the player's own avatar among the pictures fetched for the restore?</summary>
    internal bool AvatarFetched(Restored read, PictureHashes hashes) =>
        UploadedAvatarLink(read) is { } link && hashes.Entries.ContainsKey(PictureLinks.EntryName(link));

    /// <summary>The `avatar_url` an account has after a restore: the zip's address for an avatar of the game's list, the imported picture's link when the zip holds it or it was fetched (`fetched`), else the default avatar.</summary>
    // A restored profile that names a store avatar keeps it, whether or not the account owns the store item (a promise to restored players).
    internal string RestoredAvatarUrl(Restored read, long account, bool fetched = false) =>
        new ItemCatalogue(items, avatars).AvatarId(read.Model.Profile.AvatarUrl) is { } id ? ListedAvatarUrl(id)
        : fetched || ImportedAvatarOf(read) is not null ? PhotoUrl(account, ImportedAvatar) : ListedAvatarUrl(DefaultAvatar);

    /// <summary>The avatar of an account as a page draws it: a URL on `site` (the website's) for the imported picture, the website's copy `<site>/images/avatars/256/<id>.png` for an avatar of the list
    /// (the game host is the game's: a `game` reply, the in-game board pages, keeps it); null for anything else (an address that is none of the list), where the page shows its default.
    /// From the database alone, never a store call: a page or a game list draws one avatar per row, and a blocking bucket call each held a request thread per row (#2082: after a start, with every row
    /// unknown, they starved the server for minutes). An own picture is stored before the address names it, and a reset or a replacement changes the address; a picture lost some other way shows as broken.</summary>
    public string? AvatarUrl(long account, string site, bool game = false)
    {
        if (Store.AvatarUrl(account) is not { Length: > 0 } url) return null;
        if (OwnPictureName(account, url) is { } own) return PhotoUrl(account, own, site);
        return new ItemCatalogue(items, avatars).AvatarId(url) is { } id ? game ? ListedAvatarUrl(id) : $"{site}/images/avatars/256/{id}.png" : null;
    }

    /// <summary>The list's avatars the account can choose (key true: the free ones and those whose item it owns) and the others (key false: locked).</summary>
    ILookup<bool, (long Id, long? Item, string? Name)> AvatarsByUnlock(long account)
    {
        var owned = OwnedItemIds(account);
        return AvatarEntries.ToLookup(e => e.Item is not { } item || owned.Contains(item));
    }

    /// <summary>`GET /account/avatars`: `{current, ids, locked, imported, ingame, ingame_ts, face, own}`: the player's avatar (<see cref="AvatarUrl"/>), the ids of the game's avatars it can choose (the free ones, and a store avatar once the account owns its item),
    /// the others as `[{id, item, name}]` (`item` the store item that unlocks it), the imported picture's link (null without one), the in-game picture's link (null without one) and the time it was taken (Unix seconds), the `face` the game draws the player with
    /// (a 3D head: the id of the listed avatar of the same number; null for an account with none) and `own`: whether the current picture is the imported or the in-game one.</summary>
    public JsonObject AvatarChoices(long account, string site)
    {
        var parts = AvatarsByUnlock(account);
        var current = AvatarUrl(account, site);
        var imported = HasImportedAvatar(account) ? PhotoUrl(account, ImportedAvatar, site) : null;
        var game = GameAvatar(account);
        var ingame = game is { } g ? PhotoUrl(account, g.Name, site) : null;
        return new()
        {
            ["current"] = current, ["ids"] = new JsonArray([.. parts[true].Select(e => (JsonNode)e.Id)]),
            ["locked"] = new JsonArray([.. parts[false].Select(e => (JsonNode)new JsonObject { ["id"] = e.Id, ["item"] = e.Item, ["name"] = e.Name })]),
            ["imported"] = imported, ["ingame"] = ingame, ["ingame_ts"] = game is { } t ? GameAvatarTime(account, t.Photo) : null,
            ["face"] = FaceOfAccount(account), ["own"] = current is not null && (current == imported || current == ingame),
        };
    }

    /// <summary>`Avatar/getAvatars`: the list with each avatar's `unlocked` true for a free one and for a store avatar whose item the account owns (null: nobody signed in, every store avatar is locked); null without a list.</summary>
    public byte[]? AvatarListReply(long? account)
    {
        if (avatars.Count == 0) return null;
        var owned = account is { } a ? OwnedItemIds(a) : [];
        var list = (JsonArray)avatars.DeepClone();
        foreach (var entry in list.OfType<JsonObject>())
            entry["unlocked"] = !Py.IsNum(entry["unlock_item_id"]) || owned.Contains(Py.L(entry["unlock_item_id"]));
        return Py.DumpBytes(list);
    }

    /// <summary>`POST /account/avatar`: the player's avatar becomes the game's avatar `id`, or for null the imported picture (`game`: the in-game one). False, and nothing changed, for an id that is not in the list, a store avatar whose item the account does not own
    /// or for no such picture. A listed avatar also sets `gender` from its list entry; a picture keeps `gender` and `face` when the face is a 3D head of that gender (the head the player chose stays), else it gets that gender's default head.
    /// It writes what a restore does: `avatar_url`, `face` (always a 3D face), `avatar` and `avatar_id` (the head's picture for a picture) where the account has them. Under <see cref="PhotoLock"/>: the picture it names is not deleted while it is made the avatar.</summary>
    public bool SetAvatar(long account, long? id, bool game = false)
    {
        using var pictures = PlayerHold(account, PhotoLock(account)) ?? throw new AccountBusyException();
        return SetAvatarTo(account, id, game ? GameAvatar(account)?.Name : HasImportedAvatar(account) ? ImportedAvatar : null);
    }

    /// <summary>The avatar of <see cref="SetAvatar"/> with the account's own picture `own` already known (null: it has none), which a caller that wrote or found it names without asking the store again.</summary>
    bool SetAvatarTo(long account, long? id, string? own)
    {
        if (id is null ? own is null : !AvatarsByUnlock(account)[true].Any(e => e.Id == id.Value)) return false;
        var url = id is { } listed ? ListedAvatarUrl(listed) : PhotoUrl(account, own!);
        var current = GenderOf(account);
        var (face, picture, gender) = id is null && FaceOfAccount(account) is { } kept && KeepsHead(kept, current) ? (kept, kept, current) : AvatarFace(id, current);
        Store.SetAvatar(account, url, face, gender, picture);
        return true;
    }

    /// <summary>The game uploaded the 242 x 242 thumbnail of a look-at-self picture (<see cref="UploadReply"/>): it becomes the account's in-game picture and its avatar (#1782), as choosing it does (<see cref="SetAvatar"/>: `face` and `gender` stay).
    /// Nothing happens for another size, for a photo that is no look-at-self picture, for the picture the avatar is made of already (the game's retry) or an older one (a late thumbnail), and within <see cref="GameAvatarEvery"/> of the last change, counted from its file's write time (a restart keeps it).
    /// The older picture's file is removed. Returns whether the avatar changed. The check and the adoption are one step under <see cref="PhotoLock"/>: two adoptions of one account never both pass the check, and a late one for an older picture finds the newer one.</summary>
    // Known limit: any 242 x 242 JPEG is taken and nobody looks at what it shows, so a changed client can put any picture on the boards and the profile. The answer is moderation:
    // `admin avatar reset`, and a ban for repeated abuse.
    bool AdoptGamePicture(long account, long photo, byte[] thumbnail)
    {
        if (ShotJpeg.Size(thumbnail) is not (242, 242)) return false;
        lock (PhotoLock(account))
        {
            if (!IsLookAtSelf(account, photo)) return false;
            if (GameAvatar(account) is { } last && (photo <= last.Photo || DateTime.UtcNow - last.At < GameAvatarEvery)) return false;
            return WriteGameAvatar(account, photo, thumbnail);
        }
    }

    /// <summary>Is `photo` a look-at-self picture of the account (its row is there)?</summary>
    bool IsLookAtSelf(long account, long photo)
    {
        using var con = Con(account);
        return con.Scalar("SELECT photo_type FROM photos WHERE account_id = $a AND id = ?", photo) is LookAtSelf;
    }

    /// <summary>After a write of the picture `name` for the account: false, and the picture deleted again, when the account was deleted meanwhile. The account's deletion removes its rows first and takes <see cref="PhotoLock"/> for its picture passes,
    /// so a writer that holds the lock either finds the account gone here and removes what it wrote, or is removed by the deletion's pass after it. A store that cannot delete throws: an erasure is never swallowed.</summary>
    bool StillThere(long account, string name)
    {
        if (Store.AccountExists(account))
            return true;
        Photos.Delete(account, name);
        return false;
    }

    /// <summary>Store `jpeg` as the account's in-game picture of this photo, make it the avatar, then remove the older ones (never a newer one: only picture ids below this photo's go).
    /// Under <see cref="PhotoLock"/>. The photo's row (the look-at-self picture it is made of) is checked before the write and again after it: a reset or a deletion that removed it takes the picture back, and the avatar is not published.
    /// The new name is published before anything is deleted, with no store call in between that could fail: a stop or a failed listing leaves the avatar on a picture that exists (and an older one besides, which `GameAvatar` ignores).</summary>
    bool WriteGameAvatar(long account, long photo, byte[] jpeg)
    {
        var name = $"{GameAvatarPrefix}{photo}.jpg";
        lock (PhotoLock(account))
        {
            if (!IsLookAtSelf(account, photo)) return false;
            Photos.Write(account, name, jpeg);
            if (!IsLookAtSelf(account, photo))
            {
                Photos.Delete(account, name);
                return false;
            }
            var published = SetAvatarTo(account, null, name);
            foreach (var old in Photos.List(account, GameAvatarPrefix).Where(p => GameAvatarName.Match(p.Name) is { Success: true } m && long.Parse(m.Groups[1].Value) < photo))
                Photos.Delete(account, old.Name);
            return published;
        }
    }

    /// <summary>`admin avatars --from-game [--account &lt;id&gt;] [--apply]` (#1782): an account whose avatar is one of the game's list (the default included) and that took a look-at-self picture gets its newest one as its avatar (<see cref="SetAvatar"/>); an account with its own picture (imported, in game or any other address) keeps it, a banned or locked one is left alone. An account that has an in-game picture already is skipped, so a later run never overrides a player who switched back to a listed avatar.
    /// A picture counts when its thumbnail is stored and 242 x 242. One line per account that would change or changed, then the counts. Without `apply` nothing is written.</summary>
    public List<string> BackfillGameAvatars(long? only, bool apply)
    {
        var lines = new List<string>();
        int took = 0, set = 0, kept = 0, hidden = 0;
        foreach (var (account, url) in Store.AvatarUrls().Where(a => only is null || a.Id == only).OrderBy(a => a.Id))
        {
            List<object[]> photos;
            using (var con = Con(account))
                photos = con.Rows("SELECT id FROM photos WHERE account_id = $a AND photo_type = ? ORDER BY id DESC", LookAtSelf);
            byte[]? picture = null;
            long photo = 0;
            foreach (var row in photos)
            {
                photo = (long)row[0];
                var thumb = PhotoName(account, photo, LookAtSelf.ToString(CultureInfo.InvariantCulture), "thumb");
                if (Photos.Stat(account, thumb) is { Length: <= PhotoMaxBytes } && Photos.Read(account, thumb) is { } bytes && ShotJpeg.Size(bytes) is (242, 242))
                {
                    picture = bytes;
                    break;
                }
            }
            if (picture is null) continue;
            if (OperatorCommand.StopHere())
            {
                lines.Add($"stopped: the server is stopping; the accounts from {account} on were not looked at: run it again");
                break;
            }
            took++;
            lock (PhotoLock(account))  // the check and the write are one step with this process's other writers of the account's pictures
            {
                if (GameAvatar(account) is not null) { kept++; continue; }  // it has its in-game picture already (or switched back to a listed avatar later): never override that choice
                if (new ItemCatalogue(items, avatars).AvatarId(url) is null) kept++;
                else if (Store.Hidden(account)) hidden++;
                else
                {
                    set++;
                    lines.Add($"{account} {Store.HandleOf(account)} {(apply && WriteGameAvatar(account, photo, picture) ? "set" : "would set")} the picture of photo {photo}");
                }
            }
        }
        lines.Add($"{(apply ? "set" : "would set")}: {set} account(s) with a listed avatar; {took} took a picture, {kept} keep their own picture, {hidden} banned or locked left alone");
        return lines;
    }

    /// <summary>`admin avatar reset`: the account's avatar is the default listed avatar again and it keeps no own picture: the imported and the in-game picture are removed from the choices (their files), and so are its look-at-self photos, which
    /// <see cref="BackfillGameAvatars"/> would give back. `face` and `gender` stay (the body does not change). Returns what was removed.</summary>
    public string ResetAvatar(long account)
    {
        lock (PhotoLock(account))  // no adoption of an in-game picture is in flight while its pictures and photos go
        {
            var removed = Photos.Delete(account, ImportedAvatar) ? 1 : 0;
            foreach (var p in Photos.List(account, GameAvatarPrefix).Where(p => GameAvatarName.IsMatch(p.Name)))
                removed += Photos.Delete(account, p.Name) ? 1 : 0;
            List<object[]> photos;
            using (var con = Con(account))
                photos = con.Rows("SELECT id FROM photos WHERE account_id = $a AND photo_type = ?", LookAtSelf);
            foreach (var row in photos)
                DeletePhoto(account, (long)row[0]);
            Store.SetAvatar(account, ListedAvatarUrl(DefaultAvatar), null);
            Photos.Write(account, ResetMarker, []);
            StillThere(account, ResetMarker);
            return $"{account} {Store.HandleOf(account)}: the default avatar again; {removed} own picture(s) and {photos.Count} look-at-self photo(s) removed";
        }
    }

    long GenderOf(long account) => Store.FindAccountJson(account)?["gender"] is { } g && Py.IsNum(g) ? Py.L(g) : 0;

    long? FaceOfAccount(long account) => Store.FindAccountJson(account)?["face"] is { } f && Py.IsNum(f) ? Py.L(f) : null;

    /// <summary>The game's 3D faces: the 18 heads of the first series and the store's own head.</summary>
    // The game builds the player's body (arms, hands) only from these ids: a `face` of the other avatar series (1001xxx, 1002xxx: the same 18 heads) gives a body that is not proper.
    static bool IsHead(long face) => face is >= DefaultAvatar and < DefaultAvatar + 18 or 1000024;

    /// <summary>Is `face` a 3D head of the body's `gender` (a head the list gives no gender fits any)? Then it is the player's choice and stays.</summary>
    // Choosing an own picture never changes the head: to change the 3D head and keep an own picture, choose a listed avatar with that head, then the own picture again.
    bool KeepsHead(long face, long gender) => IsHead(face) && (AvatarGender(face) ?? gender) == gender;

    /// <summary>The 3D face of a listed picture: the first series' head with the same number (`1002007` is `1000007`), the same head and gender.</summary>
    public static long FaceOf(long picture) => DefaultAvatar + picture % 1000;

    /// <summary>The default 3D face of a body: the first head of the list with that gender (the male default when the list has none).</summary>
    long DefaultFace(long gender) => AvatarIds.Where(i => i is >= DefaultAvatar and < DefaultAvatar + 18 && AvatarGender(i) == gender).Select(i => (long?)i).FirstOrDefault() ?? DefaultAvatar;

    /// <summary>What an avatar writes: the `face` (always a 3D face), the picture id for `avatar`/`avatar_id` and the `gender`. A listed picture gives its head, its id and its gender (`gender` when the list has none);
    /// null (the imported picture, the default) keeps the body's `gender` and gets that gender's default face, also as its picture id.</summary>
    internal (long Face, long Picture, long Gender) AvatarFace(long? listed, long gender) =>
        listed is { } id ? (FaceOf(id), id, AvatarGender(id) ?? gender) : (DefaultFace(gender), DefaultFace(gender), gender);

    /// <summary>The listed picture the zip's avatar is, null for the player's own or none.</summary>
    internal long? ListedAvatarOf(Restored read) => new ItemCatalogue(items, avatars).AvatarId(read.Model.Profile.AvatarUrl);

    /// <summary>Once, at start: an account whose `avatar_url` is the address of a picture the player uploaded on the official site, and whose restored copy is in its photo folder,
    /// gets that picture as its imported avatar. Its other values stay, so the game and the website show the picture as after a restore.</summary>
    public void MigrateAvatars()
    {
        var list = new ItemCatalogue(items, avatars);
        foreach (var (account, url) in Store.AvatarUrls())
            if (OwnPictureName(account, url) is null && list.AvatarId(url) is null && ImportedAvatarEnd(url) is { } end  // this server's own pictures are no original-site links: no store call for them
                && Photos.List(account, "images_").FirstOrDefault(p => p.Name.EndsWith(Importer.CleanName(end), StringComparison.Ordinal)) is { } file
                && Photos.Read(account, file.Name) is { } bytes)
                lock (PhotoLock(account))
                {
                    Photos.Write(account, ImportedAvatar, bytes);
                    if (StillThere(account, ImportedAvatar)) Store.SetAvatar(account, PhotoUrl(account, ImportedAvatar), null);
                }
    }

    /// <summary>Once, at start: an account whose `avatar_url` is an avatar of the list under another address (the original's avatar host, which the game no longer reaches) gets this server's address
    /// (<see cref="ListedAvatarUrl"/>) in its `avatar_url` and its restored profile's `avatar`. Its other values stay. Idempotent: a second run finds none.</summary>
    public void MigrateListedAvatarUrls()
    {
        var list = new ItemCatalogue(items, avatars);
        foreach (var (account, url) in Store.AvatarUrls())
            if (list.AvatarId(url) is { } id && ListedAvatarUrl(id) is var ours && url != ours)
                Store.SetAvatar(account, ours, null);
    }

    /// <summary>Once, at start: an account that never restored anything and whose `gender` disagrees with its listed avatar gets the avatar's gender. Idempotent: a second run finds none.</summary>
    // Restored accounts are left out: `admin faces` is what brings them in step.
    public void MigrateAvatarGenders()
    {
        var list = new ItemCatalogue(items, avatars);
        foreach (var (account, url, _, now) in Store.FacesAndGenders())
            if (list.AvatarId(url) is { } id && AvatarGender(id) is { } gender && gender != now)  // an account that agrees costs no query of its own
                Store.FixGenderUnlessRestored(account, gender);
    }

    /// <summary>`admin body-fix`: an account restored from the archive (a claim `restored`, no restore of a zip) before the archive restore gave the male body (<see cref="MaleBody"/>) has the restore's female body: `gender` 0 (or none)
    /// and the female default head. It gets the male body and head, unless the player chose since: a listed avatar other than the default (it carries its own gender) or another head than the restore's (a listed avatar chosen, then the own picture again, as #656 allowed).
    /// The picture address stays. `apply` false: nothing changes. Returns the counts line. Idempotent: a fixed account has gender 1, so a second run finds none.
    /// ponytail: a player who chose exactly the restore's female head and then his own picture cannot be told from an untouched restore; he picks the body again in the settings.</summary>
    // A command and not a step at the start (as `admin faces`): it overwrites a body players may have kept, so the operator reads the dry run's count first.
    public string FixArchiveBodies(bool apply)
    {
        int fixes = 0;
        var restoreHead = DefaultFace(0);
        var catalogue = new ItemCatalogue(items, avatars);
        foreach (var (id, url, face) in Store.ArchiveFemaleBodies())
        {
            if (catalogue.AvatarId(url) is { } listed && listed != DefaultAvatar || face is { } f && f != restoreHead) continue;
            fixes++;
            if (apply) Store.SetBody(id, DefaultFace(MaleBody), MaleBody);
        }
        return $"{(apply ? "fixed" : "would fix")}: {fixes} archive-restored account(s) with the restore's female body";
    }

    /// <summary>`admin faces`: every account's `face` is a 3D face of its body's gender. An account whose `avatar_url` is a listed picture takes that picture's head (<see cref="FaceOf"/>) and gender (the face when the address is the default one every account starts with, or none: a restore without a picture writes it with its gender's face);
    /// any other account (its own picture: the old default face was a server fill-in, never a choice) keeps its gender and keeps its face when that is a 3D face of this gender (the store's head too),
    /// else gets the default face of the gender. `apply` false: nothing changes. Returns the counts line. Idempotent: the writes keep face and gender in step, so a second run finds none.</summary>
    // The picture fields (`avatar`, `avatar_id`, `avatar_url`) are not touched: a woman with the default address still shows picture 1000000 on the pages.
    public string FixFaces(bool apply)
    {
        int genders = 0, faces = 0;
        foreach (var (id, url, face, gender) in Store.FacesAndGenders())
        {
            if (face is not { } f) continue;
            var g = gender ?? 0;
            var picture0 = new ItemCatalogue(items, avatars).AvatarId(url);
            long? listed = picture0 is { } p0 && p0 != DefaultAvatar ? p0 : (picture0 is not null || url is null) && AvatarIds.Contains(f) ? f : null;  // the default address is no choice: the face says (a restore without a picture has the default address and its gender's face)
            var (newFace, newGender) = listed is { } picture ? (FaceOf(picture), AvatarGender(picture) ?? g)
                : KeepsHead(f, g) ? (f, g) : (DefaultFace(g), g);
            if (newGender != g) genders++;
            if (newFace != f) faces++;
            if (apply && (newGender != g || newFace != f)) Store.SetFaceAndGender(id, newFace, newGender);
        }
        return $"{(apply ? "fixed" : "would fix")}: {genders} body(ies) of another gender than their face, {faces} face(s) that are no 3D face of their body";
    }

    /// <summary>The avatar links the account's restored data holds: `avatar` of its profile and of the saved Me/me and Public_user/getByHostname replies. Empty: the data names no avatar at all.</summary>
    List<string> SavedAvatarLinks(long account)
    {
        using var con = Con(account);
        return [.. con.Rows("SELECT body FROM profile WHERE account_id = $a UNION ALL SELECT body FROM extras WHERE account_id = $a AND (path = 'Me_me.json' OR path LIKE 'Public!_user!_getByHostname%' ESCAPE '!')")
            .Select(r => JsonNode.Parse((string)r[0]) as JsonObject).Select(o => o?["avatar"]).Where(Py.IsStr).Select(n => (string)n!).Where(u => u.Length > 0).Distinct()];
    }

    /// <summary>`admin avatars`: for each account (or `only`) whose avatar is the default or a dead upload link, find the uploaded avatar its restored data names (the default avatar, which a restore writes, is no choice and never names one; with no other avatar in it, the archived
    /// user id of its claim), download it (<see cref="PictureLinks"/>) and set it as after a restore. A stored picture, a stock avatar other than the default and an account `admin avatar reset` was run for are never touched.
    /// One line per account: id, handle, result. `dry`: nothing is fetched or changed; the line says what would be tried.</summary>
    // a stop ends the wait and keeps the report of what was done
    static async Task<ReadOnlyMemory<byte>?> Fetched(PictureLinks links, string url)
    {
        try { return await links.Download(url).WaitAsync(OperatorCommand.Stop); }
        catch (OperationCanceledException) when (OperatorCommand.Stop.IsCancellationRequested) { return null; }
    }

    public async Task<List<string>> SweepAvatars(PictureLinks links, long? only, bool dry)
    {
        var lines = new List<string>();
        foreach (var (account, url) in Store.AvatarUrls().Where(a => only is null || a.Id == only))
        {
            if (new ItemCatalogue(items, avatars).AvatarId(url) is { } stock ? stock != DefaultAvatar : !url.Contains("/uploads/", StringComparison.Ordinal)) continue;
            if (Photos.Stat(account, ResetMarker) is not null) continue;  // an admin reset it: no picture back
            var saved = SavedAvatarLinks(account);
            if (UploadUid(url) is not null) saved.Add(url);
            saved.RemoveAll(u => new ItemCatalogue(items, avatars).AvatarId(u) == DefaultAvatar);  // the stock avatar every account starts with (and a restore writes) is no choice
            string? uid = null;
            if (saved.Any(IsListedAvatar)) { }  // the player chose another stock avatar: no fetch
            else if (saved.Select(UploadUid).FirstOrDefault(u => u is not null) is { } named) uid = named;
            else if (saved.Count == 0) uid = Store.ArchivedUid(account)?.ToString();
            if (OperatorCommand.StopHere())
            {
                lines.Add($"stopped: the server is stopping; the accounts from {account} on were not looked at: run it again");
                break;
            }
            var handle = (string)Store.AccountJson(account)["handle"]!;
            string result;
            if (uid is null) result = "no uploaded avatar";
            else if (dry) result = $"would fetch the avatar of user {uid}";
            else if (await Fetched(links, AvatarFetchUrl(uid)) is not { } bytes) result = OperatorCommand.StopHere() ? "not fetched: the server is stopping, run it again" : "fetch failed";
            else
                lock (PhotoLock(account))  // after the download: no await under the lock
                {
                    if (Photos.Stat(account, ResetMarker) is not null) result = "reset meanwhile";  // an admin reset it while the picture was fetched: no picture back
                    else
                    {
                        Photos.Write(account, ImportedAvatar, bytes.ToArray());
                        if (StillThere(account, ImportedAvatar))
                        {
                            Store.SetAvatar(account, PhotoUrl(account, ImportedAvatar), DefaultFace(GenderOf(account)), null);
                            result = "set";
                        }
                        else result = "account deleted meanwhile";
                    }
                }
            lines.Add($"{account} {handle} {result}");
        }
        return lines;
    }
}
