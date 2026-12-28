// The operator's commands of the competitions (docs/server.md#competitions): `admin competition-prizes [--apply]` pays the places of the ended competitions once, `admin competition-void` takes a kill or a hunter off a
// board, `admin competition-check` compares `competition_entries` with the rows made again from every account's harvests.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    static string Ordinal(int place) => place switch { 1 => "1st", 2 => "2nd", 3 => "3rd", _ => $"{place}th" };

    /// <summary>`admin competition-prizes [--apply]`: for each competition that has ended and has no recorded payment (`competition_prizes`), every hunter of each prize place (a shared place has several,
    /// <see cref="Competition.Standing.Place"/>) gets its full em$ and gm$ (wallet row `<name> prize`, `update 15`), its trophy on the profile's trophies tab (with the competition's id and name) and an inbox message, once.
    /// A competition is paid in one transaction, all or nothing: any recorded row counts as the whole competition paid, so a winner without a wallet holds back all of it. A dry run prints the same, and per winner each kill
    /// that made the value (its id, species, client-side species, coat, value, weapon, ammunition, distance, hits and the flags of the ammunition rule) for the operator to review; it only reads. A competition that has not
    /// ended is refused.
    /// Pay before removing an ended competition from the settings: only competitions in settings.json are paid, and removing one deletes its board at the next fill, and with it who won.</summary>
    public List<string> CompetitionPrizes(bool apply)
    {
        var lines = new List<string>();
        if (Competitions.Count == 0) return ["no competitions in settings.json: nothing to give"];
        var now = Clock();
        using (var marks = Store.Open())
        {
            if (!Equals(marks.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = ?", CompetitionEntriesTable.Instance.Table), CompetitionEntriesTable.Instance.Fingerprint(marks)))
                lines.Add("competition_entries was not filled under these definitions: the boards below are the last fill's (start the server with this settings.json first)");
            if ((long)marks.Scalar("SELECT COUNT(*) FROM harvest_flags WHERE kill_id IS NOT NULL AND state IN ('flagged', 'refused')")! is > 0 and var waiting)
                lines.Add($"{waiting} harvests flagged by the harvest checks wait for a decision (admin harvest-flags): a cleared one joins the boards, so decide them first");
        }
        foreach (var c in Competitions.OrderBy(c => c.Until).ThenBy(c => c.Id))
        {
            var head = $"{c.Id} {c.Name}";
            if (now < c.Until)
            {
                lines.Add($"{head}: ends at {RewardEvents.Iso(c.Until)}: its prizes are given after that");
                continue;
            }
            if (c.Prizes.Length == 0)
            {
                lines.Add($"{head}: no prizes");
                continue;
            }
            using var con = Store.Open();
            con.Begin(apply);  // a dry run only reads: it never holds the write lock
            // the board and what is paid are read in this transaction: a harvest, void or ban committed while --apply waited for the lock counts
            var board = CompetitionBoard(con, c);
            lines.AddRange(HarvestChecksOf(c, head));
            var paid = con.Rows($"SELECT place % {Competition.SharedPlaceStep}, place / {Competition.SharedPlaceStep}, account_id FROM competition_prizes WHERE competition = ? ORDER BY 1, 2", c.Id);
            if (paid.Count > 0)
            {
                lines.AddRange(paid.Select(r => $"{head}: place {r[0]}{((long)r[1] > 0 ? " (shared)" : "")}: paid already ({((long)r[2] == 0 ? "nobody" : $"account {r[2]}")})"));
                foreach (var p in c.Prizes.Where(p => !paid.Any(r => (long)r[0] == p.Place)))
                {
                    var on = board.FindAll(s => s.Place == p.Place);
                    lines.Add(on.Count == 0 ? $"{head}: place {p.Place}: nobody"
                        : $"{head}: place {p.Place}: no payment recorded, nobody is paid: a competition with a recorded payment counts as paid as a whole. On the board at this place now: {string.Join(", ", on.Select(s => $"{s.Account} {s.Handle}"))}; give by hand what is still owed");
                }
                continue;
            }
            var given = new List<string>();  // the lines of an --apply: true only once the competition's transaction commits
            var refused = false;
            foreach (var p in c.Prizes)
            {
                var winners = board.FindAll(s => s.Place == p.Place);
                if (winners.Count == 0)
                {
                    lines.Add($"{head}: place {p.Place}: nobody");
                    continue;
                }
                var what = string.Join(", ", new[] { p.Em > 0 ? $"{p.Em} em$" : null, p.Gm > 0 ? $"{p.Gm} gm$" : null, p.Trophy is { } t ? $"the trophy {t}" : null }.OfType<string>());
                for (var i = 0; i < winners.Count; i++)
                {
                    var w = winners[i];
                    var own = con.Sharing(w.Account);
                    var winner = $"{head}: place {p.Place}{(i > 0 ? " (shared)" : "")}: {w.Account} {w.Handle}, {ShownValue(c, w.Value).ToString(CultureInfo.InvariantCulture)} ({c.Rule.Metric})";
                    // what AddCurrency would refuse, asked first so that the dry run says it too: no wallet row, or a balance that would stay below 0 (a restored one can be negative)
                    string? why = null;
                    foreach (var (amount, currency) in new[] { (p.Em, "em"), (p.Gm, "gm") })
                        if (amount > 0 && own.Scalar("SELECT amount + ?1 >= 0 FROM wallet WHERE account_id = $a AND currency = ?2", amount, currency) is var enough && enough is not 1L)
                            why = enough is null ? "the account has no wallet" : "the balance would stay below 0";
                    refused |= why is not null;
                    if (!apply)
                    {
                        lines.Add(why is null ? $"{winner}: would give {(what == "" ? "nothing" : what)}" : $"{winner}: would NOT be given, {why}");
                        lines.AddRange(PrizeKills(own, c, w.Account));
                        continue;
                    }
                    if (why is not null)
                    {
                        lines.Add($"{winner}: NOT given, {why}");
                        continue;
                    }
                    var em = p.Em > 0 ? AddCurrency(own, "em", p.Em, $"{c.Name} prize") : null;
                    var gm = p.Gm > 0 ? AddCurrency(own, "gm", p.Gm, $"{c.Name} prize") : null;
                    foreach (var (balance, type) in new[] { (em, "em"), (gm, "gm") })
                        if (balance is not null)
                            own.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(new JsonObject { ["amount"] = balance.DeepClone(), ["type"] = type, ["update"] = 15 }));
                    if (p.Trophy is { } image)
                        AddEventTrophy(own, $"{c.Name}: {Ordinal(p.Place)} place", image, null, competition: c);
                    Uploads.Notify(own, lang => InboxTexts.Prize(lang, p.Place, CompetitionName(lang, c), p.Em, p.Gm, p.Trophy));
                    own.Exec("INSERT INTO competition_prizes (competition, place, account_id, kill, value, em, gm, ts) VALUES (?, ?, ?, ?, ?, ?, ?, ?)", c.Id, p.Place + i * Competition.SharedPlaceStep, w.Account, w.Kill, w.Value, p.Em, p.Gm, (long)now);
                    given.Add($"{winner}: gave {(what == "" ? "nothing" : what)}");
                }
            }
            if (refused)
                lines.Add($"{head}: {(apply ? "nothing was" : "nothing would be")} given: a competition is paid all at once (put the wallet right, or take the account off with admin competition-void)");
            if (apply && !refused)
            {
                con.Commit();
                lines.AddRange(given);
            }
            else if (apply)
                con.Rollback();
        }
        lines.Add(apply ? "applied" : "dry run: nothing written; add --apply to give (stop the server and take a backup first)");
        return lines;
    }

    /// <summary>The kills that made the winner's value (the best one, or the best N summed), one line each, for the review of the dry run.</summary>
    List<string> PrizeKills(Db con, Competition c, long account)
    {
        var rows = con.Rows("SELECT kill, value, ts FROM competition_entries WHERE competition = ? AND account_id = ?", c.Id, account)
            .Select(r => (Kill: (long)r[0], Value: Convert.ToDouble(r[1], CultureInfo.InvariantCulture), Ts: (long)r[2]));
        var picked = (c.Rule.Lowest ? rows.OrderBy(r => r.Value) : rows.OrderByDescending(r => r.Value)).ThenBy(r => r.Ts).ThenBy(r => r.Kill).Take(c.Rule.Take);
        string Name(long? id) => id is { } i && items.TryGetValue(i, out var item) ? $"{i} {Py.Str(item["name"])}" : id?.ToString(CultureInfo.InvariantCulture) ?? "none";
        return [.. picked.Select(r =>
        {
            var flags = con.Rows("SELECT kind, reason FROM unethical_kills WHERE account_id = $a AND kill_id = ?", r.Kill).Select(f => $"{f[0]} {f[1]}")
                .Concat(con.Rows("SELECT state, checks FROM harvest_flags WHERE account_id = $a AND kill_id = ?", r.Kill).Select(f => $"harvest check {f[0]} {f[1]}")).ToList();
            return CompetitionHarvestOf(con, r.Kill) is not { } h ? $"  kill {r.Kill}: value {r.Value.ToString(CultureInfo.InvariantCulture)}, the harvest is no longer on a board (hidden or no score)"
                : string.Create(CultureInfo.InvariantCulture, $"  kill {h.Kill} at {RewardEvents.Iso(h.Ts)}: species {h.Species}, client species {h.ClientSpecies?.ToString(CultureInfo.InvariantCulture) ?? "none"}, coat {h.Coat}, value {ShownValue(c, r.Value)}, ")
                  + string.Create(CultureInfo.InvariantCulture, $"weapon {Name(h.Weapon)}, ammunition {Name(h.Ammo)}, distance {h.Cm / 100:0.##} m, hits {h.Hits}, flags: {(flags.Count == 0 ? "none" : string.Join("; ", flags))}");
        })];
    }

    /// <summary>`admin competition-void <competition id> <account> [--kill <kill id>] [reason]`: takes one kill of the account (or, without a kill, the account) off the competition's board, at once and for every later rebuild
    /// (`competition_voids`). Returns the line to print, or the error.</summary>
    /// <summary>The entries of <paramref name="c"/> the stored decisions touch: those left off its board, and those on it whose hunt is held for a look before the prizes are given.</summary>
    IEnumerable<string> HarvestChecksOf(Competition c, string head)
    {
        using var con = Store.Open();
        if (!con.Filtering) return [];
        var left = con.UncheckedRows($"""
            SELECT o.account_id, o.kill FROM competition_entries_own o WHERE o.competition = {c.Id} AND NOT EXISTS
            (SELECT 1 FROM competition_entries e WHERE e.competition = o.competition AND e.account_id = o.account_id AND e.kill = o.kill) ORDER BY 1, 2
            """).Select(r => $"{head}: left off the board: account {r[0]} kill {r[1]}");
        var held = con.UncheckedRows($"""
            SELECT e.account_id, e.kill FROM competition_entries e
            JOIN harvests h ON h.account_id = e.account_id AND h.kill_id = e.kill
            JOIN expeditions x ON x.account_id = h.account_id AND x.id = json_extract(h.body, '$.expedition_id')
            WHERE e.competition = {c.Id} AND x.shadowed = 2 ORDER BY 1, 2
            """).Select(r => $"{head}: held, look before its prizes: account {r[0]} kill {r[1]}");
        return [.. left, .. held];
    }

    public (bool Ok, string Line) CompetitionVoid(long competition, string who, long? kill, string reason)
    {
        if (Competitions.FirstOrDefault(c => c.Id == competition) is not { } c) return (false, $"no competition {competition} in settings.json");
        if (AdminApi.ResolveAccount(this, who) is not { } account) return (false, $"no account {who}");
        using var con = Con(account);
        con.Begin();
        if (kill is { } k && con.Scalar("SELECT 1 FROM harvests WHERE account_id = $a AND kill_id = ?", k) is null)
        {
            con.Rollback();
            return (false, $"account {account} has no kill {k}");
        }
        con.Exec("INSERT OR REPLACE INTO competition_voids (competition, account_id, kill, reason, ts) VALUES (?, $a, ?, ?, ?)", c.Id, kill ?? 0, reason, (long)Clock());
        Aggregates.Rebuild(con, account);
        con.Commit();
        return (true, $"{c.Id} {c.Name}: {(kill is { } v ? $"kill {v} of account {account}" : $"account {account}")} is off the board{(reason == "" ? "" : $" ({reason})")}");
    }
}

