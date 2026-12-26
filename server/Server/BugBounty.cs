// The bug bounty (#1560, docs/server.md#bug-bounty): when a GitHub issue that came from a player's report in the Discord forum is closed as completed, the reporter is paid once, by the issue's priority label.
// The repository's webhook (POST /hooks/github) triggers it; the ledger `bug_bounty` and its two unique keys (the issue, the forum post) decide what was paid. Every reward is a setting, none ships.
// It is paid by the webhook at the moment the issue is closed, never by a timer, a poll or the release workflow: that workflow's log is public and must not show anything about payments.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

/// <summary>settings.json `bug_bounty` (docs/server.md#bug-bounty), read again when the file changes. <see cref="Levels"/>: level name to reward (null: the level exists and pays nothing); the names are matched without case.
/// <see cref="Secret"/> is the webhook's shared secret: it is never printed (<see cref="ToString"/>).</summary>
public sealed class BugBountyConfig
{
    /// <summary>The level only `admin bounty pay` uses: a label is never matched to it. It is for a private report of a duplication, of cheating or of another player's data, paid with `--no-thread` under the
    /// number of the issue or pull request that fixes it, probably so that nothing public links the payment to the hole.</summary>
    public const string ExploitLevel = "exploit";
    /// <summary>The label that keeps an issue from paying.</summary>
    public const string NoBountyLabel = "no-bounty";
    const int MinSecret = 16;
    static readonly string[] Keys = ["levels", "repository", "forum", "closers", "skip_reporters", "secret", "rewarded_tag"];
    static readonly Regex Repo = new(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.ECMAScript);
    static readonly Regex LevelName = new(@"\A[A-Za-z0-9][A-Za-z0-9 _.-]{0,31}\z", RegexOptions.ECMAScript);
    static readonly Regex Login = new(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}(\[bot\])?\z", RegexOptions.ECMAScript);

    public required IReadOnlyDictionary<string, Reward?> Levels { get; init; }
    public required string Repository { get; init; }
    public required string Forum { get; init; }
    public required string[] Closers { get; init; }
    public required string[] SkipReporters { get; init; }
    public required string Secret { get; init; }
    // The role bot needs Manage Threads also without this tag: writing in an archived post unarchives it and only that permission archives it again; a locked post takes the message only with it.
    public string? RewardedTag { get; init; }

    /// <summary>The same settings with `f` applied to every level's reward (the bundles expanded).</summary>
    public BugBountyConfig Map(Func<Reward, Reward> f) => new()
    {
        Levels = Levels.ToDictionary(l => l.Key, l => l.Value is null ? null : f(l.Value), StringComparer.OrdinalIgnoreCase), Repository = Repository, Forum = Forum, Closers = Closers,
        SkipReporters = SkipReporters, Secret = Secret, RewardedTag = RewardedTag,
    };

    public override string ToString() => $"bug_bounty of {Repository}";  // never the secret

    /// <summary>The level of that name as the settings write it (the names are matched without case); null when there is none.</summary>
    public string? KeyOf(string name) => Levels.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The block as it is in the file, null when absent; InvalidDataException says what is wrong (never with the secret in it). Item ids are checked against the catalogue by <see cref="State.LoadBugBounty"/>.</summary>
    public static BugBountyConfig? Parse(JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonObject o) throw new InvalidDataException("bug_bounty: an object");
        foreach (var (key, _) in o)
            if (!Keys.Contains(key)) throw new InvalidDataException($"bug_bounty.{key}: unknown; the settings are {string.Join(", ", Keys)}");
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        string DiscordId(string key) => Text(o[key]) is { } s && LinkedRoles.IsDiscordId(s) ? s : throw new InvalidDataException($"bug_bounty.{key}: a Discord id, digits only");
        string[] Strings(string key, Func<string, bool> good, string what, bool required)
        {
            if (o[key] is null) return required ? throw new InvalidDataException($"bug_bounty.{key}: a list of {what}") : [];
            if (o[key] is not JsonArray rows || (required && rows.Count == 0) || rows.Any(r => Text(r) is not { } s || !good(s)))
                throw new InvalidDataException($"bug_bounty.{key}: a list of {what}");
            return [.. rows.Select(r => Text(r)!)];
        }
        var levels = new Dictionary<string, Reward?>(StringComparer.OrdinalIgnoreCase);
        const string LevelsShape = "bug_bounty.levels: an object of level name (letters, digits, space, dot, dash and underscore, up to 32) to reward";
        if (o["levels"] is not JsonObject given) throw new InvalidDataException(LevelsShape);
        foreach (var (name, reward) in given)
        {
            if (!LevelName.IsMatch(name)) throw new InvalidDataException(LevelsShape);
            if (levels.ContainsKey(name)) throw new InvalidDataException($"bug_bounty.levels.{name}: listed twice (the names are matched without case)");
            levels[name] = Reward.Parse(reward, $"bug_bounty.levels.{name}");
        }
        return new()
        {
            Levels = levels,
            Repository = Text(o["repository"]) is { } repo && Repo.IsMatch(repo) ? repo : throw new InvalidDataException("bug_bounty.repository: \"owner/name\""),
            Forum = DiscordId("forum"),
            Closers = Strings("closers", s => Login.IsMatch(s), "GitHub logins, at least one", true),
            SkipReporters = Strings("skip_reporters", LinkedRoles.IsDiscordId, "Discord ids, digits only", false),
            Secret = Text(o["secret"]) is { } secret && secret.Length >= MinSecret ? secret : throw new InvalidDataException($"bug_bounty.secret: the webhook's shared secret, at least {MinSecret} characters"),
            RewardedTag = o["rewarded_tag"] is null ? null : DiscordId("rewarded_tag"),
        };
    }
}

