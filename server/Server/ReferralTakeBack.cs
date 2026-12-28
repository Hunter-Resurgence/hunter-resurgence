// `admin referral take-back` (#2678, docs/server.md#referrals): the operator cancels some recruits of a recruiter, stops them from recruiting and takes back from him what only they earned. Nobody is banned.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The `wallet_log` reason of what a take-back removed: the money of the row, and the items it lists (<see cref="OwnedHere"/> counts those off). Not <see cref="ReferralSummary"/>, which every reader of what was given matches.</summary>
    public const string TakenBackSummary = "Referral reward taken back";

    /// <summary>`accounts a` was cancelled by a take-back: its code takes nobody and nothing is paid to it as a recruiter. By its entry, or by its Steam id: `referral_steam` outlives the account.</summary>
    const string StoppedAccount = "(EXISTS (SELECT 1 FROM referrals c WHERE c.recruit_id = a.id AND c.cancelled_ts IS NOT NULL) OR EXISTS (SELECT 1 FROM referral_steam s WHERE s.steam_id64 = a.steam_id64 AND s.cancelled_ts IS NOT NULL))";

    static bool Stopped(Db con, long account) => con.Scalar($"SELECT 1 FROM accounts a WHERE a.id = ? AND {StoppedAccount}", account) is not null;

    /// <summary>A `referral_payouts` row.</summary>
    sealed record PayoutRow(string Kind, long Recruits, long Ts, bool Paid);

    /// <summary>A wallet row of a referral reward.</summary>
    sealed record RewardRow(long N, long Ts, string Currency, long Amount, List<long> Items);

    /// <summary>What one step paid, as the wallet has it: its rows (`wallet_log.n`), when, the money and the items.</summary>
    sealed record StepPayment(List<long> Rows, long Ts, long Em, long Gm, List<long> Items);

    /// <summary>A copy that goes: what it cost (a reward: no currency, 0) and, of a lodge item, the empty lodge that goes with it.</summary>
    sealed record TakenCopy(long Guid, long Item, string? Currency, long Paid, long? Lodge);

    /// <summary>What each paid step of the recruiter `con` is scoped to really paid: the wallet rows of referral rewards, without his own welcome reward and without those an earlier take-back used up (<paramref name="used"/>).
    /// A payment is an em$ row, a gm$ row, or an em$ row and the gm$ row written right after it, with the items on its first row; one check writes its payments in the order of its steps (tiers before Discord milestones,
    /// each ascending). A step that is not in the answer has no payment on record.</summary>
    Dictionary<(string Kind, long Recruits), StepPayment> StepPayments(Db con, List<PayoutRow> payouts, HashSet<long> used)
    {
        var cfg = referral;
        var chunks = new List<List<RewardRow>>();
        foreach (var r in con.Rows("SELECT n, ts, currency, amount, item_ids FROM wallet_log WHERE account_id = $a AND substr(summary, 1, instr(summary || ' (', ' (') - 1) = ? ORDER BY n", ReferralSummary))
        {
            var row = new RewardRow((long)r[0], (long)r[1], (string)r[2], (long)Math.Round(Convert.ToDouble(r[3])), JsonNode.Parse((string)r[4]) is JsonArray ids ? [.. ids.Select(Py.L)] : []);
            if (used.Contains(row.N)) continue;
            if (chunks.Count > 0 && chunks[^1] is [{ Currency: "em" } em] && row is { Currency: "gm", Amount: > 0, Items.Count: 0 } && row.N == em.N + 1 && row.Ts - em.Ts <= 1) chunks[^1].Add(row);
            else chunks.Add([row]);
        }
        // his own welcome reward, paid as he entered a code (or by `pay-welcome` later), has the same reason
        if (con.Scalar("SELECT COALESCE(welcome_ts, entered_ts) FROM referrals WHERE recruit_id = ?", con.Account) is long welcomed
            && chunks.FindIndex(c => c[0].Ts >= welcomed && c[0].Ts <= welcomed + 5) is var own and >= 0)
            chunks.RemoveAt(own);

        var result = new Dictionary<(string, long), StepPayment>();
        var steps = payouts.Where(p => p.Paid).OrderBy(p => p.Ts).ThenByDescending(p => Ladder(p.Kind) == "tier").ThenBy(p => p.Recruits).ToList();
        Reward? Configured(PayoutRow p) => p.Kind switch
        {
            "tier" => cfg.Tiers.FirstOrDefault(t => t.Recruits == p.Recruits)?.Reward,
            "discord" => cfg.DiscordMilestones.FirstOrDefault(t => t.Recruits == p.Recruits)?.Reward,
            "tier_extra" => cfg.ExtraRecruitReward,
            _ => cfg.ExtraDiscordReward,
        };
        for (int first = 0, end; first < steps.Count; first = end)
        {
            for (end = first + 1; end < steps.Count && steps[end].Ts - steps[end - 1].Ts <= 2; end++) { }  // one check's, or one run's of `pay-qualified`
            var to = Math.Min(steps[end - 1].Ts + 30, end < steps.Count ? steps[end].Ts - 1 : long.MaxValue);
            var mine = chunks.Where(c => c[0].Ts >= steps[first].Ts && c[0].Ts <= to).ToList();
            var wanted = steps.GetRange(first, end - first).Select(Configured).ToList();
            // an em$ reward followed by a gm$ one looks like one payment of both: split while there are more steps than payments, one that no reward of the settings is like first
            while (mine.Count < end - first)
            {
                var at = mine.FindIndex(c => c.Count == 2 && !wanted.Any(w => w is not null && w.Em == c[0].Amount && w.Gm == c[1].Amount));
                if (at < 0) at = mine.FindLastIndex(c => c.Count == 2);
                if (at < 0) break;
                mine.Insert(at + 1, [mine[at][1]]);
                mine[at] = [mine[at][0]];
            }
            for (var i = 0; i < Math.Min(mine.Count, end - first); i++)
            {
                var (step, c) = (steps[first + i], mine[i]);
                result[(step.Kind, step.Recruits)] = new([.. c.Select(r => r.N)], c[0].Ts, c.Where(r => r.Currency == "em").Sum(r => r.Amount), c.Where(r => r.Currency == "gm").Sum(r => r.Amount), [.. c.SelectMany(r => r.Items)]);
            }
        }
        return result;
    }

    /// <summary>The copy as a take-back removes it, or null when it stays: a used stack or a timed licence (used up), the loadout item (the player may have filled the loadout it made) and a lodge item with no empty lodge of its
    /// type made here (<paramref name="claimed"/>: the lodges that already go).</summary>
    TakenCopy? Removal(Db con, long guid, long item, string metadata, object? units, HashSet<long> claimed, string? currency = null, long paid = 0)
    {
        if (item == LoadoutItem || metadata.Contains("\"expires\"", StringComparison.Ordinal)
            || units is not (null or DBNull) && (Box(item) is not { } box || Convert.ToDouble(units) != box))
            return null;
        if (facts.LodgeOfItem(item) is not { } type) return new(guid, item, currency, paid, null);
        var empty = LodgeRows(con).GroupBy(r => r.Id)
            .Select(g => (Id: ExactId(g.Key), Rows: g.Select(r => JsonNode.Parse(r.Node) as JsonObject).OfType<JsonObject>().ToList()))
            .Where(l => l.Id >= ServerLodgeBase && !claimed.Contains(l.Id.Value) && l.Rows.Any(n => LodgeTypeOf(n) == item) && LodgeUse(l.Rows, type.Name) == 0)
            .OrderByDescending(l => l.Id).FirstOrDefault().Id;
        if (empty is not { } lodge) return null;
        claimed.Add(lodge);
        return new(guid, item, currency, paid, lodge);
    }

    /// <summary>`admin referral take-back` (docs/server.md#referrals), in one transaction: the named recruits' entries are cancelled (dropped, no longer counted, their own codes closed), the steps the recruiter does not reach
    /// without them come off the record, and what those paid is taken back: the reward items he still holds, then the money in his wallet, then, for what is still missing, what he bought since the first of those payments,
    /// newest first, at the price paid and never more than is missing. What he was told goes to his inbox. With <paramref name="keepRewards"/> the entries are cancelled the same, but he keeps what he was paid: nothing is taken,
    /// only steps that paid nothing leave the record, and he is not written to. A dry run only reads. `Refused`: why nothing was done.</summary>
    public (string? Refused, List<string> Lines) TakeBackReferrals(long recruiter, IEnumerable<long> recruits, bool apply, bool keepRewards = false)
    {
        var cfg = referral;
        var now = (long)Clock();
        using var con = Con(recruiter);
        con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
        string Named(long id) => $"{id} {con.Scalar("SELECT handle FROM accounts WHERE id = ?", id)}";
        var lines = new List<string> { $"take back from {Named(recruiter)}" };

        List<(long Id, long? PaidTs, long Revoked)> fresh = [];
        foreach (var recruit in recruits.Distinct())
        {
            if (con.Rows("SELECT paid_ts, revoked, cancelled_ts FROM referrals WHERE recruit_id = ? AND recruiter_id = ?", recruit, recruiter).FirstOrDefault() is not { } r)
                return ($"account {recruit} did not enter the code of account {recruiter}: nothing was changed", []);
            if (r[2] is not DBNull) { lines.Add($"  recruit {Named(recruit)}: cancelled before, left as it is"); continue; }
            var (paidTs, revoked) = (r[0] as long?, (long)r[1]);
            fresh.Add((recruit, paidTs, revoked));
            lines.Add($"  recruit {Named(recruit)}: {(paidTs is not null ? "counted" : revoked == 1 ? "dropped before" : "not counted")}: {(apply ? "cancelled" : "would be cancelled")}, and his own code takes nobody");
        }
        if (fresh.Count == 0)
        {
            lines.Add("nothing to do");
            return (null, lines);
        }
        // with the rewards left to him nothing of his is touched: a hunt or a lock is no reason to wait
        if (!keepRewards)
        {
            var hunting = HuntAlive(con);
            if (apply && con.Scalar($"SELECT 1 FROM accounts a WHERE a.id = ? AND (a.banned = {AccountDeletes.Flag} OR {Locks.Of()})", recruiter) is not null)
                return ($"account {recruiter} is locked or being deleted: nothing was changed", []);
            if (apply && hunting)
                return ($"account {recruiter} is in a hunt: nothing was changed; run it again when the hunt has ended", []);
            if (hunting) lines.Add("  he is in a hunt now: --apply is refused until it ends");
        }

        var (counted, linked) = ReferralCounts(con, recruiter);
        bool Linked(long id) => con.Scalar("SELECT 1 FROM discord_links WHERE account_id = ?", id) is not null;
        var (drop, dropLinked) = (fresh.Count(f => f.PaidTs is not null), fresh.Count(f => f.PaidTs is not null && Linked(f.Id)));
        // those the next check counts once the others are out (SettleReferrals): their steps stay, so nothing is taken only to be paid again
        var free = cfg.WeeklyCap - (long)con.Scalar("SELECT COUNT(*) FROM referrals WHERE recruiter_id = ? AND paid_ts > ?", recruiter, now - 7 * 86400)! + fresh.Count(f => f.PaidTs > now - 7 * 86400);
        var next = con.Rows("SELECT recruit_id FROM referrals WHERE recruiter_id = ? AND revoked = 0 AND paid_ts IS NULL AND qualified_ts IS NOT NULL AND same_device IS NOT 1 ORDER BY qualified_ts, recruit_id", recruiter)
            .Select(r => (long)r[0])
            .Where(id => fresh.All(f => f.Id != id) && !con.DeletePending(id) && !IsBanned(con, id) && !con.AccountHeld(id))
            .Take((int)Math.Clamp(free, 0, int.MaxValue)).ToList();
        var payouts = con.Rows("SELECT kind, recruits, paid_ts, paid FROM referral_payouts WHERE recruiter_id = ?", recruiter)
            .Select(r => new PayoutRow((string)r[0], (long)r[1], (long)r[2], (long)r[3] == 1))
            .OrderByDescending(p => Ladder(p.Kind) == "tier").ThenBy(p => p.Recruits).ToList();
        // the highest position that stays: what the remaining recruits reach, and never less than the highest on record minus the cancelled ones, so a count that anything else lowered takes nothing
        long Keeps(string ladder, long left, long cancelled) => Math.Max(left, payouts.Where(p => Ladder(p.Kind) == ladder).Select(p => p.Recruits - cancelled).DefaultIfEmpty().Max());
        var keepTiers = Keeps("tier", counted - drop + next.Count, drop);
        var keepDiscord = Keeps("discord", linked - dropLinked + next.Count(Linked), dropLinked);
        bool Goes(PayoutRow p) => !(keepRewards && p.Paid) && p.Recruits > (Ladder(p.Kind) == "tier" ? keepTiers : keepDiscord);
        lines.Add($"  counted recruits: {counted} -> {counted - drop}, with Discord linked: {linked} -> {linked - dropLinked}{(next.Count > 0 ? $"; {next.Count} more qualified, counted at the next check" : "")}");

        var used = con.Rows("SELECT record FROM referral_takebacks WHERE account_id = ?", recruiter)
            .SelectMany(r => JsonNode.Parse((string)r[0])!["walletRows"]!.AsArray().Select(n => (long)n!)).ToHashSet();
        var payments = StepPayments(con, payouts, used);
        var recordsFrom = RecordsFrom(con);
        // a restore that replaced the wallet took the earlier money with it: what is there now is his from before
        var walletFrom = (long)con.Scalar("SELECT COALESCE(MAX(ts), 0) FROM restore_audit WHERE account_id = $a AND report LIKE '%account: profile replaced%' AND report NOT LIKE '%not in the zip: wallet%'")!;

        long owedEm = 0, owedGm = 0, firstTs = long.MaxValue;
        var owedItems = new SortedDictionary<long, int>();
        var goneRows = new List<long>();
        foreach (var p in payouts)
        {
            var paid = payments.GetValueOrDefault((p.Kind, p.Recruits));
            var what = !p.Paid ? "nothing paid" : paid is null ? "no payment on record"
                : string.Join(", ", new[] { paid.Em > 0 ? $"{paid.Em} em$" : null, paid.Gm > 0 ? $"{paid.Gm} gm$" : null }.OfType<string>()
                    .Concat(paid.Items.GroupBy(i => i).Select(g => $"{g.Count()} x {ItemName(g.Key)}")));
            lines.Add($"  {p.Kind} {p.Recruits}: {what}: {(Goes(p) ? "goes" : "kept")}");
            if (!Goes(p) || paid is null) continue;
            goneRows.AddRange(paid.Rows);
            if (paid.Ts > walletFrom)
                (owedEm, owedGm, firstTs) = (owedEm + paid.Em, owedGm + paid.Gm, Math.Min(firstTs, paid.Ts));
            else if (paid.Em + paid.Gm > 0) lines.Add("    a restore replaced the wallet since: this money is let go");
            if (paid.Ts > recordsFrom)
                foreach (var id in paid.Items) owedItems[id] = owedItems.GetValueOrDefault(id) + 1;
            else if (paid.Items.Count > 0) lines.Add("    a restore or a revoke took these items since: they are let go");
        }

        var taken = new List<TakenCopy>();
        var lodges = new HashSet<long>();
        if (owedItems.Count > 0)
        {
            var given = GivenHere(con, recordsFrom);
            var removedBefore = con.Rows("SELECT j.value, COUNT(*) FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND w.ts > ?1 AND w.n IN (SELECT value FROM json_each(?2)) GROUP BY j.value",
                recordsFrom, new JsonArray([.. used.Select(n => (JsonNode?)n)]).ToJsonString()).ToDictionary(r => (long)r[0], r => (long)r[1]);
            foreach (var (item, count) in owedItems)
            {
                var held = con.Rows("SELECT i.guid, i.slot, i.metadata, i.units FROM items i WHERE i.account_id = $a AND i.item_id = ? AND NOT EXISTS (SELECT 1 FROM purchases p WHERE p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id)", item)
                    .Select(r => (Guid: (long)r[0], Slot: (long)r[1], Metadata: (string)r[2], Units: r[3]))
                    .Where(c => !c.Metadata.Contains(CLONE, StringComparison.Ordinal)).ToList();
                // the copies without a price that something else gave him (the start kit, another reward, a step he keeps) are his
                var others = given.GetValueOrDefault(item) - removedBefore.GetValueOrDefault(item) - count + StartItems().Count(k => Py.L(k!["item_id"]) == item);
                if (OwnLimit(item) is { } limit) others = Math.Min(others, limit - count);
                var most = Math.Min(count, held.Count - Math.Max(0, others));
                var n = 0;
                // those in the lodge first, then the newest
                foreach (var h in held.OrderBy(h => h.Slot > 0 || h.Metadata.Contains(POSITION, StringComparison.Ordinal)).ThenByDescending(h => h.Guid))
                    if (n < most && Removal(con, h.Guid, item, h.Metadata, h.Units, lodges) is { } copy)
                    {
                        taken.Add(copy);
                        n++;
                    }
                if (n < count) lines.Add($"  let go: {count - n} x {ItemName(item)}: used up, not found, or his from elsewhere");
            }
        }

        long em = 0, gm = 0;
        foreach (var (currency, owed) in new[] { ("em", owedEm), ("gm", owedGm) })
        {
            if (owed <= 0) continue;
            var balance = (long)Math.Floor(Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = ?", currency) ?? 0));
            var take = Math.Clamp(balance, 0, owed);
            if (currency == "em") em = take; else gm = take;
            var missing = owed - take;
            lines.Add($"  {currency}$: {owed} to take back, {take} from the wallet (it has {balance})");
            if (missing > 0)
                foreach (var r in con.Rows("SELECT i.guid, i.item_id, i.metadata, i.units, p.paid FROM purchases p JOIN items i ON i.guid = p.guid AND i.item_id = p.item_id"
                                           + " WHERE p.account_id = $a AND i.account_id = $a AND p.restored = 0 AND p.currency = ? AND p.paid > 0 AND p.ts >= ? ORDER BY p.ts DESC, p.guid DESC", currency, firstTs))
                {
                    if ((long)r[4] > missing || Removal(con, (long)r[0], (long)r[1], (string)r[2], r[3], lodges, currency, (long)r[4]) is not { } copy) continue;
                    taken.Add(copy);
                    missing -= copy.Paid;
                }
            if (missing > 0) lines.Add($"  let go: {missing} {currency}$");
        }
        foreach (var c in taken)
            lines.Add($"  goes: {ItemName(c.Item)} (item {c.Item}, copy {c.Guid}), {(c.Currency is null ? "a reward" : $"bought for {c.Paid} {c.Currency}$")}{(c.Lodge is { } l ? $", with its empty lodge {l}" : "")}");
        lines.Add(keepRewards ? "total: nothing is taken: he keeps what he was paid, and those steps are not paid again" : $"total: {em} em$, {gm} gm$ and {taken.Count} item(s)");
        if (!apply)
        {
            lines.Add($"dry run: nothing written; add --apply to {(keepRewards ? "cancel them" : "take it back")}");
            return (null, lines);
        }

        foreach (var f in fresh)
        {
            con.Exec("UPDATE referrals SET revoked = 1, paid_ts = NULL, cancelled_ts = ? WHERE recruit_id = ?", now, f.Id);
            con.Exec("INSERT OR IGNORE INTO referral_steam (steam_id64, ts) SELECT steam_id64, ? FROM accounts WHERE id = ? AND steam_id64 IS NOT NULL", now, f.Id);
            con.Exec("UPDATE referral_steam SET cancelled_ts = ? WHERE steam_id64 = (SELECT steam_id64 FROM accounts WHERE id = ?)", now, f.Id);
        }
        var gone = payouts.Where(Goes).ToList();
        foreach (var p in gone)
            con.Exec("DELETE FROM referral_payouts WHERE recruiter_id = ? AND kind = ? AND recruits = ?", recruiter, p.Kind, p.Recruits);
        // every removed row goes into the record whole, so it can be put back by hand
        JsonArray itemRows = [], lodgeRows = [];
        foreach (var c in taken)
        {
            var row = con.Rows("SELECT i.slot, i.metadata, i.units, p.currency, p.paid, p.ts, p.restored FROM items i LEFT JOIN purchases p ON p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id"
                               + " WHERE i.account_id = $a AND i.guid = ?", c.Guid)[0];
            itemRows.Add((JsonNode)new JsonObject
            {
                ["guid"] = c.Guid, ["item"] = c.Item, ["slot"] = (long)row[0], ["metadata"] = (string)row[1], ["units"] = Py.FromSql(row[2]),
                ["purchase"] = row[3] is DBNull ? null : new JsonObject { ["currency"] = (string)row[3], ["paid"] = (long)row[4], ["ts"] = (long)row[5], ["restored"] = (long)row[6] },
            });
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", c.Guid);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", c.Guid);
            if (c.Lodge is not { } lodge) continue;
            foreach (var stored in LodgeRows(con).Where(r => ExactId(r.Id) == lodge))
            {
                lodgeRows.Add((JsonNode)new JsonObject { ["source"] = stored.Source, ["id"] = stored.Id, ["node"] = stored.Node });
                con.Exec("DELETE FROM lodges WHERE account_id = $a AND n = ?", stored.N);
            }
        }
        foreach (var item in taken.Select(c => c.Item).Distinct())
            if (con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND item_id = ?", item) is null) TakeDown(con, item);

        var itemIds = taken.Select(c => c.Item).ToList();
        var listed = false;
        foreach (var (currency, amount) in new[] { ("em", em), ("gm", gm) })
        {
            if (amount <= 0 || AddCurrency(con, currency, -amount, TakenBackSummary, listed ? null : itemIds) is not { } balance) continue;
            listed = true;
            con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = C(balance), ["type"] = currency, ["update"] = 15 }));
        }
        if (!listed && itemIds.Count > 0)
        {
            con.Exec("INSERT OR IGNORE INTO wallet (account_id, currency, amount) VALUES ($a, 'gm', 0)");
            AddCurrency(con, "gm", 0, TakenBackSummary, itemIds);
        }
        con.Exec("INSERT INTO referral_takebacks (account_id, ts, record) VALUES (?, ?, ?)", recruiter, now, new JsonObject
        {
            ["keepRewards"] = keepRewards,
            ["recruits"] = new JsonArray([.. fresh.Select(f => (JsonNode?)new JsonObject { ["recruit"] = f.Id, ["paidTs"] = f.PaidTs, ["revoked"] = f.Revoked })]),
            ["payouts"] = new JsonArray([.. gone.Select(p => (JsonNode?)new JsonObject { ["kind"] = p.Kind, ["recruits"] = p.Recruits, ["paidTs"] = p.Ts, ["paid"] = p.Paid })]),
            ["walletRows"] = new JsonArray([.. goneRows.Select(n => (JsonNode?)n)]),
            ["em"] = em,
            ["gm"] = gm,
            ["items"] = itemRows,
            ["lodges"] = lodgeRows,
        }.ToJsonString());
        if (!keepRewards) Uploads.Notify(con, lang =>
        {
            var parts = new List<string>();
            if (em > 0) parts.Add($"{em} em$");
            if (gm > 0) parts.Add($"{gm} gm$");
            parts.AddRange(taken.Where(c => c.Currency is null).GroupBy(c => c.Item).Select(g => $"{g.Count()} x {InboxItemName(lang, g.Key)}"));
            parts.AddRange(taken.Where(c => c.Currency is not null).Select(c => InboxTexts.Say(lang, "referral_taken_bought", InboxItemName(lang, c.Item), $"{c.Paid} {c.Currency}$")));
            return InboxTexts.Say(lang, "referral_cancelled", fresh.Count) + " "
                + (parts.Count > 0 ? InboxTexts.Say(lang, "referral_taken", InboxTexts.List(lang, parts)) : InboxTexts.Say(lang, "referral_taken_none"));
        });
        con.Commit();
        lines.Add("applied");
        return (null, lines);
    }
}
