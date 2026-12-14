// The best harvest of each hunter per species, kind and season (docs/server.md#leaderboards-and-seasons), kept in the table `bests` by the aggregate mechanism (Aggregates.cs): the boards, the Hall of Fame and the places of a hunter are
// queries over it. `Seasons.cs` has the rules of what counts (<see cref="State.Candidates"/>), which are the source of every row.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>`bests` (schema 54, #747): one row per (account, season, species, kind, own), season 0 all time, kind 0 the best score and kind 1 the longest range. `value` is the score or the range in millimetres, `kill` the kill id here
/// (0: restored), `ts` its time, `weapon` the weapon id as JSON, `animal` the id the game's pages show, `unsure` a restored rack that may be a non-typical one (<see cref="State.RestoredBoard"/>). A tie goes to the earlier kill.
/// `own` 0 is the public row, the best of the kills outside shadowed hunts (<see cref="State.ShadowKills"/>); `own` 1 the owner's, the best of all his kills, present only where that is another kill. Only the owner sees his own 1 row, in place of his public one.
/// A banned account has no rows. The order of a board is `value` descending, then `ts`, then the account id.</summary>
sealed class BestsTable : IAggregate
{
    public static readonly BestsTable Instance = new();

    public const long Score = 0, Range = 1;

    public string Table => "bests";

    public string Schema => """
        CREATE TABLE IF NOT EXISTS bests (
            account_id INTEGER NOT NULL, season INTEGER NOT NULL, species INTEGER NOT NULL, kind INTEGER NOT NULL, own INTEGER NOT NULL DEFAULT 0,
            value REAL NOT NULL, kill INTEGER NOT NULL, ts INTEGER NOT NULL, weapon TEXT, animal INTEGER NOT NULL, unsure INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (account_id, season, species, kind, own)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS bests_board ON bests (season, kind, species, value DESC, ts, account_id);
        CREATE INDEX IF NOT EXISTS bests_unsure ON bests (season) WHERE unsure = 1;
        """;

    /// <summary>The version of what <see cref="State.Candidates"/> counts (raise it when that changes), the variant bounds that put a restored rack on a board (<see cref="State.RestoredBoard"/>) and whether shadowed hunts are left off the public rows (<see cref="Db.Shadow"/>).</summary>
    public string? Fingerprint(Db con) => "candidates-1;" + string.Join(';', Scoring.Variants.OrderBy(v => v.Key).Select(v => FormattableString.Invariant($"{v.Key}:{v.Value.Lo:R}:{v.Value.Hi:R}"))) + (con.Shadow ? ";shadow" : "");

    // the upsert of a row: the harvest replaces it when it is better, or as good and earlier
    const string Better = " ON CONFLICT (account_id, season, species, kind, own) DO UPDATE SET value = excluded.value, kill = excluded.kill, ts = excluded.ts, weapon = excluded.weapon,"
                          + " animal = excluded.animal, unsure = excluded.unsure WHERE excluded.value > bests.value OR excluded.value = bests.value AND excluded.ts < bests.ts";

    public void OnHarvest(Db con, long kill)
    {
        if (State.HarvestCand(con, Store.SeasonsOf(con), kill) is not { } c) return;
        var shadow = State.IsShadowKill(con, kill);
        foreach (var season in (long[])[0, c.Season])
            foreach (var kind in (long[])[Score, Range])
            {
                var value = kind == Range ? c.Mm : c.Score;
                if (!shadow)
                {
                    Put(con, season, kind, c.Species, c, 0, Better);
                    if (con.Shadow)  // the owner's row this harvest beats goes: the public one is now his best
                        con.Exec("DELETE FROM bests WHERE account_id = ? AND season = ? AND species = ? AND kind = ? AND own = 1 AND (value < ? OR value = ? AND ts > ?)",
                                 con.Account, season, c.Species, kind, value, value, c.Ts);
                }
                else if (con.Rows("SELECT value, ts FROM bests WHERE account_id = ? AND season = ? AND species = ? AND kind = ? ORDER BY own DESC LIMIT 1", con.Account, season, c.Species, kind)
                         is not [var held] || value > (double)held[0] || value == (double)held[0] && c.Ts < (long)held[1])
                    Put(con, season, kind, c.Species, c, 1, Better);
            }
    }