/// <summary>How <see cref="State.PayBounty"/> ended: `Paid` (written), `WouldPay` (a dry run), `Already` (the issue or the forum post is in the ledger), `Banned`, `Unlinked` (the Discord id is not linked to the account any more), `NoLevel`
/// (no such level, or one without a reward).</summary>
public enum BountyResult { Paid, WouldPay, Already, Banned, Unlinked, NoLevel }

/// <summary>What was paid (or would be): the reward, and the item ids given (an item the account may not own more of is left out).</summary>
public sealed record BountyOutcome(BountyResult Result, Reward? Reward = null, IReadOnlyList<long>? Items = null);

public sealed partial class State
{
    /// <summary>The `wallet_log` reason of every bug bounty payment.</summary>
    public const string BugBountySummary = "Bug report reward";

    volatile BugBountyConfig? bounty;

    /// <summary>The bug bounty settings in force; null: nothing is paid and the hook answers 404.</summary>
    public BugBountyConfig? BugBounty => bounty;

    /// <summary>Sets the bug bounty settings from settings.json `bug_bounty` (Settings.cs checked its shape); an item id that is not in the catalogue is refused (InvalidDataException) and what is in force stays.</summary>
    public void LoadBugBounty(JsonNode? cfg)
    {
        var read = BugBountyConfig.Parse(cfg)?.Map(r => ExpandBundles(r, "bug_bounty"));
        foreach (var reward in read?.Levels.Values.OfType<Reward>() ?? [])
            foreach (var (id, _) in reward.Items)
                if (!Py.Truthy(ItemInfo(id))) throw new InvalidDataException($"bug_bounty: item {id} is not in the catalogue");
        bounty = read;
    }

