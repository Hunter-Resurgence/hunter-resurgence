// Archive claims: a signed-in player claims the public profile the operator's archive kept for them (docs/server.md#archive-claims, ADR 0008).
// The archived replies are restored onto the claiming account with its own user id (it never changes); below hunterscore 10,000 at once, else the operator decides.
using System.Globalization;
using Microsoft.Data.Sqlite;
using Resurgence.Restore;

namespace Resurgence.Server;

/// <summary>A lookup of an archived name: Player null when there is none (or no archive); Limited when the account used its lookups of the day;
/// NameFree when the archived handle is a plain name nobody else has, so the account could take it.</summary>
public sealed record LookupResult(ArchivedPlayer? Player, bool Limited, bool NameFree);

/// <summary>What a claim came to. Kind: restored, review (kept for the operator), refused (Message says why), unknown (no such archived name), limit, confirm (the account has played and the overwrite was not confirmed).</summary>
public sealed record ClaimOutcome(int Status, string Kind, string Message)
{
    /// <summary><see cref="Message"/> in another language, for the player's inbox; null when the message never goes there.</summary>
    public Func<string?, string>? Inbox { get; init; }

    /// <summary>An outcome whose English words are an <see cref="InboxTexts"/> message.</summary>
    public static ClaimOutcome Of(int status, string kind, string key, params object[] args) =>
        new(status, kind, InboxTexts.Say(null, key, args)) { Inbox = lang => InboxTexts.Say(lang, key, args) };
}

public sealed class Claims(State state, Archive archive, string dataDir)
{
    /// <summary>Lookups one account may make per UTC day.</summary>
    public const int LookupsPerDay = 5;
    /// <summary>An archived player with this hunterscore or more is restored only by the operator. Below it a claim is restored at once: the operator prefers an occasional wrong restore, which `admin revoke` undoes,
    /// over blocking honest players.</summary>
    public const long ReviewScore = 10000;
    /// <summary>After the account of a Steam id is deleted, its next account cannot claim for this long (docs/server.md#archive-claims).</summary>
    public const int CooldownHours = 24;

    /// <summary>Called with the text for the operator when a claim waits for review (the server sets it to the review webhook).</summary>
    public Action<string> Alert { get; init; } = _ => { };

    /// <summary>Called with the text for the sign-up webhook when a claim from the website is restored at once.</summary>
    public Action<string> Signup { get; init; } = _ => { };

    readonly Lock decide = new();  // one decision at a time (one server process, ADR 0001)

    Store Store => state.Store;

    /// <summary>Where a claim's avatar is fetched from (<see cref="PictureLinks"/>); null: none is.</summary>
    public PictureLinks? Pictures { get; set; }

    /// <summary>Is there an archive: without one every lookup is "not found" and the website hides the claim box.</summary>
    public bool Enabled => archive.Enabled;

    bool NameFree(long account, string handle) => Uploads.MayAdopt(state, handle, account);

    /// <summary>Count one lookup of the account today; false when the day's lookups are used (the count is a row, so a restart keeps it).</summary>
    bool Spend(long account)
    {
        using var con = Store.Open();
        con.Begin();
        var day = Store.Now() / 86400;
        con.Exec("DELETE FROM claim_lookups WHERE account_id = ? AND day < ?", account, day);
        if (((con.Scalar("SELECT n FROM claim_lookups WHERE account_id = ? AND day = ?", account, day) as long?) ?? 0) >= LookupsPerDay) return false;
        con.Exec("INSERT INTO claim_lookups (account_id, day, n) VALUES (?, ?, 1) ON CONFLICT (account_id, day) DO UPDATE SET n = n + 1", account, day);
        con.Commit();
        return true;
    }

