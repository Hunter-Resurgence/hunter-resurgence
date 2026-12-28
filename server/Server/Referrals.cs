// Referrals (#929, docs/server.md#referrals): every account has a code; a new player enters a friend's code once and is paid the recruit reward at once; the recruiter is paid by tiers as his recruits qualify
// (hours played here and hunterscore gained since the code was entered) and by a Discord milestone as they link Discord. Every reward is a setting, empty until the operator fills it in.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>What a referral pays: gm$, em$ and items (the catalogue's ids, each `Count` copies). All zero and no items: nothing, which the settings read as no reward. `Bundles` (store bundle ids, as the settings list them) is expanded into `Items` when the settings are read (<see cref="State.ExpandBundles"/>) and is null after; `FromBundles` names the bundle each such item came from. `Instead` is set only on what <see cref="State.PayReferral"/> paid: the items the account could not own more of, paid in gm$ (their store price; the gm$ of it is already in `Gm`).</summary>
public sealed record Reward(long Gm, long Em, (long Id, long Count)[] Items, (long Id, long Count, long Gm)[]? Instead = null, long[]? Bundles = null, (long Id, long Bundle)[]? FromBundles = null)
{
    const long MaxMoney = 1_000_000_000;

    public static string Shape(string where) => $"{where}: null or {{\"gm\": 0, \"em\": 0, \"items\": [{{\"id\": 384, \"count\": 1}}]}}";

    /// <summary>The setting's reward, null for none (absent, null or all empty); InvalidDataException says what is wrong.</summary>
    public static Reward? Parse(JsonNode? node, string where)
    {
        if (node is null) return null;
        if (node is not JsonObject o || o.Any(kv => kv.Key is not ("gm" or "em" or "items" or "bundles"))) throw new InvalidDataException(Shape(where));
        long Money(string key) => o[key] switch
        {
            null => 0,
            JsonValue v when v.TryGetValue<long>(out var n) && n is >= 0 and <= MaxMoney => n,
            _ => throw new InvalidDataException($"{where}.{key}: a whole number from 0 to {MaxMoney}"),
        };
        var items = new List<(long, long)>();
        foreach (var row in o["items"] as JsonArray ?? (o["items"] is null ? new JsonArray() : throw new InvalidDataException($"{where}.items: a list of {{\"id\": an item id, \"count\": 1 or more}}")))
        {
            if (row is not JsonObject r || r.Any(kv => kv.Key is not ("id" or "count")) || r["id"] is not JsonValue id || !id.TryGetValue<long>(out var item) || item < 0
                || r["count"] is not JsonValue c || !c.TryGetValue<long>(out var count) || count is < 1 or > AdminApi.MaxStacks)
                throw new InvalidDataException($"{where}.items: a list of {{\"id\": an item id, \"count\": 1 to {AdminApi.MaxStacks}}}");
            if (items.Any(i => i.Item1 == item)) throw new InvalidDataException($"{where}.items: item {item} is listed twice (give one line with the whole count)");
            items.Add((item, count));
        }
        long[] bundles = o["bundles"] switch
        {
            null => [],
            JsonArray rows when rows.All(b => b is JsonValue v && v.TryGetValue<long>(out var n) && n >= 0) => [.. rows.Select(b => b!.GetValue<long>())],
            _ => throw new InvalidDataException($"{where}.bundles: a list of store bundle ids"),
        };
        var reward = new Reward(Money("gm"), Money("em"), [.. items], null, bundles.Length > 0 ? bundles : null);
        return reward.Gm == 0 && reward.Em == 0 && reward.Items.Length == 0 && bundles.Length == 0 ? null : reward;
    }
}

/// <summary>A milestone: reaching `Recruits` recruits pays `Reward` once; no reward: reached, nothing paid.</summary>
public sealed record ReferralTier(long Recruits, Reward? Reward);

/// <summary>settings.json `referral` (docs/server.md#referrals), read again when the file changes. Absent: the defaults, no reward anywhere.</summary>
// Setting the amounts: second accounts are cheap (one account per Steam id is the only gate), and `weekly_cap` is the only brake on extra payments, whose number has no upper limit.
// Prefer gm$ and em$ for `extra_*`: an item with an own limit is given once, after that its gm$ price is paid.
// A Discord invite is on purpose not a referral: Discord gives only a use counter per invite, so naming the inviter needs a permanently connected bot comparing counters (guesswork for joins at once; the server uses REST only),
// most joins use the one shared invite, and a minutes-old Discord account passes every gate, so a reward per join would pay for fake accounts. The proof of a player is a linked game account: Discord is rewarded by `discord_milestones`.
public sealed record ReferralConfig(double QualifyHours, long QualifyScore, long WeeklyCap, double EnterHours, long ExistingDays, Reward? RecruitReward, ReferralTier[] Tiers, ReferralTier[] DiscordMilestones, Reward? ExtraRecruitReward = null, Reward? ExtraDiscordReward = null)
{
    static readonly string[] Keys = ["qualify_hours", "qualify_score", "weekly_cap", "enter_hours", "existing_days", "recruit_reward", "tiers", "discord_milestones", "extra_recruit_reward", "extra_discord_reward"];

    public static readonly ReferralConfig Default = new(2, 10, 5, 72, 31, null, [.. new long[] { 1, 3, 5, 10, 20 }.Select(n => new ReferralTier(n, null))], [new(1, null)]);

    /// <summary>The same settings with `f` applied to every reward (the bundles expanded).</summary>
    public ReferralConfig Map(Func<Reward, Reward> f)
    {
        Reward? One(Reward? r) => r is null ? null : f(r);
        return this with
        {
            RecruitReward = One(RecruitReward),
            ExtraRecruitReward = One(ExtraRecruitReward),
            ExtraDiscordReward = One(ExtraDiscordReward),
            Tiers = [.. Tiers.Select(t => t with { Reward = One(t.Reward) })],
            DiscordMilestones = [.. DiscordMilestones.Select(t => t with { Reward = One(t.Reward) })]
        };
    }

    public IEnumerable<Reward> Rewards() => Named().Select(x => x.Reward);

    /// <summary>Each reward with where it is in the block.</summary>
    public IEnumerable<(string Name, Reward Reward)> Named() =>
        new[] { ("recruit_reward", RecruitReward), ("extra_recruit_reward", ExtraRecruitReward), ("extra_discord_reward", ExtraDiscordReward) }
            .Concat(Tiers.Select(t => ($"tiers, {t.Recruits} recruits", t.Reward)))
            .Concat(DiscordMilestones.Select(t => ($"discord_milestones, {t.Recruits} recruits", t.Reward)))
            .Where(x => x.Item2 is not null).Select(x => (x.Item1, x.Item2!));

