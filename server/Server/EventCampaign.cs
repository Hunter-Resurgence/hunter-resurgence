// The running event's campaign (facts `events.<name>.campaign`): every harvest of the event's animal with one of its counted coats (`events.<name>.campaign.coats` when the campaign has it, else `events.<name>.coats.<species>.possessed`) made between the event's
// start and end counts toward one community total, by any account on any reserve. The panel shows the total, the player's own count, the tiers reached and the board; `admin event-prizes` pays the
// prizes after the end. docs/server.md, "Seasonal events".
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State : ICampaignCount
{
    /// <summary>A tier: reached when the community has `Min` (the facts' number divided by `event_community_divisor`, rounded up) hogs; `Em` is paid, `Name` the lantern trophy of the highest tier reached, `Image` its picture's file name
    /// (slot `trophy-<image>`), `TrophyId` the original's id of that award where it is known (null: the row has none).</summary>
    sealed record TierDef(long Level, long Min, long Em, string Name, string Image, long? TrophyId);

    sealed record CampaignDef(long Species, long[] Coats, long Qualify, TierDef[] Tiers);

    /// <summary>One account's count of the campaign's animals in the window: <paramref name="Count"/> is what every reader sees; <paramref name="Own"/> what the hunter himself sees and is judged by, the same unless a harvest of his is left out for others (Withheld.cs).</summary>
    sealed record HogCount(long Account, string Handle, bool Plays, long Count, long Own);

    /// <summary>How many board rows the panel sends.</summary>
    const int CampaignBoardRows = 50;

    CampaignDef? CampaignOf(string eventName)
    {
        var content = facts.EventOf(eventName);
        if (content?["campaign"] is not JsonObject c)
            return null;
        var species = Py.L(c["species"]);
        return new(species, Ids(c["coats"] ?? content["coats"]?[species.ToString()]?["possessed"]), Py.L(c["qualify"]),
                   [.. Arr(c["tiers"]).OfType<JsonObject>().Select(t => new TierDef(Py.L(t["level"]), (Py.L(t["min"]) + CommunityDivisor - 1) / CommunityDivisor, Py.L(t["em"]), Py.Str(t["name"]), Py.Str(t["image"]), Py.IsNum(t["trophy_id"]) ? Py.L(t["trophy_id"]) : null))
                         .OrderBy(t => t.Level)]);
    }

    /// <summary>The counts of the accounts that have a hog, and the board made of them (hunters who play events: most first, equal counts by handle).</summary>
    sealed record Standing(List<HogCount> Counts, List<HogCount> Board);

    static Standing StandingOf(List<HogCount> counts) =>
        new(counts, counts.Where(n => n.Plays && n.Count > 0).OrderByDescending(n => n.Count).ThenBy(n => n.Handle, StringComparer.OrdinalIgnoreCase).ToList());

    /// <summary>The standing of the event from `event_counts` (<see cref="EventCountsTable"/>): one query, over the hunters that have a hog, banned accounts and the recorded player's account left out. No request recounts.</summary>
    Standing CampaignStanding(SeasonalEvent e)
    {
        using var con = Store.Open();
        return StandingOf([.. con.Rows("SELECT a.id, a.handle, a.seasonal_events, n.count, COALESCE(n.own, n.count) FROM event_counts n JOIN accounts a ON a.id = n.account_id WHERE n.event = ? AND (n.count > 0 OR n.own > 0) AND a.banned = 0 AND a.id IS NOT ?",
                                       e.Name, LocalAccount).Select(r => new HogCount((long)r[0], (string)r[1], !e.OptOut || (long)r[2] != 0, (long)r[3], (long)r[4]))]);
    }

    string? ICampaignCount.Event => Seasonal is { } e && CampaignOf(e.Name) is not null ? e.Name : null;

    long ICampaignCount.Count(Db con, long? kill, bool own) => Seasonal is { } e && CampaignOf(e.Name) is { } c ? CampaignCount(con, c, e, kill, own) : 0;

    /// <summary>The harvests of the account of <paramref name="con"/> (only the kill <paramref name="kill"/>, or all) of the campaign's animal with a possessed coat of the event, whose time is in the event's window (a harvest page's `timestamp`)
    /// and that are not disqualified (judged by today's ammunition rule like the statistics and the hunterscore, <see cref="Ethical"/>). The one rule: <see cref="EventCountsTable"/> adds a harvest and rebuilds an account with it,
    /// and <see cref="CampaignCounts"/>, the recount the table is checked against, calls it for every account.</summary>
    long CampaignCount(Db con, CampaignDef c, SeasonalEvent e, long? kill = null, bool own = false)
    {
        long count = 0;
        var coats = string.Join(',', c.Coats);
        object?[] args = kill is { } k ? [c.Species, e.Start.ToUnixTimeSeconds(), e.End.ToUnixTimeSeconds(), k] : [c.Species, e.Start.ToUnixTimeSeconds(), e.End.ToUnixTimeSeconds()];
        foreach (var r in con.Rows($"SELECT h.body, k.individual, k.harvest FROM harvests h LEFT JOIN kills k ON k.account_id = $a AND k.kill_id = h.kill_id"
                                   + $" WHERE h.account_id = $a AND {Counted(con, own)} AND json_extract(h.body, '$.species') = ? AND json_extract(h.body, '$.texture_id') IN ({coats})"
                                   + " AND CAST(strftime('%s', json_extract(h.body, '$.timestamp')) AS INTEGER) >= ? AND CAST(strftime('%s', json_extract(h.body, '$.timestamp')) AS INTEGER) < ?"
                                   + (kill is null ? "" : " AND h.kill_id = ?"), args))
            try
            {
                var page = Parse(r[0]);
                if (r[2] is not string harvest || Ethical(page["species"], page["texture_id"], KillHits(con, Py.FromSql(r[1]), harvest), HarvestEvent(con, harvest)))
                    count++;
            }
            catch (Exception ex) when (ex is not Microsoft.Data.Sqlite.SqliteException)  // a value a player sent, of any kind: the animal is not counted
            {
                Console.WriteLine($"campaign of account {con.Account}: a harvest is not counted: {ex.Message}");
            }
        return count;
    }

    /// <summary>Each account's <see cref="CampaignCount"/>, recounted from every account's own harvests (accounts with none are listed with 0, banned ones and the recorded player's account left out): what the panel did before `event_counts`,
    /// kept for `admin event-prizes`, which pays by it, and to check the table against (<see cref="CampaignLines"/>).
    /// ponytail: scans every account on its own connection, as <see cref="KeptHunting"/>.</summary>
    List<HogCount> CampaignCounts(CampaignDef c, SeasonalEvent e)
    {
        List<(long Id, string Handle, bool Plays)> accounts;
        using (var all = Store.Open())
            accounts = [.. all.Rows("SELECT id, handle, seasonal_events FROM accounts WHERE banned = 0 AND id IS NOT ?", LocalAccount).Select(a => ((long)a[0], (string)a[1], !e.OptOut || (long)a[2] != 0))];
        var counts = new List<HogCount>();
        foreach (var (id, handle, plays) in accounts)
        {
            using var con = Con(id);
            var own = CampaignCount(con, c, e, own: true);
            counts.Add(new(id, handle, plays, State.Withholds(con) ? CampaignCount(con, c, e) : own, own));
        }
        return counts;
    }

    /// <summary>The rule the rows of `event_counts` are made by (the table's fingerprint, <see cref="IAggregate.Fingerprint"/>): the event, its window, the campaign's animal and its possessed coats, and the version of the counting code (<see cref="CampaignCount"/>:
    /// raise it when that changes), and the ammunition the rule permits on the animal: the event's list for its possessed coats and the species' own list (<see cref="Allowed"/>), which <see cref="Ethical"/> judges the hits by. A start, or a change of the `event` setting (<see cref="SetSeasonal"/>), under another rule refills the table,
    /// so a moved window, another coat list, another ammunition list or a changed counting code reaches the table like a harvest does.
    /// The refill applies the new ammunition list to the count only: a kill judged under the old one keeps its stored verdict until `admin ethics --apply`, which rebuilds the account's rows.</summary>
    string ICampaignCount.Rule => Seasonal is { } e && CampaignOf(e.Name) is { } c
        ? string.Join(';', "campaign-1", e.Name, e.Start.ToUnixTimeSeconds(), e.End.ToUnixTimeSeconds(), c.Species, string.Join(',', c.Coats.Order()),
                      AmmoOf(Allowed(c.Species, e.Name)), AmmoOf(Allowed(c.Species, null))) : "no campaign";

    static string AmmoOf(JsonArray? ammo) => ammo is null ? "none" : string.Join(',', ammo.Select(a => a?.ToJsonString() ?? "null").Order(StringComparer.Ordinal));

    /// <summary>settings.json `event` changed (<see cref="GmBonusWatch"/>): new hunts decide by <paramref name="e"/>, a hunt that decided already keeps the event it decided under (<see cref="EventOf"/>), the community missions
    /// are the new event's, and `event_counts` is filled again when its rule changed (what the next start would do). When that fails, the previous event stays in force and the exception goes to the caller.
    /// The refill reads every account's harvests: change an event's dates outside busy hours.</summary>
    public void SetSeasonal(SeasonalEvent? e)
    {
        var (previous, next) = (eventInForce, EventInForceOf(e));  // an event that cannot be built changes nothing: its mark stays, and nothing is to be filled again
        try
        {
            eventInForce = next;
            if (countsStale || CountsMark() != CountsFingerprint())
            {
                if (RefillCampaignCounts() is { } ms)
                    Console.WriteLine($"event_counts: filled from every account's harvests in {ms} ms (the event changed)");
                else if (CountsMark() != CountsFingerprint())  // taken over by a fill of the same rule: the table is what this one would have written
                    throw new InvalidOperationException("event_counts: another refill took over");
            }
            countsStale = false;
        }
        catch
        {
            eventInForce = previous;  // the swap did not happen: the table holds no rows of this refill, as the watcher's log says
            countsStale = true;  // a harvest stored while the refill ran was counted by the other rule: the next call fills again, even when the mark is still there
            try  // and so does the next start, when the database lets the mark go
            {
                using var con = Store.Open();
                con.Exec("DELETE FROM aggregate_marks WHERE name = ?", EventCountsTable.Instance.Table);
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { }
            throw;
        }
    }

    bool countsStale;

    string? CountsMark()
    {
        using var con = Store.Open();
        return con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = ?", EventCountsTable.Instance.Table) as string;
    }

    /// <summary>`event_counts` made again from every account's harvests under the rule of today, outside the write lock and swapped in by one short transaction, as the schema step does when the rule changed; returns the milliseconds it took (`admin campaign-check` prints it), null when another refill took over.</summary>
    public long? RefillCampaignCounts()
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        return Aggregates.FillSwapped(Store, EventCountsTable.Instance, CountsFingerprint()) is null ? null : timer.ElapsedMilliseconds;
    }

    string CountsFingerprint()
    {
        using var con = Store.Open();
        return EventCountsTable.Instance.Fingerprint(con)!;
    }

    /// <summary>The time of the whole panel answer for <paramref name="account"/>, the median of <paramref name="runs"/> in milliseconds, three ways: as it was with the standing kept (the 60 s copy), as it was right after the copy expired (a recount of every
    /// account's harvests on that request) and now (the standing from `event_counts`). Null when no panel is answered for the account (no event running, no campaign, or it does not play events).</summary>
    public (double Kept, double Expired, double Table)? PanelTimes(long account, int runs, string site = "")
    {
        if (Seasonal is not { } e || CampaignOf(e.Name) is not { } c || EventPanel(account, null, site) is null)
            return null;
        Standing Recount() => StandingOf([.. CampaignCounts(c, e).Where(n => n.Count > 0)]);
        var kept = Recount();
        double Median(Func<SeasonalEvent, Standing> standing)
        {
            var times = new List<double>();
            for (var n = 0; n < runs; n++)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                EventPanelOf(account, null, site, standing);
                times.Add(timer.Elapsed.TotalMilliseconds);
            }
            return times.Order().ElementAt(times.Count / 2);
        }
        return (Median(_ => kept), Median(_ => Recount()), Median(CampaignStanding));
    }

    /// <summary>One account's panel answer timed in parts (milliseconds): `Parts` the time of `open` (the connection), `lock` (BEGIN), `missions` (the account's mission rows, the community's progress and the contributors), `texts` (the mission and item texts)
    /// and `campaign` (the standing and the board), `Total` the whole of <see cref="EventPanel"/> (the median of the runs, `Worst` the slowest run); `Harvests` and `Events` the account's rows in those tables.</summary>
    public sealed record PanelSample(long Account, double Total, double Worst, Dictionary<string, double> Parts, long Harvests, long Events);

    /// <summary>The whole panel answer, timed in parts, for every account that gets one (the median of <paramref name="runs"/> for each): `admin campaign-check` prints their distribution (#1156).</summary>
    public List<PanelSample> PanelSurvey(int runs, string site = "")
    {
        List<long> ids;
        using (var all = Store.Open())
            ids = [.. all.Rows("SELECT id FROM accounts WHERE banned = 0 AND id IS NOT ?", LocalAccount).Select(r => (long)r[0])];
        var samples = new List<PanelSample>();
        foreach (var id in ids)
        {
            var runsOf = new List<(double Total, Dictionary<string, double> Parts)>();
            for (var n = 0; n < runs; n++)
            {
                var (timer, parts, last) = (System.Diagnostics.Stopwatch.StartNew(), new Dictionary<string, double>(), 0.0);
                var panel = EventPanelOf(id, null, site, CampaignStanding, part => { var now = timer.Elapsed.TotalMilliseconds; parts[part] = now - last; last = now; });
                if (panel is null) break;
                runsOf.Add((timer.Elapsed.TotalMilliseconds, parts));
            }
            if (runsOf.Count == 0) continue;
            double Median(Func<(double Total, Dictionary<string, double> Parts), double> of) => runsOf.Select(of).Order().ElementAt(runsOf.Count / 2);
            using var con = Con(id);
            samples.Add(new(id, Median(r => r.Total), runsOf.Max(r => r.Total), runsOf[0].Parts.Keys.ToDictionary(k => k, k => Median(r => r.Parts[k])),
                            (long)con.Scalar("SELECT COUNT(*) FROM harvests WHERE account_id = $a")!, (long)con.Scalar("SELECT COUNT(*) FROM events WHERE account_id = $a")!));
        }
        return samples;
    }

    /// <summary>The standing as text, one line per fact: each account's count (those with a hog), the community total, the whole board, each tier and whether it is reached. From `event_counts`, or with
    /// <paramref name="recount"/> from every account's harvests (<see cref="CampaignCounts"/>): the tests and `admin campaign-check` compare the two. Null for no campaign.</summary>
    public List<string>? CampaignLines(bool recount)
    {
        if (Seasonal is not { } e || CampaignOf(e.Name) is not { } c)
            return null;
        var standing = recount ? StandingOf([.. CampaignCounts(c, e).Where(n => n.Count > 0 || n.Own > 0)]) : CampaignStanding(e);
        var community = standing.Counts.Sum(n => n.Count);
        return [.. standing.Counts.OrderBy(n => n.Account).Select(n => $"count {n.Account} {n.Handle} {n.Plays} {n.Count}{(n.Own == n.Count ? "" : $" own {n.Own}")}"), $"community {community}",
                .. standing.Board.Select((n, i) => $"board {i + 1} {n.Account} {n.Handle} {n.Count}"), .. c.Tiers.Select(t => $"tier {t.Level} {t.Min} {community >= t.Min}")];
    }

    /// <summary>The panel's `campaign` (null when the event has none): `qualify`, the player's `own` count and whether they `qualified`, the `community` total (every account but the banned, those who opted out included), the `tiers`
    /// (`level`, `min`, `em`, `trophy` slot, `reached`), the `leaderboard` (the top 50 hunters who play events and have a hog: `rank`, `handle`, `avatar`, `count`; equal counts by handle; `rank` the player's own place, null without a hog)
    /// and `ends` (ISO 8601 UTC). Read from <see cref="CampaignStanding"/>.</summary>
    JsonObject? CampaignPanel(long account, SeasonalEvent e, string site, Func<SeasonalEvent, Standing> standingOf)
    {
        if (CampaignOf(e.Name) is not { } c)
            return null;
        var standing = standingOf(e);
        var (counts, board) = (standing.Counts, standing.Board);
        var community = counts.Sum(n => n.Count);
        var mine = counts.FirstOrDefault(n => n.Account == account);
        var own = mine?.Own ?? 0;
        if (mine is not null && mine.Own != mine.Count)  // the player sees his own row with what is left out for others
            board = StandingOf([.. counts.Select(n => n == mine ? n with { Count = own } : n)]).Board;
        var rank = board.FindIndex(n => n.Account == account);
        return new JsonObject
        {
            ["qualify"] = c.Qualify, ["own"] = own, ["qualified"] = own >= c.Qualify, ["community"] = community,
            ["tiers"] = new JsonArray([.. c.Tiers.Select(t => (JsonNode?)new JsonObject { ["level"] = t.Level, ["min"] = t.Min, ["em"] = t.Em, ["trophy"] = $"trophy-{t.Image.Replace('_', '-')}", ["reached"] = community >= t.Min })]),
            ["leaderboard"] = new JsonObject
            {
                ["rank"] = rank < 0 ? null : rank + 1,
                ["rows"] = new JsonArray([.. board.Take(CampaignBoardRows).Select((n, i) => (JsonNode?)new JsonObject { ["rank"] = i + 1, ["handle"] = n.Handle, ["avatar"] = AvatarUrl(n.Account, site), ["count"] = n.Count })]),
            },
            ["ends"] = e.End.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
        };
    }

    /// <summary>A mission's rewards as `{kind, amount, item_id, name, slot, count}`, one per distinct reward (<see cref="RewardLines"/>).</summary>
    JsonArray RewardList(JsonNode? rewards, string eventName, bool boosted = false) => new([.. RewardLines(rewards, eventName, boosted).Select(l => (JsonNode?)l.ToJson())]);

    /// <summary>A trophy of an event on the account's trophies tab: a `Trophy/list` row like the restored award rows, the picture on the game web host's award route (Facts.TrophyPicturePath, as Facts.FixTrophyPicture writes it for the
    /// restored rows); `trophy_id` only where the original's id is known; `prizeOf`: the event whose campaign prize it is (`prize`); `competition`: the competition whose place it is (`competition_id`, `competition_name`).
    /// Call inside a transaction.</summary>
    void AddEventTrophy(Db con, string name, string image, long? trophyId, string? prizeOf = null, Competition? competition = null)
    {
        var row = new JsonObject
        {
            ["id"] = (long)con.Scalar("SELECT COALESCE(MAX(CAST(id AS INTEGER)), 0) + 1 FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'")!,
            ["image"] = $"{baseUrl}{Facts.TrophyPicturePath}{image}.png", ["name"] = name, ["competition_id"] = competition?.Id, ["competition_name"] = competition?.Name, ["ts"] = (long)Clock(),
        };
        if (trophyId is { } id)
            row["trophy_id"] = id;
        if (prizeOf is not null)
            row["prize"] = prizeOf;  // the community prize's mark: the original's trophy of the same name is not it (the game and the website read the row by field and ignore this one)
        PlayerRows.AddTrophy(con, "/v1/Trophy/list", row["id"]!.ToString(), row);
    }

    /// <summary>`admin event-prizes [--apply]`: after the event's end, each account that plays events and made at least `qualify` of the campaign's animals gets the em$ of the highest tier the community reached
    /// (not the lower tiers') and the lantern trophy of the same tier (a `Trophy/list` row, shown on the profile's trophies tab), once: `event_prizes` records what an account was given. Without `apply` it only lists them.
    /// Until Halloween 2026 the prize was the sum of all tiers reached, so old rows of `event_prizes` hold more than one tier's em$.
    /// Run it once, after the event's end. It reads `opt_out` too: keep `opt_out: false` in the settings until it has paid, or the players who had opted out drop off the list.
    /// `event_prizes` is keyed by the event's name only: a later event that reuses a name finds the accounts already paid, so give it another name or clear the old rows.
    /// A lantern the operator deleted by hand comes back at the next `--apply`, as a paid account without its marked trophy gets it again.</summary>
    public List<string> EventPrizes(bool apply)
    {
        if (Seasonal is not { } e || CampaignOf(e.Name) is not { } c)
            return ["no event with a campaign is set: nothing to give"];
        if (Clock() < e.End.ToUnixTimeSeconds())
            return [$"the event ends at {e.End:u}: its prizes are given after that"];
        var counts = CampaignCounts(c, e);
        var community = counts.Sum(n => n.Count);
        var reached = c.Tiers.Where(t => community >= t.Min).ToList();
        if (reached.Count == 0)
            return [$"the community made {community} (the first tier needs {c.Tiers.FirstOrDefault()?.Min}): no prize"];
        var top = reached[^1];
        var em = top.Em;
        var title = Py.Str(G(facts.EventOf(e.Name) ?? new JsonObject(), "title", e.Name));
        var lines = new List<string>();
        var (given, failed, backed) = (0, 0, 0);
        foreach (var n in counts.Where(n => n.Plays && n.Own >= c.Qualify).OrderBy(n => n.Account))  // a hunter keeps his own prize: judged by what he sees
        {
            using var con = Con(n.Account);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            if (con.Rows("SELECT level FROM event_prizes WHERE event = ? AND account_id = ?", e.Name, n.Account).FirstOrDefault() is { } paidRow)
            {
                // paid already (a revoke or a restore of a backup without a wallet keeps the row with the wallet, but the profile's trophies went; a claim keeps the trophy): the em$ are never paid again, a missing trophy of the tier it recorded is given back once
                // the community lantern is the row the run marked (`prize`); the original's trophy of the same name is not it
                if (c.Tiers.FirstOrDefault(t => t.Level == (long)paidRow[0]!) is not { } paid
                    || con.Scalar("SELECT 1 FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list' AND json_extract(node, '$.prize') = ?", e.Name) is not null)
                    continue;
                lines.Add($"{n.Account} {n.Handle}: {n.Own}: {(apply ? "gave back" : "would give back")} {paid.Name} (the em$ were paid)");
                backed++;
                if (apply)
                {
                    AddEventTrophy(con, paid.Name, paid.Image, paid.TrophyId, e.Name);
                    con.Commit();
                }
                continue;
            }
            if (!apply)
            {
                lines.Add($"{n.Account} {n.Handle}: {n.Own}: would give {em} em$ and {top.Name}");
                given++;
                continue;
            }
            if (AddCurrency(con, "em", em, $"{title} community prize") is not { } balance)  // no em wallet row: nothing is given or recorded, the account can be paid once it has one
            {
                lines.Add($"{n.Account} {n.Handle}: {n.Own}: NOT given, the account has no em$ wallet");
                failed++;
                continue;
            }
            lines.Add($"{n.Account} {n.Handle}: {n.Own}: gave {em} em$ and {top.Name}");
            given++;
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = balance.DeepClone(), ["type"] = "em", ["update"] = 15 }));
            AddEventTrophy(con, top.Name, top.Image, top.TrophyId, e.Name);
            con.Exec("INSERT INTO event_prizes (event, account_id, level, em, ts) VALUES (?, $a, ?, ?, ?)", e.Name, top.Level, em, (long)Clock());
            con.Commit();
        }
        lines.Add($"{(apply ? "gave" : "dry run: would give")} {em} em$ and {top.Name} to {given} accounts{(failed > 0 ? $", {failed} not given (no em$ wallet)" : "")}{(backed > 0 ? $", {(apply ? "gave back" : "would give back")} the trophy to {backed} accounts that were paid already" : "")} (the community made {community}, tiers reached: {reached.Count}){(apply ? "" : "; add --apply to give")}");
        return lines;
    }
}