    public void Rebuild(Db con)
    {
        var account = con.Account!.Value;
        con.Exec("DELETE FROM bests WHERE account_id = ?", account);
        if (con.Scalar("SELECT banned FROM accounts WHERE id = ?", account) is not 0L) return;  // deleted or banned
        var seasons = Store.SeasonsOf(con);
        var kills = State.Candidates(con, seasons);
        var shadow = State.ShadowKills(con);
        var shown = shadow.Count == 0 ? kills : [.. kills.Where(c => !shadow.Contains(c.Kill))];
        foreach (var season in (long[])[0, .. seasons.Select(s => s.No)])
        {
            var open = new Dictionary<long, (State.Cand Score, State.Cand Range)>();
            foreach (var (species, score, range) in State.Bests(shown, season))
            {
                open[species] = (score, range);
                Put(con, season, Score, species, score, 0, "");
                Put(con, season, Range, species, range, 0, "");
            }
            if (shadow.Count == 0) continue;
            foreach (var (species, score, range) in State.Bests(kills, season))
            {
                var seen = open.TryGetValue(species, out var p) ? p : default;
                if (!ReferenceEquals(score, seen.Score)) Put(con, season, Score, species, score, 1, "");
                if (!ReferenceEquals(range, seen.Range)) Put(con, season, Range, species, range, 1, "");
            }
        }
    }

    /// <summary>One row, none for a value that is not above 0 (a restored trophy has no range); <paramref name="conflict"/> follows the INSERT.</summary>
    static void Put(Db con, long season, long kind, long species, State.Cand c, long own, string conflict)
    {
        var value = kind == Range ? c.Mm : c.Score;
        if (value <= 0) return;
        con.Exec("INSERT INTO bests (account_id, season, species, kind, own, value, kill, ts, weapon, animal, unsure) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)" + conflict,
                 con.Account, season, species, kind, own, value, c.Kill, c.Ts, c.Rec["weapon_id"] is { } w ? Py.Dumps(w) : null, (long)State.Num(c.Rec["animal_id"]), c.Unsure ? 1L : 0L);
    }
}

/// <summary>The reads of `bests`: each is an indexed query, none scans the players. <paramref name="local"/> is the recorded player's account, on no board.
/// A `viewer` is the account a board is shown to (null: nobody signed in): he sees every hunter's public row and, in place of his own, his own row where he has one (<see cref="BestsTable"/>).</summary>
public sealed class BoardQueries(Store store, long local)
{
    // the columns of a row of a board: the hunter, its handle, then the row; the last three say which board it is on
    const string Head = "SELECT b.account_id, a.handle, b.value, b.weapon, b.ts, b.kill, b.animal, b.season, b.kind, b.species FROM bests b JOIN accounts a ON a.id = b.account_id";

    static long Kind(bool range) => range ? BestsTable.Range : BestsTable.Score;

    /// <summary>The condition on the row <paramref name="x"/> (an alias of `bests`) that the viewer, the SQL parameter <paramref name="viewer"/>, sees.</summary>
    static string Seen(string x, string viewer) =>
        $"({x}.own = 0 AND {x}.account_id IS NOT {viewer} OR {x}.account_id = {viewer} AND {x}.own = (SELECT MAX(o.own) FROM bests o WHERE o.account_id = {x}.account_id AND o.season = {x}.season AND o.kind = {x}.kind AND o.species = {x}.species))";

    State.BoardRow Row(object[] r, long rank) =>
        new(rank, (long)r[0], (string)r[1], (long)r[8] == BestsTable.Range ? (double)r[2] / 1000 : (double)r[2], r[3] is string w ? JsonNode.Parse(w) : null, (long)r[4], (long)r[5], (long)r[6]);

