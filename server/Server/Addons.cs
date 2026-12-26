// Add-ons (facts `addons`, docs/server.md#add-on-animals): animals beyond the original game's that a player can switch off for his hunts. What is on offer (settings `addons`), the player's switches, what a launch reports of its game,
// the set a hunt's first connect decides, and what a game that cannot load an add-on's animal is spared. The species' entries in the connect reply's lists: ClientSpecies.cs (AddAddonSpecies).
// The game reads a content file once, at its start, so a change of a switch counts only from the game's next start.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>settings.json `addons`: the ids of the add-ons on offer, in the facts' order; empty: none, and nothing of them is shown. Read again by <see cref="GmBonusWatch"/>.</summary>
    public volatile IReadOnlyList<string> OfferedAddons = [];

    /// <summary>`GET /account/addons`: the add-ons on offer and the account's switches, `{addons: [{id, on}]}`.</summary>
    public JsonObject AddonStatus(long account)
    {
        var off = Store.AddonsOff(account);
        return new() { ["addons"] = new JsonArray([.. OfferedAddons.Select(id => (JsonNode?)new JsonObject { ["id"] = id, ["on"] = !off.Contains(id) })]) };
    }

    /// <summary>What a launcher says of the game of a launch: the version of the permanent content package it mounted (0: none) and the ids of the add-ons it was started with, comma-separated.</summary>
    public readonly record struct LaunchContent(int Version, string? Addons);

    /// <summary>The `content_version` (a whole number from 1; absent: none mounted) and `addons` (add-on ids with commas; absent or empty: none) of a launcher's report or join form. An id this server does not know is left out. False: a bad value.</summary>
    public bool TryLaunchContent(string version, string addons, out LaunchContent content)
    {
        content = new(0, "");
        var number = 0;
        if (version != "" && !(int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0)) return false;
        if (addons != "" && !AddonList().IsMatch(addons)) return false;
        var named = AddonIds(addons);
        content = new(number, string.Join(',', facts.Addons.Keys.Where(named.Contains)));
        return true;
    }

    [GeneratedRegex(@"\A[a-z0-9_]{1,32}(,[a-z0-9_]{1,32}){0,15}\z")]
    private static partial Regex AddonList();

    static string[] AddonIds(string? list) => string.IsNullOrEmpty(list) ? [] : list.Split(',');

    /// <summary>What the request's <paramref name="launch"/> reported; nothing mounted for a launch without a report.</summary>
    LaunchContent LaunchReport(long account, string? launch)
    {
        if (launch is null) return new(0, "");
        using var con = Store.Open();
        return con.Rows("SELECT content_version, addons FROM addon_reports WHERE account_id = ?1 AND launch = ?2", account, launch).FirstOrDefault() is { } r
            ? new((int)(long)r[0]!, (string)r[1]!) : new(0, "");
    }

    /// <summary>What the account's newest launch reported (<see cref="AccountHasSpeciesContent"/>'s launch); null when nothing is known of its game: no launch, or one without a report.</summary>
    LaunchContent? NewestLaunchReport(long account)
    {
        using var con = Store.Open();
        return con.Rows("SELECT COALESCE(a.content_version, 0), COALESCE(a.addons, '') " + NewestReport + " LEFT JOIN addon_reports a ON a.account_id = ?1 AND a.launch = n.launch", account, Store.Now()).FirstOrDefault() is { } r
            ? new((int)(long)r[0]!, (string)r[1]!) : null;
    }

    /// <summary>The `community` version published when the content versions came in: a game that has the content and whose launcher reports no version (every released one, and a later one that does not know it) counts as this one.
    /// So it keeps what it was sent before, and nothing with a later number is sent to it. It stays when later packages are published: such a launcher cannot show it has them.</summary>
    internal const int UnreportedContentVersion = 14;

    /// <summary>The content version a game counts as: what it reported, else <see cref="UnreportedContentVersion"/> when it has the content; 0 for a game without it, which no content version keeps anything from
    /// (it is judged by the yes or no alone).</summary>
    static int VersionShown(int reported, bool content) => reported > 0 ? reported : content ? UnreportedContentVersion : 0;

    /// <summary><see cref="VersionShown"/> of the account's newest launch.</summary>
    int NewestContentVersion(long account) => VersionShown(NewestLaunchReport(account)?.Version ?? 0, AccountHasSpeciesContent(account));

    bool CanLoad(string addon, int version) => facts.Addons.TryGetValue(addon, out var a) && version >= a.MinContentVersion;

    /// <summary>The lowest content version that loads every add-on of the set; 0 for an empty one.</summary>
    int VersionFor(IEnumerable<string> addons) => addons.Select(id => facts.Addons.TryGetValue(id, out var a) ? a.MinContentVersion : 0).DefaultIfEmpty().Max();

    /// <summary>What a first connect decides for a hunt on the game's reserve number <paramref name="reserve"/> whose game reported <paramref name="game"/>: the add-ons on offer that have a population row there, that the game was
    /// started with and whose content it has. So a game asks its guests for no content its reserve's animals do not need.</summary>
    string[] AddonsFor(LaunchContent game, int reserve)
    {
        var started = AddonIds(game.Addons);
        return [.. OfferedAddons.Where(id => facts.Addons.TryGetValue(id, out var a) && a.Reserves.Contains(reserve) && started.Contains(id) && CanLoad(id, game.Version))];
    }

    /// <summary>The events during whose hunts the game cannot show an add-on's animal: a hunt that sends one has no add-on.</summary>
    static readonly string[] EventsWithoutAddons = ["halloween_brr", "whiterime_coming"];

    static bool HidesAddons(string? sentEvent) => EventsWithoutAddons.Contains(sentEvent);

    /// <summary>The add-ons of a multiplayer game whose host has not connected to it (else the game keeps them, <see cref="Games.Pin"/>): what his open hunt recorded, else what his first connect on the game's reserve number <paramref name="reserve"/> would decide at <paramref name="now"/>.</summary>
    string[] HostAddons(long host, int reserve, double now)
    {
        using (var con = Con(host))
            if (con.Rows("SELECT event, addons FROM expeditions WHERE account_id = $a AND end_ts IS NULL ORDER BY id DESC LIMIT 1").FirstOrDefault() is [string, var recorded])
                return AddonIds(recorded as string);
        return OfferedAddons.Count > 0 && NewestLaunchReport(host) is { } game && !HidesAddons(HostDecision(host, reserve, now).Sent) ? AddonsFor(game, reserve) : [];
    }

    /// <summary>Takes out the population rows of every add-on that is not among <paramref name="ids"/>.</summary>
    void DropAddonRows(JsonObject reply, IReadOnlyCollection<string> ids)
    {
        var dropped = facts.Addons.Values.Where(a => !ids.Contains(a.Id)).SelectMany(a => a.Rows).ToHashSet();
        if (dropped.Count > 0 && reply["populations"] is JsonArray rows)
            rows.RemoveAll(r => r is JsonObject row && Py.IsNum(row["index"]) && dropped.Contains((int)Py.L(row["index"])));
    }

    /// <summary>Ends the skill lists (a place per species id) before the add-on species at their end that are not among <paramref name="ids"/>; every account keeps their rows.</summary>
    void TrimAddonSkills(JsonNode? skills, IReadOnlyCollection<string> ids)
    {
        foreach (var list in new[] { skills?["tracking"], skills?["spotting"] })
            if (list is JsonArray places)
                while (places.Count > 0 && !facts.HasSpecies(places.Count - 1, ids))
                    places.RemoveAt(places.Count - 1);
    }

    /// <summary>The add-on whose mount a game without its content cannot build; the other's mount needs nothing.</summary>
    const string MountNeedingContent = "wolverine";

    /// <summary>The species a lodge reply leaves out, and a save keeps, for a game of this content version; null when it builds every mount.</summary>
    long? UnbuildableMount(int version) => facts.Addons.TryGetValue(MountNeedingContent, out var a) && version < a.MinContentVersion ? a.Species : null;

    /// <summary>The content version of the game of the request's <paramref name="launch"/> (<see cref="Store.LaunchOf(Store.Credential?)"/>): what its lodge replies and saves go by.</summary>
    public int ContentVersionOf(long account, string? launch) => VersionShown(LaunchReport(account, launch).Version, HasSpeciesContent(account, launch));
}