/// <summary>`admin competition-check`: `competition_entries` against the rows made again from every account's harvests (<see cref="CompetitionEntriesTable.Entries"/>).</summary>
public static class CompetitionCheck
{
    /// <summary>Prints how long the recount took, the lines on which the table and the recount differ (at most 20) and the time of a fill; 0 when none differ.</summary>
    public static int Run(State state, TextWriter output)
    {
        var list = state.Competitions;
        var timer = Stopwatch.StartNew();
        var counted = new List<string>();
        List<string> stored;
        using (var con = state.Store.Open())
        {
            foreach (var (id, banned) in con.Rows("SELECT id, banned FROM accounts ORDER BY id").Select(r => ((long)r[0], (long)r[1] != 0)).ToList())
            {
                if (banned) continue;
                var theirs = con.Sharing(id);
                var rows = CompetitionEntriesTable.Entries(theirs, list).Select(e => Line(e.Competition, id, e.Kill, e.Value, e.Ts)).ToList();
                counted.AddRange(rows);
                if (State.Withholds(theirs) && CompetitionEntriesTable.Entries(theirs, list, own: true) is var own && own.Count != rows.Count)  // his own view, kept beside it
                    counted.AddRange(own.Select(e => "own " + Line(e.Competition, id, e.Kill, e.Value, e.Ts)));
            }
            stored = [.. Stored("competition_entries", ""), .. Stored("competition_entries_own", "own ")];
            IEnumerable<string> Stored(string table, string view) => con.Rows($"SELECT competition, account_id, kill, value, ts FROM {table}")
                .Select(r => view + Line((long)r[0], (long)r[1], (long)r[2], Convert.ToDouble(r[3], CultureInfo.InvariantCulture), (long)r[4]));
        }
        output.WriteLine($"{list.Count} competitions; rows made again from every account's harvests in {timer.ElapsedMilliseconds} ms");
        foreach (var c in list.OrderBy(c => c.Id))
            output.WriteLine($"competition {c.Id} {c.Name}: from {RewardEvents.Iso(c.From)} until {RewardEvents.Iso(c.Until)} visible_from {(c.VisibleFrom is { } v ? RewardEvents.Iso(v) : "-")} antlers {c.Rule.Typical switch { true => "typical", false => "non_typical", _ => "any" }}");
        var different = counted.Except(stored).Select(l => "only in the recount: " + l).Concat(stored.Except(counted).Select(l => "only in competition_entries: " + l)).ToList();
        output.WriteLine($"{counted.Count} rows recounted, {stored.Count} in competition_entries, {different.Count} differ");
        foreach (var line in different.Take(20))
            output.WriteLine(line);
        output.WriteLine($"fill of competition_entries from every account's harvests (run again): {state.FillCompetitions(true)} ms");
        return different.Count == 0 ? 0 : 1;
    }

    static string Line(long competition, long account, long kill, double value, long ts) => string.Create(CultureInfo.InvariantCulture, $"{competition} {account} {kill} {value:R} {ts}");
}
