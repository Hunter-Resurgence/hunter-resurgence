// The operator's ban of a PC by its device key (docs/server.md#pc-bans): the banned thumbprints, the keys and accounts a ban reaches, and the `admin ban-device` and `unban-device` commands. Only `admin ban-device` bans a key: `admin ban`
// and every other ban leave the PC free. A banned key is refused where the server is shown one (Auth.ExchangeApp, DeviceKeys.Device), and no session is bound to it (Store.CreateWebSession, Store.UseKey).
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Resurgence.Server;

public static class DeviceBans
{
    // one row per banned key: its thumbprint, its kind and the operator's ban. Not tied to an account, so deleting one does not lift it; `unban-device` deletes the row. An older server ignores the table.
    internal const string Table = """
        CREATE TABLE IF NOT EXISTS banned_devices (
            key_jkt TEXT PRIMARY KEY, key_kind TEXT NOT NULL, ts INTEGER NOT NULL, reason TEXT NOT NULL) WITHOUT ROWID;
        """;

    /// <summary>The characters of a thumbprint the commands show (as `admin devices`), and the fewest they take to name a key.</summary>
    const int Shown = 12, Fewest = 8;

    // the keys the account ?1 used; and, one step further, the other keys of the accounts that used one of those
    const string Own = "SELECT key_jkt FROM devices WHERE account_id = ?1";
    const string Further = $"SELECT key_jkt FROM devices WHERE account_id IN (SELECT account_id FROM devices WHERE key_jkt IN ({Own})) AND key_jkt NOT IN ({Own})";

    /// <summary>An account that used a key: <see cref="Last"/> is its last use of that key; <see cref="Banned"/>: it is banned now; <see cref="Lifted"/>: when a ban of it was lifted.</summary>
    public sealed record User(long Account, string Handle, string? Steam, long? Created, long First, long Last, bool Banned, long? Lifted)
    {
        /// <summary>A ban of its PC bans it: it has a Steam id and is not banned yet.</summary>
        public bool ToBan => Steam is not null && !Banned;
    }

    /// <summary>A device key in a ban's list: <see cref="Via"/> is the account it was found through (null: a key of the account the operator named), <see cref="Banned"/>: the key is banned already.</summary>
    public sealed record Key(string Jkt, string Kind, long? Via, bool Banned, IReadOnlyList<User> Users)
    {
        public long First => Users.Min(u => u.First);
        public long Last => Users.Max(u => u.Last);
    }

    /// <summary>When the key was banned; null: it is not.</summary>
    public static long? DeviceBannedAt(this Store store, string jkt)
    {
        using var con = store.Open();
        return con.Scalar("SELECT ts FROM banned_devices WHERE key_jkt = ?", jkt) as long?;
    }

    /// <summary>Is the account's own Steam id banned.</summary>
    public static bool OwnBan(this Store store, long account) => store.SteamId64(account) is { } steam && store.IsBanned(steam);

    /// <summary>The accounts of <paramref name="keys"/>, each once.</summary>
    public static List<User> Accounts(IEnumerable<Key> keys) => [.. keys.SelectMany(k => k.Users).DistinctBy(u => u.Account).OrderBy(u => u.Account)];

