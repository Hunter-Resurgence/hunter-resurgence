// The operator's holds (docs/server.md#operator-holds): a held archived profile has every claim wait for the operator; a held account (by its Steam id, like a ban) has its claims, renames and uploads wait
// and posts an alert for each sign-in, start, claim lookup and hunt (HoldReport.cs). A hold watches and delays, it never refuses or bans. Set by `admin hold-profile` / `hold-account`, listed by `review list` and `admin hold --list`.
// A ban also holds the banned account's archived profiles, and its unban releases exactly those.
using System.Globalization;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

// A held profile or account looks to the player like any waiting item: the same reply, inbox notice and `waiting` state as a claim of 10,000 or more. Only the operator's alert and `review list` say `held`.
// A new route that treats a held account differently must keep this.
public static class Holds
{
    // held_profiles: the archived uids whose claims wait. held_accounts: the Steam ids watched (not tied to an account row, so a delete of the account or a new account of the same Steam id stays held, as banned_steam).
    // imported_ids: the zip's user id of an `import backup` onto an account with another one, which writes no `restored_ids` row: a ban holds that profile too. An older server ignores it; the cascades keep it right there.
    // held_renames: the rename of a held account, waiting for the operator. `id` is the request's own number (never reused: the operator decides that exact request); one request per account while it waits
    // (the wait counts as the account's last own rename: the cooldown). No foreign key, like handle_history: DeleteAccount drops the row and Restorer.Adopt moves it. Every start, guarded by IF NOT EXISTS (Store.Version unchanged).
    // held_notes: the operator's dated notes on a held account, part of the hold record: kept by Steam id through a delete, removed by the unhold. A note belongs to one hold: its `hold` is that hold's `note_hold`
    // (set with the first note; an older server's hold has none, so the notes of a hold it lifted are never a later one's).
    const string Tables = """
        CREATE TABLE IF NOT EXISTS held_profiles (archived_uid INTEGER PRIMARY KEY, handle TEXT NOT NULL, ts INTEGER NOT NULL, reason TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS held_accounts (steam_id64 TEXT PRIMARY KEY, ts INTEGER NOT NULL, reason TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS imported_ids (user_id INTEGER NOT NULL, account_id INTEGER NOT NULL REFERENCES accounts (id) ON DELETE CASCADE ON UPDATE CASCADE, ts INTEGER NOT NULL, PRIMARY KEY (user_id, account_id)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS held_renames (id INTEGER PRIMARY KEY AUTOINCREMENT, account_id INTEGER NOT NULL UNIQUE, handle TEXT NOT NULL, ts INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS held_notes (id INTEGER PRIMARY KEY, steam_id64 TEXT NOT NULL, hold INTEGER NOT NULL, ts INTEGER NOT NULL, note TEXT NOT NULL);
        """;

    public const int MaxReason = 200, MaxNote = 500;