    /// <summary>The block as it is in the file; InvalidDataException says what is wrong. Item ids are checked against the catalogue by <see cref="State.LoadReferral"/>.</summary>
    // Unknown keys are refused, not ignored: a mistyped key would silently pay nothing.
    public static ReferralConfig Parse(JsonNode? node)
    {
        if (node is null) return Default;
        if (node is not JsonObject o) throw new InvalidDataException("referral: an object");
        foreach (var (key, _) in o)
            if (!Keys.Contains(key)) throw new InvalidDataException($"referral.{key}: unknown; the settings are {string.Join(", ", Keys)}");
        double Hours(string key, double fallback) => o[key] switch
        {
            null => fallback,
            JsonValue v when v.TryGetValue<double>(out var n) && n >= 0 && double.IsFinite(n) => n,
            _ => throw new InvalidDataException($"referral.{key}: a number of hours, 0 or more"),
        };
        long Whole(string key, long fallback, long min) => o[key] switch
        {
            null => fallback,
            JsonValue v when v.TryGetValue<long>(out var n) && n >= min => n,
            _ => throw new InvalidDataException($"referral.{key}: a whole number, at least {min}"),
        };
        ReferralTier[] Tiers(string key, ReferralTier[] fallback)
        {
            if (o[key] is null) return fallback;
            var rows = o[key] as JsonArray ?? throw new InvalidDataException($"referral.{key}: a list of {{\"recruits\": 1 or more, \"reward\": null or a reward}}");
            var tiers = new List<ReferralTier>();
            foreach (var row in rows)
            {
                if (row is not JsonObject t || t.Any(kv => kv.Key is not ("recruits" or "reward")) || t["recruits"] is not JsonValue n || !n.TryGetValue<long>(out var recruits) || recruits < 1)
                    throw new InvalidDataException($"referral.{key}: a list of {{\"recruits\": 1 or more, \"reward\": null or a reward}}");
                tiers.Add(new(recruits, Reward.Parse(t["reward"], $"referral.{key}[{recruits}].reward")));
            }
            tiers.Sort((a, b) => a.Recruits.CompareTo(b.Recruits));
            for (var i = 1; i < tiers.Count; i++)
                if (tiers[i].Recruits == tiers[i - 1].Recruits) throw new InvalidDataException($"referral.{key}: {tiers[i].Recruits} recruits is listed twice");
            return [.. tiers];
        }
        return new(Hours("qualify_hours", Default.QualifyHours), Whole("qualify_score", Default.QualifyScore, 0), Whole("weekly_cap", Default.WeeklyCap, 1), Hours("enter_hours", Default.EnterHours),
                   Whole("existing_days", Default.ExistingDays, 0), Reward.Parse(o["recruit_reward"], "referral.recruit_reward"), Tiers("tiers", Default.Tiers), Tiers("discord_milestones", Default.DiscordMilestones),
                   Reward.Parse(o["extra_recruit_reward"], "referral.extra_recruit_reward"), Reward.Parse(o["extra_discord_reward"], "referral.extra_discord_reward"));
    }
}

public sealed partial class State
{
    /// <summary>The `wallet_log` reason of every referral reward.</summary>
    public const string ReferralSummary = "Referral reward";

    /// <summary>The letters and digits of a code: A-Z and 2-9 without the look-alikes I, O, 0 and 1.</summary>
    const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    volatile ReferralConfig referral = ReferralConfig.Default;

    /// <summary>True on the serving server only (Program, after the settings are loaded): a recruit's progress then settles his recruiter's rewards as it changes. Off for the start pass of the constructor, which runs before the settings are loaded
    /// and with the default ones, and for the admin commands, so a command that only reads (or a start pass) never writes a milestone or pays.</summary>
    public bool LiveReferrals { get; set; }

    /// <summary>Why the start did not apply the `referral` / `bug_bounty` block (the catalogue refused it), null when it did: `admin referral` and `admin bounty` stop with it.</summary>
    public string? ReferralRefusal { get; set; }
    public string? BountyRefusal { get; set; }

    /// <summary>Sets the referral settings from settings.json `referral` (Settings.cs checked its shape); an item id that is not in the catalogue is refused (InvalidDataException) and what is in force stays.</summary>
    public void LoadReferral(JsonNode? cfg)
    {
        var read = ReferralConfig.Parse(cfg).Map(r => ExpandBundles(r, "referral"));
        foreach (var reward in read.Rewards())
            foreach (var (id, _) in reward.Items)
                if (!Py.Truthy(ItemInfo(id))) throw new InvalidDataException($"referral: item {id} is not in the catalogue");
        referral = read;
    }

    /// <summary>The reward with its `bundles` expanded into plain items, one of each item the bundle lists (as buying the bundle gives), so everything that pays a reward sees items only. An item that came from a bundle and is not given pays its share of the bundle's gm$ list price
    /// instead (<see cref="Reward.Shares"/>): the bundle's gm$ price is <see cref="GmPerEm"/> x its em$ list price, never a sale price (as the store works it out), and the item's share is its own em$ list price over the sum of those of all the bundle's items,
    /// rounded up to a whole gm$. InvalidDataException: an unknown bundle, an item the catalogue lacks, a license, ammunition, fuel or service in a bundle, or an item listed twice (in `items` and a bundle, or in two bundles).</summary>
    internal Reward ExpandBundles(Reward reward, string where)
    {
        if (reward.Bundles is not { Length: > 0 } bundles) return reward;
        List<(long Id, long Count)> list = [.. reward.Items];
        List<(long Id, long Bundle)> from = [];
        HashSet<long> listed = [.. reward.Items.Select(i => i.Id)];
        foreach (var id in bundles)
        {
            var bundle = Arr(G(application, "bundles", null)).FirstOrDefault(x => Py.Eq(x!["id"], id)) ?? throw new InvalidDataException($"{where}.bundles: bundle {id} is not in the catalogue");
            var copies = new Dictionary<long, long>();  // an item a bundle lists several times (a consumable) is that many copies, as buying the bundle gives
            foreach (var item in Arr(bundle["items"]).Select(x => Py.L(x)))
            {
                var def = items.GetValueOrDefault(item) ?? throw new InvalidDataException($"{where}.bundles: bundle {id} lists item {item}, which is not in the catalogue");
                if (IsLicense(def) || Is(G(def, "cat", null), AmmoCategory) || Is(G(def, "type", null), SERVICE) || FuelItems.Contains(item))
                    throw new InvalidDataException($"{where}.bundles: bundle {id} lists item {item}, a license, ammunition, fuel or service, which a reward cannot give");
                if (listed.Contains(item)) throw new InvalidDataException($"{where}.bundles: item {item} of bundle {id} is also listed in items or in another bundle of this reward");
                copies[item] = copies.GetValueOrDefault(item) + 1;
            }
            foreach (var (item, n) in copies)
            {
                listed.Add(item);
                list.Add((item, n));
                from.Add((item, id));
            }
        }
        return reward with { Items = [.. list], Bundles = null, FromBundles = [.. from] };
    }

    /// <summary>The gm$ one copy of an item of a bundle stands for: its share of the bundle's gm$ list price in force, by the prices in force and by the catalogue's, the smaller of the two.</summary>
    long BundleShare(long bundleId, long item)
    {
        var bundle = Bundle(Shop, bundleId);
        var (listed, gm) = (Arr(bundle["items"]).Select(x => Py.L(x)).ToArray(), BundleGmList(bundle));
        long Share(Dictionary<long, JsonObject> of)
        {
            var total = listed.Sum(x => Whole(of[x]["price"]));  // every listed copy is in the total
            return total > 0 ? (gm * Whole(of[item]["price"]) + total - 1) / total : 0;
        }
        return Math.Min(Share(items), Share(catalogueShelf.Items));
    }

    /// <summary>The gm$ one copy of a reward's item pays when it is not given, by the regular prices in force: its share of the bundle it came from (<see cref="BundleShare"/>), else its gm$ price (<see cref="ReferralPrice"/>).</summary>
    internal long RewardValue(Reward reward, long id) =>
        reward.FromBundles?.Where(x => x.Id == id).Select(x => (long?)BundleShare(x.Bundle, id)).FirstOrDefault() ?? ReferralPrice(id);