    /// <summary>The keyed hash of an issue number or a forum post id (`kind` "issue" or "thread"): HMAC-SHA256 with a key derived from the server's secret key file, like the Discord reward's, so `bug_bounty_paid` (which outlives the account) names neither.</summary>
    string BountyKey(string kind, string value) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(HMACSHA256.HashData(Store.JwtKey, "bug-bounty"u8), Encoding.ASCII.GetBytes($"{kind}:{value}")));

    /// <summary>"issue" or "thread" when that issue number or that forum post was paid (<c>bug_bounty_paid</c>: it stays when the account and its ledger rows are deleted), else null.</summary>
    string? BountyHeld(Db con, long issue, string? thread) =>
        con.Scalar("SELECT 1 FROM bug_bounty_paid WHERE hash = ?", BountyKey("issue", issue.ToString(CultureInfo.InvariantCulture))) is not null || con.Scalar("SELECT 1 FROM bug_bounty WHERE issue = ?", issue) is not null ? "issue"
        : thread is not null && (con.Scalar("SELECT 1 FROM bug_bounty_paid WHERE hash = ?", BountyKey("thread", thread)) is not null || con.Scalar("SELECT 1 FROM bug_bounty WHERE thread = ?", thread) is not null) ? "thread" : null;  // the ledger too: a database restored without its key file hashes differently, and an account that still exists is then still refused cleanly

    /// <summary>"issue" or "thread" when that issue number or forum post was paid before, else null.</summary>
    public string? BountyHolds(long issue, string? thread)
    {
        using var con = Store.Open();
        return BountyHeld(con, issue, thread);
    }

    /// <summary>The account linked to the Discord id; null when none is.</summary>
    public long? DiscordAccount(string discordId)
    {
        using var con = Store.Open();
        return con.Scalar("SELECT account_id FROM discord_links WHERE discord_id = ?", discordId) as long?;
    }

    /// <summary>Pays the level's reward for the issue (and the forum post `thread`, null for none) to the account, in one transaction: the wallet rows "Bug report reward" and the items (<see cref="PayReferral"/>: an item the account may not own more of pays its gm$ price in the gm$ row; so the wallet and item updates a running
    /// game reads too), the ledger row and an inbox message. `discordId` (null: not checked) must still be the account's linked Discord id. The issue and the thread are looked up under the write lock and are unique in the ledger, so two
    /// requests at once pay one. A dry run (<paramref name="apply"/> false) writes nothing and takes no lock.</summary>
    public BountyOutcome PayBounty(long issue, string? thread, long account, string? discordId, string level, bool apply = true)
    {
        var cfg = bounty;
        if (cfg?.KeyOf(level) is not { } key || cfg.Levels[key] is not { } reward) return new(BountyResult.NoLevel);
        using var con = Con(account);
        con.Begin(apply);
        if (discordId is not null && con.Scalar("SELECT 1 FROM discord_links WHERE account_id = $a AND discord_id = ?", discordId) is null) return new(BountyResult.Unlinked);
        if (PaysNothing(con, account)) return new(BountyResult.Banned);
        if (BountyHeld(con, issue, thread) is not null) return new(BountyResult.Already);
        if (!apply) return new(BountyResult.WouldPay, PlanReferral(con, reward).Paid);  // what apply pays: items given, items paid in gm$ instead
        var paid = PayReferral(con, reward, BugBountySummary);  // what was really paid: the gm$ include the price of an item the reporter may not own more of
        List<long> items = [.. paid.Items.SelectMany(i => Enumerable.Repeat(i.Id, (int)i.Count))];
        con.Exec("INSERT INTO bug_bounty (issue, thread, account_id, level, gm, em, item_ids, ts) VALUES (?, ?, $a, ?, ?, ?, ?, ?)",
                 issue, thread, key, paid.Gm, paid.Em, Py.Dumps(new JsonArray([.. items.Select(i => (JsonNode?)i)])), (long)Clock());
        con.Exec("INSERT INTO bug_bounty_paid (hash) VALUES (?)", BountyKey("issue", issue.ToString(CultureInfo.InvariantCulture)));
        if (thread is not null) con.Exec("INSERT INTO bug_bounty_paid (hash) VALUES (?)", BountyKey("thread", thread));
        if (paid.Gm > 0 || paid.Em > 0 || items.Count > 0)  // a level whose items cannot be given pays nothing: no message, as a referral step's
            Uploads.Notify(con, lang => BountyNotice(lang, paid, items));
        con.Commit();
        return new(BountyResult.Paid, paid, items);
    }

    string BountyNotice(string? lang, Reward reward, List<long> items)
    {
        var parts = new List<string>();
        var money = new[] { reward.Gm > 0 ? $"{reward.Gm} gm$" : null, reward.Em > 0 ? $"{reward.Em} em$" : null }.OfType<string>().ToList();
        if (money.Count > 0) parts.Add(InboxTexts.Say(lang, "bounty_wallet", InboxTexts.List(lang, money))
            + (reward.Instead is { } instead ? " " + InboxTexts.Say(lang, "bounty_instead_note", string.Join(", ", instead.Select(i => InboxTexts.Say(lang, "bounty_instead", i.Gm, i.Count, InboxItemName(lang, i.Id))))) : ""));
        if (items.Count > 0)
            parts.Add(InboxTexts.Say(lang, "bounty_inventory", string.Join(", ", items.GroupBy(i => i).Select(g => $"{g.Count()} x {InboxItemName(lang, g.Key)}"))));
        return InboxTexts.Say(lang, "bounty", InboxTexts.List(lang, parts));
    }

    /// <summary>The item's name in the language for an inbox message.</summary>
    // a definition of the install's (`item_id`, no `id`) has no text of any language here: only a correction of the English one applies to it
    string InboxItemName(string? lang, long id) =>
        ItemInfo(id) is { } info ? info["id"] is null ? ItemTexts.Shown("i", id, "name", Py.Str(info["name"])) : Py.Str(ItemTexts.Name(lang, info)!) : $"item {id}";

    /// <summary>The message the role bot posts in the paid forum post: it mentions the thread's owner and names the level and what was paid (the amounts of <see cref="BountyNotice"/>). Built from the level's name, numbers and catalogue names only, never from the issue's text;
    /// an `@` is dropped from the names, and the post's `allowed_mentions` lets only the owner be pinged anyway.</summary>
    internal string BountyThreadText(string owner, string level, Reward paid, IReadOnlyList<long> items)
    {
        static string Clean(string s) => s.Replace("@", "");
        string Name(long id) => ItemInfo(id) is { } info ? ItemTexts.Shown("i", id, "name", Py.Str(info["name"])) : $"item {id}";
        var parts = new[] { paid.Gm > 0 ? $"{paid.Gm.ToString("N0", CultureInfo.InvariantCulture)} gm$" : null, paid.Em > 0 ? $"{paid.Em.ToString("N0", CultureInfo.InvariantCulture)} em$" : null }.OfType<string>()
            .Concat(items.GroupBy(i => i).Select(g => $"{g.Count()} x {Clean(Name(g.Key))}"));
        return $"<@{owner}> This report was rewarded: {string.Join(", ", parts)} ({Clean(level)}). Thank you!";
    }

    /// <summary>`admin bounty pay`: pays the level's reward for the issue to the account `who` names (a Discord id: the account linked to it; else a user id or handle), once; the forum post `thread` is recorded with it (and, like the issue,
    /// paid once). Without `apply` only says what it would pay. Done is false when nothing was or would be paid; the message says why. `onOutcome` gets the level's key, what was paid (or would be, in a dry run) and the account.
    /// Operator rule: for a report from the forum always give `--thread`, also by hand: one thread is one reward, so a later issue linking it pays nothing.</summary>
    public (bool Done, string Message) PayBountyByHand(long issue, string who, string level, string? thread, bool apply, Action<string, BountyOutcome, long>? onOutcome = null)
    {
        if (bounty is not { } cfg) return (false, "bug_bounty is not set in settings.json");
        if (cfg.KeyOf(level) is not { } key || cfg.Levels[key] is null)
            return (false, $"unknown level {level}: the levels with a reward are {string.Join(", ", cfg.Levels.Where(l => l.Value is not null).Select(l => l.Key))}");
        var discordId = LinkedRoles.IsDiscordId(who) ? who : null;
        var account = discordId is not null ? DiscordAccount(discordId) : AdminApi.ResolveAccount(this, who) is { } id && Store.AccountExists(id) ? id : (long?)null;
        if (account is not { } found) return (false, discordId is not null ? "no account has linked that Discord id" : $"no account {who}");
        var handle = Store.HandleOf(found);
        if (thread is not null && (thread = BugBountyHook.ThreadId(thread)) is null) return (false, "the thread is not a forum post id");
        var outcome = PayBounty(issue, thread, found, discordId, key, apply);
        if (outcome.Result is BountyResult.Paid or BountyResult.WouldPay) onOutcome?.Invoke(key, outcome, found);
        return outcome.Result switch
        {
            BountyResult.Paid => (true, $"issue #{issue}: paid {key} ({DescribeReward(outcome.Reward!)}) to account {found} {handle}"),
            BountyResult.WouldPay => (true, $"issue #{issue}: would pay {key} ({DescribeReward(outcome.Reward!)}) to account {found} {handle}; add --apply to pay"),
            BountyResult.Already => (false, $"issue #{issue} or its thread was already paid"),
            BountyResult.Banned => (false, $"account {found} {handle} is banned, locked or being deleted"),
            _ => (false, "no account has linked that Discord id"),
        };
    }

    /// <summary>`admin bounty list`: the ledger (one account's with `only`), newest first, one line per payment, then the total per currency.</summary>
    public List<string> BountyReport(long? only)
    {
        var lines = new List<string>();
        long gm = 0, em = 0;
        using var con = Store.Open();
        foreach (var r in con.Rows("SELECT b.issue, b.thread, b.account_id, a.handle, b.level, b.gm, b.em, b.item_ids, b.ts FROM bug_bounty b JOIN accounts a ON a.id = b.account_id"
                                   + " WHERE ?1 IS NULL OR b.account_id = ?1 ORDER BY b.ts DESC, b.issue DESC", only))
        {
            var items = (JsonNode.Parse((string)r[7]) as JsonArray)?.Select(i => (long)i!).ToList() ?? [];
            gm += (long)r[5];
            em += (long)r[6];
            lines.Add($"#{r[0]} {RewardEvents.Iso((long)r[8])} account {r[2]} {r[3]}: {r[4]}, {r[5]} gm$, {r[6]} em${(items.Count > 0 ? ", items " + string.Join(" ", items) : "")}, thread {r[1] as string ?? "-"}");
        }
        lines.Add(lines.Count == 0 ? "no bug bounty paid" : $"total: {lines.Count} paid, {gm} gm$, {em} em$");
        return lines;
    }
}