    /// <summary>At every start: make the tables, and turn the hand-written placeholder rows of `claims` (state `held`, written before the holds existed) into profile holds and delete them.
    /// A real claim is never in that state, so the check is the state alone; a second run finds none.</summary>
    // A rollback to an older image lifts the profile holds made from placeholder rows (it does not know `held_profiles`, and the rows are gone): the start's log line is the only record of the account id.
    public static void Migrate(Db con)
    {
        con.Script(Tables);
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('handle_history') WHERE name = 'asked_ts'")! == 0)
            // Two different starts for one rename: the old handle is reserved `rename_cooldown_days` from `ts` (the approval), the player's cooldown runs from `asked_ts` (his request).
            con.Script("ALTER TABLE handle_history ADD COLUMN asked_ts INTEGER");  // additive, an older server ignores it: when the player asked for a rename the operator approved later (`ts` is when the name changed)
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('expeditions') WHERE name = 'held_reported'")! == 0)
            con.Script("ALTER TABLE expeditions ADD COLUMN held_reported REAL");  // additive too, the hunt lines of held accounts (State.ReportHeldHunts): 0 not posted, else the end the posted line had; NULL never to be posted
        // the hunts open at this start end after it: they are reported. Every other NULL ended before the column, or an older server made the hunt (one a late heartbeat reopens is set then, State.Heartbeat)
        con.Script("UPDATE expeditions SET held_reported = 0 WHERE end_ts IS NULL AND held_reported IS NULL");
        if ((long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('held_accounts') WHERE name = 'note_hold'")! == 0)
            con.Script("ALTER TABLE held_accounts ADD COLUMN note_hold INTEGER");
        con.Script("DELETE FROM held_notes WHERE NOT EXISTS (SELECT 1 FROM held_accounts h WHERE h.steam_id64 = held_notes.steam_id64 AND h.note_hold = held_notes.hold)");  // of a hold an older server lifted
        foreach (var r in con.Rows("SELECT account_id, archived_uid, handle FROM claims WHERE state = 'held' ORDER BY id"))  // one line each: the account id of a placeholder is lost with the row
            Console.WriteLine($"holds: placeholder claim of account {r[0]} became a hold of archived profile {r[1]} ({r[2]})");
        con.Script("""
            INSERT OR IGNORE INTO held_profiles (archived_uid, handle, ts, reason) SELECT archived_uid, handle, ts, COALESCE(NULLIF(note, ''), 'placeholder claim') FROM claims WHERE state = 'held';
            DELETE FROM claims WHERE state = 'held';
            """);
    }

    public sealed record Profile(long Uid, string Handle);

    /// <summary>What a ban did about the banned account's archived profiles. NameOnly: an archived profile of the account's name that nothing else ties to it, left to the operator. Error: why profiles may be missing from the lists.</summary>
    public sealed record BanHeld(List<Profile> Held, List<Profile> AlreadyHeld, List<Profile> NameOnly, string? Error = null);

    // The reason of a ban's hold, which is how `unban` knows it: one part per ban that holds the profile, each naming its Steam id, which still tells them apart after an account was deleted.
    // The operator's hand-written form, `banned account <id> <name>`, is a part too. A reason with anything else is the operator's own: never changed.
    // `; restored`: set when the account is deleted, whose rows then prove nothing any more (KeepThroughDelete).
    static string BanReason(long account, string steam, bool restored = false) => $"banned account {account} (Steam {steam}{(restored ? "; restored" : "")})";

    static readonly Regex Part = new(@"\Abanned account (?<account>\d+) (?:\(Steam (?<steam>[^;)]+)(?<restored>; restored)?\)|[A-Za-z0-9_-]+)\z");

    /// <summary>The ban parts of a hold's reason; null when the reason is the operator's own.</summary>
    static List<Match>? Parts(string reason) => reason.Split(", ").Select(p => Part.Match(p)).ToList() is var parts && parts.TrueForAll(p => p.Success) ? parts : null;

    /// <summary>Inside the ban's transaction: hold the archived profiles that belong to the banned account — its restored or waiting claim's, the one of its own user id, and those of backup zips restored onto it. A profile held already
    /// keeps its reason; a hold of another ban takes this one beside it. A failure leaves the ban as it is and is told in <see cref="BanHeld.Error"/>.</summary>
    public static BanHeld HoldForBan(Db con, Archive? archive, long account, string steam, long at)
    {
        var done = new BanHeld([], [], []);
        var found = new SortedDictionary<long, string>();
        string? unread = null;
        Profile? named = null;
        try
        {
            foreach (var r in con.Rows("SELECT archived_uid, handle FROM claims WHERE account_id = ? AND state IN ('restored', 'waiting')", account)) found[(long)r[0]] = (string)r[1];
            if (archive is { Enabled: true })
            {
                foreach (var uid in con.Rows("SELECT ?1 UNION SELECT user_id FROM restored_ids WHERE account_id = ?1 UNION SELECT user_id FROM imported_ids WHERE account_id = ?1", account).Select(r => (long)r[0]))
                    if (!found.ContainsKey(uid) && archive.HandleOf(uid) is { } handle) found[uid] = handle;
                if (con.Scalar("SELECT handle FROM accounts WHERE id = ?", account) is string name && archive.UidOf(name) is { } same && !found.ContainsKey(same)
                    && con.Scalar("SELECT 1 FROM held_profiles WHERE archived_uid = ?", same) is null)
                    named = new(same, archive.HandleOf(same)!);
            }
        }
        catch (Exception e)  // what was found before it is still held
        {
            Console.WriteLine($"holds: finding the profiles of banned account {account} failed: {e.Message}");
            unread = e.Message;
        }
        var unwritten = Guarded(con, $"holding the profiles of banned account {account}", () =>
        {
            foreach (var (uid, handle) in found)
            {
                var added = con.Exec("INSERT OR IGNORE INTO held_profiles (archived_uid, handle, ts, reason) VALUES (?, ?, ?, ?)", uid, handle, at, BanReason(account, steam)) > 0;
                (added ? done.Held : done.AlreadyHeld).Add(new(uid, handle));
                if (!added && con.Scalar("SELECT reason FROM held_profiles WHERE archived_uid = ?", uid) is string reason && Parts(reason) is { } parts && !parts.Exists(p => p.Groups["steam"].Value == steam))
                    con.Exec("UPDATE held_profiles SET reason = ?2 WHERE archived_uid = ?1", uid, $"{reason}, {BanReason(account, steam)}");
            }
        });
        if (unwritten is not null) return new([], [], [], unwritten);
        if (named is not null) done.NameOnly.Add(named);
        return done with { Error = unread };
    }

    /// <summary>Inside the unban's transaction, after the ban is lifted: take the part of this Steam id, and the hand-written one of its account, out of the holds' reasons, and release a hold that no ban has a part in.
    /// A profile that another banned account's claim, user id or restored zip ties to it stays held under that account. Returns the released profiles and why some may be left.</summary>
    public static (List<Profile> Released, string? Error) ReleaseForUnban(Db con, string steam, long? account)
    {
        List<Profile> released = [];
        var failed = Guarded(con, "releasing the profiles of an unbanned account", () =>
        {
            foreach (var r in con.Rows("SELECT archived_uid, handle, reason FROM held_profiles ORDER BY archived_uid"))
            {
                var uid = (long)r[0];
                if (Parts((string)r[2]) is not { } parts) continue;
                var rest = parts.Where(p => p.Groups["steam"] is { Success: true } s
                    ? s.Value != steam && con.Scalar("SELECT 1 FROM banned_steam WHERE steam_id64 = ? AND lifted_ts IS NULL", s.Value) is not null  // an older server's unban leaves its part
                    : p.Groups["account"].Value != account?.ToString(CultureInfo.InvariantCulture)).Select(p => p.Value).ToList();
                if (rest.Count == parts.Count) continue;
                if (rest.Count == 0 && Ties(con, uid) is [var other, ..]) rest.Add(BanReason(other.Account, other.Steam));
                if (rest.Count > 0) con.Exec("UPDATE held_profiles SET reason = ?2 WHERE archived_uid = ?1", uid, string.Join(", ", rest));
                else
                {
                    con.Exec("DELETE FROM held_profiles WHERE archived_uid = ?", uid);
                    released.Add(new(uid, (string)r[1]));
                }
            }
        });
        return failed is null ? (released, null) : ([], failed);
    }

    /// <summary>Inside the transaction that deletes an account, before its rows go: the holds a banned account's ban has a part in keep its Steam id and whether it had restored the profile, for
    /// <see cref="BannedTie"/> and `unban`. A hand-written part takes the ban's form. A failure never stops the delete.</summary>
    public static void KeepThroughDelete(Db con, long account) => Guarded(con, $"keeping the profile holds of deleted account {account}", () =>
    {
        if (con.Scalar("SELECT a.steam_id64 FROM accounts a JOIN banned_steam b ON b.steam_id64 = a.steam_id64 AND b.lifted_ts IS NULL WHERE a.id = ?", account) is not string steam) return;
        var number = account.ToString(CultureInfo.InvariantCulture);
        foreach (var r in con.Rows("SELECT archived_uid, reason FROM held_profiles"))
        {
            var uid = (long)r[0];
            if (Parts((string)r[1]) is not { } parts || !parts.Exists(p => p.Groups["account"].Value == number)) continue;
            var restored = Ties(con, uid).Exists(t => t.Account == account && t.Checked);
            var reason = string.Join(", ", parts.Select(p => p.Groups["account"].Value == number ? BanReason(account, steam, restored) : p.Value).Distinct());
            con.Exec("UPDATE held_profiles SET reason = ?2 WHERE archived_uid = ?1", uid, reason);
        }
    });

    /// <summary>What ties the archived profile to a banned account, in words for the operator only; null when no ban that stands does. A lifted ban, a rejected claim and a revoked restore tie nothing.
    /// A deleted account is known by its part of the hold's reason, while the ban of its Steam id stands. An account that is not banned and holds the profile is named first.</summary>
    public static string? BannedTie(this Store store, long uid)
    {
        using var con = store.Open();
        var ties = Ties(con, uid);
        var deleted = con.Scalar("SELECT reason FROM held_profiles WHERE archived_uid = ?", uid) is string reason && Parts(reason) is { } parts
            ? parts.Where(p => p.Groups["steam"] is { Success: true } s && con.Scalar("SELECT 1 FROM banned_steam b WHERE b.steam_id64 = ?1 AND b.lifted_ts IS NULL"
                    + " AND NOT EXISTS (SELECT 1 FROM accounts WHERE steam_id64 = ?1)", s.Value) is not null)
                .OrderByDescending(p => p.Groups["restored"].Success).FirstOrDefault()
            : null;
        var banned = ties is [{ Checked: true } proven, ..] ? $"restored by banned account {proven.Account}"
            : deleted?.Groups["restored"].Success == true ? $"restored by banned account {deleted.Groups["account"].Value} (deleted)"
            : ties.Count > 0 ? $"claimed by banned account {ties[0].Account}, not checked"
            : deleted is not null ? $"held since the ban of account {deleted.Groups["account"].Value}"
            : null;
        if (banned is null || Store.Holder(con, uid) is not { } holder) return banned;
        return ties.Exists(t => t.Account == holder) ? $"restored by banned account {holder}" : $"restored by account {holder}, which is not banned; {banned}";
    }

    // the banned accounts tied to the profile, those with more than an unchecked (waiting) claim first
    static List<(long Account, string Steam, bool Checked)> Ties(Db con, long uid) =>
        [.. con.Rows("SELECT a.id, a.steam_id64, MAX(t.checked) FROM (SELECT ?1 AS account, 1 AS checked"
                     + " UNION ALL SELECT account_id, state = 'restored' FROM claims WHERE archived_uid = ?1 AND state IN ('restored', 'waiting')"
                     + " UNION ALL SELECT account_id, 1 FROM restored_ids WHERE user_id = ?1 UNION ALL SELECT account_id, 1 FROM imported_ids WHERE user_id = ?1) t"
                     + " JOIN accounts a ON a.id = t.account JOIN banned_steam b ON b.steam_id64 = a.steam_id64 AND b.lifted_ts IS NULL GROUP BY a.id ORDER BY 3 DESC, a.id", uid)
            .Select(r => ((long)r[0], (string)r[1], (long)r[2] != 0))];

    // a hold never stops a ban or its lift: a failure undoes only its own writes and is told
    static string? Guarded(Db con, string what, Action work)
    {
        con.Exec("SAVEPOINT ban_holds");
        try
        {
            work();
            con.Exec("RELEASE ban_holds");
            return null;
        }
        catch (Exception e)
        {
            con.Exec("ROLLBACK TO ban_holds");
            con.Exec("RELEASE ban_holds");
            Console.WriteLine($"holds: {what} failed: {e.Message}");
            return e.Message;
        }
    }

    public static bool ProfileHeld(this Store store, long uid)
    {
        using var con = store.Open();
        return con.Scalar("SELECT 1 FROM held_profiles WHERE archived_uid = ?", uid) is not null;
    }

    /// <summary>Is the account's Steam id held (by the Steam id, so a new account of it is held too).</summary>
    public static bool AccountHeld(this Store store, long account)
    {
        using var con = store.Open();
        return con.AccountHeld(account);
    }

    /// <summary>As <see cref="AccountHeld"/>, inside the caller's transaction.</summary>
    internal static bool AccountHeld(this Db con, long account) => con.Scalar("SELECT 1 FROM accounts a JOIN held_accounts h ON h.steam_id64 = a.steam_id64 WHERE a.id = ?", account) is not null;

    internal static string Cut(string? reason, int max = MaxReason)
    {
        var r = (reason ?? "").Trim();
        return r.Length > max ? r[..max] : r;
    }

    /// <summary>`admin hold-note`: append a dated note to the hold of the Steam id, on one line. False: it is not held, nothing was written.</summary>
    public static bool AddHoldNote(this Store store, string steam, string note)
    {
        using var con = store.Open();
        con.Begin();
        var added = con.Exec("INSERT INTO held_notes (steam_id64, hold, ts, note) SELECT ?1, COALESCE(note_hold, (SELECT COALESCE(MAX(id), 0) + 1 FROM held_notes)), ?2, ?3 FROM held_accounts WHERE steam_id64 = ?1",
            steam, Store.Now(), Cut(string.Concat(note.Select(c => char.IsControl(c) ? ' ' : c)), MaxNote)) > 0;
        con.Exec("UPDATE held_accounts SET note_hold = (SELECT MAX(hold) FROM held_notes WHERE steam_id64 = ?1) WHERE steam_id64 = ?1 AND note_hold IS NULL", steam);
        con.Commit();
        return added;
    }

    public static void HoldProfile(this Store store, ArchivedPlayer p, string? reason)
    {
        using var con = store.Open();
        con.Begin();
        con.Exec("INSERT INTO held_profiles (archived_uid, handle, ts, reason) VALUES (?1, ?2, ?3, ?4) ON CONFLICT (archived_uid) DO UPDATE SET handle = ?2, ts = ?3, reason = ?4", p.Uid, p.Handle, Store.Now(), Cut(reason));
        con.Commit();
    }

    /// <summary>Lift the hold of the profile named by archived user id or by handle (any case) as it was held; the archive is not needed. The held handle, else null: it was not held.</summary>
    // A claim that waited under the hold stays `waiting` (only a new claim restores itself again): decide it by hand. Another account's waiting or rejected claim of this profile still sends a later one to review.
    public static string? UnholdProfile(this Store store, string who)
    {
        using var con = store.Open();
        con.Begin();
        who = who.Trim();
        var row = con.Rows("SELECT archived_uid, handle FROM held_profiles WHERE handle = ? COLLATE NOCASE", who).FirstOrDefault()  // a name first, as a claim reads it
                  ?? (long.TryParse(who, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? con.Rows("SELECT archived_uid, handle FROM held_profiles WHERE archived_uid = ?", uid).FirstOrDefault() : null);
        if (row is not null) con.Exec("DELETE FROM held_profiles WHERE archived_uid = ?", row[0]);
        con.Commit();
        return (string?)row?[1];
    }

    public static void HoldAccount(this Store store, string steam, string? reason)
    {
        using var con = store.Open();
        con.Begin();
        con.Exec("INSERT INTO held_accounts (steam_id64, ts, reason) VALUES (?1, ?2, ?3) ON CONFLICT (steam_id64) DO UPDATE SET ts = ?2, reason = ?3", steam, Store.Now(), Cut(reason));
        con.Commit();
    }

    public static bool UnholdAccount(this Store store, string steam)
    {
        using var con = store.Open();
        con.Begin();
        var lifted = con.Exec("DELETE FROM held_accounts WHERE steam_id64 = ?", steam) > 0;
        con.Exec("DELETE FROM held_notes WHERE steam_id64 = ?", steam);  // the notes are the hold record's
        con.Commit();
        return lifted;
    }

    /// <summary>`admin hold-account` / `unhold-account` (and the locks': <paramref name="what"/> names the action in the error): the Steam id an operator names: itself (17 digits; an account of it may not exist) or the one of an account (user id or handle).
    /// Status and Error say why it is null: 404 no such account, 409 no Steam id.</summary>
    public static (string? Steam, int Status, string? Error) Target(State state, string who, string what = "hold")
    {
        who = who.Trim();
        if (AdminApi.IsSteamId(who)) return (who, 200, null);
        if (who == "" || AdminApi.ResolveAccount(state, who) is not { } id) return (null, 404, $"no account {who}");
        return state.Store.SteamId64(id) is { } steam ? (steam, 200, null) : (null, 409, $"account {who} has no Steam id: nothing to {what}");
    }

    /// <summary>The lines `admin ban` and `admin ban-device` print about the profiles.</summary>
    public static IEnumerable<string> Lines(this BanHeld done)
    {
        static string Name(Profile p) => $"archived profile {p.Uid} ({State.Printable(p.Handle, int.MaxValue, '?')})";
        foreach (var p in done.Held) yield return $"held {Name(p)}: its claims wait for you";
        foreach (var p in done.AlreadyHeld) yield return $"{Name(p)} was held already and keeps its reason";
        foreach (var p in done.NameOnly) yield return $"NOT held, only the name matches: {Name(p)} (`admin hold-profile {p.Uid} <reason>` holds it)";
        if (done.Error is { } why) yield return $"profiles may be missing from these holds ({why}): use `admin hold-profile`";
    }

    /// <summary>The holds as the lines `review list` and `admin hold --list` print: kind, target, time and reason, then an account's newest note, tab separated; profiles first, then accounts, each oldest first.</summary>
    public static List<string> Lines(this Store store)
    {
        static string At(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u", CultureInfo.InvariantCulture);
        using var con = store.Open();
        var lines = con.Rows("SELECT archived_uid, handle, ts, reason FROM held_profiles ORDER BY ts, archived_uid")
            .Select(r => $"held profile\tarchived {r[0]}\thandle {State.Printable((string)r[1], int.MaxValue, '?')}\t{At((long)r[2])}\t{r[3]}").ToList();
        lines.AddRange(con.Rows("SELECT h.steam_id64, (SELECT a.id FROM accounts a WHERE a.steam_id64 = h.steam_id64), h.ts, h.reason, n.ts, n.note FROM held_accounts h"
                                + " LEFT JOIN held_notes n ON n.id = (SELECT MAX(m.id) FROM held_notes m WHERE m.steam_id64 = h.steam_id64 AND m.hold = h.note_hold) ORDER BY h.ts, h.steam_id64")
            .Select(r => $"held account\tsteam id {r[0]}\taccount {(r[1] is long a ? a.ToString(CultureInfo.InvariantCulture) : "none")}\t{At((long)r[2])}\t{r[3]}"
                         + (r[4] is long noted ? $"\tnote {At(noted)}: {r[5]}" : "")));
        return lines;
    }

    /// <summary>A rename of a held account that waits for the operator: Id is the request's own number, Old the account's handle now.</summary>
    public sealed record WaitingRename(long Id, long Account, string Old, string New, long Ts);

    /// <summary>Keep the account's rename request, in one write transaction that also checks the account still exists and its Steam id is still held (a delete, an adoption of its user id or an unhold in between queues nothing),
    /// and that his cooldown has run out. A request still waiting whose cooldown has run out is replaced: the old number becomes stale (one log line). False: nothing was queued.</summary>
    public static bool WaitRename(this Store store, long account, string handle, long at, int days)
    {
        using var con = store.Open(account);
        con.Begin();
        if (con.Rows("SELECT id, ts FROM held_renames WHERE account_id = $a").FirstOrDefault() is { } old)
        {
            if ((long)old[1] + days * 86400L > at) return false;  // still in its cooldown: this is not a newer rename
            con.Exec("DELETE FROM held_renames WHERE id = ?", old[0]);
            Console.WriteLine($"holds: rename request n{old[0]} of account {account} was never decided and is replaced by a newer one");
        }
        if (con.Scalar("SELECT MAX(COALESCE(asked_ts, ts)) FROM handle_history WHERE account_id = $a AND kind = 'self'") is long last && last + days * 86400L > at) return false;
        var added = con.Exec("INSERT INTO held_renames (account_id, handle, ts) SELECT ?1, ?2, ?3 WHERE EXISTS (SELECT 1 FROM accounts a JOIN held_accounts h ON h.steam_id64 = a.steam_id64 WHERE a.id = ?1)", account, handle, at) > 0;
        if (!added) return false;
        con.Commit();
        return true;
    }

    /// <summary>The waiting rename requests, oldest first (one when `id` is given).</summary>
    public static List<WaitingRename> WaitingRenames(this Store store, long? id = null)
    {
        using var con = store.Open();
        return [.. con.Rows("SELECT r.id, r.account_id, a.handle, r.handle, r.ts FROM held_renames r JOIN accounts a ON a.id = r.account_id WHERE ?1 IS NULL OR r.id = ?1 ORDER BY r.id", id)
            .Select(r => new WaitingRename((long)r[0], (long)r[1], (string)r[2], (string)r[3], (long)r[4]))];
    }

    /// <summary>The handle the account's waiting rename request asks for, null when none waits.</summary>
    public static string? RenameWaitingFor(this Store store, long account)
    {
        using var con = store.Open();
        return con.Scalar("SELECT handle FROM held_renames WHERE account_id = ?", account) as string;
    }

    /// <summary>Inside the transaction that renames the account: remove exactly request `id` for exactly this handle. False: it is gone or was replaced, and nothing may be written.</summary>
    public static bool Take(Db con, long id, string handle) => con.Exec("DELETE FROM held_renames WHERE id = ? AND account_id = $a AND handle = ?", id, handle) > 0;

    /// <summary>The operator's reject of request `id`: it goes and the player gets a notice, in one transaction. False: no such request (decided already).</summary>
    public static bool RejectRename(this Store store, long id)
    {
        if (store.WaitingRenames(id) is not [var w]) return false;
        using var con = store.Open(w.Account);
        con.Begin();
        if (!Take(con, id, w.New)) return false;
        Uploads.Notify(con, lang => InboxTexts.Say(lang, "rename_refused"));
        con.Commit();
        return true;
    }
}