    /// <summary>A code as typed: letters and digits only, upper case (spaces and dashes are ignored).</summary>
    public static string NormalizeCode(string? raw) => new((raw ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>`accounts a`: banned, or its Steam id is banned now. A recruit like that never counts; a code owner like that takes no recruit.</summary>
    const string BannedAccount = "(a.banned = 1 OR EXISTS (SELECT 1 FROM banned_steam b WHERE b.steam_id64 = a.steam_id64 AND b.lifted_ts IS NULL))";

    static bool IsBanned(Db con, long account) => con.Scalar($"SELECT 1 FROM accounts a WHERE a.id = ? AND {BannedAccount}", account) is not null;

    /// <summary>Banned, locked or being deleted: nothing is paid to it (a lock freezes the wallet and the inbox; the steps it reaches during the lock are paid after the unlock only by `admin referral pay-qualified --apply`, a recruit's skipped welcome reward only by `admin referral pay-welcome --apply`, not by a later settlement).</summary>
    internal static bool PaysNothing(Db con, long account) => con.Scalar($"SELECT 1 FROM accounts a WHERE a.id = ? AND (a.banned = {AccountDeletes.Flag} OR {Locks.Of()} OR {BannedAccount})", account) is not null;

    /// <summary>Do the two accounts share a device key (`devices`, the launcher's: the same PC and Windows user), each used within the <see cref="DeviceKeys.DeviceDays"/> days of the two-accounts alert? Such a recruit is never counted (#1954): the answer at his qualification is stored (`referrals.same_device`), since the keys are purged.</summary>
    // A recruit with no device row (an older launcher, or website only) counts: the rule cannot judge him without a key.
    static bool SameDevice(Db con, long recruit, long recruiter, long now) =>
        (long)con.Scalar($"SELECT {Store.SharedDevice("?1", "?2", "?3")}", recruit, recruiter, now - DeviceKeys.DeviceDays * 86400L)! == 1;

    internal static double ScoreOf(Db con, long account) => Convert.ToDouble(con.Scalar("SELECT COALESCE(json_extract(account, '$.hunterscore'), 0) FROM accounts WHERE id = ?", account) ?? 0);

    /// <summary>The account's code, made (random, unique) the first time it is asked for.</summary>
    string ReferralCodeOf(Db con, long account)
    {
        while (true)
        {
            if (con.Scalar("SELECT code FROM referral_codes WHERE account_id = ?", account) is string code) return code;
            con.Exec("INSERT OR IGNORE INTO referral_codes (account_id, code) VALUES (?, ?)", account, RandomNumberGenerator.GetString(CodeAlphabet, 8));  // ignored by a taken code (try another) or a request that won the race (read it)
        }
    }

    /// <summary>The last second a code can be entered: 72 hours (`enter_hours`) after the account was made, and for an account made before the feature first started, the later of that and `existing_days` after it did.</summary>
    long ReferralEnterUntil(Db con, long account)
    {
        var cfg = referral;
        var created = (long)con.Scalar("SELECT created_ts FROM accounts WHERE id = ?", account)!;
        var until = created + (long)(cfg.EnterHours * 3600);
        var release = (long)con.Scalar("SELECT COALESCE(MIN(ts), 0) FROM referral_release")!;
        return created < release ? Math.Max(until, release + cfg.ExistingDays * 86400) : until;
    }

    /// <summary>The player enters a code (POST /account/referral/code): `ok` with the recruiter's handle and the reward paid at once (null: none is set), or why not: `already`, `expired`, `unknown`, `own`,
    /// `banned` or `closed` (the code's owner is banned, or a take-back stopped him from recruiting); a refusal is written to the log. His hunterscore and server playtime now are the start of what the qualification counts.
    /// Two players may recruit each other: only his own code is refused as `own`.
    /// After <see cref="CodeRefusalsPerHour"/> refusals in the last hour of the account, or <see cref="AddressCodeRefusalsPerHour"/> of `address` (an IPv6 one as its /64): `wait`, the code is not looked at and nothing is written, a log line says which of the two is at the limit (one an hour per account) and the review channel is alerted (#1786).</summary>
    public (string Status, string? Recruiter, Reward? Reward) EnterReferralCode(long account, string? raw, string? website = null, string? address = null)
    {
        var now = Clock();
        var keys = CodeKeys(account, address);
        if (CountCodeAttempt(keys, now) is { } limited)
        {
            var hit = $"{limited.Whose}: {limited.Limit} refused codes an hour";
            if (Guard.Once("referral limit " + account, 3600)) Guard.Log($"referral code limit: account {account}: limited by {hit}");  // the record when the alert limiter drops the alert
            Guard.Raise(account, "\U0001F6A8", "Referral code limit hit", fields: [("limit", hit)]);
            return ("wait", null, null);
        }
        (string Status, string? Recruiter, Reward? Reward) result = default;
        try { result = Enter(account, raw, website); }
        finally
        {
            if (result.Status is null or "ok")  // only a refusal stays counted
                lock (codeRefusals)
                    foreach (var (key, _) in keys) codeRefusals.GetValueOrDefault(key)?.Remove(now);
        }
        if (result.Status != "ok") Console.WriteLine($"referral code refused: account {account}: {result.Status}, entered \"{Printable(raw)}\"");
        return result;
    }

    /// <summary>The refused codes an account may have in an hour, and an address: more for an address, which several players of one home share.</summary>
    public const int CodeRefusalsPerHour = 5, AddressCodeRefusalsPerHour = 20;

    // ponytail: in memory, so a restart forgets the refusals
    readonly Dictionary<string, List<double>> codeRefusals = [];

    static (string Key, int Limit)[] CodeKeys(long account, string? address) =>
        IpRange.Parse(address) is { } range ? [($"account {account}", CodeRefusalsPerHour), ($"address {range}", AddressCodeRefusalsPerHour)]  // an IPv6 address is its /64, as the IP bans take it
            : [($"account {account}", CodeRefusalsPerHour)];

    /// <summary>Counts an attempt under every key before the code is looked at, so parallel guesses cannot pass a limit (an accepted one is given back); null when counted, else nothing is counted and the answer says whose limit is reached (`account` or `address`) and the limit.</summary>
    (string Whose, int Limit)? CountCodeAttempt((string Key, int Limit)[] keys, double now)
    {
        lock (codeRefusals)
        {
            if (codeRefusals.Count > 10_000)
                foreach (var (key, times) in codeRefusals.ToList())
                    if (times.All(t => now - t >= 3600)) codeRefusals.Remove(key);
            foreach (var (key, limit) in keys)
                if (codeRefusals.TryGetValue(key, out var times) && times.RemoveAll(t => now - t >= 3600) >= 0 && times.Count >= limit) return (key[..key.IndexOf(' ')], limit);
            foreach (var (key, _) in keys)
            {
                if (!codeRefusals.TryGetValue(key, out var times)) codeRefusals[key] = times = [];
                times.Add(now);
            }
            return null;
        }
    }

    /// <summary>The seconds until the account can try a code again from this address (the `Retry-After` of the 429).</summary>
    public int ReferralCodeRetryAfter(long account, string? address)
    {
        var (now, wait) = (Clock(), 1.0);
        lock (codeRefusals)
            foreach (var (key, limit) in CodeKeys(account, address))
                if (codeRefusals.TryGetValue(key, out var times) && times.Count >= limit) wait = Math.Max(wait, times.Min() + 3600 - now);
        return (int)Math.Ceiling(wait);
    }

    /// <summary>Text from a player or a client as a log or console line shows it: control, format (right-to-left marks) and line-break characters are dropped, or each becomes <paramref name="instead"/>;
    /// at most <paramref name="max"/> characters. Where they are marked, the joiners of emoji and of Persian words (U+200C, U+200D) stay.</summary>
    internal static string Printable(string? raw, int max = 32, char? instead = null)
    {
        var shown = new StringBuilder();
        Span<char> units = stackalloc char[2];
        // runes, not UTF-16 units: the invisible tag characters lie above U+FFFF
        foreach (var rune in (raw ?? "").EnumerateRunes())
        {
            var hidden = Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                && !(instead is not null && rune.Value is '\u200C' or '\u200D');
            if (hidden && instead is null) continue;
            var length = hidden ? 1 : rune.EncodeToUtf16(units);
            if (shown.Length + length > max) break;
            if (hidden) shown.Append(instead!.Value); else shown.Append(units[..length]);
        }
        return shown.ToString();
    }

    (string Status, string? Recruiter, Reward? Reward) Enter(long account, string? raw, string? website)
    {
        using var con = Con(account);
        con.Begin();
        if (con.Scalar("SELECT 1 FROM referrals WHERE recruit_id = ?", account) is not null || EnteredBySteam(con, account)) return ("already", null, null);
        if (Clock() > ReferralEnterUntil(con, account)) return ("expired", null, null);
        if (con.Scalar("SELECT account_id FROM referral_codes WHERE code = ?", NormalizeCode(raw)) is not long owner) return ("unknown", null, null);
        // Only the own code is refused: two players may recruit each other, each entry qualifies, pays and is revoked on its own.
        if (owner == account) return ("own", null, null);
        if (con.Scalar($"SELECT 1 FROM accounts a WHERE a.id = ? AND (a.banned = {AccountDeletes.Flag} OR {Locks.Of()})", owner) is not null) return ("unknown", null, null);  // a locked or deleted owner's code is no code, as its handle is no player
        if (IsBanned(con, owner)) return ("banned", null, null);
        if (Stopped(con, owner)) return ("closed", null, null);  // cancelled by a take-back
        var reward = referral.RecruitReward;
        con.Exec("INSERT INTO referrals (recruit_id, recruiter_id, entered_ts, score_at_entry, seconds_at_entry, welcome_ts) VALUES (?, ?, ?, ?, ?, ?)",
                 account, owner, (long)Clock(), ScoreOf(con, account), (double)HuntSecondsHere(con), reward is null ? null : (long)Clock());  // a welcome reward is paid below: the entry is marked
        con.Exec("INSERT OR IGNORE INTO referral_steam (steam_id64, ts) SELECT steam_id64, ? FROM accounts WHERE id = ? AND steam_id64 IS NOT NULL", (long)Clock(), account);
        var paid = reward is null ? null : PayReferral(con, reward);
        if (paid is not null) NotifyReferral(con, "referral_code", 0, paid, website);
        con.Commit();
        return ("ok", (string)con.Scalar("SELECT handle FROM accounts WHERE id = ?", owner)!, paid);
    }

    /// <summary>An item every player has or that is no item to pay for: a license under `all_licenses`, an ammunition under `unlimited_ammo`, a fuel under `unlimited_fuel` (<see cref="OverOwnLimit"/> says they are over the limit always). A reward is
    /// not given them and pays nothing for them.</summary>
    bool FreeForAll(long id) => IsUnlimitedFuel(id) || items.GetValueOrDefault(id) is { } item && (AllLicenses && IsLicense(item) || IsUnlimitedAmmo(item));

    /// <summary>The gm$ a unit of the item is worth: its gm$ price in force, else 17 x its em$ price, whether or not the store sells it (a `notbuyable` item has its price), never a sale price; 0 for a service and an item with no price.</summary>
    long ReferralPrice(long id) =>
        items.GetValueOrDefault(id) is not { } item || Is(G(item, "type", null), SERVICE) ? 0 : Whole(G(item, "silver_price", null)) is >= 1 and var gm ? gm : GmPerEm * Math.Max(0, Whole(G(item, "price", null)));

    /// <summary>What paying the reward to the account `con` is scoped to comes to now, without writing: the reward as it would be paid (`Gm` with the price of every unit of an item the account may not own more of added, `Items` the copies
    /// that can be given, `Instead` the items paid in gm$) and the units that pay nothing (an item every player has, <see cref="FreeForAll"/>; an item with no price, <see cref="ReferralPrice"/>). A count of 2 with room for 1 gives one and pays for
    /// one. `planned`: the copies earlier payments of the same dry run would give (they are added to it), so a run that plans several payments to one account sees what apply sees, step by step.</summary>
    (Reward Paid, (long Id, long Count)[] Unpaid) PlanReferral(Db con, Reward reward, Dictionary<long, long>? planned = null)
    {
        List<(long Id, long Count)> given = [], unpaid = [];
        List<(long Id, long Count, long Gm)> instead = [];
        foreach (var (id, count) in reward.Items)
        {
            if (FreeForAll(id)) { unpaid.Add((id, count)); continue; }
            var room = Room(con, id) - (planned?.GetValueOrDefault(id) ?? 0);
            var n = Math.Min(count, Math.Max(0, room));
            if (n > 0) { given.Add((id, n)); if (planned is not null) planned[id] = planned.GetValueOrDefault(id) + n; }
            if (n == count) continue;
            if (RewardValue(reward, id) is > 0 and var price) instead.Add((id, count - n, (count - n) * price));
            else unpaid.Add((id, count - n));
        }
        return (new Reward(reward.Gm + instead.Sum(i => i.Gm), reward.Em, [.. given], instead.Count > 0 ? [.. instead] : null), [.. unpaid]);
    }

    /// <summary>The first words (an <see cref="InboxTexts"/> key, `{0}` the recruits) of the inbox message of a payment for a step the recruiter reached: `tier` (reward level), `discord` (Discord milestone) or the recruit past the last one (`tier_extra`, `discord_extra`).</summary>
    static string StepNotice(string kind) => kind switch
    {
        "tier" => "referral_tier",
        "discord" => "referral_discord",
        "tier_extra" => "referral_past_tier",
        _ => "referral_past_discord",
    };

    /// <summary>A message from the notice sender in the inbox of the account `con` is scoped to, in the payment's transaction: `intro`, then what was received (the reward's own gm$ and em$, each item given, and each item paid in gm$ instead with
    /// its amount and the reason). Nothing when the payment gave nothing. <paramref name="website"/>: <see cref="Uploads.Notify(Db, Func{string?, string}, string?)"/>.</summary>
    void NotifyReferral(Db con, string intro, long recruits, Reward paid, string? website = null)
    {
        var instead = paid.Instead ?? [];
        var own = paid.Gm - instead.Sum(i => i.Gm);
        if (own <= 0 && paid.Em <= 0 && paid.Items.Length == 0 && instead.Length == 0) return;
        Uploads.Notify(con, lang =>
        {
            var got = new List<string>();
            if (own > 0) got.Add($"{own} gm$");
            if (paid.Em > 0) got.Add($"{paid.Em} em$");
            got.AddRange(paid.Items.Select(i => $"{i.Count} x {InboxItemName(lang, i.Id)}"));
            got.AddRange(instead.Select(i => i.Count > 1 ? InboxTexts.Say(lang, "referral_owned_many", i.Gm, i.Count, InboxItemName(lang, i.Id)) : InboxTexts.Say(lang, "referral_owned_one", i.Gm, InboxItemName(lang, i.Id))));
            return InboxTexts.Say(lang, "referral_received", InboxTexts.Say(lang, intro, recruits), InboxTexts.List(lang, got));
        }, website);
    }

    /// <summary>Pays the reward to the account `con` is scoped to (<see cref="PlanReferral"/>): a wallet row `summary` ("Referral reward", the bug bounty's "Bug report reward") per currency (the items given listed on the first, or on a row of 0 gm$ when only items are paid; the gm$ row
    /// says "in gm$ instead of ..." when it includes the price of an item the account may not own more of, and its `base` is the whole amount) and the items in the inventory. `explain` false keeps the caller's `summary` on every row (the daily links' "Daily reward" is matched whole). Returns what was paid. An item with no price that is not
    /// given is said in the log. Call it inside a transaction.</summary>
    Reward PayReferral(Db con, Reward reward, string summary = ReferralSummary, bool explain = true)
    {
        var (paid, unpaid) = PlanReferral(con, reward);
        foreach (var (id, count) in unpaid) Console.WriteLine($"{summary.ToLowerInvariant()}: account {con.Account}: item {id} x{count} not given and not paid: every player has it, or the account may not own more of it and it has no gm$ price");
        List<long> ids = [.. paid.Items.SelectMany(i => Enumerable.Repeat(i.Id, (int)i.Count))];
        var rows = new List<(string Currency, long Amount, string Summary)>();
        if (paid.Em > 0) rows.Add(("em", paid.Em, summary));
        if (paid.Gm > 0) rows.Add(("gm", paid.Gm, explain && paid.Instead is { } instead ? $"{summary} (in gm$ instead of {string.Join(", ", instead.Select(i => $"{i.Count} x {(ItemInfo(i.Id) is { } info ? Py.Str(info["name"]) : $"item {i.Id}")}"))})" : summary));
        if (rows.Count == 0 && ids.Count > 0) rows.Add(("gm", 0, summary));
        for (var i = 0; i < rows.Count; i++)
            if (AddCurrency(con, rows[i].Currency, rows[i].Amount, rows[i].Summary, i == 0 ? ids : null) is { } balance)
                con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = balance.DeepClone(), ["type"] = rows[i].Currency, ["update"] = 15 }));
        if (ids.Count > 0) Give(con, ids);
        return paid;
    }

    /// <summary>Hours played here and hunterscore gained since the recruit's entry.</summary>
    (double Hours, double Score) ReferralProgress(Db con, long recruit, double score0, double seconds0)
    {
        var mine = con.Sharing(recruit);
        return (Math.Max(0, (HuntSecondsHere(mine) - seconds0) / 3600), Math.Max(0, ScoreOf(con, recruit) - score0));
    }

    /// <summary>The Steam id of the account entered a code once: that is for good, deleting the account and signing up again does not give another entry (`referral_steam` outlives the account).</summary>
    static bool EnteredBySteam(Db con, long account) =>
        con.Scalar("SELECT 1 FROM referral_steam WHERE steam_id64 = (SELECT steam_id64 FROM accounts WHERE id = ?)", account) is not null;

    /// <summary>The recruits the recruiter's tiers count (counted: qualified and inside the weekly cap) and those the Discord milestone counts (counted and with Discord linked).</summary>
    static (long Counted, long Linked) ReferralCounts(Db con, long recruiter) =>
        ((long)con.Scalar("SELECT COUNT(*) FROM referrals WHERE recruiter_id = ? AND paid_ts IS NOT NULL", recruiter)!,
         (long)con.Scalar("SELECT COUNT(*) FROM referrals r WHERE r.recruiter_id = ? AND r.paid_ts IS NOT NULL AND EXISTS (SELECT 1 FROM discord_links l WHERE l.account_id = r.recruit_id)", recruiter)!);

    /// <summary>Brings a recruiter's recruits up to date, inside the caller's transaction: an unpaid recruit who is banned is dropped; one who now has the hours and the score qualifies; a qualified one is paid (counted)
    /// while fewer than `weekly_cap` were in the last 7 days, he is not held and he did not share the recruiter's device when he qualified (<see cref="SameDevice"/>, judged once and stored with the qualification); then, unless the recruiter is banned, locked, held or stopped from recruiting, each tier and Discord milestone the counts reach is written down and its reward, when one is set, paid. Only a step above what the recruiter had **before this
    /// check** is paid (the highest step on record or the count before the check, whichever is higher): a step the settings put within reach later (a reward set after the recruits were counted, a tier listed or an extra reward
    /// started later, a last tier lowered or raised) is written down unpaid and left to `admin referral pay-qualified`, whose dry run the operator reads first. `linkedNow`: the recruit whose new Discord link this check follows
    /// (he counts as not linked before it).</summary>
    void SettleReferrals(Db con, long recruiter, long? linkedNow = null)
    {
        var cfg = referral;
        var now = (long)Clock();
        var (countedBefore, linkedBefore) = ReferralCounts(con, recruiter);
        if (linkedNow is { } fresh && con.Scalar("SELECT 1 FROM referrals WHERE recruit_id = ? AND recruiter_id = ? AND paid_ts IS NOT NULL", fresh, recruiter) is not null) linkedBefore--;
        var paidThisWeek = (long)con.Scalar("SELECT COUNT(*) FROM referrals WHERE recruiter_id = ? AND paid_ts > ?", recruiter, now - 7 * 86400)!;
        foreach (var r in con.Rows("SELECT recruit_id, score_at_entry, seconds_at_entry, qualified_ts, same_device FROM referrals WHERE recruiter_id = ? AND revoked = 0 AND paid_ts IS NULL ORDER BY COALESCE(qualified_ts, 1 << 62), recruit_id", recruiter))
        {
            var recruit = (long)r[0];
            if (con.DeletePending(recruit)) continue;  // its row goes with it
            if (IsBanned(con, recruit)) { con.Exec("UPDATE referrals SET revoked = 1 WHERE recruit_id = ?", recruit); continue; }
            if (r[3] is DBNull)
            {
                var (hours, score) = ReferralProgress(con, recruit, Convert.ToDouble(r[1]), Convert.ToDouble(r[2]));
                if (hours < cfg.QualifyHours || score < cfg.QualifyScore) continue;
                con.Exec("UPDATE referrals SET qualified_ts = ? WHERE recruit_id = ?", now, recruit);
            }
            var shared = r[4] as long?;
            if (shared is null)  // at the qualification; also one an older image qualified after a rollback (those from before the column were judged when it was added, Store)
                con.Exec("UPDATE referrals SET same_device = ? WHERE recruit_id = ?", shared = SameDevice(con, recruit, recruiter, now) ? 1 : 0, recruit);
            if (shared == 1 || paidThisWeek >= cfg.WeeklyCap || con.AccountHeld(recruit)) continue;  // qualified and uncounted: the same device for good, the cap and a hold looked at again at the next check
            con.Exec("UPDATE referrals SET paid_ts = ? WHERE recruit_id = ?", now, recruit);
            paidThisWeek++;
        }
        if (PaysNothing(con, recruiter) || con.AccountHeld(recruiter) || Stopped(con, recruiter)) return;  // a banned, locked, held or stopped recruiter is paid nothing (his recruits are still brought up to date above)
        var (counted, linked) = ReferralCounts(con, recruiter);
        var before = new Dictionary<string, long> { ["tier"] = countedBefore, ["discord"] = linkedBefore };
        var onRecord = new Dictionary<string, long>();
        long OnRecord(string ladder)  // the highest number of the ladder on record, read once per ladder, before this check writes its rows
        {
            if (!onRecord.TryGetValue(ladder, out var top))
                onRecord[ladder] = top = (long)con.Scalar("SELECT COALESCE(MAX(recruits), 0) FROM referral_payouts WHERE recruiter_id = ? AND kind IN (?, ?)", recruiter, ladder, ladder + "_extra")!;
            return top;
        }
        foreach (var (kind, recruits, reward) in ReachedSteps(cfg, counted, linked, OnRecord))
        {
            var ladder = Ladder(kind);
            var pay = reward is not null && recruits > Math.Max(before[ladder], OnRecord(ladder));
            if (con.Exec("INSERT OR IGNORE INTO referral_payouts (recruiter_id, kind, recruits, paid_ts, paid) VALUES (?, ?, ?, ?, ?)", recruiter, kind, recruits, now, pay ? 1 : 0) > 0 && pay)
                NotifyReferral(con.Sharing(recruiter), StepNotice(kind), recruits, PayReferral(con.Sharing(recruiter), reward!));
        }
    }

    /// <summary>A recruit's hunterscore or hunt time changed (<see cref="HunterscoreIn"/>), or he linked Discord: his recruiter's recruits are brought up to date. Inside the caller's transaction.</summary>
    internal void SettleReferralOf(Db con, long recruit, bool linkedNow = false)
    {
        if (LiveReferrals && con.Scalar("SELECT recruiter_id FROM referrals WHERE recruit_id = ? AND revoked = 0", recruit) is long recruiter)
            SettleReferrals(con, recruiter, linkedNow ? recruit : null);
    }

    /// <summary>A restore or claim changed the account's hunterscore by what the backup held (<see cref="Restorer"/>): the same amount moves the score its entry counted from, so what the backup brought is not gained.</summary>
    internal void RebaseReferral(Db con, long recruit, double scoreBefore, double score)
    {
        var delta = score - scoreBefore;
        if (delta != 0) con.Exec("UPDATE referrals SET score_at_entry = score_at_entry + ? WHERE recruit_id = ?", delta, recruit);
    }

    public JsonNode? RewardJson(Reward? reward)
    {
        if (reward is null) return null;
        string Name(long id) => ItemInfo(id) is { } info ? ItemTexts.Shown("i", id, "name", Py.Str(info["name"])) : $"Item {id}";
        var json = new JsonObject
        {
            ["gm"] = reward.Gm, ["em"] = reward.Em,
            ["items"] = new JsonArray([.. reward.Items.Select(i => (JsonNode?)new JsonObject { ["id"] = i.Id, ["name"] = Name(i.Id), ["count"] = i.Count })]),
        };
        if (reward.Instead is { Length: > 0 } instead)  // only on what a payment paid: the items the account may not own more of, paid in gm$ (their gm$ are in `gm`)
            json["instead"] = new JsonArray([.. instead.Select(i => (JsonNode?)new JsonObject { ["id"] = i.Id, ["name"] = Name(i.Id), ["count"] = i.Count, ["gm"] = i.Gm })]);
        return json;
    }

    /// <summary>`GET /account/referral`: the account's code and link, whether and until when it can enter one, the code it entered, the qualification, its recruits (not yet qualified first, the closest to qualifying
    /// first, then the qualified by when) and the tiers and Discord milestones with what they give. The recruits are brought up to date first.</summary>
    public JsonObject ReferralStatus(long account, string site)
    {
        var cfg = referral;
        using var con = Con(account);
        var code = ReferralCodeOf(con, account);
        if (con.Scalar("SELECT 1 FROM referrals WHERE recruiter_id = ? AND revoked = 0 LIMIT 1", account) is not null)
        {
            con.Begin();
            SettleReferrals(con, account);
            con.Commit();
        }
        // a locked recruiter's handle and code are not shown (nor his entry's: a code is still entered, so none can be entered again)
        var entry = con.Rows($"SELECT CASE WHEN a.banned = {AccountDeletes.Flag} OR {Locks.Of()} THEN NULL ELSE a.handle END, CASE WHEN a.banned = {AccountDeletes.Flag} OR {Locks.Of()} THEN NULL ELSE c.code END"
                             + " FROM referrals r JOIN accounts a ON a.id = r.recruiter_id LEFT JOIN referral_codes c ON c.account_id = r.recruiter_id WHERE r.recruit_id = ?", account).FirstOrDefault();
        var until = ReferralEnterUntil(con, account);
        var canEnter = entry is null && !EnteredBySteam(con, account) && Clock() <= until;
        double Ratio(double have, double need) => need <= 0 ? 1 : Math.Min(have / need, 1);
        var recruits = con.Rows("SELECT r.recruit_id, a.handle, r.score_at_entry, r.seconds_at_entry, r.qualified_ts, r.paid_ts, EXISTS (SELECT 1 FROM discord_links l WHERE l.account_id = r.recruit_id)"
                                + $" FROM referrals r JOIN accounts a ON a.id = r.recruit_id WHERE r.recruiter_id = ? AND r.revoked = 0 AND a.banned <> {AccountDeletes.Flag} AND NOT {Locks.Of()}", account)  // a locked or deleted recruit is not listed; the counts still count him
            .Select(r =>
            {
                var (hours, score) = ReferralProgress(con, (long)r[0], Convert.ToDouble(r[2]), Convert.ToDouble(r[3]));
                return (Handle: (string)r[1], Hours: hours, Score: score, Qualified: r[4] as long?, Paid: r[5] is not DBNull, Linked: (long)r[6] == 1);
            })
            .OrderBy(r => r.Qualified is not null).ThenByDescending(r => Ratio(r.Hours, cfg.QualifyHours) + Ratio(r.Score, cfg.QualifyScore)).ThenByDescending(r => r.Qualified).ThenBy(r => r.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var (counted, linked) = ReferralCounts(con, account);
        // the highest step he was paid on a list is reached too: above his count only after `take-back --keep-rewards`, and not paid again
        long PaidTo(string ladder) => (long)con.Scalar("SELECT COALESCE(MAX(recruits), 0) FROM referral_payouts WHERE recruiter_id = ? AND paid = 1 AND kind IN (?, ?)", account, ladder, ladder + "_extra")!;
        var (tiersTo, discordTo) = (Math.Max(counted, PaidTo("tier")), Math.Max(linked, PaidTo("discord")));
        JsonArray Tiers(ReferralTier[] tiers, long n) => new([.. tiers.Select(t => (JsonNode?)new JsonObject { ["recruits"] = t.Recruits, ["reward"] = RewardJson(t.Reward), ["reached"] = n >= t.Recruits })]);
        JsonObject Extra(Reward? reward, ReferralTier[] tiers, long n) => new() { ["reward"] = RewardJson(reward), ["reached"] = ExtraReached(tiers, n) };
        return new JsonObject
        {
            ["code"] = code,
            ["link"] = $"{site}/join/{code}",
            ["stopped"] = Stopped(con, account),
            ["canEnter"] = canEnter,
            ["enterUntil"] = canEnter ? JsonValue.Create(until) : null,
            ["enteredCode"] = entry?[1] as string,
            ["recruiter"] = entry?[0] as string,
            ["qualification"] = new JsonObject { ["hours"] = cfg.QualifyHours, ["score"] = cfg.QualifyScore },
            ["recruits"] = new JsonArray([.. recruits.Select(r => (JsonNode?)new JsonObject
            {
                ["handle"] = r.Handle, ["hours"] = Math.Round(r.Hours, 2), ["score"] = (long)Math.Floor(r.Score), ["qualified"] = r.Qualified is not null, ["qualifiedAt"] = r.Qualified,
                ["discordLinked"] = r.Linked, ["paid"] = r.Paid,
            })]),
            ["qualifiedCount"] = (int)(long)con.Scalar("SELECT COUNT(*) FROM referrals WHERE recruiter_id = ? AND revoked = 0 AND qualified_ts IS NOT NULL", account)!,
            ["countedCount"] = (int)counted,
            ["tiers"] = Tiers(cfg.Tiers, tiersTo),
            ["discord"] = new JsonObject { ["linkedCount"] = linked, ["milestones"] = Tiers(cfg.DiscordMilestones, discordTo), ["extra"] = Extra(cfg.ExtraDiscordReward, cfg.DiscordMilestones, discordTo) },
            ["extraRecruit"] = Extra(cfg.ExtraRecruitReward, cfg.Tiers, tiersTo),
            ["recruitReward"] = RewardJson(cfg.RecruitReward),
        };
    }

    static string DescribeReward(Reward r) =>
        string.Join(", ", new[] { r.Gm > 0 ? $"{r.Gm} gm$" : null, r.Em > 0 ? $"{r.Em} em$" : null }.OfType<string>().Concat(r.Items.Select(i => $"{i.Count} x item {i.Id}")))
        + (r.Instead is { } instead ? $"; the gm$ include, instead of items the account may not own more of: {string.Join(", ", instead.Select(i => $"{i.Count} x item {i.Id} = {i.Gm} gm$"))}" : "");

    /// <summary>What the dry runs and the lines of `pay-qualified` and `pay-welcome` say a payment to the account `con` is scoped to is: <see cref="PlanReferral"/> as text, with the units that have no price and are not paid at all.</summary>
    string PlannedText(Db con, Reward reward, Dictionary<long, long>? planned = null)
    {
        var (paid, unpaid) = PlanReferral(con, reward, planned);
        return DescribeReward(paid) + (unpaid.Length > 0 ? $"; not given and not paid (every player has it, or no gm$ price): {string.Join(", ", unpaid.Select(i => $"{i.Count} x item {i.Id}"))}" : "");
    }

    /// <summary>`admin referral list`: for the recruiters (or the one account, as recruiter and as recruit) a line with the code and the counts, a line per recruit with his progress and state (`waiting`, `qualified` over the weekly cap
    /// and not yet counted, `qualified (not counted yet)` the cap not reached: the next check counts him, `qualified (same device)` never counted, `qualified (same device, not stored yet)` what the next check will store for one an older image qualified after a rollback, `qualified (held)` not counted while held, `paid` counted, `dropped`), and the milestones reached with whether their reward was paid. A held recruiter's line says so.</summary>
    public List<string> ReferralReport(long? only)
    {
        var cfg = referral;
        var lines = new List<string>();
        using var con = Store.Open();
        string Name(long id) => $"{id} {con.Scalar("SELECT handle FROM accounts WHERE id = ?", id)}";
        if (only is { } one && con.Rows("SELECT recruiter_id, entered_ts, welcome_ts FROM referrals WHERE recruit_id = ?", one).FirstOrDefault() is { } mine)
            lines.Add($"{Name(one)} entered the code of {Name((long)mine[0])} at {RewardEvents.Iso((long)mine[1])}; welcome reward {Welcome(mine[2])}{(Stopped(con, one) ? "; cancelled: his own code takes nobody" : "")}");
        foreach (var recruiter in con.Rows("SELECT DISTINCT recruiter_id FROM referrals WHERE ?1 IS NULL OR recruiter_id = ?1 ORDER BY recruiter_id", only).Select(r => (long)r[0]))
        {
            var (counted, linked) = ReferralCounts(con, recruiter);
            var capped = (long)con.Scalar("SELECT COUNT(*) FROM referrals WHERE recruiter_id = ? AND paid_ts > ?", recruiter, (long)Clock() - 7 * 86400)! >= cfg.WeeklyCap;
            lines.Add($"{Name(recruiter)}: code {con.Scalar("SELECT code FROM referral_codes WHERE account_id = ?", recruiter)}, {counted} counted, {linked} with Discord linked{(con.AccountHeld(recruiter) ? "; held: paid nothing" : "")}{(Stopped(con, recruiter) ? "; stopped from recruiting: paid nothing" : "")}");
            foreach (var r in con.Rows("SELECT recruit_id, score_at_entry, seconds_at_entry, qualified_ts, paid_ts, revoked, welcome_ts, same_device, cancelled_ts FROM referrals WHERE recruiter_id = ? ORDER BY entered_ts, recruit_id", recruiter))
            {
                var (hours, score) = ReferralProgress(con, (long)r[0], Convert.ToDouble(r[1]), Convert.ToDouble(r[2]));
                var state = r[8] is not DBNull ? "cancelled" : (long)r[5] == 1 ? "dropped" : r[4] is not DBNull ? "paid" : r[3] is DBNull ? "waiting"
                    : r[7] is 1L ? "qualified (same device)" : r[7] is DBNull && SameDevice(con, (long)r[0], recruiter, (long)Clock()) ? "qualified (same device, not stored yet)"
                    : con.AccountHeld((long)r[0]) ? "qualified (held)" : capped ? "qualified (over the weekly cap)" : "qualified (not counted yet)";
                lines.Add($"  {Name((long)r[0])}: {hours.ToString("0.##", CultureInfo.InvariantCulture)} of {cfg.QualifyHours.ToString(CultureInfo.InvariantCulture)} h, score +{score.ToString("0.##", CultureInfo.InvariantCulture)} of {cfg.QualifyScore}: {state}; welcome reward {Welcome(r[6])}");
            }
            foreach (var p in con.Rows("SELECT kind, recruits, paid FROM referral_payouts WHERE recruiter_id = ? ORDER BY kind DESC, recruits", recruiter))
                lines.Add($"  {p[0]} {p[1]} reached: {((long)p[2] == 1 ? "reward paid" : "no reward paid")}");
        }
        if (lines.Count == 0) lines.Add("no referral");
        return lines;
    }

    /// <summary>`admin referral revoke`: drops the recruit's entry while the recruiter has not been paid for him (it stays on record, so he cannot enter another code). The message says what happened; Done is false when nothing was dropped.</summary>
    public (bool Done, string Message) RevokeReferral(long recruit)
    {
        using var con = Con(recruit);
        con.Begin();
        if (con.Rows("SELECT paid_ts, revoked FROM referrals WHERE recruit_id = ?", recruit).FirstOrDefault() is not { } row) return (false, $"account {recruit} entered no code");
        if ((long)row[1] == 1) return (false, $"account {recruit}: the entry is already dropped");
        if (row[0] is not DBNull) return (false, $"account {recruit}: the recruiter was already paid for him; paid rewards stay");
        con.Exec("UPDATE referrals SET revoked = 1 WHERE recruit_id = ?", recruit);
        con.Commit();
        return (true, $"account {recruit}: the entry is dropped");
    }

    /// <summary>`admin referral pay-qualified`: pays the tier, Discord milestone and extra rewards that are set now to the recruiters who already reached them (while the reward was unset, or before the step was listed), once each.
    /// A position is paid once whichever step it is: a recruit's number already paid as a tier (or Discord milestone) is not paid again as an extra, and the reverse, so a tier listed above recruits already paid as extras lists nothing for them. Without `apply` only says what it would pay.</summary>
    public List<string> PayReferralMilestones(bool apply)
    {
        var cfg = referral;
        var lines = new List<string>();
        List<long> recruiters;
        using (var all = Store.Open())
            recruiters = [.. all.Rows("SELECT DISTINCT recruiter_id FROM referrals ORDER BY recruiter_id").Select(r => (long)r[0])];
        foreach (var recruiter in recruiters)
        {
            using var con = Con(recruiter);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            if (PaysNothing(con, recruiter) || con.AccountHeld(recruiter) || Stopped(con, recruiter)) continue;  // a banned, locked, held or stopped recruiter is paid nothing
            var (counted, linked) = ReferralCounts(con, recruiter);
            Dictionary<long, long>? planned = apply ? null : [];  // a dry run plans each step after the ones before it, as apply gives them
            foreach (var (kind, recruits, reward) in ReachedSteps(cfg, counted, linked, _ => 0).Where(s => s.Reward is not null))
            {
                if (con.Scalar("SELECT 1 FROM referral_payouts WHERE recruiter_id = ? AND kind IN (?, ?) AND recruits = ? AND paid = 1", recruiter, Ladder(kind), Ladder(kind) + "_extra", recruits) is not null) continue;
                lines.Add($"{recruiter} {con.Scalar("SELECT handle FROM accounts WHERE id = ?", recruiter)}: {kind} {recruits}: {(apply ? "paid" : "would pay")} {PlannedText(con, reward!, planned)}");
                if (!apply) continue;
                con.Exec("INSERT OR REPLACE INTO referral_payouts (recruiter_id, kind, recruits, paid_ts, paid) VALUES (?, ?, ?, ?, 1)", recruiter, kind, recruits, (long)Clock());
                NotifyReferral(con, StepNotice(kind), recruits, PayReferral(con, reward!));
            }
            con.Commit();
        }
        lines.Add(apply ? $"paid {lines.Count}" : $"dry run: {lines.Count} to pay; add --apply to pay");
        return lines;
    }

    /// <summary>What a recruiter's counts reach, as the rows of `referral_payouts`: each listed tier (`tier`) and Discord milestone (`discord`) the count has reached and, past the last one, each further recruit (`tier_extra`, `discord_extra`,
    /// `recruits` the number it is) with the extra reward (null: none is set). An empty list has no extra: a list with no steps pays nothing past them. `rowsUpTo(ladder)`: the extra positions up to it already have a row (or are covered
    /// by one of the ladder's other rows) and are left out, which keeps the work of a check constant as the count grows.</summary>
    static IEnumerable<(string Kind, long Recruits, Reward? Reward)> ReachedSteps(ReferralConfig cfg, long counted, long linked, Func<string, long> rowsUpTo)
    {
        foreach (var (kind, steps, extra, n) in new[] { ("tier", cfg.Tiers, cfg.ExtraRecruitReward, counted), ("discord", cfg.DiscordMilestones, cfg.ExtraDiscordReward, linked) })
        {
            foreach (var step in steps.Where(t => t.Recruits <= n)) yield return (kind, step.Recruits, step.Reward);
            for (var k = steps.Length > 0 ? Math.Max(steps[^1].Recruits, rowsUpTo(kind)) + 1 : n + 1; k <= n; k++) yield return (kind + "_extra", k, extra);
        }
    }

    /// <summary>The ladder a `referral_payouts` kind belongs to: `tier` for `tier` and `tier_extra`, `discord` for the other two.</summary>
    static string Ladder(string kind) => kind.Split('_')[0];

    /// <summary>How many further recruits the count has past the last step of the list (0 for an empty list).</summary>
    static long ExtraReached(ReferralTier[] steps, long n) => steps.Length > 0 ? Math.Max(0, n - steps[^1].Recruits) : 0;

    /// <summary>`admin referral mark-welcome`: marks as paid the welcome reward of the entries made at or after `since` that have no mark and **were paid**: the recruit has a "Referral reward" wallet row written at the entry. A server from before the
    /// marker wrote that row in the entry's own transaction, so its time is the entry's second or a few after it (up to 5 s are allowed for the transaction to cross a second); an entry made while the reward was unset has none and stays unmarked, for `pay-welcome`.
    /// A line per entry (account, handle, entry time) and the count; without `apply` it writes nothing.</summary>
    public List<string> MarkWelcomePaid(long since, bool apply)
    {
        var lines = new List<string>();
        List<(long Recruit, long Entered)> entries;
        using (var all = Store.Open())
            entries = [.. all.Rows("SELECT recruit_id, entered_ts FROM referrals WHERE welcome_ts IS NULL AND entered_ts >= ? ORDER BY entered_ts, recruit_id", since).Select(r => ((long)r[0], (long)r[1]))];
        foreach (var (recruit, entered) in entries)
        {
            using var con = Con(recruit);
            con.Begin(apply);
            if (con.Scalar("SELECT 1 FROM wallet_log WHERE account_id = $a AND summary LIKE ? AND ts BETWEEN ? AND ? + 5", ReferralSummary + "%", entered, entered) is null) continue;  // no payment at the entry: it stays for `pay-welcome`
            if (apply && con.Exec("UPDATE referrals SET welcome_ts = entered_ts WHERE recruit_id = ? AND welcome_ts IS NULL", recruit) == 0) continue;
            lines.Add($"{recruit} {con.Scalar("SELECT handle FROM accounts WHERE id = ?", recruit)}: entered at {RewardEvents.Iso(entered)}: {(apply ? "marked" : "would mark")}");
            con.Commit();
        }
        if (apply) Console.WriteLine($"referral mark-welcome: {lines.Count} entries made since {RewardEvents.Iso(since)} marked as paid");  // the run is on record in the log
        lines.Add(apply ? $"marked {lines.Count}" : $"dry run: {lines.Count} to mark; add --apply to mark");
        return lines;
    }

    static string Welcome(object? paidTs) => paidTs is DBNull or null ? "not paid" : "paid";

    /// <summary>`admin referral pay-welcome`: pays the welcome reward that is set now (`recruit_reward`) to every recruit whose entry paid none (<c>welcome_ts</c> empty: he entered a code while it was unset), once, and marks him;
    /// an entry the operator dropped, and a banned or locked account, are skipped. A line per recruit with what is paid (items he may not own more of as gm$). Without `apply` only says what it would pay and writes nothing.</summary>
    public List<string> PayWelcomeRewards(bool apply)
    {
        var reward = referral.RecruitReward;
        if (reward is null) return ["recruit_reward is not set: nothing to pay"];
        var lines = new List<string>();
        List<long> recruits;
        using (var all = Store.Open())
            recruits = [.. all.Rows("SELECT recruit_id FROM referrals WHERE revoked = 0 AND welcome_ts IS NULL ORDER BY entered_ts, recruit_id").Select(r => (long)r[0])];
        foreach (var recruit in recruits)
        {
            using var con = Con(recruit);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            if (PaysNothing(con, recruit) || con.Scalar("SELECT 1 FROM referrals WHERE recruit_id = ? AND revoked = 0 AND welcome_ts IS NULL", recruit) is null) continue;  // the second check: another command or a revoke came first
            lines.Add($"{recruit} {con.Scalar("SELECT handle FROM accounts WHERE id = ?", recruit)}: {(apply ? "paid" : "would pay")} {PlannedText(con, reward)}");
            if (apply)
            {
                con.Exec("UPDATE referrals SET welcome_ts = ? WHERE recruit_id = ?", (long)Clock(), recruit);
                NotifyReferral(con, "referral_code", 0, PayReferral(con, reward));
            }
            con.Commit();
        }
        lines.Add(apply ? $"paid {lines.Count}" : $"dry run: {lines.Count} to pay; add --apply to pay");
        return lines;
    }
}