    /// <summary>The check code of what a ban of <paramref name="keys"/> bans: their keys and accounts not banned yet. `--apply` asks for it, so it bans what the preview showed or nothing.</summary>
    public static string CheckCode(IReadOnlyCollection<Key> keys)
    {
        var lines = keys.Where(k => !k.Banned).Select(k => "key " + k.Jkt).Concat(Accounts(keys).Where(u => u.ToBan).Select(u => $"account {u.Account} {u.Steam}")).Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..8];
    }

    // the keys `which` selects (SQL over ?1), each with the accounts that used it and are still there, in one query
    static List<Key> KeysWhere(Db con, string which, params object[] args) =>
    [
        .. con.Rows("SELECT d.key_jkt, d.key_kind, d.account_id, a.handle, a.steam_id64, a.created_ts, d.first_ts, d.last_ts,"
                    + " CASE WHEN a.steam_id64 IS NULL THEN a.banned = 1 ELSE s.steam_id64 IS NOT NULL AND s.lifted_ts IS NULL END, s.lifted_ts, b.key_jkt IS NOT NULL"
                    + " FROM devices d JOIN accounts a ON a.id = d.account_id LEFT JOIN banned_steam s ON s.steam_id64 = a.steam_id64 LEFT JOIN banned_devices b ON b.key_jkt = d.key_jkt"
                    + $" WHERE d.key_jkt IN ({which}) ORDER BY d.account_id", args)
            .GroupBy(r => (string)r[0]!, r => (Kind: (string)r[1]!, Banned: (long)r[10]! != 0,
                User: new User((long)r[2]!, r[3] as string ?? "", r[4] as string, r[5] as long?, (long)r[6]!, (long)r[7]!, (long)r[8]! != 0, r[9] as long?)))
            .Select(g => new Key(g.Key, g.First().Kind, null, g.First().Banned, [.. g.Select(r => r.User)]))
    ];

    // the one of `keys` that begins with `prefix`, or why there is none
    static (string? Jkt, string? Error) Match(string prefix, IEnumerable<string> keys, string none)
    {
        if (prefix.Length < Fewest) return (null, $"{prefix} is too short: give at least {Fewest} characters of the key (the commands show {Shown})");
        var found = keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        return found.Count == 1 ? (found[0], null) : (null, found.Count == 0 ? none : $"{found.Count} keys begin with {prefix}: give more of the one you mean ({string.Join(", ", found)})");
    }

    /// <summary><see cref="Keys"/>: what `ban-device` bans, with their accounts. <see cref="Linked"/>: the further keys of those accounts and who used them, which the preview shows and nothing bans.</summary>
    public sealed record BanList(List<Key> Keys, List<Key> Linked);

    // the keys the account itself used, with every account of each; `withLinked` takes in what is one step further; `only` narrows to the one key it names. What is one step further is read only to ban it or to show it,
    // so a ban without the switch does not read it under its write lock
    static (BanList? List, string? Error) Listed(Db con, long account, string? only, bool withLinked, bool preview)
    {
        var own = KeysWhere(con, Own, account).OrderBy(k => k.Users.First(u => u.Account == account).First).ThenBy(k => k.Jkt, StringComparer.Ordinal).ToList();
        if (own.Count == 0) return (null, $"no device key is kept for account {account}: there is no PC to ban");
        List<Key> further = [];
        if (withLinked || preview && only is null)
        {
            var on = Accounts(own).Select(u => u.Account).ToHashSet();
            further = [.. KeysWhere(con, Further, account).Select(k => k with { Via = k.Users.First(u => on.Contains(u.Account)).Account }).OrderBy(k => k.First).ThenBy(k => k.Jkt, StringComparer.Ordinal)];
        }
        List<Key> chosen = withLinked ? [.. own, .. further] : own;
        if (only is null) return (new(chosen, withLinked ? [] : further), null);
        var (jkt, why) = Match(only, chosen.Select(k => k.Jkt), withLinked ? $"no key of the list begins with {only}" : $"no key that account {account} used begins with {only} (a key reached through others needs --with-linked)");
        return jkt is null ? (null, $"--only-key: {why}") : (new([chosen.Single(k => k.Jkt == jkt)], []), null);
    }

    /// <summary>What `ban-device` would ban, and what it would leave. Only reads.</summary>
    public static (BanList? List, string? Error) DeviceBanList(this Store store, long account, string? only = null, bool withLinked = false)
    {
        using var con = store.Open();
        con.BeginRead();
        return Listed(con, account, only, withLinked, preview: true);
    }

    /// <summary>Bans the keys of the list and their accounts, as `admin ban` bans an account, in one transaction; nothing changes unless <paramref name="check"/> is still the list's <see cref="CheckCode"/>. A key or an account banned before
    /// keeps its time and reason; an account without a Steam id cannot be banned. Returns the list as it was before the ban; `held` takes what the ban of each account held (<see cref="Holds.HoldForBan"/>).</summary>
    public static (BanList? List, string? Error) BanDevices(this Store store, long account, string? only, bool withLinked, string check, string reason, long at, Archive? archive = null, List<(long Account, Holds.BanHeld Holds)>? held = null)
    {
        using var con = store.Open();
        con.Begin();  // disposed without a commit: rolled back
        var (list, error) = Listed(con, account, only, withLinked, preview: false);
        if (list is null) return (null, error);
        if (!string.Equals(CheckCode(list.Keys), check, StringComparison.OrdinalIgnoreCase))
            return (null, $"the check code {check} does not fit what these switches would ban now: nothing was changed; run the preview again");
        foreach (var key in list.Keys.Where(k => !k.Banned)) con.Exec("INSERT INTO banned_devices (key_jkt, key_kind, ts, reason) VALUES (?, ?, ?, ?)", key.Jkt, key.Kind, at, reason);
        foreach (var user in Accounts(list.Keys).Where(u => u.ToBan))
            if (Store.Ban(con, user.Steam!, reason, at, archive).Holds is { } holds) held?.Add((user.Account, holds));
        con.Commit();
        return (list, null);
    }

    /// <summary>Lifts the ban of the one banned key that begins with <paramref name="prefix"/>; the accounts stay as they are. Returns the key and the accounts of it that are banned.</summary>
    public static (string? Jkt, List<User> StillBanned, string? Error) UnbanDevice(this Store store, string prefix)
    {
        using var con = store.Open();
        con.Begin();
        var (jkt, why) = Match(prefix, con.Rows("SELECT key_jkt FROM banned_devices").Select(r => (string)r[0]!), $"no banned key begins with {prefix}");
        if (jkt is null) return (null, [], why);
        var banned = KeysWhere(con, "?1", jkt).SelectMany(k => k.Users).Where(u => u.Banned).ToList();
        con.Exec("DELETE FROM banned_devices WHERE key_jkt = ?", jkt);
        con.Commit();
        return (jkt, banned, null);
    }

    /// <summary>The banned keys, oldest ban first, with the accounts that used each.</summary>
    public static List<(string Jkt, string Kind, long Ts, string Reason, IReadOnlyList<User> Users)> BannedDevices(this Store store)
    {
        using var con = store.Open();
        con.BeginRead();
        var users = KeysWhere(con, "SELECT key_jkt FROM banned_devices").ToDictionary(k => k.Jkt, k => k.Users);
        return [.. con.Rows("SELECT key_jkt, key_kind, ts, reason FROM banned_devices ORDER BY ts, key_jkt").Select(r => ((string)r[0]!, (string)r[1]!, (long)r[2]!, (string)r[3]!, users.GetValueOrDefault((string)r[0]!, [])))];
    }

    /// <summary>The banned keys `admin unban` names as still banned, as the commands show them: those <paramref name="account"/> used. A deleted account's `devices` rows went with it (<paramref name="account"/> null): then those banned in the
    /// same step as <paramref name="steam"/>, which one `ban-device` writes with one time on both.</summary>
    public static List<string> BannedKeysOf(this Store store, long? account, string steam)
    {
        using var con = store.Open();
        var (where, arg) = account is { } id ? ($"key_jkt IN ({Own})", (object)id) : ("ts IN (SELECT ts FROM banned_steam WHERE steam_id64 = ?1)", steam);
        return [.. con.Rows($"SELECT key_jkt FROM banned_devices WHERE {where} ORDER BY key_jkt", arg).Select(r => Short((string)r[0]!))];
    }

    public static string Short(string jkt) => jkt[..Math.Min(Shown, jkt.Length)];

    // ---- the commands

    /// <summary>The words of `admin ban-device` or `unban-device`.</summary>
    public sealed record Command(string? Account = null, string Reason = "", string? OnlyKey = null, bool WithLinked = false, bool Apply = false, string? Expect = null, string? Unban = null)
    {
        /// <summary>A preview and `--list` change nothing.</summary>
        public bool Reads => !Apply && Unban is null;

        /// <summary>Null when the words are not one of the commands; an unknown option is not a word of the reason.</summary>
        public static Command? Parse(string[] a)
        {
            if (a is ["unban-device", var key]) return new(Unban: key);
            if (a is ["ban-device", "--list"]) return new();
            if (a is not ["ban-device", var who, .. var rest] || who.StartsWith("--", StringComparison.Ordinal)) return null;
            var command = new Command(who);
            var reason = new List<string>();
            for (var i = 0; i < rest.Length; i++)
                if (rest[i] == "--apply") command = command with { Apply = true };
                else if (rest[i] == "--with-linked") command = command with { WithLinked = true };
                else if (rest[i] == "--only-key" && i + 1 < rest.Length) command = command with { OnlyKey = rest[++i] };
                else if (rest[i] == "--expect" && i + 1 < rest.Length && !rest[i + 1].StartsWith("--", StringComparison.Ordinal)) command = command with { Expect = rest[++i] };
                else if (rest[i].StartsWith("--", StringComparison.Ordinal)) return null;
                else reason.Add(rest[i]);
            return command.Expect is not null && !command.Apply ? null : command with { Reason = string.Join(' ', reason) };
        }

        /// <summary>Runs it; the exit code.</summary>
        public int Run(State state, TextWriter output, TextWriter error)
        {
            var store = state.Store;
            if (Unban is { } prefix)
            {
                var (jkt, stay, why) = store.UnbanDevice(prefix);
                if (jkt is null) return Fail(why!);
                output.WriteLine($"lifted the ban of device key {Short(jkt)}");
                if (stay.Count == 0) output.WriteLine("no account of this key is banned");
                else output.WriteLine("these accounts stay banned until `admin unban <Steam id>`:");
                foreach (var user in stay) output.WriteLine($"  account {user.Account}\t{Name(user)}\t{user.Steam ?? "-"}");
                return 0;
            }
            if (Account is null)
            {
                var bans = store.BannedDevices();
                if (bans.Count == 0) output.WriteLine("no banned device key");
                foreach (var (jkt, kind, ts, reason, users) in bans)
                    output.WriteLine($"{Short(jkt)}\t{kind}\t{At(ts)}\t{(reason == "" ? "-" : Plain(reason))}\taccounts {(users.Count == 0 ? "-" : string.Join(", ", users.Select(u => $"{u.Account} {Name(u)}{(u.Banned ? "" : " (not banned)")}")))}");
                return 0;
            }
            if (AdminApi.ResolveAccountOrSteam(state, Account) is not { } account) return Fail($"no account {Account}");
            if (Apply && Expect is null) return Fail("--apply needs --expect <check code>, as the preview prints it: nothing was changed");
            List<(long Account, Holds.BanHeld Holds)> held = [];
            var (list, refused) = Apply ? store.BanDevices(account, OnlyKey, WithLinked, Expect!, AdminApi.Reason(Reason), (long)state.Clock(), state.OldProfiles, held) : store.DeviceBanList(account, OnlyKey, WithLinked);
            if (list is null) return Fail(refused!);
            var (keys, linked) = list;
            var accounts = Accounts(keys);
            foreach (var key in keys) Print(key);
            if (!Apply)
            {
                // the command to run, as the operator's shell reads it
                var suggested = $"  admin ban-device {account}{(Reason == "" ? "" : $" '{Plain(Reason).Replace("'", "'\\''")}'")}{(OnlyKey is null ? "" : " --only-key " + OnlyKey)}";
                if (linked.Count > 0)
                {
                    output.WriteLine("reached through others, not included:");
                    foreach (var key in linked) Print(key);
                }
                output.WriteLine($"preview, nothing was changed: {keys.Count} device key(s), {accounts.Count} account(s). To ban these accounts and these PCs:");
                output.WriteLine($"{suggested}{(WithLinked ? " --with-linked" : "")} --apply --expect {CheckCode(keys)}");
                if (linked.Count > 0)
                {
                    List<Key> all = [.. keys, .. linked];
                    output.WriteLine($"with what is reached through others as well, {all.Count} device key(s), {Accounts(all).Count} account(s):");
                    output.WriteLine($"{suggested} --with-linked --apply --expect {CheckCode(all)}");
                }
                return 0;
            }
            foreach (var user in accounts.Where(u => u.Steam is null)) output.WriteLine($"account {user.Account} has no Steam id: not banned");
            output.WriteLine($"banned now: {keys.Count(k => !k.Banned)} device key(s) and {accounts.Count(u => u.ToBan)} account(s); lift with `admin unban-device <key>` and `admin unban <Steam id>` for each account");
            var before = keys.Where(k => k.Banned).Select(k => $"key {Short(k.Jkt)}").Concat(accounts.Where(u => u.Banned).Select(u => $"account {u.Account} {Name(u)}")).ToList();
            if (before.Count > 0) output.WriteLine($"banned before and left as it was: {string.Join(", ", before)}");
            foreach (var (banned, holds) in held)
                foreach (var line in holds.Lines()) output.WriteLine($"account {banned}: {line}");
            return 0;

            void Print(Key key)
            {
                output.WriteLine($"key {Short(key.Jkt)}\t{key.Kind}\tfirst {At(key.First)}\tlast {At(key.Last)}" + (key.Via is { } via ? $"\tfound through account {via}" : "") + (key.Banned ? "\tbanned before" : ""));
                foreach (var user in key.Users)
                    output.WriteLine($"  account {user.Account}\t{Name(user)}\tcreated {(user.Created is { } c ? At(c) : "-")}\tlast use {At(user.Last)}\t{State(user)}");
            }

            string State(User user) => Apply
                ? user.Banned ? "was banned already" : user.ToBan ? "banned now" : "not banned"
                : user.Banned ? "banned" : user.Lifted is { } lifted ? $"ban lifted {At(lifted)[..10]}" : "not banned";

            int Fail(string why)
            {
                error.WriteLine(why);
                return 1;
            }
        }

        static string Plain(string text) => State.Printable(text, int.MaxValue, '?');
        static string Name(User user) => Plain(user.Handle);
        static string At(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("u", CultureInfo.InvariantCulture);
    }
}
