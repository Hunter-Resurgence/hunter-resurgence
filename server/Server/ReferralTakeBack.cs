// `admin referral take-back` (#2678, docs/server.md#referrals): the operator cancels some recruits of a recruiter, stops them from recruiting and takes back from him what only they earned. Nobody is banned.
using System.Text.Json.Nodes;
using Resurgence.Restore;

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

    /// <summary>The paid steps written together (their `paid_ts` at most two seconds apart) and the reward rows of the wallet at that time. Nothing records which row paid which step (one check pays in one second, an item
    /// owned already is paid as money, a step may pay nothing), so the rows are told only as a whole. <paramref name="Welcome"/>: his own welcome reward was written then too.</summary>
    sealed record PaidTogether(List<PayoutRow> Steps, List<RewardRow> Rows, bool Welcome);

    /// <summary>A copy that goes: what it cost (a reward: no currency, 0) and, of a lodge item, the empty lodge that goes with it.</summary>
    sealed record TakenCopy(long Guid, long Item, string? Currency, long Paid, long? Lodge);

    /// <summary>The paid steps of the recruiter `con` is scoped to, with what the wallet has of them, without the rows an earlier take-back dealt with (<paramref name="closed"/>).</summary>
    List<PaidTogether> PaidSteps(Db con, List<PayoutRow> payouts, HashSet<long> closed)
    {
        var rows = con.Rows("SELECT n, ts, currency, amount, item_ids FROM wallet_log WHERE account_id = $a AND substr(summary, 1, instr(summary || ' (', ' (') - 1) = ? ORDER BY n", ReferralSummary)
            .Select(r => new RewardRow((long)r[0], (long)r[1], (string)r[2], (long)Math.Round(Convert.ToDouble(r[3])), JsonNode.Parse((string)r[4]) is JsonArray ids ? [.. ids.Select(Py.L)] : []))
            .Where(r => !closed.Contains(r.N)).ToList();
        // his own welcome reward, paid as he entered a code (or by `pay-welcome` later), has the same reason
        // when that was is on record only to a few seconds (not at all for some old entries), so a payment near it may be it
        var welcomed = con.Scalar("SELECT COALESCE(welcome_ts, entered_ts) FROM referrals WHERE recruit_id = ?", con.Account) as long?;
        var steps = payouts.Where(p => p.Paid).OrderBy(p => p.Ts).ToList();
        var result = new List<PaidTogether>();
        for (int first = 0, end; first < steps.Count; first = end)
        {
            for (end = first + 1; end < steps.Count && steps[end].Ts - steps[end - 1].Ts <= 2; end++) { }
            var (from, to) = (steps[first].Ts, steps[end - 1].Ts + 2);
            result.Add(new(steps.GetRange(first, end - first), [.. rows.Where(r => r.Ts >= from && r.Ts <= to)], rows.Any(r => r.Ts >= from && r.Ts <= to && r.Ts >= welcomed - 5 && r.Ts <= welcomed + 5)));
        }
        return result;
    }

    void Delete(Db con, TakenCopy c)
    {
        con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", c.Guid);
        con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", c.Guid);
        if (c.Lodge is not { } lodge) return;
        foreach (var stored in LodgeRows(con).Where(r => ExactId(r.Id) == lodge))
            con.Exec("DELETE FROM lodges WHERE account_id = $a AND n = ?", stored.N);
    }

    void TakeDownGone(Db con, List<TakenCopy> gone)
    {
        foreach (var item in gone.Select(c => c.Item).Distinct())
            if (con.Scalar("SELECT 1 FROM items WHERE account_id = $a AND item_id = ?", item) is null) TakeDown(con, item);
    }

    /// <summary>What the account has before a restore writes: its copies by number and item, and whether it has a wallet.</summary>
    internal sealed record HeldBefore(HashSet<(long Guid, long Item)> Copies, bool Wallet);

    internal static HeldBefore HeldNow(Db con) =>
        new([.. con.Rows("SELECT guid, item_id FROM items WHERE account_id = $a").Select(r => ((long)r[0], (long)r[1]))], con.Scalar("SELECT 1 FROM wallet WHERE account_id = $a") is not null);

    /// <summary>What take-backs took does not come back with a restore of any backup (#2678), in the restore's transaction. A copy taken then, by number and item, that the backup brings and the account did not hold just
    /// before is removed again (a later copy can reuse a number, hence that test). The money taken comes off a wallet the backup gave, never below 0, when the backup was made before that take-back, does not say when,
    /// says a time still to come, or brings such a copy. Lines for the restore's report.</summary>
    internal List<string> TakeBackAgain(Db con, PlayerModel m, HeldBefore before, bool merge, bool fill)
    /// <summary>What a restore of this zip could bring back of what take-backs took from the account (#2678), for the operator, who approves every restore (docs/server/restore.md#review). `target` null: the
    /// account of the zip's user id. Empty when nothing was ever taken from it.</summary>
    public List<string> TakeBackNote(long? target, string zipPath)
    {
        var lines = new List<string>();
        var records = con.Rows("SELECT ts, record FROM referral_takebacks WHERE account_id = $a ORDER BY id").Select(r => (Ts: (long)r[0], Record: JsonNode.Parse((string)r[1])!)).ToList();
        if (records.Count == 0) return lines;
        var zip = m.Items.Select(i => ((long)i.Guid, (long)i.ItemId)).ToHashSet();
        var at = m.Wallet?.At is { } made ? new DateTimeOffset(made).ToUnixTimeSeconds() : (long?)null;
        var walletGiven = !merge && m.Wallet is not null && !(fill && before.Wallet);
        var back = new SortedSet<(long Guid, long Item)>();
        var owed = new SortedDictionary<(string Currency, string Why), long>();
        var read = target is null ? Importer.Read(zipPath, Catalogue) : null;
        var account = target ?? long.Parse(read!.Model.Identity.Uid);
        if (!Store.AccountExists(account)) return [];
        using var con = Con(account);
        var records = con.Rows("SELECT ts, record FROM referral_takebacks WHERE account_id = $a ORDER BY id")
            .Select(r => (Ts: (long)r[0], Record: JsonNode.Parse((string)r[1])!))
            .Where(r => Py.L(r.Record["em"]) > 0 || Py.L(r.Record["gm"]) > 0 || r.Record["items"]!.AsArray().Count > 0).ToList();
        if (records.Count == 0) return [];
        string Copy((long Guid, long Item) c) => $"{ItemName(c.Item)} (item {c.Item}, copy {c.Guid})";
        List<(long Guid, long Item)> Copies(JsonNode record) => [.. record["items"]!.AsArray().Select(i => (Py.L(i!["guid"]), Py.L(i["item"])))];
        List<string> lines = [$"take-back: referral rewards were taken back from account {account}; a backup from before would bring them back"];
        foreach (var (ts, record) in records)
        {
            var brought = record["items"]!.AsArray().Select(i => (Py.L(i!["guid"]), Py.L(i["item"]))).Where(c => zip.Contains(c) && !before.Copies.Contains(c)).ToList();
            back.UnionWith(brought);
            var why = at is null ? "the backup does not say when it was made"
                : at > (long)Clock() ? "the backup's time is still to come"
                : at <= ts ? "the backup was made before the take-back"
                : brought.Count > 0 ? "the backup brings an item taken then"
                : null;
            if (why is null || !walletGiven) continue;
            foreach (var currency in new[] { "em", "gm" })
                if (Py.L(record[currency]) is > 0 and var amount) owed[(currency, why)] = owed.GetValueOrDefault((currency, why)) + amount;
        }
        var gone = new List<TakenCopy>();
        var lodges = new HashSet<long>();
        foreach (var (guid, item) in back)
        {
            if (con.Rows("SELECT metadata, units FROM items WHERE account_id = $a AND guid = ? AND item_id = ?", guid, item) is not [var row]) continue;
            if (Removal(con, guid, item, (string)row[0], row[1], lodges) is not { } copy)
            {
                lines.Add($"referral take-back: {ItemName(item)} (item {item}, copy {guid}) was taken, but stays: used up or in use");
                continue;
            }
            Delete(con, copy);
            gone.Add(copy);
            lines.Add($"referral take-back: left out: {ItemName(item)} (item {item}, copy {guid}), taken back before");
        }
        TakeDownGone(con, gone);
        foreach (var ((currency, why), amount) in owed)
            lines.Add($"  taken {DateTimeOffset.FromUnixTimeSeconds(ts):u}: {Py.L(record["em"])} em$, {Py.L(record["gm"])} gm$, {(Copies(record) is { Count: > 0 } items ? string.Join(", ", items.Select(Copy)) : "no item")}");
        try
        {
            var balance = (long)Math.Floor(Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = ?", currency) ?? 0));
            var take = Math.Clamp(balance, 0, amount);
            if (take > 0) AddCurrency(con, currency, -take, TakenBackSummary, null);
            lines.Add($"referral take-back: {take} {currency}$ taken off the backup's wallet, of {amount} taken back before: {why}");
            var m = (read ?? Importer.Read(zipPath, Catalogue)).Model;
            var zip = m.Items.Select(i => ((long)i.Guid, (long)i.ItemId)).ToHashSet();
            var held = records.SelectMany(r => Copies(r.Record)).Distinct().Where(zip.Contains).Select(Copy).ToList();
            lines.Add($"  this zip says it was made {(m.Identity.StartedUtc is { } made ? $"{made:u}" : "at no stated time")}; of the items taken it holds {(held.Count > 0 ? string.Join(", ", held) : "none")}; "
                      + (m.Wallet is { } wallet ? FormattableString.Invariant($"its wallet: {wallet.Em} em$, {wallet.Gm} gm$") : "it has no wallet"));
        }
        catch (Exception e) when (e is RestoreException or InvalidDataException or IOException) { lines.Add("  this zip cannot be read"); }
        return lines;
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
    /// only steps that paid nothing leave the record, and his message says that he keeps them. The steps at the positions in <paramref name="keepSteps"/> are spared for good. A dry run only reads. `Refused`: why nothing was done.</summary>
    public (string? Refused, List<string> Lines) TakeBackReferrals(long recruiter, IEnumerable<long> recruits, bool apply, bool keepRewards = false, IReadOnlySet<long>? keepSteps = null)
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
        // the inbox of a locked account and of one being deleted is frozen, and a message is written with every --apply
        if (con.Scalar($"SELECT 1 FROM accounts a WHERE a.id = ? AND (a.banned = {AccountDeletes.Flag} OR {Locks.Of()})", recruiter) is not null)
        {
            if (apply) return ($"account {recruiter} is locked or being deleted: nothing was changed", []);
            lines.Add("  he is locked or being deleted: --apply is refused");
        }
        // with the rewards left to him nothing of his is taken: a hunt is no reason to wait
        if (!keepRewards)
        {
            var hunting = HuntAlive(con);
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
        var records = con.Rows("SELECT record FROM referral_takebacks WHERE account_id = ?", recruiter).Select(r => JsonNode.Parse((string)r[0])!).ToList();
        if (keepSteps?.Except(payouts.Select(p => p.Recruits)).ToList() is [var unknown, ..])
            return ($"no step at {unknown} recruits is on record for him: nothing was changed", []);
        // the steps he was told he keeps (--keep-rewards) and those an operator spared (--keep-step) are his for good
        var his = records.SelectMany(r => r["kept"]!.AsArray()).Select(p => ((string)p!["kind"]!, (long)p["recruits"]!, (long)p["paidTs"]!)).ToHashSet();
        var everCounted = con.Rows("SELECT r.recruit_id, r.paid_ts, d.linked_ts FROM referrals r LEFT JOIN discord_links d ON d.account_id = r.recruit_id WHERE r.recruiter_id = ? AND r.paid_ts IS NOT NULL", recruiter)
            .Select(r => (Id: (long)r[0], PaidTs: (long)r[1], LinkedTs: r[2] as long?)).ToList();
        var (leftTiers, leftDiscord) = (counted - drop + next.Count, linked - dropLinked + next.Count(Linked));
        // why a step stays, null when it goes. It goes only when a recruit cancelled now had counted when it was paid and the others do not reach it (so too few of them had counted then, too).
        // A recruit who deleted his account since is in no row: a step paid late (`pay-qualified`) with more counted than its position can go although he supported it
        string? Stays(PayoutRow p)
        {
            if (his.Contains((p.Kind, p.Recruits, p.Ts))) return "his to keep since an earlier take-back";
            if (keepSteps?.Contains(p.Recruits) == true) return "kept by --keep-step";
            if (keepRewards && p.Paid) return "he keeps it";
            var tier = Ladder(p.Kind) == "tier";
            var then = everCounted.Where(r => r.PaidTs <= p.Ts && (tier || r.LinkedTs <= p.Ts)).ToList();
            return !then.Any(r => fresh.Any(f => f.Id == r.Id)) ? "no recruit cancelled now had counted when it was paid"
                : p.Recruits <= (tier ? leftTiers : leftDiscord) ? "the other recruits reach it"
                : null;
        }
        bool Goes(PayoutRow p) => Stays(p) is null;
        lines.Add($"  counted recruits: {counted} -> {counted - drop}, with Discord linked: {linked} -> {linked - dropLinked}{(next.Count > 0 ? $"; {next.Count} more qualified, counted at the next check" : "")}");

        var closed = records.SelectMany(r => r["walletRows"]!.AsArray().Select(n => (long)n!)).ToHashSet();
        var recordsFrom = RecordsFrom(con);
        // a restore that replaced the wallet, or an operator's revoke, took the earlier money with it: what is there now is from elsewhere
        var walletFrom = Math.Max(RevokedAt(con), (long)con.Scalar("SELECT COALESCE(MAX(ts), 0) FROM restore_audit WHERE account_id = $a AND report LIKE '%account: profile replaced%' AND report NOT LIKE '%not in the zip: wallet%'")!);

        // per currency: what is owed, and the time and row of the first of those payments in it
        var owedMoney = new Dictionary<string, (long Amount, long Ts, long Row)>();
        var owedItems = new SortedDictionary<long, int>();
        var dealt = new List<long>();  // the wallet rows of the steps that go, told apart or not: no later take-back reads them again
        var goneItems = new List<long>();
        static string Named2(PayoutRow p) => $"{p.Kind} {p.Recruits}";
        string Paid(List<RewardRow> rows) => rows.Count == 0 ? "no payment on record" : string.Join(", ", rows.Where(r => r.Amount > 0).Select(r => $"{r.Amount} {r.Currency}$")
            .Concat(rows.SelectMany(r => r.Items).GroupBy(i => i).Select(g => $"{g.Count()} x {ItemName(g.Key)}")));
        foreach (var p in payouts.Where(p => !p.Paid))
            lines.Add($"  {Named2(p)}: nothing paid: {(Stays(p) is { } why ? $"kept ({why})" : "goes")}");
        foreach (var group in PaidSteps(con, payouts, closed))
        {
            var going = group.Steps.Where(Goes).ToList();
            var name = string.Join(" and ", group.Steps.Select(Named2));
            if (going.Count == 0)
            {
                lines.Add($"  {name}: {Paid(group.Rows)}: kept ({string.Join("; ", group.Steps.Select(p => Stays(p)!).Distinct())})");
                continue;
            }
            dealt.AddRange(group.Rows.Select(r => r.N));
            // one recruit counted in the second a step was paid is the usual check; otherwise more may have counted than are on record now
            foreach (var p in going.Where(p => everCounted.Count(r => r.PaidTs == p.Ts) != 1))
                lines.Add($"  {Named2(p)}: paid late: if a real recruit deleted his account or unlinked Discord since, this may be his; check before --apply (--keep-step {p.Recruits} spares it)");
            var stays = group.Steps.Where(p => !Goes(p)).Select(Named2).ToList();
            if (group.Welcome) stays.Add("what may be his own welcome reward");
            if (stays.Count > 0 && group.Rows.Count > 0)
            {
                lines.Add($"  {name}: {Paid(group.Rows)}: {string.Join(" and ", going.Select(Named2))} goes, but what was paid is let go: paid in one go with {string.Join(" and ", stays)}, so it cannot be told apart");
                continue;
            }
            lines.Add($"  {name}: {Paid(group.Rows)}: {(stays.Count > 0 ? string.Join(" and ", going.Select(Named2)) + " goes" : "goes")}");
            goneItems.AddRange(group.Rows.SelectMany(r => r.Items));
            foreach (var row in group.Rows)
            {
                if (row.Amount > 0 && row.Ts <= walletFrom) lines.Add($"    a restore or a revoke replaced the wallet since: {row.Amount} {row.Currency}$ let go");
                else if (row.Amount > 0)
                {
                    var had = owedMoney.GetValueOrDefault(row.Currency, (Amount: 0, Ts: long.MaxValue, Row: long.MaxValue));
                    owedMoney[row.Currency] = (had.Amount + row.Amount, Math.Min(had.Ts, row.Ts), Math.Min(had.Row, row.N));
                }
                if (row.Ts > recordsFrom)
                    foreach (var id in row.Items) owedItems[id] = owedItems.GetValueOrDefault(id) + 1;
                else if (row.Items.Count > 0) lines.Add("    a restore or a revoke took these items since: they are let go");
            }
        }

        var taken = new List<TakenCopy>();
        var lodges = new HashSet<long>();
        if (owedItems.Count > 0)
        {
            var given = GivenHere(con, 0);
            var takenBefore = records.SelectMany(r => r["items"]!.AsArray()).Where(i => i!["purchase"] is null).GroupBy(i => (long)i!["item"]!).ToDictionary(g => g.Key, g => (long)g.Count());
            foreach (var (item, count) in owedItems)
            {
                var held = con.Rows("SELECT guid, slot, metadata, units FROM items WHERE account_id = $a AND item_id = ?", item)
                    .Select(r => (Guid: (long)r[0], Slot: (long)r[1], Metadata: (string)r[2], Units: r[3]))
                    .Where(c => !c.Metadata.Contains(CLONE, StringComparison.Ordinal)).ToList();
                // nothing records which copy a reward made: one goes only when nothing else on record can have given him a copy of the item (a restored copy is marked in `purchases`).
                // Known limit: an operator's gift from before gifts were recorded is on no record
                var why = StartItems().Any(k => Py.L(k!["item_id"]) == item) ? "the start kit gives it too"
                    : con.Scalar("SELECT 1 FROM purchases WHERE account_id = $a AND item_id = ? AND restored = 1", item) is not null ? "a restored backup brought him one"
                    : con.Scalar("SELECT 1 FROM purchases WHERE account_id = $a AND item_id = ?1 UNION ALL SELECT 1 FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND w.summary = ?2 AND j.value = ?1", item, PAYMENT) is not null ? "he also bought it"
                    : given.GetValueOrDefault(item) - takenBefore.GetValueOrDefault(item) > count ? "something else gave it to him too"
                    : held.Count > count ? "he holds more of it than these rewards gave"
                    : null;
                if (why is not null)
                {
                    if (held.Count > 0) lines.Add($"  let go: {count} x {ItemName(item)}: {why}, so the reward's own copy cannot be told apart (item {item}, he holds {string.Join(", ", held.Select(h => $"copy {h.Guid}"))})");
                    else lines.Add($"  let go: {count} x {ItemName(item)}: used up or not found");
                    continue;
                }
                var n = 0;
                foreach (var h in held)
                    if (Removal(con, h.Guid, item, h.Metadata, h.Units, lodges) is { } copy)
                    {
                        taken.Add(copy);
                        n++;
                    }
                if (n < count) lines.Add($"  let go: {count - n} x {ItemName(item)}: used up, in use, or not found");
            }
        }

        long em = 0, gm = 0;
        foreach (var (currency, (owed, firstTs, firstRow)) in owedMoney.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            var balance = (long)Math.Floor(Convert.ToDouble(con.Scalar("SELECT amount FROM wallet WHERE account_id = $a AND currency = ?", currency) ?? 0));
            // never below the lowest balance since just before the first of those payments: that part was his all along. What earlier take-backs took is left out of the history, so it does not look like his spending
            double? low = null;
            var takenBack = 0.0;
            foreach (var r in con.Rows("SELECT amount, after, summary FROM wallet_log WHERE account_id = $a AND currency = ? AND n >= ? ORDER BY n", currency, firstRow))
            {
                var (amount, after) = (Convert.ToDouble(r[0]), Convert.ToDouble(r[1]));
                low ??= after - amount;
                if ((string)r[2] == TakenBackSummary) takenBack -= amount;
                low = Math.Min(low.Value, after + takenBack);
            }
            var take = Math.Clamp((long)Math.Floor(balance - (low ?? balance)), 0, owed);
            if (currency == "em") em = take; else gm = take;
            var missing = owed - take;
            lines.Add($"  {currency}$: {owed} to take back, {take} from the wallet (it has {balance}; {(long)Math.Floor(low ?? balance)} or more he had all along)");
            if (missing > 0)
                foreach (var r in con.Rows("SELECT i.guid, i.item_id, i.metadata, i.units, p.paid FROM purchases p JOIN items i ON i.guid = p.guid AND i.item_id = p.item_id"
                                           + " WHERE p.account_id = $a AND i.account_id = $a AND p.restored = 0 AND p.currency = ? AND p.paid > 0 AND p.ts > ? ORDER BY p.ts DESC, p.guid DESC", currency, firstTs))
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
        string Say(string? lang)
        {
            var parts = new List<string>();
            if (em > 0) parts.Add($"{em} em$");
            if (gm > 0) parts.Add($"{gm} gm$");
            parts.AddRange(taken.Where(c => c.Currency is null).GroupBy(c => c.Item).Select(g => $"{g.Count()} x {InboxItemName(lang, g.Key)}"));
            parts.AddRange(taken.Where(c => c.Currency is not null).Select(c => InboxTexts.Say(lang, "referral_taken_bought", InboxItemName(lang, c.Item), $"{c.Paid} {c.Currency}$")));
            return InboxTexts.Say(lang, "referral_cancelled", fresh.Count) + " "
                + (keepRewards ? InboxTexts.Say(lang, "referral_kept") : parts.Count > 0 ? InboxTexts.Say(lang, "referral_taken", InboxTexts.List(lang, parts)) : InboxTexts.Say(lang, "referral_taken_none"));
        }
        lines.Add($"message to him: {Say(con.Scalar("SELECT launch_language FROM accounts WHERE id = ?", recruiter) as string)}");
        if (!apply)
        {
            lines.Add($"dry run: nothing written; add --apply to {(keepRewards ? "cancel them" : "take it back")}");
            return (null, lines);
        }

        var steam = new JsonArray();
        foreach (var f in fresh)
        {
            var had = con.Rows("SELECT s.steam_id64, s.ts, s.cancelled_ts, a.steam_id64 FROM accounts a LEFT JOIN referral_steam s ON s.steam_id64 = a.steam_id64 WHERE a.id = ? AND a.steam_id64 IS NOT NULL", f.Id).FirstOrDefault();
            if (had is not null) steam.Add((JsonNode)new JsonObject { ["recruit"] = f.Id, ["steam"] = Py.FromSql(had[3]), ["before"] = had[0] is DBNull ? null : new JsonObject { ["ts"] = Py.FromSql(had[1]), ["cancelledTs"] = Py.FromSql(had[2]) } });
            con.Exec("UPDATE referrals SET revoked = 1, paid_ts = NULL, cancelled_ts = ? WHERE recruit_id = ?", now, f.Id);
            con.Exec("INSERT OR IGNORE INTO referral_steam (steam_id64, ts) SELECT steam_id64, ? FROM accounts WHERE id = ? AND steam_id64 IS NOT NULL", now, f.Id);
            con.Exec("UPDATE referral_steam SET cancelled_ts = ? WHERE steam_id64 = (SELECT steam_id64 FROM accounts WHERE id = ?)", now, f.Id);
        }
        var gone = payouts.Where(Goes).ToList();
        foreach (var p in gone)
            con.Exec("DELETE FROM referral_payouts WHERE recruiter_id = ? AND kind = ? AND recruits = ?", recruiter, p.Kind, p.Recruits);
        // every removed row goes into the record whole, so it can be put back by hand
        JsonArray itemRows = [];
        var lodgesBefore = LodgeRows(con);
        foreach (var c in taken)
        {
            var row = con.Rows("SELECT i.slot, i.metadata, i.units, p.currency, p.paid, p.ts, p.restored FROM items i LEFT JOIN purchases p ON p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id"
                               + " WHERE i.account_id = $a AND i.guid = ?", c.Guid)[0];
            itemRows.Add((JsonNode)new JsonObject
            {
                ["guid"] = c.Guid, ["item"] = c.Item, ["slot"] = (long)row[0], ["metadata"] = (string)row[1], ["units"] = Py.FromSql(row[2]),
                ["purchase"] = row[3] is DBNull ? null : new JsonObject { ["currency"] = (string)row[3], ["paid"] = (long)row[4], ["ts"] = (long)row[5], ["restored"] = (long)row[6] },
            });
            Delete(con, c);
        }
        TakeDownGone(con, taken);

        // every lodge row that changed, as it was: a removed lodge's, and those whose weapon racks lost the item
        var lodgesAfter = LodgeRows(con).ToDictionary(r => r.N, r => r.Node);
        var lodgeRows = new JsonArray([.. lodgesBefore.Where(r => lodgesAfter.GetValueOrDefault(r.N) != r.Node)
            .Select(r => (JsonNode?)new JsonObject { ["n"] = r.N, ["source"] = r.Source, ["id"] = r.Id, ["node"] = r.Node })]);

        var lastRow = (long)con.Scalar("SELECT COALESCE(MAX(n), 0) FROM wallet_log WHERE account_id = $a")!;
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
            ["kept"] = new JsonArray([.. payouts.Where(p => keepRewards && p.Paid || keepSteps?.Contains(p.Recruits) == true).Select(p => (JsonNode?)new JsonObject { ["kind"] = p.Kind, ["recruits"] = p.Recruits, ["paidTs"] = p.Ts })]),
            ["recruits"] = new JsonArray([.. fresh.Select(f => (JsonNode?)new JsonObject { ["recruit"] = f.Id, ["paidTs"] = f.PaidTs, ["revoked"] = f.Revoked, ["linked"] = Linked(f.Id) })]),
            ["steam"] = steam,
            ["payouts"] = new JsonArray([.. gone.Select(p => (JsonNode?)new JsonObject { ["kind"] = p.Kind, ["recruits"] = p.Recruits, ["paidTs"] = p.Ts, ["paid"] = p.Paid })]),
            ["walletRows"] = new JsonArray([.. dealt.Select(n => (JsonNode?)n)]),
            ["goneItems"] = new JsonArray([.. goneItems.Select(n => (JsonNode?)n)]),
            ["takenRows"] = new JsonArray([.. con.Rows("SELECT n FROM wallet_log WHERE account_id = $a AND n > ? ORDER BY n", lastRow).Select(r => (JsonNode?)(long)r[0])]),
            ["em"] = em,
            ["gm"] = gm,
            ["items"] = itemRows,
            ["lodges"] = lodgeRows,
        }.ToJsonString());
        Uploads.Notify(con, Say);
        con.Commit();
        lines.Add("applied");
        return (null, lines);
    }
}