    /// <summary>The place of a row (1 and the rows before it) on its board as <paramref name="viewer"/> sees it, counting up to <paramref name="cap"/> rows of each of the two kinds of row before it (the better value; the same value and an earlier kill).</summary>
    long Rank(Db con, long season, long kind, long species, double value, long ts, long account, long? viewer, long cap = long.MaxValue) =>
        1 + (long)con.Scalar($"SELECT (SELECT COUNT(*) FROM (SELECT 1 FROM bests x WHERE season = ?1 AND kind = ?2 AND species = ?3 AND account_id IS NOT ?4 AND value > ?5 AND {Seen("x", "?9")} LIMIT ?8))"
                             + $" + (SELECT COUNT(*) FROM (SELECT 1 FROM bests x WHERE season = ?1 AND kind = ?2 AND species = ?3 AND account_id IS NOT ?4 AND value = ?5 AND (ts < ?6 OR ts = ?6 AND account_id < ?7) AND {Seen("x", "?9")} LIMIT ?8))",
                             season, kind, species, local, value, ts, account, cap, viewer)!;

    List<State.BoardRow> RowsOf(Db con, bool range, long season, long species, int skip, int take, long? viewer) =>
        take <= 0 ? [] : [.. con.Rows(Head + $" WHERE b.season = ?1 AND b.kind = ?2 AND b.species = ?3 AND b.account_id IS NOT ?4 AND {Seen("b", "?7")} ORDER BY b.value DESC, b.ts, b.account_id LIMIT ?5 OFFSET ?6",
                                      season, Kind(range), species, local, take, skip, viewer).Select((r, i) => Row(r, skip + i + 1))];

    /// <summary>The ranked rows <paramref name="skip"/> to <paramref name="skip"/> + <paramref name="take"/> of the board of a species as <paramref name="viewer"/> sees it, best first.</summary>
    public List<State.BoardRow> Rows(bool range, long season, long species, int skip, int take, long? viewer)
    {
        using var con = store.Open();
        return RowsOf(con, range, season, species, skip, take, viewer);
    }

    /// <summary>The species that have a row on the boards of a kind and a season, in id order (a species whose only row is the recorded player's, or one a viewer does not see, too).</summary>
    static List<long> SpeciesOf(Db con, long season, long kind) =>
        [.. con.Rows("WITH RECURSIVE s(sp) AS (SELECT MIN(species) FROM bests WHERE season = ?1 AND kind = ?2"
                     + " UNION ALL SELECT (SELECT MIN(species) FROM bests WHERE season = ?1 AND kind = ?2 AND species > s.sp) FROM s WHERE s.sp IS NOT NULL) SELECT sp FROM s WHERE sp IS NOT NULL", season, kind).Select(r => (long)r[0])];

    /// <summary>The best <paramref name="n"/> of each species' board as <paramref name="viewer"/> sees it, in species id order; a species with no ranked hunter is left out.</summary>
    public SortedDictionary<long, List<State.BoardRow>> Tops(bool range, long season, int n, long? viewer)
    {
        using var con = store.Open();
        var boards = new SortedDictionary<long, List<State.BoardRow>>();
        foreach (var species in SpeciesOf(con, season, Kind(range)))
            if (RowsOf(con, range, season, species, 0, n, viewer) is { Count: > 0 } rows)
                boards[species] = rows;
        return boards;
    }

    /// <summary>Per species the best score and the best range of a season as <paramref name="viewer"/> sees them, a species with neither left out.</summary>
    public List<(long Species, State.BoardRow? Score, State.BoardRow? Range)> HallOfFame(long season, long? viewer)
    {
        var (score, range) = (Tops(false, season, 1, viewer), Tops(true, season, 1, viewer));
        return [.. score.Keys.Union(range.Keys).Order().Select(s => (s, score.TryGetValue(s, out var a) ? a[0] : null, range.TryGetValue(s, out var b) ? b[0] : null))];
    }