    // ponytail: in memory, so a restart forgets the day's count; a table needs a schema step (claim_lookups is keyed on the account, and a sign-in has none yet)
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Day, int N)> steamLookups = new();

    /// <summary>Count one lookup of a Steam id that has no account yet (the sign-in's name page) against the same <see cref="LookupsPerDay"/> of the UTC day; false when they are used.</summary>
    public bool SpendFor(string steamId)
    {
        var day = Store.Now() / 86400;
        foreach (var gone in steamLookups.Where(e => e.Value.Day < day).Select(e => e.Key)) steamLookups.TryRemove(gone, out _);  // past days are forgotten
        return steamLookups.AddOrUpdate(steamId, (day, 1), (_, old) => old.Day == day ? (day, old.N + 1) : (day, 1)).N <= LookupsPerDay;
    }

    /// <summary>The archived player named exactly `name` (any case), counted as one of the account's lookups of the day.</summary>
    public LookupResult Lookup(long account, string name, string? ip = null)
    {
        if (!archive.Enabled) return new(null, false, false);
        if (!Spend(account)) return new(null, true, false);
        Watch(account, "claim lookup", ip);  // a counted lookup only: the ones past the day's cap are refused and not alerted
        var player = archive.Find(name);
        return new(player, false, player is not null && NameFree(account, player.Handle));
    }

    /// <summary>A held account did something (`action`: sign-in, start game, claim lookup): one line to the operator's alert channel with the account, the action, the time and the client address (null: unknown). Nothing for any other account,
    /// and nothing the player can see (docs/server.md#operator-holds).
    /// The alert goes to the review channel, which keeps it past the address and log clearing; the privacy text tells the players only that alerts stay until the operator deletes them (`Data.Keep.Text`, `Data.Delete.Records`).</summary>
    public void Watch(long account, string action, string? ip)
    {
        if (!Store.AccountHeld(account)) return;
        var at = (long)state.Clock();
        var address = ip is null ? "" : new string([.. ip.Where(c => char.IsAsciiHexDigit(c) || c is '.' or ':')]);  // a proxy's header text: only address characters
        Alert(Alerts.Text("\U0001F441", "Held account", null, ("handle", Alerts.Handle(Store.HandleOf(account) ?? "")), ("account", account), ("action", action),
            ("time", $"{DateTimeOffset.FromUnixTimeSeconds(at):u}"), ("address", address == "" ? null : $"`{address}`")));
    }

    /// <summary>The rename of a held account waits for the operator (`review list`, `review approve|reject n<request>`): the player was told it is done, as for any rename.
    /// Accepted limit (#1760, the maintainer): the player can notice that it waits, because the page still shows the old name and `formerly` stays null while the cooldown already runs.</summary>
    public bool WaitRename(long account, string handle)
    {
        if (!Store.WaitRename(account, handle, (long)state.Clock(), state.RenameCooldownDays)) return false;
        Alert(Alerts.Text("\u270F\uFE0F", "Rename waiting for review", "review list", ("account", account), ("handle", Alerts.Handle(Store.HandleOf(account) ?? "")), ("wants", Alerts.Handle(handle))));
        return true;
    }

    /// <summary>`admin hold-profile`: hold the archived player named `who` (name in any case, else user id) so that every claim of it waits for the operator. Null Player: no such archived player.</summary>
    public ArchivedPlayer? HoldProfile(string who, string? reason)
    {
        who = who.Trim();
        var player = archive.Find(who) ?? (long.TryParse(who, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? archive.Find(uid) : null);
        if (player is not null) Store.HoldProfile(player, reason);
        return player;
    }

    /// <summary>The archived player named `name`, not counted as a lookup: for the sign-up page, where there is no account yet.</summary>
    public ArchivedPlayer? Peek(string name) => archive.Find(name);

    /// <summary>The handle is an archived player's name (any case) and the account has not restored that profile (a `restored` claim of its uid, or that user id in `restored_ids`): a rename or a sign-up with it answers `taken` (#1709).
    /// Never true without an archive. `account` 0 is a sign-up, which has restored nothing.
    /// It renames nobody: an account that already holds an archived name keeps it, and `admin rename` does not ask this, so the operator has to check the archive himself.</summary>
    public bool ArchivedNameOfAnother(long account, string handle)
    {
        if (archive.UidOf(handle) is not { } uid) return false;
        using var con = Store.Open();
        return con.Scalar("SELECT 1 FROM restored_ids WHERE account_id = ?1 AND user_id = ?2 UNION ALL SELECT 1 FROM claims WHERE account_id = ?1 AND archived_uid = ?2 AND state = 'restored'", account, uid) is null;
    }

    /// <summary>The account's own claim, null when it made none.</summary>
    public sealed record OwnClaim(string State, string Handle, long Ts);

    public OwnClaim? Of(long account)
    {
        using var con = Store.Open();
        return con.Rows("SELECT state, handle, ts FROM claims WHERE account_id = ?", account).Select(r => new OwnClaim((string)r[0], (string)r[1], (long)r[2])).SingleOrDefault();
    }

    /// <summary>When the account's Steam id was banned before and the ban was lifted, as text for the operator ("2026-01-02, lifted 2026-01-05"); null when it never was, or is banned now (it could not have signed in).</summary>
    string? EarlierBan(long account)
    {
        if (Store.SteamId64(account) is not { } steam || Store.BanOf(steam) is not var (ts, lifted) || lifted is not { } l) return null;
        static string Day(long t) => DateTimeOffset.FromUnixTimeSeconds(t).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"{Day(ts)}, lifted {Day(l)}";
    }

    /// <summary>The account claims the archived player named `name` (the operator may give a user id too). One claim per account, ever. `useOldName`: take the archived handle when it is allowed and free.
    /// `byOperator`: no limit, no review, no confirmation; the account's earlier claim row, if any, is replaced.</summary>
    public ClaimOutcome Claim(long account, string name, bool useOldName, bool confirmOverwrite, bool byOperator = false, bool announce = false, string? website = null)
    {
        if (!archive.Enabled) return ClaimOutcome.Of(404, "unknown", "claim_no_archive");
        var player = archive.Find(name)
                     ?? (byOperator && long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? archive.Find(uid) : null);
        // one claim, restore or delete of the account, and one of the archived profile, at a time (#1863); `decide`, which other players' claims need, only for the decision
        var profile = player?.Uid ?? account;
        AccountGate low = state.RestoreLock(Math.Min(account, profile)), high = state.RestoreLock(Math.Max(account, profile));
        using var lower = byOperator ? low.Enter() : low.TryEnter();
        using var higher = lower is null ? null : byOperator ? high.Enter() : high.TryEnter();
        if (higher is null) return new(429, "busy", AccountBusyException.Text);  // a player's request never waits for a restore
        {
            lock (decide)
                if (Decide(account, player, useOldName, confirmOverwrite, byOperator, website) is { } outcome)
                    return outcome;
            var done = Restore(account, player!, useOldName, byOperator ? null : website);
            if (!byOperator && announce && done.Kind == "restored")
                Signup(Alerts.Text("\u2705", "Claim restored", null, ("handle", Alerts.Handle((string)Store.AccountJson(account)["handle"]!)), ("account", account),
                    ("archived handle", Alerts.Handle(player!.Handle)), ("hunterscore", player.Hunterscore), ("steam", Alerts.Steam(Store.SteamId64(account))), ("earlier ban", EarlierBan(account))));
            return done;
        }
    }

    // the answer that ends a claim before anything is restored; null: restore
    ClaimOutcome? Decide(long account, ArchivedPlayer? player, bool useOldName, bool confirmOverwrite, bool byOperator, string? website)
    {
        if (!byOperator && Of(account) is not null) return ClaimOutcome.Of(409, "refused", "claim_once");
        if (!byOperator && Store.SteamId64(account) is { } steam && Store.DeletedAt(steam) is { } gone && gone + CooldownHours * 3600L > (long)state.Clock())
            return ClaimOutcome.Of(409, "refused", "claim_cooldown", CooldownHours,
                                   DateTimeOffset.FromUnixTimeSeconds(gone + CooldownHours * 3600L).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture));
        if (player is null)  // an unknown name costs a lookup: a claim is not a way to list the archive
            return byOperator || Spend(account) ? ClaimOutcome.Of(404, "unknown", "claim_unknown") : ClaimOutcome.Of(429, "limit", "claim_limit");
        if (byOperator) return null;
        if (!confirmOverwrite && Store.Played(account))
            return new(409, "confirm", BackupRestored(account)
                ? "This account has played and restored its own backup. A claim replaces nothing of that backup: it only adds what the backup lacks; hunts, kills and photos made here stay. Confirm to go on."
                : "This account has played. A claim replaces its items, achievements, trophies and lodges; items bought or got here, trophies won here, higher skills, missions, hunts, kills and photos made here stay. Confirm to go on.");
        if (Store.ProfileHeld(player.Uid) || Store.AccountHeld(account)) return Review(account, player, useOldName, "waiting for the operator: held", website);  // a hold waits as any claim does: same status, same text, same notice; it is the operator's reason even for a score of 10,000 or more
        if (player.Hunterscore >= ReviewScore) return Review(account, player, useOldName, $"waiting for the operator: hunterscore {ReviewScore} or more", website);
        using (var con = Store.Open())
            if (con.Scalar("SELECT 1 FROM claims WHERE archived_uid = ? AND account_id <> ? AND state <> 'revoked'", player.Uid, account) is not null)
                return Review(account, player, useOldName, "waiting for the operator: already claimed by another account", website);
        return null;
    }

    /// <summary>Keep the claim for the operator: a `waiting` row, a notice for the player and an alert. Nothing is restored.</summary>
    ClaimOutcome Review(long account, ArchivedPlayer p, bool useOldName, string note, string? website)
    {
        long id;
        using (var con = Store.Open(account))
        {
            con.Begin();
            id = con.Insert("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (?, ?, ?, ?, 'waiting', ?, ?, ?)",
                            account, p.Uid, p.Handle, p.Hunterscore, Store.Now(), note, useOldName ? 0L : 1L);
            Uploads.Notify(con, lang => InboxTexts.Say(lang, "claim_waiting"), website);  // the same for a held profile or account: nothing tells them apart
            con.Commit();
        }
        // the archive's own text: Alerts.Handle keeps only plain name characters
        Alert(Alerts.Text("\U0001F4DC", "Claim waiting for review", "review list", ("claim", $"c{id}"), ("handle", Alerts.Handle(p.Handle)), ("account", account),
            ("archived id", p.Uid), ("hunterscore", p.Hunterscore), ("steam", Alerts.Steam(Store.SteamId64(account))), ("backup restored", BackupRestored(account) ? "yes, the claim adds only what the backup lacks" : null), ("earlier ban", EarlierBan(account)),
            ("held", string.Join(" and ", new[] { Store.ProfileHeld(p.Uid) ? "profile" : null, Store.AccountHeld(account) ? "account" : null }.OfType<string>()) is { Length: > 0 } held ? held : null),
            ("profile", Store.BannedTie(p.Uid))));
        return new(200, "review", "Received. An operator will check it. Nothing was restored yet.");
    }

    /// <summary>Has the account a restore of its own backup (an audit row of mode `my-account`), whose rows an approved claim must not replace.</summary>
    bool BackupRestored(long account)
    {
        using var con = Store.Open(account);
        return con.Scalar("SELECT 1 FROM restore_audit WHERE account_id = $a AND mode = 'my-account'") is not null;
    }

    /// <summary>Called after a claim has decided whether the account's own backup is restored and before it writes (a seam for the test of a backup approved in that gap).</summary>
    public Action? BeforeWrite { get; init; }

    /// <summary>The restore itself: the archived replies replace the account's profile rows, the account keeps its user id and its hunts, kills and photos, and the claim row is written in the same transaction.</summary>
    ClaimOutcome Restore(long account, ArchivedPlayer p, bool useOldName, string? website = null)
    {
        Restored read;
        try
        {
            var replies = archive.Replies(p.Uid);
            if (replies.Count == 0) return ClaimOutcome.Of(409, "refused", "claim_empty");
            read = Importer.FromReplies(p.Uid.ToString(CultureInfo.InvariantCulture), p.Handle, replies, state.Catalogue);
        }
        catch (RestoreException e)
        {
            OperatorCommand.TellError($"claim of account {account}: archived {p.Uid}: {State.Printable(e.Message, int.MaxValue, '?')}");
            return ClaimOutcome.Of(409, "refused", "claim_unrestorable");
        }
        while (true)
            try
            {
                return Write(account, p, useOldName, read, website);
            }
            catch (Restorer.FillChangedException)  // a backup was approved since Write looked (another process may approve): decide again
            {
            }
    }

    ClaimOutcome Write(long account, ArchivedPlayer p, bool useOldName, Restored read, string? website)
    {
        var current = (string)Store.AccountJson(account)["handle"]!;
        var fill = BackupRestored(account) ? new HashSet<string>() : null;  // the account's own backup was restored: the claim only adds what that left empty (checked again inside the write transaction)
        BeforeWrite?.Invoke();
        var adopt = fill is null && useOldName && NameFree(account, p.Handle);
        var handle = adopt ? p.Handle : current;
        var m = read.Model;
        string Text(string? lang) =>
            (fill is null ? InboxTexts.Say(lang, "claim_restored", m.Items.Count, m.Trophies.Count, m.Lodges.Count) : InboxTexts.Say(lang, "claim_added"))
            + " " + InboxTexts.Say(lang, "claim_id_unchanged", handle)
            + (fill is null && useOldName && !adopt ? " " + InboxTexts.Say(lang, "claim_old_name_unused") : "");
        // the player's own avatar, when the archive holds no picture of it, is fetched now as an upload's gallery links are (a claim has no zip, so the fetched picture is a temporary zip)
        string? links = Path.Combine(dataDir, $"claim-{account}.pictures");
        try
        {
            // one picture, 15 s at most
            if (Pictures is null || state.UploadedAvatarLink(read) is not { } avatar || Pictures.Fetch([avatar], links).GetAwaiter().GetResult() == 0) links = null;
            Restorer.Apply(state, null, "archive:" + p.Uid.ToString(CultureInfo.InvariantCulture), read, account, account, handle, exists: true, backupDatabase: false, dataDir, con =>
            {
                con.Exec("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, decided_ts, note, keep_handle) VALUES (?1, ?2, ?3, ?4, 'restored', ?5, ?5, '', ?6) "
                         + "ON CONFLICT (account_id) DO UPDATE SET archived_uid = ?2, handle = ?3, hunterscore = ?4, state = 'restored', decided_ts = ?5, note = '', keep_handle = ?6",
                         account, p.Uid, p.Handle, p.Hunterscore, Store.Now(), useOldName ? 0L : 1L);
                Uploads.Notify(con, Text, website);
            }, links, fill: fill, checkFill: true);
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19)  // the name was taken between the check and the write
        {
            return ClaimOutcome.Of(409, "refused", "claim_name_taken");
        }
        catch (RestoreException e)  // refused before anything was written (a lodge id of the server's range): as a profile the reader refuses
        {
            OperatorCommand.TellError($"claim of account {account}: archived {p.Uid}: {State.Printable(e.Message, int.MaxValue, '?')}");
            return ClaimOutcome.Of(409, "refused", "claim_unrestorable");
        }
        finally
        {
            File.Delete(Path.Combine(dataDir, $"claim-{account}.pictures"));
        }
        return new(200, "restored", Text(null));
    }

    /// <summary>A claim waiting for the operator. BackupRestored: the account has a restore of its own backup. EarlierBan: when the claiming Steam id was banned before and the ban was lifted (null: never).
    /// BannedTie: what ties the claimed profile to a banned account (<see cref="Holds.BannedTie"/>).</summary>
    public sealed record Pending(long Id, long Account, long Uid, string Handle, long Hunterscore, long Ts, string Note, bool KeepHandle, bool BackupRestored, string? EarlierBan = null, string? BannedTie = null);

    /// <summary>The waiting claims, oldest first (one when `id` is given). BackupRestored: the account has a restore of its own backup, which the claim will not replace.</summary>
    public List<Pending> Waiting(long? id = null)
    {
        using var con = Store.Open();
        var rows = con.Rows("SELECT id, account_id, archived_uid, handle, hunterscore, ts, note, keep_handle FROM claims WHERE state = 'waiting' AND (?1 IS NULL OR id = ?1) ORDER BY id", id);
        return rows.Select(r => new Pending((long)r[0], (long)r[1], (long)r[2], (string)r[3], (long)r[4], (long)r[5], (string)r[6], (long)r[7] != 0, BackupRestored((long)r[1]), EarlierBan((long)r[1]), Store.BannedTie((long)r[2]))).ToList();
    }

    /// <summary>The operator's approve of a waiting claim: the same restore as an automatic one. `keepHandle`: the account keeps its own name whatever the player chose. Status 404: no such waiting claim.</summary>
    public ClaimOutcome Approve(long id, bool keepHandle = false)
    {
        if (Waiting(id).SingleOrDefault() is not { } seen) return new(404, "unknown", $"No waiting claim c{id}.");
        using var lower = state.RestoreLock(Math.Min(seen.Account, seen.Uid)).Enter();
        using var higher = state.RestoreLock(Math.Max(seen.Account, seen.Uid)).Enter();
        {
            Pending row;
            lock (decide)
            {
                if (Waiting(id).SingleOrDefault() is not { } found) return new(404, "unknown", $"No waiting claim c{id}.");  // decided since it was read
                row = found;
            }
            if (!archive.Enabled) return new(409, "refused", "There is no archive on this server.");
            return Restore(row.Account, new(row.Uid, row.Handle, row.Hunterscore, 0, 0, 0, false, false, false), !keepHandle && !row.KeepHandle);
        }
    }

    /// <summary>The operator's reject: the claim is kept as `rejected` with the reason (may be empty), which the player gets in the inbox. False: no such waiting claim.</summary>
    public bool Reject(long id, string? reason = null)
    {
        if (Waiting(id).SingleOrDefault() is not { } seen) return false;
        using var one = state.RestoreLock(seen.Account).Enter();  // not while an approval restores the claim
        lock (decide)
        {
            if (Waiting(id).SingleOrDefault() is not { } row) return false;
            reason = reason?.Trim() ?? "";
            using var con = Store.Open(row.Account);
            con.Begin();
            con.Exec("UPDATE claims SET state = 'rejected', decided_ts = ?, note = ? WHERE id = ?", Store.Now(), reason, id);
            Uploads.Notify(con, lang => reason == "" ? InboxTexts.Say(lang, "claim_rejected") : InboxTexts.Say(lang, "claim_rejected_reason", reason));
            con.Commit();
            return true;
        }
    }

    /// <summary>What <see cref="Revoke"/> found or did. Status 200 (not refused), 404 (no such account) or 409 (refused: Message says why). Applied: the database was written. Counts: what the revoke removes, one entry per kind:
    /// the rows of each profile table (items, purchases, wallet (only when a backup zip, which replaces the wallet, or `delete` is concerned), skills, profile, statistics, achievements, trophies, lodges, extras (saved replies), loadouts, missions, mission_prefs, challenges),
    /// gallery (restored pictures), restoredFiles (the picture, kill, image and avatar files they leave on disk), friends (edges), restoredIds, restoreAudit, uploadResults, keptZips (kept for the operator, not removed);
    /// what the account did since the earliest restore (huntsSinceRestore, eventsSinceRestore, walletChangesSinceRestore); ownBackups (restores of a backup zip, which a claim's revoke takes back too);
    /// with `delete` also what goes with the account (hunts, harvests, kills, photos taken here). Present whenever the account has a restore, also for a refusal and a dry run.</summary>
    public sealed record Revocation(int Status, bool Applied, string Message, Dictionary<string, long> Counts);

    /// <summary>The operator's revoke of a wrong restore (an archive claim or a restored backup zip): the account starts over with the starting profile, and the archived profile (and the zip's user id) is free again;
    /// or, with `delete`, the account is deleted at once (`uploads`). Nothing is written without `apply`. Refused (409) without `force`: the account has played since its earliest restore (hunts, events, wallet changes),
    /// or it restored a backup zip as well as a claim (the revoke takes both back; a claim over its own backup only filled what that left empty, so the two cannot be told apart).
    /// Without `delete`: the profile rows, the restored gallery and the account's friend edges (the restore's cannot be told from the others) go, the start kit, skills and, when a backup zip was restored, the wallet are written as for a new account
    /// (a claim never replaced the wallet: the account keeps its own), the restore records and `restored_ids` rows go, the claim row becomes `revoked` with the reason, the player gets the reason in the inbox, and a name the restore gave the account
    /// (the archived handle) is replaced by `user-&lt;id&gt;`. Hunts, kills and the photos taken here stay (the gallery pictures with `saved` set, imported trophy shots included, go), and the zips kept under restores/. The play is counted again inside the write transaction, so a hunt that starts in between is not lost without `force`.
    /// The boards read the `bests` table, which the same transaction makes again. A backup zip that gave the account its user id is not undone here: Status 409, `delete` it.
    /// The kept zips stay because the real owner's backup is theirs to restore onto the right account. Achievements the preview lists may come back at once: the server awards again those the hunts made here reach.</summary>
    public Revocation Revoke(long account, bool delete, bool force, bool apply, string? reason, Uploads uploads)
    {
        reason = reason?.Trim() ?? "";
        using var one = state.RestoreLock(account).Enter();  // not `decide`: a delete and the files of a revoke call the picture store, and other players' claims must not wait for that
        {
            if (!Store.AccountExists(account)) return new(404, false, $"No account {account}.", new());
            if (!delete && Store.DeletePending(account)) return new(409, false, "This account is being deleted.", new());
            OwnClaim? claim;
            List<(long Uid, long Ts)> ids;
            using (var con = Store.Open())
            {
                claim = con.Rows("SELECT state, handle, COALESCE(decided_ts, ts) FROM claims WHERE account_id = ?", account).Select(r => new OwnClaim((string)r[0], (string)r[1], (long)r[2])).SingleOrDefault();
                ids = [.. con.Rows("SELECT user_id, ts FROM restored_ids WHERE account_id = ?", account).Select(r => ((long)r[0], (long)r[1]))];
            }
            List<(long Ts, bool Zip)> audit;  // Zip: a backup zip's restore (not an archive claim, not a later merge of the claim's profile)
            List<string> given;  // the names a restore gave the account: the claim's archived handle and the handle of each restored backup that was taken
            using (var mine = Store.Open(account))
            {
                audit = [.. mine.Rows("SELECT ts, zip_sha256, mode FROM restore_audit WHERE account_id = $a").Select(r => ((long)r[0], !((string)r[1]).StartsWith("archive:", StringComparison.Ordinal) && (string)r[2] != "merge"))];
                given = [.. mine.Rows("SELECT handle FROM upload_results WHERE account_id = $a AND kind = 'restored' AND handle_kept = 0").Select(r => (string)r[0])];
            }
            var restoredClaim = claim is { State: "restored" };
            var zipRestored = ids.Count > 0 || audit.Any(a => a.Zip);
            if (!restoredClaim && !zipRestored)
                return new(409, false, claim is { State: "revoked" } ? "The restore of this account was revoked already." : "This account has no restore to revoke.", new());
            if (!delete && ids.Any(i => i.Uid == account))
                return new(409, false, $"The user id {account} of this account is the one a backup restored onto it, so it cannot be freed: delete the account (--delete) instead.", new());
            var since = new[] { restoredClaim ? claim!.Ts : long.MaxValue }.Concat(ids.Select(i => i.Ts)).Concat(audit.Select(a => a.Ts)).Min();  // the earliest: the revoke takes back every restore
            var handle = Store.HandleOf(account)!;
            var counts = new Dictionary<string, long>();
            using (var mine = Store.Open(account))
            {
                long N(string sql, params object[] args) => (long)mine.Scalar(sql, args)!;
                foreach (var table in PlayerRows.ModelTables.Where(t => t != "wallet"))
                    counts[table] = N($"SELECT COUNT(*) FROM {table} WHERE account_id = $a");
                if (zipRestored || delete) counts["wallet"] = N("SELECT COUNT(*) FROM wallet WHERE account_id = $a");
                counts["gallery"] = N("SELECT COUNT(*) FROM photos WHERE account_id = $a AND saved IS NOT NULL");
                try
                {
                    counts["restoredFiles"] = state.RestoredFiles(mine, account);  // lists the picture store
                }
                catch (Exception e)
                {
                    return new(500, false, $"The pictures of account {account} could not be listed, so nothing was changed: {e.Message}", counts);
                }
                counts["friends"] = N("SELECT COUNT(*) FROM friends WHERE account_id = ?1 OR other_id = ?1", account);
                counts["restoredIds"] = ids.Count;
                counts["restoreAudit"] = audit.Count;
                counts["uploadResults"] = N("SELECT COUNT(*) FROM upload_results WHERE account_id = $a AND kind = 'restored'");
                var zips = Path.Combine(dataDir, "restores", account.ToString(CultureInfo.InvariantCulture));
                counts["keptZips"] = Directory.Exists(zips) ? Directory.GetFiles(zips).Length : 0;
                counts["ownBackups"] = audit.Count(a => a.Zip);
                foreach (var (k, v) in Played(mine, since)) counts[k] = v;
                if (delete)
                {
                    counts["hunts"] = N("SELECT COUNT(*) FROM expeditions WHERE account_id = $a");
                    counts["harvests"] = N("SELECT COUNT(*) FROM harvests WHERE account_id = $a");
                    counts["kills"] = N("SELECT COUNT(*) FROM kills WHERE account_id = $a");
                    counts["photos"] = N("SELECT COUNT(*) FROM photos WHERE account_id = $a AND saved IS NULL");
                }
            }
            if (restoredClaim) given.Add(claim!.Handle);
            var named = given.Contains(handle, StringComparer.OrdinalIgnoreCase) ? $"user-{account}" : handle;
            if (named != handle && Store.AccountByHandle(named) is not null) named += $"-{Store.Now()}";
            var because = new List<string>();
            if (Played(counts) > 0) because.Add($"the account has played since the restore ({counts["huntsSinceRestore"]} hunts, {counts["eventsSinceRestore"]} events, {counts["walletChangesSinceRestore"]} wallet changes)");
            if (restoredClaim && zipRestored) because.Add($"it restored a backup of its own as well as the claim ({audit.Count(a => a.Zip)}), and the revoke takes both back");
            if (because.Count > 0 && !force)
                return new(409, false, $"Refused: {string.Join("; ", because)}. Add --force to revoke anyway and lose what the counts show.", counts);
            if (!apply)
                return new(200, false, delete
                    ? "Dry run: nothing was written. Add --apply to delete the account (and with it its hunts, harvests, kills and photos, as counted)."
                    : "Dry run: nothing was written. Add --apply to reset the account to the starting profile: the rows counted are removed, the start kit, skills and statistics of a new account are written"
                      + (zipRestored ? ", the wallet is the start's" : ", the wallet is kept as it is") + ", its avatar and gender are a new account's, the restored files are deleted, the restore records and the account's friend edges go, "
                      + $"the claim is set to revoked{(named != handle ? $" and the account is renamed {named}" : "")}; the gallery pictures that came with the restore or that an operator imported (trophy shots with no kill) go with its files; hunts, kills and the photos taken here stay.", counts);
            if (delete)
            {
                bool picturesGone;
                try
                {
                    picturesGone = uploads.Delete(account);
                }
                catch (DeleteRefusedException e)  // logged by Uploads: the account stays
                {
                    return new(500, false, e.Message, counts);
                }
                return new(200, true, $"Deleted account {account}. Its Steam id can claim again after {CooldownHours} hours."
                                      + (picturesGone ? "" : $" WARNING: its pictures could not all be removed from the store: delete the objects under photos/{account}/ and photos/-{account}/ by hand."), counts);
            }
            string Text(string? lang) => InboxTexts.Say(lang, "claim_revoked")
                + (named != handle ? " " + InboxTexts.Say(lang, "claim_revoked_name", named) : "") + (reason == "" ? "" : " " + InboxTexts.Say(lang, "claim_revoked_reason", reason));
            State.Unpacking pictures;
            using (var con = Store.Open(account))
            {
                con.Begin();  // the write lock: the play is counted again under it, as the command line does not share the server's lock
                if (!force && Played(con, since).Values.Sum() > 0)
                {
                    foreach (var (k, v) in Played(con, since)) counts[k] = v;
                    con.Rollback();
                    return new(409, false, $"Refused: the account has played since the restore ({counts["huntsSinceRestore"]} hunts, {counts["eventsSinceRestore"]} events, {counts["walletChangesSinceRestore"]} wallet changes). Add --force to revoke anyway and lose what the counts show.", counts);
                }
                var before = State.ScoreOf(con, account);
                state.ResetToStart(con, account, named, keepWallet: !zipRestored);
                pictures = state.DropRestoredPictures(con);
                con.Exec("DELETE FROM restore_audit WHERE account_id = $a");
                con.Exec("DELETE FROM upload_results WHERE account_id = $a AND kind = 'restored'");
                con.Exec("DELETE FROM restored_ids WHERE account_id = ?", account);
                con.Exec("DELETE FROM imported_ids WHERE account_id = ?", account);
                con.Exec("DELETE FROM friends WHERE account_id = ?1 OR other_id = ?1", account);
                con.Exec("UPDATE claims SET state = 'revoked', decided_ts = ?, note = ? WHERE account_id = ? AND state = 'restored'", Store.Now(), reason, account);
                Uploads.Notify(con, Text);
                Aggregates.Rebuild(con, account);
                state.HunterscoreIn(con, account, true, before);
                con.Commit();
            }
            var cleanup = state.Unpack(account, null, null, pictures);  // a card sweep that fails is a warning below: the revoke is committed and its files are gone
            if (state.Online) state.BackfillLodges(account);
            return new(200, true, (cleanup is null ? "" : $"WARNING: {cleanup} ") + $"Revoked: account {account} is back to the starting profile"
                                  + (restoredClaim ? $" and the archived profile {State.Printable(claim!.Handle, int.MaxValue, '?')} is free" : "") + (ids.Count > 0 ? $", user id {string.Join(", ", ids.Select(i => i.Uid))} is free" : "") + ".", counts);
        }
    }

    static long Played(Dictionary<string, long> counts) => counts["huntsSinceRestore"] + counts["eventsSinceRestore"] + counts["walletChangesSinceRestore"];

    /// <summary>What the account did since `since` (a restore): hunts started, events received and wallet changes, on the account's own Db.</summary>
    static Dictionary<string, long> Played(Db mine, long since) => new()
    {
        ["huntsSinceRestore"] = (long)mine.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a AND start_ts >= ?", since)!,
        ["eventsSinceRestore"] = (long)mine.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a AND ts >= ?", since)!,
        ["walletChangesSinceRestore"] = (long)mine.Scalar("SELECT COUNT(*) FROM wallet_log WHERE account_id = $a AND ts >= ? AND summary <> ? AND summary NOT LIKE ? AND summary NOT LIKE ?", since, State.GrantSummary, State.REFUNDED + "%", State.PRICE_REFUND + "%")!,  // the restore's own refunds, a price refund and an admin grant's record are no play
    };
}