/// <summary>The repository's `issues` webhook (POST /hooks/github): the signature of the raw body is checked first, then the closed, completed issue is traced to its forum post and the reporter is paid (<see cref="State.PayBounty"/>).
/// Every refusal and skip is one log line with the issue number and the reason, never the secret, the signature or the body.</summary>
public sealed class BugBountyHook(State state, LinkedRoles discord)
{
    /// <summary>The largest body taken (an `issues` delivery is a few KB; the issue's own text is at most 64 KB).</summary>
    public const long MaxBodyBytes = 1L << 20;
    /// <summary>Discord's epoch (2015-01-01T00:00:00Z) in Unix milliseconds: the bits above the 22nd of an id are the milliseconds since it.</summary>
    const long DiscordEpochMs = 1420070400000;
    const int MaxTags = 5;
    // the first line of the issue's body: `Discord report: <thread link>`, the link maybe with a message id after the thread's
    static readonly Regex ThreadLine = new(@"\ADiscord report: https://discord\.com/channels/\d{15,25}/(\d{15,25})(?:[/?#\s]|\z)", RegexOptions.ECMAScript);

    /// <summary>Where the lines go: the server's error output.</summary>
    public Action<string> Log { get; set; } = line => Console.Error.WriteLine(line);

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The member of an object; null for anything that is not one (a payload is signed, but a node of another type must not throw).</summary>
    static JsonNode? Get(JsonNode? n, string key) => (n as JsonObject)?[key];