    /// <summary>The account's rows <paramref name="viewer"/> sees, each with its place on its board, of a season (null: every season), a kind and a species (null: all).</summary>
    List<(long Season, bool Range, long Species, State.BoardRow Row)> Own(long account, long? season, long? kind, long? species, long? viewer)
    {
        using var con = store.Open();
        return [.. con.Rows(Head + $" WHERE b.account_id = ?1 AND b.account_id IS NOT ?2 AND (?3 IS NULL OR b.season = ?3) AND (?4 IS NULL OR b.kind = ?4) AND (?5 IS NULL OR b.species = ?5) AND {Seen("b", "?6")} ORDER BY b.species, b.kind",
                            account, local, season, kind, species, viewer)
            .Select(r => ((long)r[7], (long)r[8] == BestsTable.Range, (long)r[9], Row(r, Rank(con, (long)r[7], (long)r[8], (long)r[9], (double)r[2], (long)r[4], account, viewer))))];
    }

    /// <summary>The account's row on a board with its place as the account sees it, also beyond the top 100; null when it has none.</summary>
    public State.BoardRow? Place(bool range, long season, long species, long account) =>
        Own(account, season, Kind(range), species, account) is [var (_, _, _, row), ..] ? row : null;

    /// <summary>The account's places on every board of a season as <paramref name="viewer"/> sees them, species order, score before range.</summary>
    public List<(long Species, bool Range, State.BoardRow Row)> PlacesOf(long account, long season, long? viewer) =>
        [.. Own(account, season, null, null, viewer).Select(p => (p.Species, p.Range, p.Row))];

    sealed record Held(long Season, long Kind, long Species, double Value, long Ts);

    List<Held> HeldBy(Db con, long account, long viewer) =>
        [.. con.Rows($"SELECT season, kind, species, value, ts FROM bests x WHERE account_id = ?1 AND account_id IS NOT ?2 AND {Seen("x", "?3")}", account, local, viewer)
            .Select(r => new Held((long)r[0], (long)r[1], (long)r[2], (double)r[3], (long)r[4]))];

    /// <summary>Whether a board shows <paramref name="other"/> to <paramref name="caller"/> (<see cref="State.OnView"/>), as the caller sees the boards: on the top 100 of any board of any season, or within the window of the caller's own place on one both are on.</summary>
    public bool Shows(long caller, long other)
    {
        using var con = store.Open();
        var mine = HeldBy(con, caller, caller).ToDictionary(h => (h.Season, h.Kind, h.Species));
        foreach (var h in HeldBy(con, other, caller))
        {
            if (Rank(con, h.Season, h.Kind, h.Species, h.Value, h.Ts, other, caller, State.BoardTop) <= State.BoardTop) return true;  // counts no further than the top
            if (mine.TryGetValue((h.Season, h.Kind, h.Species), out var m)
                && State.OnView(Rank(con, h.Season, h.Kind, h.Species, h.Value, h.Ts, other, caller), Rank(con, m.Season, m.Kind, m.Species, m.Value, m.Ts, caller, caller))) return true;
        }
        return false;
    }

    /// <summary>The public boards rows each kill holds ((account, kill) to rows and top-10 places), over every board of every season and all time; a restored kill (0) holds none that counts.</summary>
    public Dictionary<(long, long), (int Rows, int Top10)> KillPlaces()
    {
        using var con = store.Open();
        return con.Rows("SELECT account_id, kill, COUNT(*), SUM(rn <= 10) FROM (SELECT account_id, kill, ROW_NUMBER() OVER (PARTITION BY season, kind, species ORDER BY value DESC, ts, account_id) AS rn"
                        + " FROM bests WHERE own = 0 AND account_id IS NOT ?1) WHERE kill > 0 GROUP BY account_id, kill", local)
            .ToDictionary(r => ((long)r[0], (long)r[1]), r => ((int)(long)r[2], (int)(long)r[3]));
    }

    /// <summary>The restored trophies that could be non-typical racks and rank on the typical boards (<see cref="State.RestoredBoard"/>): those that are a hunter's best of Season 1.</summary>
    public int UnsureRestored()
    {
        using var con = store.Open();
        return (int)(long)con.Scalar("SELECT COUNT(*) FROM bests WHERE season = 1 AND kind = 0 AND own = 0 AND unsure = 1 AND account_id IS NOT ?1", local)!;
    }

