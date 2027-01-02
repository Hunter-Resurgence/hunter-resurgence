// Restore layer B: the player model of a backup zip (src/Restore, layer A) becomes the rows of one account of the
// database, in one transaction, and the zip is kept. The same zip always gives the same rows.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Restore;

namespace Resurgence.Server;

public static class Restorer
{
    /// <summary>Report: what layer A read, what was stored per table, what was dropped and why (also kept in the audit row).</summary>
    public sealed record Result(long Account, bool Created, string Sha256, string Report);

    /// <summary>The account's own-backup restore changed between the caller's check and the write transaction (<see cref="Apply"/>, `checkFill`): nothing was written.</summary>
    internal sealed class FillChangedException : Exception;

    /// <summary>The restore is committed and not all its pictures are stored; the message says what to run.</summary>
    internal sealed class PicturesNotStoredException(string message, Exception cause) : IOException(message, cause);

    /// <summary>The gm$ an account a restore creates has when the zip holds no wallet: a new account starts with the same (`start.wallet` of the facts file). An existing account's wallet is never raised to it (#1473).</summary>
    public const double StartGm = 15000;

    /// <summary>The em$ a new account starts with (`start.wallet`): a restore never takes the part of it the account has not spent.</summary>
    public const double StartEm = 1000;

    /// <summary>The line of a restore's dropped list when the zip had no skills: what `admin restore-skills` looks for.</summary>
    public const string SkillsNotInTheZip = "not in the zip: skills (a new player's levels stored)";

    /// <summary>The same when the statistics gave tracking and spotting an estimate (the weapon skills are a new player's).</summary>
    public const string SkillsNotInTheZipEstimated = "not in the zip: weapon skills (a new player's levels stored); tracking and spotting estimated from statistics";

    /// <summary>Keys dropped from every JSON reply that is stored: the accounts of this server keep no e-mail, real name, address or phone.</summary>
    static readonly string[] Personal = ["email", "first_name", "last_name", "real_name", "address", "phone"];

    /// <summary>Restore the zip into an account: any zip is accepted and replaces the account's profile rows (no merge;
    /// hunt history stays). target null: the account of the zip's user id. A missing target account is created only from
    /// that user id. An existing account is copied aside first (<see cref="Store.Backup"/>). The account takes the zip's handle only
    /// when <see cref="Uploads.MayAdopt"/> allows it; otherwise it keeps its own, a new one is named `user-&lt;uid&gt;` (`-2`, `-3` when taken),
    /// and a warning of the report says so. The zip is kept as `restores/&lt;account&gt;/&lt;sha256&gt;.zip` in dataDir.</summary>
    /// <exception cref="RestoreException">The zip is refused, the target does not exist, or the zip's handle is another account's and the account would be new.</exception>
    public static Result Import(State state, string zipPath, long? target, string dataDir, PictureLinks? links = null)
    {
        var sha = Sha256(zipPath);
        var read = Importer.Read(zipPath, state.Catalogue);
        var model = read.Model;
        var uid = long.Parse(model.Identity.Uid);  // layer A: digits only and a 64-bit id
        var id = target ?? uid;
        var store = state.Store;
        using var one = state.RestoreLock(id).Enter();  // one restore or delete of the account at a time
        var exists = store.AccountExists(id);
        if (!exists && id != uid)
            throw new RestoreException($"account {id} does not exist (a new account takes the zip's user id)");
        var zipHandle = model.Profile.Handle ?? model.Identity.Handle;
        // a new account never takes another's name: the operator most likely means that player's account
        if (!exists && zipHandle is not null && store.AccountByHandle(zipHandle) is not null)
            throw new RestoreException("the zip's handle belongs to another account: restore it into that account, or settle the handle first");
        // otherwise the name checks of `review approve` (Uploads.Approve): a name the zip may not give leaves the account its own, and a new account gets a made one
        var adopt = zipHandle is not null && Uploads.MayAdopt(state, zipHandle, id);
        var handle = adopt ? zipHandle! : exists ? (string)store.AccountJson(id)["handle"]! : FreeName(state, uid);
        var note = adopt || zipHandle == handle ? null
            : zipHandle is not null ? $"name: the zip's name {State.Printable(zipHandle, 64, '?')} is not allowed or is taken: the account {(exists ? "keeps the name" : "is named")} {handle}"
            : !exists && handle != $"user-{uid}" ? $"name: the zip has none and user-{uid} is not free: the account is named {handle}"
            : null;
        if (note is not null)  // a warning of the report, so the stored audit row has it too
            read = read with { Report = read.Report with { Warnings = [.. read.Report.Warnings, note] } };
        // another user id's zip: no `restored_ids` row, so what a later ban needs to know is kept here (Holds.HoldForBan)
        Action<Db>? keep = uid == id ? null : con => con.Exec("INSERT OR REPLACE INTO imported_ids (user_id, account_id, ts) VALUES (?, ?, ?)", uid, id, Store.Now());
        return Apply(state, zipPath, sha, read, id, id, handle, exists, backupDatabase: true, dataDir, keep, pictureLinks: links);
    }

    static string FreeName(State state, long uid)
    {
        var name = $"user-{uid}";
        for (var n = 2; !Uploads.MayAdopt(state, name, uid); n++)
            name = $"user-{uid}-{n}";
        return name;
    }

