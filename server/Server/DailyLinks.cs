// Daily links (#1563, docs/server.md#daily-links): the operator's own links on the Rewards page, each one opened once a day for a small reward. The server cannot know what a player does on the other site, so the reward is
// for the claim the page makes when it opens the link: once per account, link and UTC day, decided by the unique key of `daily_link_claims`. The links are a setting, empty until the operator fills it in.
// A promise and a rule for the texts: nothing is checked on the other site, and nothing may ask the player to follow, star, like or sign in there (probably because many sites forbid paid follows).
// The section is hidden and pays nothing until the operator sets links.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>One link of settings.json `daily_links`: `Key` is what a claim is recorded under (short, unique, stable), `Label` is shown as it is (a name, not translated), `Reward` what a claim pays.
/// A renamed key is a new link that pays again the same day; a changed address or label keeps the claims. The operator's real addresses are never put in the repository.
/// Keep items with an own limit out of `Reward`: once owned, each day's claim pays the item's full gm$ price instead (the wallet row says only `Daily reward`); an item with no price that cannot be given is left out and logged.</summary>
public sealed record DailyLinkEntry(string Key, string Url, string Label, Reward Reward)
{
    public const int Max = 10;

    static readonly string[] Fields = ["key", "url", "label", "reward"];

    public static string Shape => "daily_links: a list of at most " + Max + " {\"key\": \"profile\", \"url\": \"https://example.com/me\", \"label\": \"My profile\", \"reward\": {\"gm\": 50}}";

    /// <summary>The setting as it is in the file (absent or null: none); InvalidDataException says what is wrong with it. Item ids are checked against the catalogue by <see cref="State.LoadDailyLinks"/>.</summary>
    public static DailyLinkEntry[] Parse(JsonNode? node)
    {
        if (node is null) return [];
        if (node is not JsonArray rows) throw new InvalidDataException(Shape);
        if (rows.Count > Max) throw new InvalidDataException($"daily_links: at most {Max} links, {rows.Count} are listed");
        var links = new List<DailyLinkEntry>();
        foreach (var (row, n) in rows.Select((row, n) => (row, n)))
        {
            var where = $"daily_links[{n}]";
            if (row is not JsonObject o || o.Any(kv => !Fields.Contains(kv.Key))) throw new InvalidDataException(Shape);
            var key = Text(o, "key", where, 32);
            if (!key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) throw new InvalidDataException($"{where}.key: letters, digits, _ and - only");
            if (links.Any(l => string.Equals(l.Key, key, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException($"{where}.key: \"{key}\" is listed twice");
            var url = Text(o, "url", where, 500);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || url.Any(c => char.IsControl(c) || c is ' ' or '"' or '<' or '>'))
                throw new InvalidDataException($"{where}.url: an https address without a user name or password");
            var label = Text(o, "label", where, 60);
            if (label.Any(char.IsControl)) throw new InvalidDataException($"{where}.label: text without control characters");
            links.Add(new(key, url, label, Reward.Parse(o["reward"], $"{where}.reward") ?? throw new InvalidDataException($"{where}.reward: gm$, em$ or items, not nothing")));
        }
        return [.. links];
    }

    static string Text(JsonObject o, string field, string where, int max) =>
        o[field] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length >= 1 && text.Length <= max && text.Trim() == text ? text : throw new InvalidDataException($"{where}.{field}: text of 1 to {max} characters, no space at either end");
}

public sealed partial class State
{
    /// <summary>The `wallet_log` reason of every daily link reward. Not in the hunting statistics' other rewards: it is no play.</summary>
    public const string DailyLinkSummary = "Daily reward";

    volatile DailyLinkEntry[] dailyLinks = [];

    /// <summary>The `daily_links` setting in force as it is in the file (what <see cref="GmBonusWatch"/> compares the next read with), null for none.</summary>
    public string? DailyLinksJson { get; private set; }

    /// <summary>Sets the links from settings.json `daily_links` (Settings.cs checked its shape); an item id that is not in the catalogue is refused (InvalidDataException) and what is in force stays.</summary>
    public void LoadDailyLinks(JsonNode? cfg)
    {
        var read = DailyLinkEntry.Parse(cfg).Select((l, n) => l with { Reward = ExpandBundles(l.Reward, $"daily_links[{n}].reward") }).ToArray();
        foreach (var link in read)
            foreach (var (id, _) in link.Reward.Items)
                if (!Py.Truthy(ItemInfo(id))) throw new InvalidDataException($"daily_links: item {id} is not in the catalogue");
        dailyLinks = read;
        DailyLinksJson = cfg?.ToJsonString();
    }

    /// <summary>The UTC date a claim is recorded under.</summary>
    string Today() => DayOf(Clock()).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>`GET /account/daily-links`: each link in force (`key`, `label`, `url`, `reward`, `claimed` today) and `resetAt`, the next 00:00 UTC in Unix seconds (as the daily missions').</summary>
    public JsonObject DailyLinksStatus(long account)
    {
        using var con = Con(account);
        var claimed = con.Rows("SELECT link FROM daily_link_claims WHERE account_id = $a AND day = ?", Today()).Select(r => (string)r[0]).ToHashSet();  // recorded in lower case: a change of capitals in the setting is not another link
        return new JsonObject
        {
            ["links"] = new JsonArray([.. dailyLinks.Select(l => (JsonNode?)new JsonObject { ["key"] = l.Key, ["label"] = l.Label, ["url"] = l.Url, ["reward"] = RewardJson(l.Reward), ["claimed"] = claimed.Contains(l.Key.ToLowerInvariant()) })]),
            ["resetAt"] = ((long)Math.Floor(Clock() / 86400) + 1) * 86400,
        };
    }

    /// <summary>`POST /account/daily-links/claim`: pays the link's reward unless the account claimed it today (the unique key decides, also for two requests at once) and returns its address either way; null for a key that is not in force.</summary>
    public string? ClaimDailyLink(long account, string key)
    {
        if (dailyLinks.FirstOrDefault(l => l.Key == key) is not { } link) return null;
        using var con = Con(account);
        con.Begin();
        if (con.Exec("INSERT OR IGNORE INTO daily_link_claims (account_id, link, day, ts) VALUES ($a, ?, ?, ?)", link.Key.ToLowerInvariant(), Today(), (long)Clock()) > 0)
            PayReferral(con, link.Reward, DailyLinkSummary, explain: false);
        con.Commit();
        return link.Url;
    }
}
