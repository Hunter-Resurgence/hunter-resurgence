using System.Text.Json.Nodes;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Generated histories of one account through the releases that treated a restore differently, against a model that knows where every copy came from. After each restore of today's rules no item has more copies
/// than the account bought, was given, got with the backup or starts with, and none is missing unless `admin restore-repair` lists it or it is one of the losses below.</summary>
public partial class RestoreKeepTests
{
    // bought and given / given, never bought / a start item / a stack that is used up
    // and one an account can hold once
    const long Both = 6106, Gift = 6102, Kit = 512, Stack = 6103, Limited = 6101;
    static readonly long[] Tracked = [Both, Gift, Kit, Stack, Limited];
    // the mission that rewards each item (the fixtures' catalogue)
    static readonly Dictionary<long, long> Rewarding = new() { [Gift] = 1201, [Stack] = 1301 };
    const int Histories = 400;

    [Fact]
    public async Task TestGeneratedHistoriesNeverAddACopyOrLoseOneUnnoticed()
    {
        var failures = new List<string>();
        for (var seed = 0; seed < Histories; seed++)
        {
            await using var t = new RestoreKeepTests();
            var h = new History(t, seed);
            h.Play();
            if (h.Failure is { } f) failures.Add($"seed {seed}: {f}\n    {string.Join(" | ", h.Trace)}");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {Histories} histories\n{string.Join("\n", failures.OrderBy(f => f.Length).Take(8))}");
    }

    /// <summary>Where a copy the account holds came from.</summary>
    enum From { Bought, BoughtUnrecorded, Grant, Present, Backup, Starter, GrantMarkedRestored, PresentMarkedRestored }

    sealed class History(RestoreKeepTests t, int seed)
    {
        readonly Random random = new(seed);
        readonly Dictionary<long, (long Item, From From)> held = [];
        // what restores before today's rules dropped and the account never got again, per item
        readonly Dictionary<long, int> lostBought = [], lostGrant = [], lostPresent = [], undecided = [];
        Dictionary<long, (long Item, From From)> repaired = [];
        bool claimed, ownRestore, prize;
        long guid = 50_000;
        (string Zip, List<(long Guid, long Item)> Rows)? saved;  // a backup made here, restored later
        // how the account got the item it can hold once: it keeps it through any backup's copy that takes its place, until it sells it
        readonly HashSet<From> own = [];
        public string? Failure;
        public readonly List<string> Trace = [];

        public void Play()
        {
            t.Sql("UPDATE restore_keep SET since = ?", Store.Now() + 100_000);
            foreach (var row in Rows().Where(r => r.Item == Kit)) held[row.Guid] = (Kit, From.Starter);
            // before `purchases` (no marks), before the keeping rules, then releases where restores kept bought copies
            var table = random.Next(2) == 0;
            if (!table) { Era(random.Next(5), Old(marks: false, keeps: false)); Backfill(); }
            Era(random.Next(6), Old(marks: true, keeps: false));
            t.Sql("UPDATE restore_keep SET since = ?", Store.Now() - 5);
            Era(random.Next(4), Old(marks: true, keeps: true));
            Era(2 + random.Next(7), Today);
        }

        void Era(int ops, Action op)
        {
            for (var i = 0; i < ops && Failure is null; i++)
            {
                op();
                foreach (var table in (string[])["wallet_log", "restore_audit", "purchases", "present_prizes", "mission_rewards", "restore_repairs", "event_prizes"])
                    t.Sql($"UPDATE {table} SET ts = ts - 10 WHERE account_id = $a");
                t.Sql("UPDATE restore_keep SET since = since - 10");
            }
        }

        /// <summary>A step of play, or a restore as an older release did it.</summary>
        Action Old(bool marks, bool keeps) => () =>
        {
            if (random.Next(3) == 0) OldRestore(marks, keeps);
            else Deed(sell: marks);
            if (!marks) t.Sql("DELETE FROM purchases WHERE account_id = $a");
            foreach (var (id, c) in held.ToList())
                if (!marks && c.From == From.Bought) held[id] = (c.Item, From.BoughtUnrecorded);
        };

        void Today()
        {
            switch (random.Next(10))
            {
                case 0 or 1 or 2: NewRestore(); break;
                case 3: Repair(); break;
                case 4: Undo(); break;
                case 7 when random.Next(2) == 0:
                    Trace.Add("back up");
                    saved = (t.Here($"saved{guid++}.zip"), Rows());
                    break;
                case 8 when saved is { } made:
                    RestoreMadeHere(made.Zip, made.Rows);
                    break;
                case 5 when random.Next(4) == 0: Revoke(); break;
                // a gift recorded and not handed over, as the account holds the item already: it must add nothing to a later sale
                case 6 when random.Next(2) == 0 && own.Count > 0 && held.Values.Any(c => c.Item == Limited):
                    Trace.Add("record only");
                    t.Sql("INSERT INTO present_prizes (event, account_id, level, item, gm, ts) VALUES (?, $a, 1, ?, 0, ?)", $"r{guid++}", Limited, Store.Now());
                    break;
                default: Deed(sell: true); break;
            }
        }

        /// <summary>The operator takes the account's restores back: a new player's profile, and nothing got before counts again.</summary>
        void Revoke()
        {
            if (t.One("SELECT 1 FROM restore_audit WHERE account_id = $a") is null) return;
            Trace.Add("revoke");
            using (var con = t.state.Store.Open(ME))
            {
                con.Begin();
                t.state.ResetToStart(con, ME, "Me", keepWallet: true);
                con.Exec("DELETE FROM restore_audit WHERE account_id = $a");
                con.Commit();
            }
            held.Clear();
            own.Clear();
            foreach (var row in Rows().Where(r => r.Item == Kit)) held[row.Guid] = (Kit, From.Starter);
            foreach (var counts in (Dictionary<long, int>[])[lostBought, lostGrant, lostPresent, undecided]) counts.Clear();
            repaired = [];
            (undo, ownRestore) = (null, false);
        }

        List<(long Guid, long Item)> Rows() => [.. t.Held().Select(i => (i.Guid, i.Item))];

        /// <summary>Runs `act` and records the copies it added as `from` and forgets those it removed.</summary>
        List<long> Changes(From from, Action act)
        {
            var before = Rows();
            act();
            var after = Rows();
            foreach (var row in before.Except(after)) held.Remove(row.Guid);
            var added = after.Except(before).Where(r => Tracked.Contains(r.Item)).ToList();
            if (added.Any(r => r.Item == Limited)) own.Add(from);
            foreach (var row in added) held[row.Guid] = (row.Item, from);
            return [.. added.Select(r => r.Guid)];
        }

        long? Pick(Func<(long Item, From From), bool> which) => held.Where(c => which(c.Value)).Select(c => (long?)c.Key).Order().ToList() is { Count: > 0 } ids ? ids[random.Next(ids.Count)] : null;

        void Deed(bool sell)
        {
            var item = Tracked[random.Next(Tracked.Length)];
            if (item == Limited && held.Values.Any(c => c.Item == Limited)) item = Both;
            switch (random.Next(8))
            {
                case 0:
                    var wanted = item is Gift or Kit ? Both : item;
                    if (Changes(From.Bought, () => t.state.WebBuy(ME, wanted, false, 1, false)).Count > 0) Trace.Add($"buy {wanted}");
                    break;
                case 7 when Rewarding.TryGetValue(item, out var mission) && t.One("SELECT 1 FROM mission_rewards WHERE account_id = $a AND mission_id = ?", mission) is null:
                    Trace.Add($"mission {item}");
                    Changes(From.Present, () => t.state.GrantItems(ME, item));  // a record a restore of a backup dropped, as a present's
                    t.Sql("UPDATE wallet_log SET summary = 'mission', item_ids = '[]' WHERE account_id = $a AND n = (SELECT MAX(n) FROM wallet_log WHERE account_id = $a)");
                    t.Sql("INSERT INTO mission_rewards (account_id, mission_id, ts) VALUES ($a, ?, ?)", mission, Store.Now());
                    break;
                case 1:
                    Trace.Add($"grant {item}");
                    Changes(From.Grant, () => t.state.GrantItems(ME, item));
                    break;
                case 2:
                    Trace.Add($"present {item}");
                    Changes(From.Present, () => t.state.GrantItems(ME, item));
                    t.Sql("UPDATE wallet_log SET summary = 'present', item_ids = '[]' WHERE account_id = $a AND n = (SELECT MAX(n) FROM wallet_log WHERE account_id = $a)");
                    t.Sql("INSERT INTO present_prizes (event, account_id, level, item, gm, ts) VALUES (?, $a, 1, ?, 0, ?)", $"e{guid++}", item, Store.Now());
                    break;
                case 3:
                    if (Pick(c => c.Item == Stack && c.From is From.Grant or From.Present or From.Bought) is { } used)
                    {
                        Trace.Add("use up");
                        t.Sql("DELETE FROM items WHERE account_id = $a AND guid = ?", used);
                        t.Sql("DELETE FROM purchases WHERE account_id = $a AND guid = ?", used);
                        held.Remove(used);
                    }
                    break;
                case 4:
                    if (sell && Pick(c => c.From == From.Bought || c.Item == Limited && c.From == From.Backup) is { } sold && t.state.WebSell(ME, sold).Balance is not null)
                    {
                        Trace.Add($"sell {held[sold].Item}");
                        if (held[sold].Item == Limited) own.Clear();
                        held.Remove(sold);
                    }
                    break;
                case 5 when !prize:
                    Trace.Add("prize");
                    prize = true;
                    t.Sql("INSERT INTO event_prizes (event, account_id, level, em, ts) VALUES ('campaign', $a, 1, 150, ?)", Store.Now());
                    using (var con = t.state.Store.Open(ME))
                        PlayerRows.AddTrophy(con, "/v1/Trophy/list", "77", O("""{"id": 77, "name": "Test Lantern", "prize": "campaign", "ts": 1}"""));
                    break;
            }
        }

        static void Add(Dictionary<long, int> counts, long item, int n = 1) => counts[item] = counts.GetValueOrDefault(item) + n;

        /// <summary>The schema step that made `purchases`: every copy of an account that had restored is marked restored, but those of items it had paid for.</summary>
        void Backfill()
        {
            using (var con = t.state.Store.Open())
                con.Script(Store.RestoredBackfill);
            using var mine = t.state.Store.Open(ME);
            foreach (var r in mine.Rows("SELECT guid FROM purchases WHERE account_id = $a AND restored = 1").ToList())
                if (held.TryGetValue((long)r[0], out var c) && c.From is From.Grant or From.Present)
                    held[(long)r[0]] = (c.Item, c.From == From.Grant ? From.GrantMarkedRestored : From.PresentMarkedRestored);
        }

        /// <summary>A restore of a release before this change: of a backup, or the account's one archive claim, which adds only what is missing after a restore of an own backup.</summary>
        void OldRestore(bool marks, bool keeps)
        {
            var claim = !claimed && random.Next(3) == 0;
            if (claim && ownRestore)
            {
                Trace.Add("claim filling");
                claimed = true;
                using var con = t.state.Store.Open(ME);
                PlayerRows.AddAudit(con, "archive:1", "my-account", "account: profile kept, only what it had no row for was added\n");
                return;
            }
            var rewards = claim && keeps && random.Next(2) == 0;  // the releases that put won and given items back
            var zip = Backup();
            var records = Tracked.ToDictionary(i => i, Records);
            var kept = new HashSet<long>();
            var (bought, carried) = (0, 0);
            var report = "";
            using (var con = t.state.Store.Open(ME))
            {
                con.Begin();
                if (keeps)
                    foreach (var r in con.Rows("SELECT i.guid FROM items i JOIN purchases p ON p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND p.restored = 0"))
                        if (kept.Add((long)r[0])) bought++;
                if (rewards)
                    foreach (var item in Tracked)
                        foreach (var r in con.Rows("SELECT i.guid FROM items i WHERE i.account_id = $a AND i.item_id = ? AND NOT EXISTS (SELECT 1 FROM purchases p WHERE p.account_id = $a AND p.guid = i.guid) ORDER BY i.units DESC, i.guid DESC LIMIT ?", item, records[item]))
                            if (kept.Add((long)r[0])) carried++;
                foreach (var (id, item) in Rows().Where(r => Tracked.Contains(r.Item)))
                {
                    if (kept.Contains(id)) continue;
                    if (held.Remove(id, out var c))
                        switch (c.From)
                        {
                            case From.Bought: case From.BoughtUnrecorded when !keeps: Add(lostBought, item); break;
                            // #1473's releases kept the copies with a `purchases` row only, and its repair reads the payments of older restores only
                            case From.Grant: Add(lostGrant, item); break;
                            case From.Present: Add(lostPresent, item); break;
                            case From.GrantMarkedRestored: Add(lostGrant, item); break;
                            case From.PresentMarkedRestored: Add(lostPresent, item); break;
                        }
                    con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", id);
                    con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", id);
                }
                void Insert(long item, From from, bool mark)
                {
                    var id = guid = Math.Max(guid, (long)con.Scalar("SELECT COALESCE(MAX(guid), 0) FROM items WHERE account_id = $a")!) + 1;
                    con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, ?, ?, 0, '{}', ?)", id, item, item == Stack ? 25L : 0L);
                    if (mark) con.Exec("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, ?, ?, 'gm', 0, ?, 1)", id, item, Store.Now());
                    held[id] = (item, from);
                }
                foreach (var item in zip.Where(i => i != Limited || !held.Values.Any(c => c.Item == Limited))) Insert(item, From.Backup, marks);
                if (!held.Values.Any(c => c.Item == Kit)) Insert(Kit, From.Starter, false);
                if (bought > 0) report += $"bought here, put back: {bought} kept, 0 dropped\n";
                if (carried > 0) report += $"items won or given here, put back: {carried}\n";
                PlayerRows.AddAudit(con, claim ? "archive:1" : "abc", "my-account", "account: profile replaced\n" + report);
                if (!claim)
                {
                    con.Exec("DELETE FROM mission_rewards WHERE account_id = $a");
                    con.Exec("DELETE FROM present_prizes WHERE account_id = $a");  // a backup drops these records, so what they stood for cannot be given back
                    lostPresent.Clear();
                    own.Remove(From.Present);
                }
                con.Commit();
            }
            claimed |= claim;
            ownRestore |= !claim;
            Trace.Add($"old {(claim ? "claim" : "restore")}{(rewards ? " with rewards" : "")} [{string.Join(",", zip)}]");
        }

        int Records(long item)
        {
            using var con = t.state.Store.Open(ME);
            return (int)(long)con.Scalar("SELECT (SELECT COUNT(*) FROM present_prizes WHERE account_id = $a AND item = ?1) + (SELECT COUNT(*) FROM wallet_log w, json_each(w.item_ids) j WHERE w.account_id = $a AND w.amount >= 0 AND j.value = ?1)", item)!
                + (Rewarding.TryGetValue(item, out var mission) ? (int)(long)con.Scalar("SELECT COUNT(*) FROM mission_rewards WHERE account_id = $a AND mission_id = ?", mission)! : 0);
        }

        List<long> Backup() => [.. new[] { Both, Gift, Kit, Limited }.Where(_ => random.Next(3) == 0)];

        int Count(long item, params From[] from) => held.Values.Count(c => c.Item == item && from.Contains(c.From));

        void NewRestore()
        {
            var zip = Backup();
            var wallet = random.Next(2) == 0;
            Trace.Add($"restore{(wallet ? " own" : " public")} [{string.Join(",", zip)}]");
            var before = Tracked.ToDictionary(i => i, i => (Bought: Count(i, From.Bought), Given: Count(i, From.Grant, From.Present), Doubt: Count(i, From.BoughtUnrecorded, From.GrantMarkedRestored, From.PresentMarkedRestored)));
            var trophies = Prizes();
            var mine = own.Count > 0 && held.Values.Any(c => c.Item == Limited && c.From != From.BoughtUnrecorded);  // that one is among the losses below
            guid = Math.Max(guid, (long)t.One("SELECT COALESCE(MAX(guid), 0) FROM items WHERE account_id = $a")!) + 1;
            var inventory = string.Join(",", zip.Select(i => Copy(i, guid++)).Append(Copy(6107, guid++)));
            File.Delete(Path.Combine(t.tmp, "backup.zip"));
            // a bought copy the backup's takes the place of is refunded when the wallet stays
            if (!wallet && zip.Contains(Limited) && held.Values.Any(c => c.Item == Limited && c.From == From.Bought)) (mine, _) = (false, own.Remove(From.Bought));
            Restorer.Import(t.state, t.Zip(inventory, wallet: wallet), ME, t.tmp);
            ownRestore = true;
            if (Prizes() != trophies) Fail($"the community prize: {trophies} became {Prizes()}");
            held.Clear();
            using var con = t.state.Store.Open(ME);
            foreach (var item in Tracked)
            {
                var rows = con.Rows("SELECT i.guid, p.restored FROM items i LEFT JOIN purchases p ON p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND i.item_id = ?", item).ToList();
                foreach (var r in rows) held[(long)r[0]] = (item, r[1] is long mark ? mark == 0 ? From.Bought : From.Backup : From.Grant);
                var (b, g, doubt) = before[item];
                var z = zip.Count(i => i == item);
                var due = z + b + g;
                if (item == Kit && due == 0) due = 1;
                if (item == Limited) (due, doubt) = (mine ? 1 : Math.Min(due, 1), due + doubt > 0 && due == 0 && !mine ? 1 : 0);
                if (rows.Count > due + doubt) Fail($"item {item}: {rows.Count} copies, at most {due + doubt} (backup {z}, bought {b}, given {g}, in doubt {doubt})");
                if (rows.Count < due) Fail($"item {item}: {rows.Count} copies, at least {due} (backup {z}, bought {b}, given {g}, in doubt {doubt})");
            }
            // a kept copy stays under its number (#2673): one the repair gave is still the repair's
            repaired = repaired.Where(r => held.TryGetValue(r.Key, out var c) && c.Item == r.Value.Item && c.From != From.Backup).ToDictionary();
            Covered();
        }

        /// <summary>A backup made here, restored after whatever happened since: never more copies than the account and the backup hold by number, never fewer than it bought or got and still holds.</summary>
        void RestoreMadeHere(string zip, List<(long Guid, long Item)> backup)
        {
            Trace.Add("restore made here");
            var (before, was) = (Rows(), held.ToDictionary());
            Restorer.Import(t.state, zip, ME, t.tmp);
            ownRestore = true;
            held.Clear();
            using var con = t.state.Store.Open(ME);
            foreach (var item in Tracked)
            {
                var rows = con.Rows("SELECT i.guid, p.restored FROM items i LEFT JOIN purchases p ON p.account_id = $a AND p.guid = i.guid AND p.item_id = i.item_id WHERE i.account_id = $a AND i.item_id = ?", item).ToList();
                foreach (var r in rows)
                    held[(long)r[0]] = (item, r[1] is long mark ? mark == 0 ? From.Bought : From.Backup
                        : was.TryGetValue((long)r[0], out var c) && c.Item == item && c.From != From.Backup ? c.From : From.Grant);
                var most = Math.Max(before.Concat(backup).Where(r => r.Item == item).Distinct().Count(), item == Kit ? 1 : 0);
                var least = was.Values.Count(c => c.Item == item && (c.From == From.Bought || item != Kit && item != Stack && c.From is From.Grant or From.Present));
                if (item == Limited) least = Math.Min(least, 1);
                if (rows.Count > most || rows.Count < least) Fail($"item {item}: {rows.Count} copies after a backup made here, {least} to {most}");
            }
            repaired = repaired.Where(r => held.TryGetValue(r.Key, out var c) && c.Item == r.Value.Item && c.From != From.Backup).ToDictionary();
            Covered();
        }

        (long, long) Prizes() => ((long)t.One("SELECT COUNT(*) FROM event_prizes WHERE account_id = $a")!, (long)t.One("SELECT COUNT(*) FROM trophies WHERE account_id = $a AND node LIKE '%Test Lantern%'")!);

        /// <summary>Every dropped copy the server still has a record of is in the repair's list, or in the undo file of the run that gave what it could.</summary>
        void Covered()
        {
            var listed = new Dictionary<long, int>(undecided);
            foreach (var line in Parts(t.state.RepairRestores(apply: false)).Items)
                Add(listed, (long)line["item"]!, (int)line["count"]! + (line["recorded"] is null ? (int?)line["undecided"] ?? 0 : 0));
            // a stack is never given back, only counted in the repair's total line; an item held once that the account holds again cannot be given back over its limit
            foreach (var item in Tracked.Where(i => i != Stack && !(i == Limited && held.Values.Any(c => c.Item == i))))
            {
                var lost = lostBought.GetValueOrDefault(item) + lostGrant.GetValueOrDefault(item) + lostPresent.GetValueOrDefault(item);
                if (lost > listed.GetValueOrDefault(item)) Fail($"item {item}: {lost} dropped, the repair lists {listed.GetValueOrDefault(item)}");
            }
        }

        void Repair()
        {
            Trace.Add("repair");
            var record = new StringWriter();
            List<string> lines = [];
            var given0 = own.Contains(From.Grant);
            var added = Changes(From.Grant, () => lines = t.state.RepairRestores(apply: true, undo: record));
            // a copy over its item's limit is left for good, as a bought one is: the run says so
            foreach (var line in Parts(lines).Items)
                Add(undecided, (long)line["item"]!, (int?)line["overLimit"] ?? 0);
            repaired = [];
            using var con = t.state.Store.Open(ME);
            foreach (var group in added.GroupBy(id => held[id].Item))
            {
                var (item, bought) = (group.Key, group.Count(id => con.Scalar("SELECT 1 FROM purchases WHERE account_id = $a AND guid = ?", id) is not null));
                var given = group.Count() - bought;
                if (item == Limited && bought > 0 && given == 0)  // bought again, not given
                {
                    if (!given0) own.Remove(From.Grant);
                    own.Add(From.Bought);
                }
                if (bought > lostBought.GetValueOrDefault(item)) Fail($"item {item}: the repair gave {bought} bought, {lostBought.GetValueOrDefault(item)} were dropped");
                if (given > lostGrant.GetValueOrDefault(item) + lostPresent.GetValueOrDefault(item)) Fail($"item {item}: the repair gave {given} given, {lostGrant.GetValueOrDefault(item) + lostPresent.GetValueOrDefault(item)} were dropped");
                var grants = Math.Min(given, lostGrant.GetValueOrDefault(item));
                Add(lostBought, item, -Math.Min(bought, lostBought.GetValueOrDefault(item)));
                Add(lostGrant, item, -grants);
                Add(lostPresent, item, -Math.Min(given - grants, lostPresent.GetValueOrDefault(item)));
                foreach (var id in group)
                {
                    if (con.Scalar("SELECT 1 FROM purchases WHERE account_id = $a AND guid = ?", id) is not null) held[id] = (item, From.Bought);
                    repaired[id] = held[id];
                }
            }
            foreach (var (_, item, copies) in Undecided(record.ToString())) Add(undecided, item, copies);
            undo = record.ToString();
            Covered();
        }

        string? undo;

        void Undo()
        {
            if (undo is null) return;
            Trace.Add("undo");
            var before = Rows();
            t.state.UndoRepair(undo.Split('\n', StringSplitOptions.RemoveEmptyEntries), apply: true);
            // the undo keeps a restore's mark when it leaves a copy: what stayed undecided of it is then still only in that file
            foreach (var (audit, item, copies) in Undecided(undo))
                if (t.One("SELECT 1 FROM restore_audit WHERE account_id = $a AND id = ? AND report LIKE '%got here: repaired%'", audit) is null)
                    Add(undecided, item, -copies);
            undo = null;
            foreach (var row in before.Except(Rows()))
            {
                if (!repaired.Remove(row.Guid, out var c)) { Fail($"item {row.Item}: the undo took a copy the repair did not give"); continue; }
                held.Remove(row.Guid);
                Add(c.From == From.Bought ? lostBought : lostGrant, row.Item);
            }
            Covered();
        }

        static IEnumerable<(long Audit, long Item, int Copies)> Undecided(string record) =>
            record.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!)
                .SelectMany(l => (l["undecided"]?.AsArray() ?? []).Select(o => ((long)l["audit"]!, (long)o![0]!, (int)o[1]!)));

        void Fail(string what) => Failure ??= what;
    }
}