    /// <summary>Every public board (range, season) by species, whole, as <see cref="BoardCheck.Scan"/> makes them: for the check against it and the tests, not for a request.</summary>
    public Dictionary<(bool Range, long Season), SortedDictionary<long, List<State.BoardRow>>> All()
    {
        using var con = store.Open();
        var all = new Dictionary<(bool Range, long Season), SortedDictionary<long, List<State.BoardRow>>>();
        (long, long, long) board = default;
        long rank = 0;
        foreach (var r in con.Rows(Head + " WHERE b.own = 0 AND b.account_id IS NOT ?1 ORDER BY b.season, b.kind, b.species, b.value DESC, b.ts, b.account_id", local))
        {
            var key = ((long)r[7], (long)r[8], (long)r[9]);
            rank = key == board ? rank + 1 : 1;
            board = key;
            var boards = all.TryGetValue(((long)r[8] == BestsTable.Range, key.Item1), out var b) ? b : all[((long)r[8] == BestsTable.Range, key.Item1)] = [];
            (boards.TryGetValue(key.Item3, out var list) ? list : boards[key.Item3] = []).Add(Row(r, rank));
        }
        return all;
    }
}

/// <summary>The boards as they were computed before `bests` (every account's data, one by one), kept to check the table against: the tests and `admin boards-check`.</summary>
public static class BoardCheck
{
    /// <summary>Every public board (range, season) by species, from every account's own data (<see cref="State.Candidates"/> but the kills of shadowed hunts, <see cref="State.ShadowKills"/>), one account at a time: what a cold board cost before schema 54.</summary>
    public static Dictionary<(bool Range, long Season), SortedDictionary<long, List<State.BoardRow>>> Scan(Store store, long local)
    {
        var seasons = store.Seasons();
        List<(long Id, string Handle)> accounts;
        using (var con = store.Open())
            accounts = [.. con.Rows("SELECT id, handle FROM accounts WHERE banned = 0 AND id IS NOT ? ORDER BY id", local).Select(r => ((long)r[0], (string)r[1]))];
        var all = new Dictionary<(bool Range, long Season), SortedDictionary<long, List<(long Id, string Handle, State.Cand Kill)>>>();
        foreach (var (id, handle) in accounts)
        {
            using var con = store.Open(id);
            var shadow = State.ShadowKills(con);
            var kills = State.Candidates(con, seasons).Where(c => !shadow.Contains(c.Kill)).ToList();
            foreach (var season in (long[])[0, .. seasons.Select(s => s.No)])
                foreach (var (species, score, best) in State.Bests(kills, season))
                    foreach (var range in (bool[])[false, true])
                    {
                        var c = range ? best : score;
                        if ((range ? c.Mm : c.Score) <= 0) continue;
                        var board = all.TryGetValue((range, season), out var b) ? b : all[(range, season)] = [];
                        (board.TryGetValue(species, out var list) ? list : board[species] = []).Add((id, handle, c));
                    }
        }
        return all.ToDictionary(kv => kv.Key, kv =>
        {
            var boards = new SortedDictionary<long, List<State.BoardRow>>();
            foreach (var (species, list) in kv.Value)
                boards[species] = [.. list.OrderByDescending(e => kv.Key.Range ? e.Kill.Mm : e.Kill.Score).ThenBy(e => e.Kill.Ts).ThenBy(e => e.Id)
                    .Select((e, i) => new State.BoardRow(i + 1, e.Id, e.Handle, kv.Key.Range ? e.Kill.Mm / 1000 : e.Kill.Score, e.Kill.Rec["weapon_id"], e.Kill.Ts, e.Kill.Kill, (long)State.Num(e.Kill.Rec["animal_id"])))];
            return boards;
        });
    }

    /// <summary>One line per row of every board, to compare two sets of boards.</summary>
    public static List<string> Lines(Dictionary<(bool Range, long Season), SortedDictionary<long, List<State.BoardRow>>> boards) =>
        [.. boards.OrderBy(b => b.Key.Season).ThenBy(b => b.Key.Range).SelectMany(b => b.Value.SelectMany(s => s.Value.Select(r =>
            string.Join(' ', b.Key.Range ? "range" : "score", b.Key.Season, s.Key, r.Rank, r.Account, r.Handle, r.Value.ToString("R", CultureInfo.InvariantCulture), r.Weapon?.ToJsonString() ?? "null", r.Ts, r.Kill, r.Animal))))];