    static Reply Answer(int status, string what) => new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store")], Py.DumpBytes(new JsonObject { ["status"] = what }), "hook");

    /// <summary>`X-Hub-Signature-256` is `sha256=` and the HMAC-SHA256 of the raw body keyed with the secret, in hex; compared in constant time.</summary>
    internal static bool Signed(byte[] body, string secret, string? header)
    {
        const string Prefix = "sha256=";
        if (header is not { } h || h.Length != Prefix.Length + 64 || !h.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        byte[] given;
        try { given = Convert.FromHexString(h.AsSpan(Prefix.Length)); }
        catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body), given);
    }

    /// <summary>The words after `admin bounty pay`: the issue number, who, the level and exactly one of `--thread <forum post id>` and `--no-thread` (a private report has no thread; a forum report's thread is recorded, so one thread is one reward), `--apply` and `--quiet`
    /// (no message and no tag in the thread). Null: a usage error.</summary>
    public static (long Issue, string Who, string Level, string? Thread, bool Apply, bool Quiet)? ParsePayArgs(string[] words)
    {
        if (words is not [var issueText, var who, var level, .. var options] || !long.TryParse(issueText, NumberStyles.None, CultureInfo.InvariantCulture, out var issue) || issue < 1) return null;
        var (apply, quiet, noThread, thread) = (false, false, false, (string?)null);
        for (var i = 0; i < options.Length; i++)
            if (options[i] == "--apply") apply = true;
            else if (options[i] == "--quiet") quiet = true;
            else if (options[i] == "--no-thread") noThread = true;
            else if (options[i] == "--thread" && i + 1 < options.Length && thread is null && BugBountyHook.ThreadId(options[++i]) is { } id && LinkedRoles.IsDiscordId(id)) thread = id;
            else return null;
        return noThread == (thread is null) ? (issue, who, level, thread, apply, quiet) : null;
    }

    /// <summary>A thread id as the ledger and its hashes hold it: digits only, no leading zero (the hook and `admin bounty pay --thread` both go through this); null for anything else.</summary>
    public static string? ThreadId(string? raw) =>
        long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id.ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>The time a Discord id (a snowflake) was made, in Unix milliseconds.</summary>
    public static long CreatedMs(long snowflake) => (snowflake >> 22) + DiscordEpochMs;

    Reply Skip(long issue, string why)
    {
        Log($"bug bounty: issue #{issue}: {why}");
        return Answer(200, "ignored");
    }

    /// <summary>A delivery that failed with nothing written: 500 and one log line with the issue number. GitHub never sends a failed delivery again by itself: the operator redelivers it by hand from the webhook's "Recent Deliveries" (kept 3 days), or pays it with `admin bounty pay`.</summary>
    Reply Failed(long issue, string why, string what)
    {
        Log($"bug bounty: issue #{issue}: {why}; answered 500 and nothing was written: resend the delivery from the webhook's Recent Deliveries (3 days) or pay it with `admin bounty pay`");
        return Answer(500, what);
    }

    public async Task<Reply> Handle(Req r)
    {
        if (state.BugBounty is not { } cfg) return Answer(404, "off");
        if (!Signed(r.Body, cfg.Secret, r.Header("X-Hub-Signature-256")))
        {
            Log("bug bounty: delivery refused: the signature is missing or wrong");
            return Answer(401, "signature");
        }
        if (r.Header("X-GitHub-Event") != "issues") return Answer(200, "ignored");  // the `ping` of a new webhook, or an event the webhook should not have
        JsonObject? body;
        try { body = JsonNode.Parse(r.Body) as JsonObject; }
        catch (JsonException) { body = null; }
        if (body is null)
        {
            Log("bug bounty: delivery refused: the body is not a JSON object");
            return Answer(400, "invalid");
        }
        if (Text(body["action"]) != "closed" || body["issue"] is not JsonObject issue) return Answer(200, "ignored");  // opened, labeled, edited, ...: no line, there is one for most deliveries
        if (issue["number"] is not JsonValue n || !n.TryGetValue<long>(out var number) || number < 1)
        {
            Log("bug bounty: a closed issue without a number");
            return Answer(200, "ignored");
        }
        if (Text(issue["state_reason"]) != "completed") return Skip(number, $"closed as {Printable(Text(issue["state_reason"]) ?? "no reason")}, not completed");
        if (!string.Equals(Text(Get(body["repository"], "full_name")), cfg.Repository, StringComparison.OrdinalIgnoreCase)) return Skip(number, "not of the repository of the settings");
        // Why these checks: an issue's author can close it himself. The priority label counts as the maintainer's approval, since only people with triage rights can set it. The author is checked because he can
        // still edit the body, and so the thread that is paid, after the label was set.
        var closer = Text(Get(body["sender"], "login"));
        if (closer is null || !cfg.Closers.Contains(closer, StringComparer.OrdinalIgnoreCase)) return Skip(number, $"closed by {Printable(closer ?? "nobody")}, who is not one of the closers");
        var author = Text(Get(issue["user"], "login"));  // the body is the author's to edit after a maintainer approved the issue: only a closer's own issue names the payee
        if (author is null || !cfg.Closers.Contains(author, StringComparer.OrdinalIgnoreCase)) return Skip(number, $"opened by {Printable(author ?? "nobody")}, who is not one of the closers (`admin bounty pay` pays it)");
        var labels = (issue["labels"] as JsonArray)?.Select(l => Text(Get(l, "name"))).OfType<string>().ToList() ?? [];
        if (labels.Contains(BugBountyConfig.NoBountyLabel, StringComparer.OrdinalIgnoreCase)) return Skip(number, $"has the label {BugBountyConfig.NoBountyLabel}");
        var firstLine = (Text(issue["body"]) ?? "").Split('\n', 2)[0].TrimEnd('\r');
        if (ThreadLine.Match(firstLine) is not { Success: true } link || ThreadId(link.Groups[1].Value) is not { } thread || !long.TryParse(thread, NumberStyles.None, CultureInfo.InvariantCulture, out var threadId))
            return Skip(number, "no \"Discord report: <thread link>\" on the first line of its body");  // an all-zeros or too long id is no thread
        var levels = labels.Select(cfg.KeyOf).OfType<string>().Where(k => !k.Equals(BugBountyConfig.ExploitLevel, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (levels.Count == 0) return Skip(number, "no priority label");
        if (levels.Count > 1) return Skip(number, "more than one priority label");
        var level = levels[0];
        if (cfg.Levels[level] is null) return Skip(number, $"the level {level} has no reward");
        if (state.BountyHolds(number, thread) is { } held) return Skip(number, $"already paid: the {held} was paid before");

        (int Status, JsonObject? Body) read;
        try { read = await discord.BotCall(HttpMethod.Get, $"/channels/{thread}"); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return Failed(number, $"reading the Discord thread failed: {e.Message}", "discord");
        }
        if (read.Status == 404) return Skip(number, "Discord has no such thread");
        if (read.Status != 200 || read.Body is not { } channel)
        {
            return Failed(number, $"Discord answered {read.Status} reading the thread" + (read.Status == 403 ? " (the role bot cannot see the forum)" : ""), "discord");
        }
        var (owner, notOwner) = PostOwner(channel, cfg.Forum);
        if (owner is null) return Skip(number, notOwner!);
        if (!DateTimeOffset.TryParse(Text(issue["created_at"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var opened)) return Skip(number, "no time of creation");
        // Older than the issue: a player who reports a bug that already has an issue may be linked in it (`Discord report:`) to get the release reply, and gets no bounty.
        if (CreatedMs(threadId) >= opened.ToUnixTimeMilliseconds()) return Skip(number, "its thread is not older than the issue");
        if (cfg.SkipReporters.Contains(owner)) return Skip(number, "its thread is a skipped reporter's");
        if (state.DiscordAccount(owner) is not { } account) return Skip(number, "the owner of its thread has no account with Discord linked");

        BountyOutcome paid;
        try { paid = state.PayBounty(number, thread, account, owner, level); }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            return Failed(number, $"the payment was not written: {e.Message}", "database");
        }
        switch (paid.Result)
        {
            case BountyResult.Paid:
                Log($"bug bounty: issue #{number}: paid {level} to account {account}, thread {thread}");
                _ = Announce(number, thread, level, paid, cfg.RewardedTag, cfg.Forum, account, channel);  // after the reply: GitHub waits 10 s, Discord may take longer; a failure is only logged
                return Answer(200, "paid");
            case BountyResult.Already: return Skip(number, "already paid: it was paid before");
            // Nothing else records this debt: only this log line, which is cleared after 30 days (the level is on the GitHub issue).
            case BountyResult.Banned: return Skip(number, $"account {account} is banned, locked or being deleted");
            case BountyResult.NoLevel: return Failed(number, $"the level {level} has no reward now: the settings changed during the delivery", "settings");
            default: return Failed(number, $"account {account} is no longer linked to that Discord id: it changed during the delivery", "account");
        }
    }

    /// <summary>The owner of the forum post `channel` when it is in `forum` (and, with `account`, when that account is the one linked to the owner's Discord id); else null and why. The one check of the hook (before it pays) and of <see cref="Announce"/>: a message is
    /// posted only in a post of the bounty forum that belongs to the player paid.</summary>
    (string? Owner, string? Why) PostOwner(JsonObject channel, string forum, long? account = null)
    {
        if (Text(channel["parent_id"]) != forum) return (null, "its thread is not in the forum of the settings");
        if (Text(channel["owner_id"]) is not { } owner || !LinkedRoles.IsDiscordId(owner)) return (null, "its thread has no owner");
        return account is { } paid && state.DiscordAccount(owner) != paid ? (null, "its thread's owner is not the account that was paid") : (owner, null);
    }

    /// <summary>The forum post as the role bot reads it; null and why when it cannot (nothing is written).</summary>
    async Task<(JsonObject? Channel, string? Why)> ReadThread(string thread)
    {
        try
        {
            var (status, body) = await discord.BotCall(HttpMethod.Get, $"/channels/{thread}");
            return status == 200 && body is not null ? (body, null) : (null, $"Discord answered {status} reading the thread");
        }
        catch (Exception e)
        {
            return (null, $"reading the thread failed: {e.Message}");
        }
    }

    /// <summary>The dry run of `admin bounty pay --thread`: one line saying where <see cref="Announce"/> would post for the account, or why it would not (a read of the post only; nothing is written).</summary>
    internal async Task<string> Preview(string thread, string forum, long account, string? tag)
    {
        try
        {
            var (channel, why) = await ReadThread(thread);
            if (channel is null) return $"cannot check thread {thread} ({why}): it is not known whether the message would be posted";
            var (owner, refused) = PostOwner(channel, forum, account);
            return owner is null ? $"would post nothing in thread {thread}: {refused}" : $"would post the reward message in thread {thread} (a post of the forum, owned by the account paid)" + (tag is null ? "" : " and set the Rewarded tag");
        }
        catch (Exception e)
        {
            return $"cannot check thread {thread}: {e.Message}";
        }
    }

    /// <summary>After a payment for a forum post: the role bot posts one message in it (<see cref="State.BountyThreadText"/>), then adds the "Rewarded" tag when `tag` is set, keeping the tags the post has. Only a post of `forum` owned by the player
    /// of `account` gets either (<see cref="PostOwner"/>); otherwise nothing is posted and Why says so. An archived post (the release's replies archive it, and an idle one archives itself) is archived again after what was written; the tag is edited while
    /// the same request unarchives it. `channel` is the post as the hook read it; null: it is read here. Every failure is logged with the issue number and never undoes the payment.
    /// A message that failed is not posted later: the operator writes it in the post by hand.
    /// Returns whether the message was posted, whether the post has the tag now and why nothing was done, if so.</summary>
    internal async Task<(bool Posted, bool Tagged, string? Why)> Announce(long issue, string thread, string level, BountyOutcome paid, string? tag, string forum, long account, JsonObject? channel = null)
    {
        async Task<bool> Call(HttpMethod method, string path, JsonObject json, string what, string needs)
        {
            try
            {
                var (status, _) = await discord.BotCall(method, path, json);
                if (status is >= 200 and < 300) return true;
                Log($"bug bounty: issue #{issue}: Discord answered {status} {what}" + (status == 403 ? $" ({needs})" : ""));
            }
            catch (Exception e)  // the hook does not await this: whatever it is, it is logged here
            {
                Log($"bug bounty: issue #{issue}: {what} failed: {e.Message}");
            }
            return false;
        }
        (bool, bool, string?) Refused(string why)
        {
            Log($"bug bounty: issue #{issue}: {why}, nothing was posted");
            return (false, false, why);
        }
        bool posted = false, tagged = false;
        try
        {
            if (channel is null)
            {
                var (read, why) = await ReadThread(thread);
                if (read is null) return Refused(why!);
                channel = read;
            }
            var (owner, refusal) = PostOwner(channel, forum, account);
            if (owner is null) return Refused(refusal!);
            var archived = Get(channel["thread_metadata"], "archived") is JsonValue a && a.TryGetValue<bool>(out var isArchived) && isArchived;
            var message = new JsonObject
            {
                ["content"] = state.BountyThreadText(owner, level, paid.Reward!, paid.Items!),
                ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray(), ["users"] = new JsonArray { owner } },  // only the owner can be pinged, whatever the text holds
            };
            posted = await Call(HttpMethod.Post, $"/channels/{thread}/messages", message, "posting the message", "the role bot needs Send Messages in Threads, and Manage Threads for a locked post");
            var wrote = posted;
            if (tag is not null)
            {
                var tags = (channel["applied_tags"] as JsonArray)?.Select(Text).OfType<string>().ToList() ?? [];
                if (tags.Contains(tag)) tagged = true;
                else if (tags.Count >= MaxTags) Log($"bug bounty: issue #{issue}: the thread has {MaxTags} tags already, the Rewarded tag was not added");
                else
                {
                    tags.Add(tag);
                    var edit = new JsonObject { ["applied_tags"] = new JsonArray([.. tags.Select(t => (JsonNode?)t)]) };
                    if (archived) edit["archived"] = false;
                    if (await Call(HttpMethod.Patch, $"/channels/{thread}", edit, "adding the Rewarded tag", "the role bot needs Manage Threads")) tagged = wrote = true;
                }
            }
            if (archived && wrote) await Call(HttpMethod.Patch, $"/channels/{thread}", new JsonObject { ["archived"] = true }, "archiving the thread again", "the role bot needs Manage Threads");
            return (posted, tagged, null);
        }
        catch (Exception e)  // not a Discord call: the database, the text; the hook does not await this
        {
            Log($"bug bounty: issue #{issue}: announcing in the thread failed: {e.Message}");
            return (posted, tagged, $"failed: {e.Message}");
        }
    }

    static string Printable(string s) => State.Printable(s);
}

public static class BugBountyApi
{
    /// <summary>`POST /hooks/github` on the website's domain, when the Discord application and the role bot are set (it reads the forum with the bot, [docs/server.md](docs/server.md#bug-bounty)).</summary>
    public static void MapBugBounty(this WebApplication app, Game game)
    {
        if (app.Services.GetService<BugBountyHook>() is not { } hook) return;
        app.MapPost("/hooks/github", async (HttpContext ctx) =>
            {
                var on = game.State!.BugBounty is not null;
                if (!on || ctx.Request.ContentLength > BugBountyHook.MaxBodyBytes)
                {
                    AccountApi.NoBody(ctx);  // never read
                    return on ? Reply413 : Reply404;
                }
                ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = BugBountyHook.MaxBodyBytes;  // a chunked body has no length to check; set after the refusal, or the server would close the connection its reply kept open
                return await hook.Handle(await Req.ReadAsync(ctx));
            })
            .RequireHost(game.Web).WithName("BugBountyHook").WithGroupName("game").WithTags("Bug bounty (web_host, GitHub webhook)")
            .WithSummary("The repository's `issues` webhook: pays the reporter of a closed, completed issue")
            .WithDescription("Needs `bug_bounty` in the settings (404 without) and the signature `X-Hub-Signature-256` of the raw body (401). Acts only on `closed` with `state_reason` `completed` from the settings' repository, closed by one of its closers; "
                             + "every other delivery answers 200 and does nothing. 500 (one log line with the issue number) when Discord, the database or a settings change failed the payment: GitHub does not send it again by itself; the operator resends the delivery by hand from the webhook's Recent Deliveries (3 days) or pays with `admin bounty pay`.");
    }

    static readonly Reply Reply404 = new(404, [("Content-Type", "application/json")], Py.DumpBytes(new JsonObject { ["status"] = "off" }), "hook");
    static readonly Reply Reply413 = new(413, [("Content-Type", "application/json")], Py.DumpBytes(new JsonObject { ["status"] = "too large" }), "hook");
}
