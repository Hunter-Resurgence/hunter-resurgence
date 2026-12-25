// The rewards of an event's personal mission beyond the gm$ and em$ (#1356): the items go into the lodge inventory and the trophy onto the trophies tab, in the transaction that completes the mission, once.
// The panel, the website's missions page and the launcher show the reward texts grouped: one line per distinct reward with a count.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The reward text of the subscription that makes ammunition unlimited: with `unlimited_ammo` on it changes nothing, so it is neither given nor shown.</summary>
    const string AmmoSubscription = "Unlimited Ammo Subscription";

    /// <summary>One distinct reward of a mission and how many lines of the catalogue list it: <paramref name="Kind"/> gm, em, item or trophy; for gm and em <paramref name="Amount"/> is the sum of the lines.</summary>
    sealed record RewardLine(string Kind, long? Amount, long? ItemId, string Name, string? Slot, int Count)
    {
        /// <summary>`name` is the text with its count (`6× First Aid Kit`), so a launcher that does not know `count` shows it too.</summary>
        public JsonObject ToJson() => new() { ["kind"] = Kind, ["amount"] = Amount, ["item_id"] = ItemId, ["name"] = Text, ["slot"] = Slot, ["count"] = Count };

        /// <summary>The line as the website's missions page shows it: `15000 gm$`, `6× First Aid Kit`, `Wind Indicator`.</summary>
        public string Text => Kind is "gm" or "em" || Count == 1 ? Name : $"{Count}× {Name}";
    }

    /// <summary>A mission's reward texts, one line per distinct reward: gm$ and em$ first, the trophy last, the others in the order each first appears in the catalogue. `N gm$` and `N em$` are currency (the lines' sum); a text that is
    /// an item the event's `mission_items` (facts: reward text to item id) names is that item, else the first catalogue item of that name (without its parenthesis; Camping Supplies is the 10 pack) (slot `item-&lt;id&gt;`); the text that is the <paramref name="eventName"/>'s `mission_trophy` (facts) is its trophy (slot `trophy-` + <see cref="TrophyImage"/>, its underscores as hyphens);
    /// anything else an item with no id and no picture. The subscription of <see cref="AmmoSubscription"/> is left out while `unlimited_ammo` is on.</summary>
    List<RewardLine> RewardLines(JsonNode? rewards, string? eventName, bool boosted = false)
    {
        var trophyText = eventName is null ? null : (string?)facts.EventOf(eventName)?["mission_trophy"];
        var lines = new List<RewardLine>();
        foreach (var text in Arr(rewards).OfType<JsonObject>().Select(x => Py.Str(G(x, "text", "")).Trim()))
        {
            RewardLine line;
            if (Reward.Match(text) is { Success: true } paid)
                line = new(paid.Groups[2].Value.ToLowerInvariant(), long.Parse(paid.Groups[1].Value), null, text, null, 1);
            else if (UnlimitedAmmo && string.Equals(text, AmmoSubscription, StringComparison.OrdinalIgnoreCase))
                continue;
            else if (ItemOf(eventName, text) is { } itemId)
                line = new("item", null, itemId, text, $"item-{itemId}", 1);
            else if (string.Equals(text, trophyText, StringComparison.OrdinalIgnoreCase))
                line = new("trophy", null, null, text, $"trophy-{TrophyImage(eventName!).Replace('_', '-')}", 1);
            else
                line = new("item", null, null, text, null, 1);
            var at = lines.FindIndex(l => l.Kind == line.Kind && (l.Kind is "gm" or "em" || string.Equals(l.Name, line.Name, StringComparison.OrdinalIgnoreCase)));
            if (at < 0)
                lines.Add(line);
            else
            {
                var sum = lines[at].Amount + line.Amount;
                lines[at] = lines[at] with { Count = lines[at].Count + 1, Amount = sum, Name = sum is { } n ? $"{n} {line.Kind}$" : line.Name };
            }
        }
        var now = Clock();  // `boosted` (a mission still to be completed): the pages show what is paid now, the amount a mission bonus running now makes of it (<see cref="Boosted"/>); a completed one shows what it paid
        return [.. lines.Select(l => boosted && l.Kind is "gm" or "em" && Boosted(l.Amount!.Value, now) is var (amount, mark) && mark.Length > 0 ? l with { Amount = amount, Name = $"{amount} {l.Kind}${mark}" } : l)
                        .OrderBy(l => l.Kind switch { "gm" => 0, "em" => 1, "trophy" => 3, _ => 2 })];
    }

    /// <summary>The event mission trophy's picture file, without extension: the event's `mission_trophy_image` (facts; an event key with no year, `christmas`, names one there so that a later year's trophy has a file of its own), else
    /// `&lt;event&gt;_mission`. A trophy already given keeps the address its row was written with.</summary>
    string TrophyImage(string eventName) => (string?)facts.EventOf(eventName)?["mission_trophy_image"] ?? $"{eventName}_mission";

    /// <summary>The catalogue item of a reward text: the one the event's `mission_items` names (the variant the mission means, where several items share the name), else the first of that name in the catalogue; null for neither.</summary>
    long? ItemOf(string? eventName, string text)
    {
        if (eventName is not null && facts.EventOf(eventName)?["mission_items"] is JsonObject map
            && map.FirstOrDefault(m => string.Equals(m.Key, text, StringComparison.OrdinalIgnoreCase)).Value is { } id && items.ContainsKey(Py.L(id)))
            return Py.L(id);
        return items.FirstOrDefault(i => i.Value is not null && string.Equals(Py.Str(G(i.Value, "name", "")).Split(" (")[0], text, StringComparison.OrdinalIgnoreCase)) is { Value: not null } item ? item.Key : null;
    }

    /// <summary>The event (of the facts file, running or not) whose personal missions list the mission (`missions`, or a pack of `mission_packs`); null for a regular mission.</summary>
    string? EventOfMission(long id) => facts.EventNames.FirstOrDefault(n => MissionsOfEvent(n).Contains(id));

    /// <summary>The item and trophy lines an event mission gives on completion; none for any other mission.</summary>
    (string Event, List<RewardLine> Lines)? Owed(MissionDef m) =>
        EventOfMission(m.Id) is { } e && RewardLines(m.Rewards, e).Where(l => l.Kind is "item" or "trophy").ToList() is { Count: > 0 } lines ? (e, lines) : null;

    /// <summary>An event mission's items and trophy, given once per account (`mission_rewards` records it; a mission opened again, or the catch-up after the completion, gives nothing more). Each item line is one inventory row
    /// per line of the catalogue (6 lines of one item, 6 rows) like an admin grant, up to the item's own limit; a text that is no catalogue item is not given. The trophy is a `Trophy/list` row (<see cref="AddEventTrophy"/>).
    /// Call inside a transaction; false when there is nothing to give or it was given.</summary>
    bool GiveMissionRewards(Db con, MissionDef m)
    {
        if (Owed(m) is not { } owed || con.Exec("INSERT OR IGNORE INTO mission_rewards (account_id, mission_id, ts) VALUES ($a, ?, ?)", m.Id, (long)Clock()) == 0)
            return false;
        var (eventName, lines) = owed;
        var ids = new List<long>();
        foreach (var l in lines.Where(l => l.ItemId is not null))
        {
            var room = (int)Math.Min(l.Count, Room(con, l.ItemId!.Value));
            ids.AddRange(Enumerable.Repeat(l.ItemId.Value, room));
            if (room < l.Count)
                Console.WriteLine($"mission reward: account {con.Account} mission {m.Id}: {l.Count - room} of {l.Count} x {l.Name} not given, the account may not own more");
        }
        if (ids.Count > 0)
            Give(con, ids);
        foreach (var l in lines.Where(l => l.Kind == "trophy"))
            AddEventTrophy(con, l.Name, TrophyImage(eventName), null);
        return true;
    }

    /// <summary>The item and trophy lines of the event missions `mission_rewards` records as given to the account.</summary>
    List<RewardLine> RecordedRewards(Db con) =>
        [.. con.Rows("SELECT mission_id FROM mission_rewards WHERE account_id = $a").SelectMany(r => missions.TryGetValue((long)r[0], out var m) && Owed(m) is { } owed ? owed.Lines : [])];

    /// <summary>The copies of the items won or given here that the account still holds, for an archive claim to put back as it does the bought ones (<see cref="KeepBought"/>). What was given: those missions' reward items,
    /// the present gifts given as items (`present_prizes` with `gm` 0) and the items on the wallet rows of referrals, the bug bounty, daily links, daily missions' special rewards and admin grants. Of each item at most as many as all of them gave, the fullest first and then the newest, and none
    /// with a `purchases` row (bought or restored). A copy used up is not made again.
    /// They come in that order, so over an item's limit the fullest stay, then the newest.</summary>
    IEnumerable<Bought> RewardCopies(Db con) =>
        RecordedRewards(con).Where(l => l.ItemId is not null).Select(l => (Item: l.ItemId!.Value, Count: (long)l.Count))
            .Concat(con.Rows("SELECT item, COUNT(*) FROM present_prizes WHERE account_id = $a AND gm = 0 GROUP BY item")
                // a summary may go on with " (in gm$ instead of ...)"
                .Concat(con.Rows("SELECT j.value, COUNT(*) FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND substr(w.summary, 1, instr(w.summary || ' (', ' (') - 1) IN (?, ?, ?, ?, ?) GROUP BY j.value",
                    ReferralSummary, BugBountySummary, DailyLinkSummary, GrantSummary, SpecialRewardSummary))
                .Select(r => (Item: (long)r[0]!, Count: (long)r[1]!)))
            .GroupBy(l => l.Item).SelectMany(g => con.Rows(
            "SELECT i.guid, i.metadata, i.units FROM items i WHERE i.account_id = $a AND i.item_id = ? AND NOT EXISTS (SELECT 1 FROM purchases p WHERE p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id) ORDER BY i.units DESC, i.guid DESC LIMIT ?",
            g.Key, g.Sum(l => l.Count)).Select(r => new Bought((long)r[0], g.Key, (string)r[1], r[2], null, 0, 0)));

    /// <summary>The trophy rows the account holds that it won here, as stored: of those missions, of the event days of its daily missions, of their special rewards, the community prize (the row marked `prize`) of each event in `event_prizes` and the
    /// places in `competition_prizes`. An archive claim puts them back (<see cref="PutBackTrophies"/>), as it keeps what they stand for.</summary>
    internal List<JsonObject> WonTrophies(Db con)
    {
        var names = RecordedRewards(con).Where(l => l.Kind == "trophy").Select(l => l.Name).Concat(facts.DailyTrophies.Values.Select(t => t.Name))
            .Concat(facts.Special?.Steps.Values.Select(s => s.Trophy?.Name).OfType<string>() ?? []).ToHashSet();
        var events = con.Rows("SELECT event FROM event_prizes WHERE account_id = $a").Select(r => (string)r[0]).ToHashSet();
        var places = con.Rows("SELECT competition, place FROM competition_prizes WHERE account_id = $a").Select(r => (Id: (long)r[0], Place: (int)(long)r[1])).ToList();
        bool Won(JsonObject t) => names.Contains(Py.Str(t["name"]))
            || t["prize"] is { } prize && events.Contains(Py.Str(prize))
            || t["competition_id"] is JsonValue c && c.TryGetValue<long>(out var id)
               && places.Any(p => p.Id == id && Py.Str(t["name"]) == $"{Py.Str(t["competition_name"])}: {Ordinal(p.Place)} place");
        return [.. con.Rows("SELECT node FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'").Select(r => JsonNode.Parse((string)r[0])!.AsObject()).Where(Won)];
    }

    /// <summary>The rows of <see cref="WonTrophies"/> back on the trophies tab, under new ids. One the account holds by now stays out: of the same name, and for a community prize with the same event's mark, for a
    /// competition's place of the same competition.</summary>
    internal static void PutBackTrophies(Db con, List<JsonObject> trophies)
    {
        foreach (var t in trophies)
        {
            var prize = t["prize"] is { } p ? Py.Str(p) : null;
            long? competition = t["competition_id"] is JsonValue c && c.TryGetValue<long>(out var id) ? id : null;
            if (con.Scalar("SELECT 1 FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list' AND json_extract(node, '$.name') = ?1 AND (?2 IS NULL OR json_extract(node, '$.prize') = ?2) AND (?3 IS NULL OR json_extract(node, '$.competition_id') = ?3)",
                    Py.Str(t["name"]), prize, competition) is not null)
                continue;
            t["id"] = (long)con.Scalar("SELECT COALESCE(MAX(CAST(id AS INTEGER)), 0) + 1 FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'")!;
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", Py.Str(t["id"]), t);
        }
    }

    /// <summary>`admin mission-rewards [--apply]`: the items and trophy of the event missions an account completed before they were given (#1356: the server before it paid none), once each. A mission a restore marked
    /// completed is the original's, whose rewards the player has: it is skipped. Without `apply` it only lists them.</summary>
    public List<string> MissionRewardsCatchUp(bool apply)
    {
        var lines = new List<string>();
        var given = 0;
        foreach (var account in Store.AccountIds())
        {
            using var con = Con(account);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            foreach (var id in con.Rows("SELECT mission_id FROM missions WHERE account_id = $a AND state = 3 AND COALESCE(kept, '') <> ? ORDER BY mission_id", RestoredMark).Select(r => (long)r[0]))
            {
                if (!missions.TryGetValue(id, out var m) || Owed(m) is not { } owed || con.Scalar("SELECT 1 FROM mission_rewards WHERE account_id = $a AND mission_id = ?", id) is not null)
                    continue;
                if (apply)
                    GiveMissionRewards(con, m);
                lines.Add($"{account} {con.Scalar("SELECT handle FROM accounts WHERE id = ?", account)}: mission {id}: {(apply ? "gave" : "would give")} {string.Join(", ", owed.Lines.Select(l => l.Text))}");
                given++;
            }
            if (apply)
                con.Commit();
        }
        lines.Add($"{(apply ? "gave" : "dry run: would give")} the items and trophy of completed event missions to {given} mission rows{(apply ? "" : "; add --apply to give")}");
        return lines;
    }
}