    /// <summary>Time <see cref="Aggregates.Rebuild"/> of every account (each in a transaction that is rolled back, so the file keeps its rows) and print the total, the median, the slowest and the place by harvests of the slowest's account (no ids).</summary>
    static void RebuildTimes(Store store, TextWriter output)
    {
        List<long> ids;
        using (var all = store.Open())
            ids = [.. all.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0])];
        var times = new List<(double Ms, long Kills)>();
        foreach (var id in ids)
        {
            using var con = store.Open(id);
            var kills = (long)con.Scalar("SELECT COUNT(*) FROM kills WHERE account_id = $a")!;
            var timer = Stopwatch.StartNew();
            con.Begin();
            Aggregates.Rebuild(con, id);
            timer.Stop();
            con.Rollback();
            times.Add((timer.Elapsed.TotalMilliseconds, kills));
        }
        if (times.Count == 0) return;
        var slowest = times.MaxBy(t => t.Ms);
        var place = 1 + times.Count(t => t.Kills > slowest.Kills);
        output.WriteLine($"rebuild of one account's rows: {times.Count} accounts, total {times.Sum(t => t.Ms):F0} ms, median {times.OrderBy(t => t.Ms).ElementAt(times.Count / 2).Ms:F1} ms, slowest {slowest.Ms:F0} ms"
                         + $" ({slowest.Kills} harvests, place {place} of {times.Count} by harvests, the most has {times.Max(t => t.Kills)})");
    }

    /// <summary>`admin boards-check <db> [--local <account>]`: opens the database (a schema before 54 is migrated and `bests` filled: it WRITES to it, so give it a copy, and the time of that is printed), makes every board the old way and from `bests`, prints both times,
    /// the time of each cold board query (the best 100 of every species of the current season, score and range, and the Hall of Fame of the season before), the time of a rebuild of every account's rows (the slowest, and which place by harvests it holds;
    /// each rolled back) and the rows on which the two differ. 0: none differ. <paramref name="local"/> is the recorded player's account, on no board (-1: none).</summary>
    public static int Run(string db, long local, TextWriter output)
    {
        var timer = Stopwatch.StartNew();
        var store = new Store(db);
        output.WriteLine($"open (migrate and fill): {timer.ElapsedMilliseconds} ms (recorded player's account: {(local < 0 ? "none" : "left out")})");
        var queries = new BoardQueries(store, local);
        RebuildTimes(store, output);
        timer.Restart();
        var scanned = Scan(store, local);
        output.WriteLine($"every board from the players' data (before schema 54): {timer.ElapsedMilliseconds} ms");
        timer.Restart();
        var stored = queries.All();
        output.WriteLine($"every board from bests, read whole: {timer.ElapsedMilliseconds} ms");
        var seasons = store.Seasons();
        foreach (var range in (bool[])[false, true])
        {
            timer.Restart();
            var top = queries.Tops(range, seasons[^1].No, State.BoardTop, null);
            output.WriteLine($"best {State.BoardTop} of every species, {(range ? "range" : "score")}, season {seasons[^1].No}: {timer.ElapsedMilliseconds} ms ({top.Count} species, {top.Values.Sum(l => l.Count)} rows)");
        }
        if (seasons.Count > 1)
        {
            timer.Restart();
            var hall = queries.HallOfFame(seasons[^2].No, null);
            output.WriteLine($"Hall of Fame of season {seasons[^2].No}: {timer.ElapsedMilliseconds} ms ({hall.Count} species)");
        }
        var (was, now) = (BoardCheck.Lines(scanned).ToHashSet(), BoardCheck.Lines(stored).ToHashSet());
        var different = was.Except(now).Select(l => "only before: " + l).Concat(now.Except(was).Select(l => "only in bests: " + l)).ToList();
        output.WriteLine($"{was.Count} rows before, {now.Count} in bests, {different.Count} differ");
        foreach (var line in different.Take(20))
            output.WriteLine(line);
        return different.Count == 0 ? 0 : 1;
    }
}