    /// <summary>Restore only the pictures of the zip onto an existing account (<see cref="State.PreparePictures"/>) and its avatar; nothing else of the account changes, and no picture of it is removed:
    /// only what the account lacks is added (and, with the zip of one of the account's restores, rows left without a picture are filled or removed), because a zip that holds only links could otherwise wipe a gallery restored from files. The pictures of the gallery links the zip lacks come from the zip of
    /// fetched pictures kept with it (<see cref="PicturesZip"/>); with `links`, what that zip still lacks is fetched now. Returns the pictures report and the avatar link.</summary>
    /// <exception cref="RestoreException">The zip is refused or the account does not exist.</exception>
    // It exists for an account restored before the server stored pictures that has played since: another full restore would replace its profile, this adds only the pictures.
    public static (string Report, string Avatar) ImportPictures(State state, string zipPath, long id, string dataDir, PictureLinks? links = null)
    {
        var read = Importer.Read(zipPath, state.Catalogue);
        var store = state.Store;
        using var one = state.RestoreLock(id).Enter();  // one restore or delete of the account at a time
        if (!store.AccountExists(id)) throw new RestoreException($"account {id} does not exist");
        if (store.DeletePending(id)) throw new RestoreException($"account {id} is being deleted");
        var sha = Sha256(zipPath);
        var kept = Path.Combine(dataDir, "restores", id.ToString(), sha + ".zip");
        var copied = !File.Exists(kept);
        if (copied)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            File.Copy(zipPath, kept);
        }
        string avatar;
        State.Unpacking pictures;
        bool own;  // the zip is one of the account's restores: only then are rows without a picture filled or removed
        try
        {
            var linked = PicturesZip(kept);
            FetchMissing(state, read, links, linked);  // before the transaction opens
            var hashes = state.HashPictures(read, id, kept, File.Exists(linked) ? linked : null, replace: false);  // before the transaction: it holds the database for writing
            avatar = state.RestoredAvatarUrl(read, id, state.AvatarFetched(read, hashes));
            using var con = store.Open(id);
            con.Begin();
            own = con.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND zip_sha256 = ?", sha) is not null;
            pictures = state.PreparePictures(con, read, hashes, replace: false, import: true, repair: own);
            var account = store.AccountJson(id);
            var (face, picture, gender) = state.AvatarFace(state.ListedAvatarOf(read), account["gender"] is JsonValue g0 && g0.TryGetValue<long>(out var g1) ? g1 : 0);
            SetAvatar(account, face, picture, avatar);
            account["gender"] = gender;
            con.Exec("UPDATE accounts SET account = ? WHERE id = ?", Py.Dumps(account), id);
            if (con.Scalar("SELECT body FROM profile WHERE account_id = $a") is string body && JsonNode.Parse(body) is JsonObject me)
            {
                me["avatar"] = avatar;
                me["gender"] = gender;
                PlayerRows.SetProfile(con, me);
            }
            con.Commit();
        }
        catch
        {
            if (copied)
            {
                File.Delete(kept);
                File.Delete(PicturesZip(kept));
            }
            throw;
        }
        var cleanup = state.Unpack(id, kept, PicturesZip(kept), pictures);  // a card sweep that fails is a warning in the report: the restore is committed
        state.RematchShots(id);  // the trophy shots kept for the operator may fit the kills the zip brought
        var report = own ? pictures.Report
            : $"{pictures.Report}\nthis zip is none of the account's restores: it is the save of user id {State.Printable(read.Model.Identity.Uid, int.MaxValue, '?')}, name {State.Printable(read.Model.Identity.Handle, int.MaxValue, '?')}; no gallery entry was filled or removed";
        return (cleanup is null ? report : $"{report}\n{cleanup}", avatar);
    }

    /// <summary>The zip of the pictures fetched from the links of a kept backup zip (<see cref="PictureLinks"/>), beside it: `restores/&lt;account&gt;/&lt;sha256&gt;.pictures.zip`.</summary>
    public static string PicturesZip(string keptZip) => keptZip[..^".zip".Length] + ".pictures.zip";

    public static string Sha256(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(f));
    }

    /// <summary>Every link the zip lacks (<see cref="State.MissingPictures"/>: the player's own avatar first, then the gallery) that the pictures zip `linked` (created when absent) lacks too, fetched into it; no `links`: nothing.
    /// The fetch at upload time gives up at its time budget (it is part of the player's request), so every restore path (approve, `import backup`, `import pictures`) completes it, with no budget but the per-link one.
    /// ponytail: on the caller's thread, which is the operator's command; a link that fails is tried again at each restore.</summary>
    static void FetchMissing(State state, Restored read, PictureLinks? links, string linked)
    {
        if (links is not null && state.MissingPictures(read) is { Count: > 0 } missing)
            links.Fetch(missing, linked, Timeout.InfiniteTimeSpan).WaitAsync(OperatorCommand.Stop).GetAwaiter().GetResult();
    }

    /// <summary>Write the model into the account `current` (created when it does not exist) and keep the zip. finalId: the id
    /// the account has afterwards (a restore that adopts the zip's user id; every row, token and session moves with it).
    /// within runs inside the transaction after the rows are written. backupDatabase: copy the whole database first
    /// (the local rule; a community server keeps the zip as the way back instead). zipPath null: the model came from the operator's archive and no zip is kept.
    /// fill: not null = replace nothing: no row, picture file or name of the account is replaced, only the tables and keys the account has no row for are filled (an archive claim over a restore of the account's own backup);
    /// it receives the paths of the saved replies (extras) that were added. checkFill: inside the transaction, throw <see cref="FillChangedException"/> when the account's own backup is restored differently from what `fill` assumed.
    /// merge: the account already has this profile from an archive claim (`exists`, finalId == current): only what it lacks is added (<see cref="Merge"/>), nothing it has is replaced; separate from fill (an own-backup restore).
    /// A model with a lodge id in the range the server grants from (<see cref="State.InServerLodgeRange"/>: no original has one), in a row's id or in the `id` inside it, is refused before anything is written: the lodge counter is global (#1337).</summary>
    internal static Result Apply(State state, string? zipPath, string sha, Restored read, long current, long finalId, string handle, bool exists,
                                 bool backupDatabase, string dataDir, Action<Db>? within, string? linksZip = null, PictureLinks? pictureLinks = null, HashSet<string>? fill = null, bool checkFill = false, bool merge = false)
    {
        var model = read.Model;
        if (model.Lodges.FirstOrDefault(l => State.InServerLodgeRange(l.Id) || l.Node is JsonObject o && o["id"] is JsonValue v
                && (v.TryGetValue<string>(out var s) ? State.InServerLodgeRange(s) : v.TryGetValue<double>(out var d) && d >= State.ServerLodgeBase)) is { } lodge)
            throw new RestoreException($"lodge '{lodge.Id}' has an id in the range of the lodges this server makes");
        var store = state.Store;
        // every restore and claim goes through here, under the restore lock of both ids, as the delete's order does
        if (store.DeletePending(current)) throw new RestoreException($"account {current} is being deleted");
        if (finalId != current && store.DeletePending(finalId)) throw new RestoreException($"account {finalId} is being deleted");
        var kept = Path.Combine(dataDir, "restores", finalId.ToString(), sha + ".zip");
        var copied = zipPath is not null && !File.Exists(kept);
        var (madeDir, madeCompanion) = (copied && !Directory.Exists(Path.GetDirectoryName(kept)), copied && !File.Exists(PicturesZip(kept)));
        void Undo()  // what this call created under the id the account would get: a zip that no row belongs to is stranded when the account keeps its old id
        {
            if (!copied) return;
            File.Delete(kept);
            if (madeCompanion) File.Delete(PicturesZip(kept));
            if (madeDir && Path.GetDirectoryName(kept) is { } dir && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        var backup = exists && backupDatabase ? store.Backup() : null;
        if (copied)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            File.Copy(zipPath!, kept);
        }
        // the pictures fetched at upload time sit beside the kept zip: under the account's id here, or under the one it had before it adopted the zip's; an archive claim has no zip: the caller's own (`linksZip`)
        var linked = zipPath is null ? linksZip : new[] { kept, Path.Combine(dataDir, "restores", current.ToString(), sha + ".zip") }.Select(PicturesZip).FirstOrDefault(File.Exists);
        State.PictureHashes hashes;
        try
        {
            if (zipPath is not null)  // a zip kept with some of its links not fetched (the upload's time budget, or a zip kept before): the rest are fetched now, into the pictures zip beside the kept zip
            {
                var target = linked ?? PicturesZip(kept);
                FetchMissing(state, read, pictureLinks, target);
                if (File.Exists(target)) linked = target;
            }
            // a user id the restore takes, or a new account of one, holds no pictures of its own: what an earlier account of that id left behind is not inherited. The evidence archives (`evidence/`) are not touched
            if (state.Online && !store.AccountExists(finalId))
                lock (state.PhotoLock(finalId))
                    state.DeleteAllPictures(finalId);
            OperatorCommand.Stop.ThrowIfCancellationRequested();  // the last point at which a stopping server leaves nothing of the restore behind
            state.FoldRestored(model);  // nothing stored holds a client-side species
            hashes = state.HashPictures(read, current, zipPath, linked, replace: fill is null && !merge);  // before the transaction: it holds the database for writing; it calls the picture store, which can fail
        }
        catch
        {
            Undo();
            throw;
        }
        var avatarUrl = state.RestoredAvatarUrl(read, finalId, state.AvatarFetched(read, hashes));
        // a public-mode zip or an archive claim (the same public pages, which never showed a gender) has none: the original's default body, male, unless the profile's listed avatar names its own; an own backup's zip keeps its gender
        var (face, picture, gender) = state.AvatarFace(state.ListedAvatarOf(read), model.Identity.Mode == "public" ? State.MaleBody : model.Profile.Gender);  // a 3D face of the body's gender, whatever the archive's face and gender were
        model = model with { Profile = model.Profile with { Gender = (int)gender }, Account = model.Account with { Face = (int)face } };
        double? scoreBefore = null;  // the account's hunterscore before the restore, read in its transaction: a referral entry counts what is gained after it, not what the backup brings
        var account = AccountObject(exists ? store.AccountJson(current) : state.NewAccount(current, handle), model, finalId, handle, avatarUrl, picture);
        var report = "";
        State.Unpacking? pictures = null;
        var itemsWritten = false;
        void Write(Db con)
        {
            itemsWritten = !merge && (fill is null || con.Scalar("SELECT 1 FROM items WHERE account_id = $a") is null);  // the same test as Rows' `empty` for the items
            pictures = state.PreparePictures(con, read, hashes, replace: fill is null && !merge, keepFiles: fill is not null || merge);
            if (!merge) state.UpgradeStartKit(con, current);  // an account the server's start has not reached gets its kit's additions first, with the records the restore keeps them by
            report = merge ? Merge(con, model, read.Report, sha, pictures.Report) : Rows(con, model, avatarUrl.EndsWith("/" + State.ImportedAvatar, StringComparison.Ordinal) ? read.Report with { Warnings = [.. read.Report.Warnings.Where(w => !w.StartsWith("the avatar picture address matches no avatar", StringComparison.Ordinal))] } : read.Report,
                          finalId, handle, exists, sha, backup, pictures.Report, avatarUrl, state.StartItems(), fill, state);  // the importer warns of an address that is no stock avatar; a stored picture is no default
            within?.Invoke(con);
            if (!merge)
            {
                if (finalId != current) Adopt(con, current, finalId);
                Friends(con, finalId, fill is null ? model.Extras : model.Extras.Where(e => fill.Contains(e.Key)).ToDictionary());
                if (long.TryParse(model.Identity.Uid, out var oldId)) Store.ReconnectFriends(con, oldId);  // the edges other restores saved to this profile's old user id now name the account that holds it
            }
            Aggregates.Rebuild(con, finalId);  // a restore, a merge and a claim change the restored bests, trophies and lodges the boards read
            if (finalId != current) Aggregates.Rebuild(con, current);  // the id the account left holds no rows
            // the hunterscore the written rows give is stored and the referral baseline moves by what the backup added, in this transaction: no heartbeat or page sees the backup's score before the baseline has it
            if (scoreBefore is not null) state.HunterscoreIn(con.Sharing(finalId), finalId, true, scoreBefore);
        }
        try
        {
            if (!exists)
                store.CreateAccount(current, handle, account, null, Write, state.KitVersion);  // the restore adds the whole kit
            else
            {
                using var con = store.Open(current);
                con.Begin();
                scoreBefore = State.ScoreOf(con, current);
                if (checkFill && (con.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND mode = 'my-account'") is not null) != (fill is not null))
                    throw new FillChangedException();  // the account's own backup was restored since the caller looked: nothing is written, the caller decides again
                if (fill is null && !merge)
                {
                    // a restore or a claim that gives the account another name: the name it leaves is reserved for it like after a rename (kind `restore`: it does not start the cooldown of a player's own)
                    if ((string)con.Scalar("SELECT handle FROM accounts WHERE id = ?", current)! is var left && left != handle)
                        con.Exec("INSERT INTO handle_history (account_id, old_handle, new_handle, ts, kind) VALUES (?, ?, ?, ?, 'restore')", current, left, handle, (long)state.Clock());
                    con.Exec("UPDATE accounts SET handle = ?, account = ? WHERE id = ?", handle, Py.Dumps(account), current);
                }
                Write(con);
                con.Commit();
            }
        }
        catch
        {
            Undo();
            throw;
        }
        using (var con = store.Open(finalId))  // a community server's value is computed from the restored statistics
        {
            state.UpdateHunterscore(con, finalId);
            if (itemsWritten) State.LogEquipped(con, "restore");  // after the commit: a restore that rolled back wrote no slot
        }
        if (state.Online) state.BackfillLodges(finalId);  // a community server: the restore brings lodge items, not the lodges
        var before = Path.Combine(dataDir, "restores", current.ToString());
        if (finalId != current && Directory.Exists(before))  // zips kept for review under the old id follow the account
        {
            foreach (var file in Directory.GetFiles(before))
                File.Move(file, Path.Combine(Path.GetDirectoryName(kept)!, Path.GetFileName(file)), overwrite: true);
            Directory.Delete(before);
        }
        if (finalId != current)
            state.MoveReadCounts(current, finalId);  // today's read counts held in memory follow the account
        var reports = Path.Combine(dataDir, "reports", current.ToString());
        if (finalId != current && Directory.Exists(reports))  // so do its problem reports, whose references name the account
        {
            var target = Path.Combine(dataDir, "reports", finalId.ToString());
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(reports))
                File.Move(file, Path.Combine(target, Path.GetFileName(file).Replace($"p{current}-", $"p{finalId}-")), overwrite: true);
            Directory.Delete(reports);
        }
        string? cardNote, cleanup;
        try
        {
            cardNote = finalId != current ? state.MovePhotos(current, finalId) : null;  // the photos taken here follow the account (a name clash keeps the account's own photo); after the local moves: it calls the picture store, and its failure must not leave the reports under the old id
            cleanup = state.Unpack(finalId, zipPath is null ? null : kept, zipPath is null ? linksZip : PicturesZip(kept), pictures!);  // last: the files follow the committed rows, and a failure here (the disk) leaves the account restored, its hunterscore updated and its zips under its id; a restore again replaces them
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var again = zipPath is null ? "" : $". Once the picture store works, run `import pictures {kept} --account {finalId}`";
            throw new PicturesNotStoredException($"account {finalId} is restored, but not all its pictures are stored: {e.Message}{again}", e);
        }
        state.RematchShots(finalId);  // the trophy shots kept for the operator may fit the kills the restore brought
        return new(finalId, !exists, sha, string.Join("\n", new[] { report, cardNote, cleanup }.Where(n => !string.IsNullOrEmpty(n))));
    }

    /// <summary>The saved replies a merge adds: the hunt list and details, the gallery lists and the competition replies (by their names in `extras`). Every other reply (the profiles, friends, missions, ...) is the claim's or the account's own.</summary>
    static readonly string[] Merged = ["Expedition_list", "Public_user_expedition", "Gallery_list", "Page_content_"];

    /// <summary>The report as the operator reads it: its lines quote the zip (keys, file names), so what would break a line or steer a terminal shows as `?`.</summary>
    static Report Shown(Report report)
    {
        static IReadOnlyList<string> Lines(IReadOnlyList<string> lines) => [.. lines.Select(l => State.Printable(l, int.MaxValue, '?'))];
        return report with
        {
            Restored = Lines(report.Restored),
            Unsupported = Lines(report.Unsupported),
            Missing = Lines(report.Missing),
            Warnings = Lines(report.Warnings),
            Failed = Lines(report.Failed),
            Rejected = Lines(report.Rejected)
        };
    }

    /// <summary>What a save adds to an account that has its profile from an archive claim: the saved replies <see cref="Merged"/> (hunts and their details, gallery lists, competitions) and the lodge rows it lacks; one it has stays, and so do its
    /// items, wallet, skills, statistics, achievements, trophies, profile and the play since. The gallery pictures come from <see cref="State.PreparePictures"/> (no replace). Adds the audit row (mode `merge`, which the start em$ rule
    /// does not count as a restored wallet); returns the report.</summary>
    static string Merge(Db con, PlayerModel m, Report layerA, string sha, string pictures)
    {
        int extras = 0, lodges = 0;
        var wanted = m.Extras.Where(e => Merged.Any(p => e.Key.StartsWith(p, StringComparison.Ordinal))).ToList();
        foreach (var (path, body) in wanted)
        {
            Strip(body);
            if (PlayerRows.AddExtra(con, path, body)) extras++;
        }
        // a saved lodge is added (both of its rows) when the account has no lodge of its id and none of its type. When the account holds a lodge of that type, the saved one replaces it
        // (rows updated in place: the account's lodge id stays) only if that lodge has nothing placed (the empty lodge the server gave for a lodge item, which a claim without lodges leaves); else the account's stays
        static bool Placed(JsonNode? slots, string key) => slots is JsonArray a && a.OfType<JsonObject>().Any(s => s[key] is { } v && !(Py.IsNum(v) && Py.L(v) == 0));
        static bool Filled(JsonNode? node) => Placed(node?["animal_slots"], "trophy_id") || Placed(node?["weapon_slots"], "weapon_id");
        var held = con.Rows("SELECT id, node FROM lodges WHERE account_id = $a AND source IN (?, ?)", State.LodgeList, State.LodgeOne)
            .Select(r => (Id: (string)r[0], Node: JsonNode.Parse((string)r[1]))).GroupBy(r => r.Id)
            .Select(g => (Id: g.Key, Type: g.Select(r => State.LodgeTypeOf(r.Node)).FirstOrDefault(t => t is not null), Filled: g.Any(r => Filled(r.Node)), Taken: false)).ToList();
        foreach (var lodge in m.Lodges.GroupBy(l => l.Id).OrderBy(g => g.Key.Length).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var type = lodge.Select(l => State.LodgeTypeOf(l.Node)).FirstOrDefault(t => t is not null);
            if (held.Any(h => h.Id == lodge.Key)) continue;
            var same = type is null ? -1 : held.FindIndex(h => h.Type == type && !h.Taken && !h.Filled);
            if (type is not null && same < 0 && held.Any(h => h.Type == type)) continue;  // the account's lodge of that type has something placed, or was just replaced
            foreach (var l in lodge)
            {
                Strip(l.Node);
                if (same < 0) PlayerRows.AddLodge(con, l.Source, l.Id, l.Node);
                else
                {
                    var id = held[same].Id;
                    if (l.Node is JsonObject o) o["id"] = long.TryParse(id, out var number) ? number : id;
                    State.ReadableTrophyIds(l.Node);  // as PlayerRows.AddLodge stores it
                    if (con.Exec("UPDATE lodges SET node = ? WHERE account_id = $a AND source = ? AND id = ?", Py.Dumps(l.Node), l.Source, id) == 0) PlayerRows.AddLodge(con, l.Source, id, l.Node);
                }
                lodges++;
            }
            if (same >= 0) held[same] = held[same] with { Taken = true };
        }
        var text = new StringBuilder(Shown(layerA).ToText());
        text.AppendLine("account: archive claim kept, missing parts added");
        text.AppendLine($"added: saved replies {extras} of {wanted.Count}, lodge rows {lodges} of {m.Lodges.Count}");
        text.AppendLine(pictures);
        var report = text.ToString();
        PlayerRows.AddAudit(con, sha, "merge", report);
        return report;
    }

    /// <summary>Give the account (and its rows, tokens, sessions and claimed user ids) another user id, inside the caller's
    /// transaction: the foreign keys are checked at its end, when every row has moved.</summary>
    public static void Adopt(Db con, long from, long to)
    {
        con.Script("PRAGMA defer_foreign_keys = ON");
        foreach (var table in Store.PlayerTables)
            con.Exec($"UPDATE {table} SET account_id = ? WHERE account_id = $a", to);
        // the other side of a multiplayer harvest (#1041): the kills of this account a harvester's trophy shot links, and the trophy shots of others' kills this account's game took
        con.Exec("UPDATE harvest_links SET owner = ? WHERE owner = $a", to);
        con.Exec("UPDATE photos SET taker = ? WHERE taker = $a", to);
        foreach (var table in new[] { "tokens", "web_sessions", "restored_ids", "claims", "claim_lookups", "community_progress", "event_prizes", "competition_voids", "competition_prizes", "harvest_flags", "brought_harvests", "mission_rewards", "present_hunts", "present_pickups", "present_prizes", "restore_repairs", "bundle_share_payments", "crash_reports", "admin_messages", "discord_links", "discord_rewards", "bug_bounty", "referral_takebacks", "handle_history", "held_renames", "local_shots", "hit_context", "trophy_posts", "species_reports", "addon_reports", "heartbeat_marks", "start_parts" })
            con.Exec($"UPDATE {table} SET account_id = ? WHERE account_id = ?", to, from);
        con.Exec("UPDATE accounts SET id = ? WHERE id = ?", to, from);
        con.Exec("UPDATE OR IGNORE account_ips SET account_id = ? WHERE account_id = ?", to, from);  // the addresses (#1758, no foreign key); one the new id has already stays
        con.Exec("DELETE FROM account_ips WHERE account_id = ?", from);
        con.Exec("UPDATE OR IGNORE read_days SET account_id = ? WHERE account_id = ?", to, from);  // the read counts (#1761, no foreign key); a day the new id has already stays
        con.Exec("DELETE FROM read_days WHERE account_id = ?", from);
        con.Exec("UPDATE OR IGNORE devices SET account_id = ? WHERE account_id = ?", to, from);  // the launchers' device keys (#1761, no foreign key); a key the new id has already stays
        con.Exec("DELETE FROM devices WHERE account_id = ?", from);
        con.Exec("UPDATE OR IGNORE daily_link_claims SET account_id = ? WHERE account_id = ?", to, from);  // no foreign key: a row the new id has already for that link and day stays, the old id's is dropped
        con.Exec("DELETE FROM daily_link_claims WHERE account_id = ?", from);
        foreach (var (table, column) in new[] { ("referral_codes", "account_id"), ("referrals", "recruit_id"), ("referrals", "recruiter_id"), ("referral_payouts", "recruiter_id") })  // referrals (#929): the code, the entry and the recruits move with the account
            con.Exec($"UPDATE {table} SET {column} = ? WHERE {column} = ?", to, from);
        foreach (var column in new[] { "account_id", "other_id" })  // the friend edges (no foreign keys); one the new id has already stays
            con.Exec($"UPDATE OR IGNORE friends SET {column} = ? WHERE {column} = ?", to, from);
        con.Exec("DELETE FROM friends WHERE account_id = ?1 OR other_id = ?1", from);
        foreach (var column in new[] { "host_id", "banned_id" })  // the host bans (no foreign keys either)
            con.Exec($"UPDATE OR IGNORE host_bans SET {column} = ? WHERE {column} = ?", to, from);
        con.Exec("DELETE FROM host_bans WHERE host_id = ?1 OR banned_id = ?1", from);
        foreach (var (table, column) in new[] { ("private_messages", "sender"), ("private_messages", "recipient"), ("message_reports", "reporter"), ("message_reports", "sender") })  // private messages (#1545): no foreign keys either
            con.Exec($"UPDATE {table} SET {column} = ? WHERE {column} = ?", to, from);
        foreach (var column in new[] { "blocker", "blocked" })
            con.Exec($"UPDATE OR IGNORE message_blocks SET {column} = ? WHERE {column} = ?", to, from);
        con.Exec("DELETE FROM message_blocks WHERE blocker = ?1 OR blocked = ?1", from);
    }

    /// <summary>The friend edges of the restored `User_friendslist` and `Me_friends` replies: a friend, an incoming request (`requests`),
    /// an outgoing one (`pending`). A player's old user id is the account that holds that profile here (<see cref="Store.Holder"/>); each edge counts once the other player has an account here (<see cref="Store.FriendsOf"/>).</summary>
    static void Friends(Db con, long id, IReadOnlyDictionary<string, JsonNode?> extras)
    {
        static IEnumerable<JsonNode?> List(JsonNode? body, string key) => (body as JsonObject)?[key] as JsonArray ?? [];
        static long Id(JsonNode? n) => n is JsonObject o ? Id(o["id"]) : n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
        foreach (var (path, body) in extras.Where(e => e.Key.StartsWith("User_friendslist", StringComparison.Ordinal) || e.Key == "Me_friends.json"))
        {
            foreach (var f in List(body, "friends")) Store.RestoreFriendEdge(con, id, Id(f), "friend");
            foreach (var f in List(body, "requests")) Store.RestoreFriendEdge(con, Id(f), id, "request");
            foreach (var f in List(body, "pending")) Store.RestoreFriendEdge(con, id, Id(f), "request");
        }
    }

    /// <summary>The connect reply's `account` object: base (the account's own, or the recorded one for a new account) with the
    /// profile's fields and the importer's defaults, and `avatarUrl` (<see cref="State.RestoredAvatarUrl"/>). No e-mail, Facebook id or Steam id of the zip.</summary>
    static JsonObject AccountObject(JsonObject baseAccount, PlayerModel m, long id, string handle, string avatarUrl, long picture)
    {
        var a = (JsonObject)baseAccount.DeepClone();
        var p = m.Profile;
        a["handle"] = handle;
        a["user_id"] = id;
        a["account_id"] = id;
        a["hostname"] = handle.ToLowerInvariant();  // the handle's other form, never the zip's own
        a["membership"] = p.MembershipInt;
        a["gender"] = p.Gender;
        a["hunterscore"] = p.Hunterscore;
        SetAvatar(a, m.Account.Face, picture, avatarUrl);
        a["facebook_enabled"] = m.Account.FacebookEnabled;
        a["share_on_facebook"] = m.Account.ShareOnFacebook != 0;
        return a;
    }

    /// <summary>The account's own copies of the chosen avatar: `face` (a 3D face), `avatar`, `avatar_id` (the picture, where it has them) and `avatar_url`.</summary>
    static void SetAvatar(JsonObject a, long face, long picture, string avatarUrl)
    {
        a["face"] = face;
        foreach (var key in new[] { "avatar", "avatar_id" })
            if (a.ContainsKey(key)) a[key] = picture;
        a["avatar_url"] = avatarUrl;
    }

    static void Put(JsonObject o, string key, JsonNode? value)
    {
        if (value is not null) o[key] = value;
    }

    /// <summary>Drop the personal keys from every object below n; returns how many.</summary>
    static int Strip(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                var count = 0;
                foreach (var key in o.Select(p => p.Key).ToList())
                    if (Personal.Contains(key, StringComparer.OrdinalIgnoreCase))
                    {
                        o.Remove(key);
                        count++;
                    }
                    else
                        count += Strip(o[key]);
                return count;
            case JsonArray a:
                return a.Sum(Strip);
            default:
                return 0;
        }
    }

    static JsonObject Vec(Vec3I v) => new() { ["x"] = v.X, ["y"] = v.Y, ["z"] = v.Z };

    /// <summary>The zip's hunt list names a hunt the account played here, by its id and start, as a backup made on this server from this account does. A zip edited to name one passes too: that only makes a restore add less.
    /// Without one (another zip, or no hunt played before the backup) nothing proves it, and no copy is taken for one the zip holds.</summary>
    static bool MadeHere(Db con, PlayerModel m) =>
        m.Extras.Where(e => e.Key.StartsWith("Expedition_list", StringComparison.Ordinal))
            .SelectMany(e => (e.Value as JsonObject)?["expeditions"] as JsonArray ?? [])
            .Any(h => h is JsonObject o && Number(o["id"]) is { } id && Number(o["start_ts"]) is { } ts
                      && con.Scalar("SELECT 1 FROM expeditions WHERE account_id = $a AND id = ? AND CAST(start_ts AS INTEGER) = ?", id, ts) is not null);

    /// <summary>A number of a zip that fits a column, else null.</summary>
    static long? Number(JsonNode? n) => Py.IsNum(n) && Math.Abs(Py.D(n)) < 9e18 ? Py.L(n) : null;

    /// <summary>Replace the account's profile rows with the model's (inside the caller's transaction) and add the audit row; `filled` not null: replace nothing, fill what the account lacks (see <see cref="Apply"/>).
    /// returns the report.</summary>
    static string Rows(Db con, PlayerModel m, Report layerA, long id, string handle, bool replaced, string sha, string? backup, string pictures, string avatarUrl, JsonArray kit, HashSet<string>? filled, State state)
    {
        // the start em$ the account has not spent yet, until a zip's wallet replaced them once (a claim keeps the account's wallet)
        var unspentStartEm = con.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND zip_sha256 NOT LIKE 'archive:%' AND mode <> 'merge'") is null
            ? Math.Min(Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'em'") ?? 0.0, System.Globalization.CultureInfo.InvariantCulture), StartEm)
            : 0;
        // a fill (an archive claim over a restore of the account's own backup) replaces nothing: only a table with no row of the account is written, and an extra only under a path it lacks
        var empty = new[] { "profile", "wallet", "items", "skills", "statistics", "achievements", "trophies", "lodges", "loadouts" }
            .Where(t => filled is null || con.Scalar($"SELECT 1 FROM {t} WHERE account_id = $a") is null).ToHashSet();
        // the account's wallet, what it bought or got here, the trophies it won here and its skills are read before the rows are replaced: a restore without a wallet leaves the wallet, those copies and trophies are put back and no skill is lowered (#1473, #1924)
        double? Own(string currency) => con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = ?", currency) is { } v ? Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        var (ownEm, ownGm) = (Own("em"), Own("gm"));
        var archived = sha.StartsWith("archive:", StringComparison.Ordinal);
        var claim = archived && filled is null;  // a plain archive claim keeps the account's missions (#2199), and the items and trophies won or given here (#2206)
        // only in a backup proven to be made here does a copy number name one of the account's copies (#2673): the start kit's numbers are the same on every account, and other zips count their own
        HashSet<(long, long)> inZip = filled is null && MadeHere(con, m) ? m.Items.Select(i => ((long)i.Guid, (long)i.ItemId)).ToHashSet() : [];
        var bought = filled is null ? state.BoughtBefore(con, inZip) : null;
        var ownLoadouts = filled is null ? State.SavedLoadouts(con) : [];
        var wonTrophies = filled is null ? state.WonTrophies(con) : [];
        var ownSkills = filled is null ? State.SkillRows(con) : [];
        State.KeptLodges? keptLodges = null;
        var onlyReserve = filled is null && State.OnlyReserveTicked(con);  // the missions page's box (#2221): no backup holds it, so it stays the account's own
        if (filled is null) PlayerRows.ClearModel(con, keepPrizes: archived || m.Wallet is null, claim: claim, restore: true);  // a claim, or a backup without a wallet, keeps the account's wallet, so what paid into it stays recorded
        var lines = new List<string>();
        var dropped = new List<string>();
        var personal = 0;

        // profile: the zip's own Me/me reply (the wallet is its own table) under the typed fields
        var me = m.Extras.TryGetValue("Me_me.json", out var raw) && raw is JsonObject saved ? (JsonObject)saved.DeepClone() : [];
        foreach (var key in new[] { "ems", "gms", "unread_messages" })
            me.Remove(key);
        var p = m.Profile;
        me["id"] = id;
        me["handle"] = handle;
        me["hostname"] = handle.ToLowerInvariant();  // as in the account object
        me["gender"] = p.Gender;
        me["hunterscore"] = p.Hunterscore;
        me["avatar"] = avatarUrl;
        Put(me, "membershipType", p.MembershipType);
        Put(me, "uuid", p.Uuid);
        Put(me, "locale", p.Locale);
        Put(me, "timezone", p.Timezone);
        Put(me, "country", p.Country);
        Put(me, "memberSince", p.MemberSince);
        Put(me, "rank", p.Rank);
        me["user_group"] ??= p.UserGroup;
        personal += Strip(me);
        if (empty.Contains("profile")) PlayerRows.SetProfile(con, me);

        if (empty.Contains("wallet"))
        {
            // a zip with a wallet gives it (the start em$ not spent yet stay); one without (a public zip, an archive claim) leaves the account's, a new account's start gm$ and no em$
            var (em, gm) = m.Wallet is { } wallet ? (Math.Max(wallet.Em, unspentStartEm), wallet.Gm) : (ownEm ?? 0, ownGm ?? StartGm);
            PlayerRows.SetWallet(con, "em", em);
            PlayerRows.SetWallet(con, "gm", gm);
            if (m.Wallet is null) dropped.Add($"not in the zip: wallet (the account's stays: {em} em, {gm} gm)");
            else if (em > m.Wallet.Em) lines.Add($"wallet: em raised from {m.Wallet.Em} to {em}");
        }

        if (empty.Contains("items"))
        {
            // a player owns at most as many of an item as its limit: the copies in use stay (equipped, placed; not a weapon in a slot it does not fit), then the oldest (State.Excess); the rest are not restored
            var over = state.Excess(m.Items, i => i.ItemId, i => state.SlotFits(i.ItemId, i.Slot) && (i.Slot > 0 || i.Position is not null), i => i.Guid).Select(i => i.Guid).ToHashSet();
            if (over.Count > 0) lines.Add($"items over their own limit, not restored: {over.Count}");
            var misplaced = 0;  // weapons the zip holds in a slot they do not fit: they come back in the lodge
            foreach (var i in m.Items.Where(x => !over.Contains(x.Guid)))
            {
                var fits = state.SlotFits(i.ItemId, i.Slot);
                if (!fits) misplaced++;
                var metadata = (JsonObject)i.Metadata.DeepClone();
                metadata.Remove(State.POSITION);  // the zip's own metadata cannot claim a placement
                metadata.Remove(State.DIRECTION);
                if (fits && i.Position is { } pos) metadata[State.POSITION] = Vec(pos);  // a weapon that comes back in the lodge is not placed
                if (fits && i.Direction is { } dir) metadata[State.DIRECTION] = Vec(dir);
                metadata.Remove(State.RESERVE);
                if (fits && i.WebReserve is { } reserve) metadata[State.RESERVE] = reserve;
                PlayerRows.AddItem(con, i.Guid, i.ItemId, fits ? i.Slot : 0, i.Units, metadata);
                PlayerRows.MarkRestored(con, i.Guid, i.ItemId);
            }

            // the copies of items the account bought or got here come back next to the restored ones (State.KeepBought); the restored loadouts and equipped slots win
            // a refund of a dropped copy only when the restore keeps the account's wallet: a zip's wallet replaces it, money and all
            if (bought is not null) keptLodges = state.KeepBought(con, bought, m.Lodges.GroupBy(l => l.Id).Select(g => g.Select(l => State.LodgeTypeOf(l.Node)).FirstOrDefault(t => t is not null)), refund: m.Wallet is null, lines);
            if (filled is null) lines.Add(State.GotHerePutBack + (keptLodges?.GotHere ?? 0));  // also 0: `admin restore-repair` takes a restore with this line to have dropped nothing got here

            // every restore leaves at least the starting kit: each start item id the account lacks is added as a new account gets it (its slot unless taken, else the backpack)
            var last = (long)con.Scalar("SELECT COALESCE(MAX(guid), 0) FROM items WHERE account_id = $a")!;
            var added = PlayerRows.AddMissingStart(con, kit, con.Rows("SELECT item_id, slot FROM items WHERE account_id = $a").Select(r => ((long)r[0], (long)r[1])), last);
            if (added > 0) lines.Add($"start items added: {added}");
            // the kit a restore adds is marked as brought by it: the next restore replaces it and does not take it for a copy got here (State.KitCopies)
            if (added > 0 && filled is null)
                foreach (var r in con.Rows("SELECT guid, item_id FROM items WHERE account_id = $a AND guid > ?", last))
                    PlayerRows.MarkRestored(con, (long)r[0], (long)r[1]);

            // one weapon to a weapon slot and one fitting ammunition to its ammunition slot (the zip's two inventory replies can each hold one): the others go to the lodge (#1009)
            var lodged = misplaced + state.SettleEquipped(con);
            if (lodged > 0) lines.Add($"weapons and ammunition not fitting the equipped slots, put in the lodge: {lodged}");
        }

        var skills = 0;
        void SkillXp(string kind, long key, double xp)
        {
            if (!empty.Contains("skills")) return;
            PlayerRows.SetSkill(con, kind, key, xp);
            skills++;
        }
        void Skill(string kind, long key, double number) => SkillXp(kind, key, Skills.Xp(Math.Min(number, Skills.MAX_LEVEL)));  // a backup's value is at most the top level
        if (m.Skills is { } s)
        {
            // one weapon skill per weapon type: the variants a zip holds at different levels end with the highest, under the family's representative
            foreach (var (key, number) in state.OneSkillPerWeaponType(s.Weapon.Select(w => ((long)w.Key, w.Value)))) Skill("weapon", key, number);
            for (var k = 0; k < s.Tracking.Length; k++) Skill("tracking", k, s.Tracking[k]);
            for (var k = 0; k < s.Spotting.Length; k++) Skill("spotting", k, s.Spotting[k]);
        }
        else if (empty.Contains("skills"))
        {
            // no Skill/list: tracking and spotting follow the statistics' counts where there are any (Skills.Estimate), a new player's level elsewhere; the weapon skills are a new player's
            var animal = m.Stats?.UserStats["animal"] as JsonObject;
            var estimated = 0;
            for (var k = 0; k < state.SpeciesCount; k++)
            {
                var (tracking, spotting) = Skills.Estimate(animal?[k.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                SkillXp("tracking", k, tracking ?? Skills.Xp(1));
                SkillXp("spotting", k, spotting ?? Skills.Xp(1));
                estimated += (tracking is null ? 0 : 1) + (spotting is null ? 0 : 1);
            }
            dropped.Add(estimated == 0 ? SkillsNotInTheZip : SkillsNotInTheZipEstimated);
        }
        if (empty.Contains("skills"))
            state.AddAddonSkills(con);  // a Skill/list of an older game ends before the add-ons

        if (filled is null && state.KeepSkills(con, ownSkills) is > 0 and var higher)
            lines.Add($"{State.SkillsKept}{higher} higher rows of the account");

        if (m.Stats is { } st && empty.Contains("statistics"))
            PlayerRows.SetStatistics(con, st.UserStats, st.Distance, st.Duration, st.BustThroughScore, st.LaneBanditScore);
        if (empty.Contains("achievements"))
            foreach (var a in m.Achievements)
                PlayerRows.AddAchievement(con, a.Id, a.CategoryId, a.GroupId, a.Value, a.Triggers);
        foreach (var t in m.Trophies.Where(_ => empty.Contains("trophies")))
        {
            personal += Strip(t.Node);
            PlayerRows.AddTrophy(con, t.Source, t.Id, t.Node);
        }
        State.PutBackTrophies(con, wonTrophies);  // after the restored trophies: one of the same name is not given twice
        foreach (var l in m.Lodges.Where(_ => empty.Contains("lodges")))
        {
            personal += Strip(l.Node);
            PlayerRows.AddLodge(con, l.Source, l.Id, l.Node);
        }
        if (keptLodges is not null) state.KeepLodges(con, keptLodges);  // after the restored lodges and trophies: a kept lodge never holds what the restore took
        foreach (var (path, body) in m.Extras)
        {
            if (path == State.ShownList) continue;  // the server's own note of what a running game shows, no part of a save
            personal += Strip(body);
            if (filled is null) PlayerRows.SetExtra(con, path, body);
            else if (PlayerRows.AddExtra(con, path, body)) filled.Add(path);
        }
        State.EnsureMissions(con);  // the saved mission states become the account's rows (the account's own, when it has them)
        if (onlyReserve) State.TickOnlyReserve(con);
        con.Exec(Store.RestoredChallenges);  // the saved completed challenges too (a challenge the account has stays)
        var loadouts = filled is null || (filled.Contains("game_user_loadout.json") && empty.Contains("loadouts")) ? con.Exec(Store.RestoredLoadouts) : 0;  // the saved loadouts, now under this server's ids
        State.PutBackLoadouts(con, ownLoadouts, m.Items.Count(i => i.ItemId == State.LoadoutItem));
        var loadoutsAdded = State.AddMissingLoadouts(con);  // a zip with fewer loadouts than units of the loadout item, a public restore or an archive claim (no loadouts at all) still gets one empty loadout per unit

        lines.Add($"{(filled is null ? "stored" : "offered, stored only where the account had no row")}: items {m.Items.Count}, wallet 2, skills {skills}, profile 1, statistics {(m.Stats is null ? 0 : 1)}, achievements {m.Achievements.Count}, "
                  + $"trophies {m.Trophies.Count}, lodges {m.Lodges.Count}, extras {m.Extras.Count}, loadouts {loadouts}, loadouts added for the owned loadout slots {loadoutsAdded}");
        lines.Add(pictures);
        if (personal > 0) dropped.Add($"{personal} personal field(s) (e-mail, real name, address, phone) in the saved replies");
        dropped.Add("e-mail, Facebook id and the other login-only fields of the account: this server's accounts keep none");
        if (m.Identity.SteamId64 is not null) dropped.Add("the zip's Steam id: a claim, not proof; the account's Steam id is only the one the server verified");
        dropped.Add("the zip's claim hash: a per-PC key, not proof of the account");

        var text = new StringBuilder(Shown(layerA).ToText());
        text.AppendLine($"account: {(filled is not null ? "profile kept, only what it had no row for was added" : replaced ? "profile replaced" : "created")}");
        if (backup is not null) text.AppendLine($"old database copied to {Path.GetFileName(backup)}");
        foreach (var line in lines) text.AppendLine(line);
        text.AppendLine($"dropped: {dropped.Count}");
        foreach (var d in dropped) text.AppendLine("  " + d);
        var report = text.ToString();
        PlayerRows.AddAudit(con, sha, layerA.Mode, report);
        return report;
    }
}
