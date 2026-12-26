// The running seasonal event's community missions (facts `events.<name>.community`): objectives that every player who plays events counts
// toward together. A target is the facts' number divided by the `event_community_divisor` setting, rounded up; each contributor is paid once.
// Also the launcher's and the website's event panel (GET /account/events/panel). docs/server.md, "Seasonal events".
// The shipped Halloween event's list is empty because the original's numbers are not known.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>A community mission: its title is read like a mission objective's; <paramref name="Target"/> is the facts' number, before the divisor.</summary>
    sealed record CommunityDef(long Id, string Title, Rule Rule, long Target, long Gm, long Em);

    /// <summary>The configured event and its community missions, one value replaced in one write (<see cref="SetSeasonal"/>): whatever uses both reads it once.</summary>
    sealed record EventInForce(SeasonalEvent? Event, IReadOnlyList<CommunityDef> Community);

    volatile EventInForce eventInForce = new(null, []);

    /// <summary>settings.json `event_community_divisor` (at least 1): a community mission needs ceil(target / divisor).</summary>
    // The default is 20 because this community is far smaller than the original's.
    public int CommunityDivisor { get; set; } = 20;

    long Needed(CommunityDef c) => (c.Target + CommunityDivisor - 1) / CommunityDivisor;

    Func<string, Rule>? communityRule;  // the mission reader's, kept from the start for an event read again (SetSeasonal)

    /// <summary><paramref name="e"/> with its community missions (none without an event or facts for it, and none on a local server, which reads no missions and so has no <see cref="communityRule"/>).</summary>
    EventInForce EventInForceOf(SeasonalEvent? e)
    {
        var list = new List<CommunityDef>();
        if (communityRule is { } rule)
            foreach (var c in ((e is null ? null : facts.EventOf(e.Name)?["community"] as JsonArray) ?? []).OfType<JsonObject>())
            {
                var title = Py.Str(G(c, "title", ""));
                list.Add(new(Py.L(c["id"]), title, rule(title), Math.Max(1, (long)Num(c["target"])), (long)Num(c["gm"]), (long)Num(c["em"])));
            }
        return new(e, list);
    }

    /// <summary>How many the players have counted together for this community mission of the event.</summary>
    static long Progress(Db con, string eventName, CommunityDef c) =>
        (long)con.Scalar("SELECT COALESCE(SUM(count), 0) FROM community_progress WHERE event = ? AND mission_id = ?", eventName, c.Id)!;

    /// <summary>A hunt's event (from <see cref="MissionEvent"/>, inside the heartbeat's transaction) counts 1 for each community mission of the running event it meets
    /// that is not done yet, when the hunt of the event row <paramref name="eventId"/> recorded that the event ran for it (`Sent` of its <see cref="EventDecision"/>: the host's for a multiplayer hunt, whatever the player's own setting is; <see cref="State.HuntEventSent"/>, so a tutorial's events, which the hunt's event does not judge, count nothing); a hunt with no
    /// record (no connect) counts for a player who plays events.</summary>
    void CommunityCount(Db con, Kind kind, Func<Rule, bool> meets, long eventId)
    {
        var (e, community) = eventInForce;
        if (community.Count == 0 || e is null || !e.Running(Clock()))
            return;
        if (HuntEventSent(con, eventId) is { } recorded
                ? recorded != e.Name : e.OptOut && con.Scalar("SELECT seasonal_events FROM accounts WHERE id = ?", con.Account) is 0L)
            return;
        foreach (var c in community.Where(c => c.Rule.Kind == kind && meets(c.Rule)).ToList())
            if (Progress(con, e.Name, c) < Needed(c))
            {
                con.Exec("INSERT INTO community_progress (event, mission_id, account_id, count) VALUES (?, ?, ?, 1)"
                         + " ON CONFLICT (event, mission_id, account_id) DO UPDATE SET count = count + 1", e.Name, c.Id, con.Account);
                con.Counted?.Add(new JsonObject { ["community"] = c.Id });
            }
    }

    /// <summary>The player's reward of each done community mission they counted for and were not paid yet (a heartbeat, after its events): gm$ and em$ through
    /// <see cref="AddCurrency"/>, update 15 into `updates`, a toast. A hunt changes only its own player's wallet, so every contributor is paid at their own next heartbeat.</summary>
    // Whoever sends no heartbeat before the operator removes the event is not paid: leave it set for a while after a mission is reached.
    void CommunityPay(Db con, JsonArray updates)
    {
        var (e, community) = eventInForce;  // read before the wait for the write lock: progress of one event is never paid by another's missions
        if (community.Count == 0 || e is null
            || con.Scalar("SELECT 1 FROM community_progress WHERE event = ? AND account_id = $a AND paid = 0 AND count > 0", e.Name) is null)
            return;
        con.Begin();
        foreach (var c in community.Where(c => Progress(con, e.Name, c) >= Needed(c)).ToList())
        {
            if (con.Exec("UPDATE community_progress SET paid = 1 WHERE event = ? AND mission_id = ? AND account_id = ? AND paid = 0 AND count > 0", e.Name, c.Id, con.Account) == 0)
                continue;
            foreach (var (currency, amount) in new[] { ("gm", c.Gm), ("em", c.Em) })
                if (amount > 0 && PayMission(con, currency, amount, $"{currency}$ community reward", Clock(), kind: Pays.Community) is { } balance)
                    if (updates.OfType<JsonObject>().LastOrDefault(x => Is(x["update"], 15) && Py.Str(x["type"]) == currency) is { } same)
                        same["amount"] = balance.DeepClone();
                    else
                        updates.Add(new JsonObject { ["amount"] = balance, ["type"] = currency, ["update"] = 15 });
            Toast(con, lang => MissionTexts.CommunityDone(lang, Texts.Text(lang, $"c{e.Name}.{c.Id}.title", c.Title)));
        }
        con.Commit();
    }

    /// <summary>GET /account/events/panel: the running event for a player who plays events (null otherwise): `name`, `title`, `start` and `end` (unix seconds),
    /// `community` (id, title, progress, the divided target, gm, em), the top 10 `contributors` (handle, count), the player's personal event `missions`
    /// (id, title, state `active`, `available`, `completed` or `locked`, objectives with `done`, `rewards` as <see cref="RewardList"/>), the event's store `items` (id, name), its `campaign` (<see cref="CampaignPanel"/>; null
    /// without one) its `animals` (facts `events.<name>.animals`, as they are; null without) and the names of its picture slots `banner` and `background`. <paramref name="site"/> is the website's origin, for the avatars of the campaign's board.</summary>
    public JsonObject? EventPanel(long account, string? lang = null, string site = "") => EventPanelOf(account, lang, site, CampaignStanding);

    JsonObject? EventPanelOf(long account, string? lang, string site, Func<SeasonalEvent, Standing> standing, Action<string>? lap = null)
    {
        var (e, community) = eventInForce;
        if (e is null || !e.Running(Clock()) || !PlaysEvent(e, account))
            return null;
        lang = MissionTexts.Code(lang);  // the request's language, read once: each text asks for it again
        var content = facts.EventOf(e.Name);
        using var con = Con(account);
        lap?.Invoke("open");
        if (con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a") is null)  // a first visit makes the account's mission rows: the one write
        {
            con.Begin();
            EnsureMissions(con);
            con.Commit();
        }
        con.BeginRead();  // a read: it never waits for a heartbeat or a harvest that holds the write lock (#1156)
        lap?.Invoke("lock");
        var rows = MissionRows(con);
        var shownAt = Clock();
        var shared = community.Select(c => new JsonObject
        {
            ["id"] = c.Id, ["title"] = Texts.Text(lang, $"c{e.Name}.{c.Id}.title", c.Title), ["progress"] = Math.Min(Progress(con, e.Name, c), Needed(c)), ["target"] = Needed(c),
            ["gm"] = Boosted(c.Gm, shownAt, kind: Pays.Community).Amount, ["em"] = Boosted(c.Em, shownAt, kind: Pays.Community).Amount,  // the amount paid now: multiplied only when the running bonus has `community`
        }).ToList();
        var contributors = con.Rows("SELECT a.handle, SUM(p.count) AS n FROM community_progress p JOIN accounts a ON a.id = p.account_id"
                                    + " WHERE p.event = ? AND a.banned = 0 GROUP BY p.account_id ORDER BY n DESC, a.handle LIMIT 10", e.Name)
            .Select(r => new JsonObject { ["handle"] = (string)r[0], ["count"] = (long)r[1] }).ToList();
        var presents = PresentsPanel(con, e);
        // the event's daily trophy: the days of the event this account has completed a daily (DailyMissions.CountForEvent), of the `count` that give it
        JsonObject? dailyTrophy = facts.DailyTrophies.TryGetValue(e.Name, out var dt)
            ? new() { ["days"] = con.Scalar("SELECT COALESCE(json_extract(body, '$.events.' || json_quote(?)), 0) FROM daily_missions WHERE account_id = $a", e.Name) is long d ? d : 0, ["goal"] = dt.Count, ["name"] = Texts.Text(lang, $"t.{dt.Name}", dt.Name), ["trophy"] = $"trophy-{dt.Image.Replace('_', '-')}" } : null;
        con.Commit();
        lap?.Invoke("missions");
        var available = Available(rows, HiddenMissions()).Select(m => m.Id).ToHashSet();
        var defs = Arr(G(application, "missions", null)).OfType<JsonObject>().Where(d => TryKey(d["id"], out _)).ToDictionary(d => Py.L(d["id"]));
        var personal = MissionsOfEvent(e.Name).Where(missions.ContainsKey).Select(id =>
        {
            var done = rows.TryGetValue(id, out var r) ? r : (State: 0L, Done: []);
            return new JsonObject
            {
                ["id"] = id, ["title"] = Texts.Text(lang, $"m{id}.title", missions[id].Title),
                ["desc"] = Unmarked(Texts.Text(lang, $"m{id}.desc", defs.TryGetValue(id, out var def) ? Py.Str(G(def, "desc", "")) : "")),
                ["state"] = done.State == 3 ? "completed" : done.State == 2 ? "active" : available.Contains(id) ? "available" : "locked",
                ["objectives"] = new JsonArray([.. missions[id].Objectives.Select(o => (JsonNode?)new JsonObject { ["title"] = Texts.Text(lang, $"m{id}.o{o.Id}", o.Title), ["done"] = done.State == 3 || done.Done.Contains(o.Id) })]),
                ["rewards"] = RewardList(defs.GetValueOrDefault(id)?["rewards"], e.Name, done.State != 3),
            };
        }).ToList();
        var storeItems = Ids(content?["items"]).Where(items.ContainsKey).Select(id => new JsonObject { ["id"] = id, ["name"] = (ItemTexts.ShownName(items[id]) ?? "").Split(" (")[0] }).ToList();
        lap?.Invoke("texts");
        var campaign = CampaignPanel(account, e, site, standing);
        lap?.Invoke("campaign");
        return new JsonObject
        {
            ["name"] = e.Name, ["title"] = content?["title"] is JsonValue t && t.TryGetValue<string>(out var title) ? title : e.Name,
            ["start"] = e.Start.ToUnixTimeSeconds(), ["end"] = e.End.ToUnixTimeSeconds(),
            ["community"] = new JsonArray([.. shared]), ["contributors"] = new JsonArray([.. contributors]),
            ["missions"] = new JsonArray([.. personal]), ["items"] = new JsonArray([.. storeItems]),
            ["campaign"] = campaign, ["presents"] = presents, ["competitions"] = CompetitionsPanel(account, site, content?["animals"], lang: lang), ["daily"] = dailyTrophy, ["ended_competitions"] = CompetitionsPanel(account, site, content?["animals"], e.Start.ToUnixTimeSeconds(), lang), ["banner"] = $"event-{e.Name}-banner", ["background"] = $"event-{e.Name}-background",
            ["animals"] = content?["animals"]?.DeepClone(),
        };
    }
}
