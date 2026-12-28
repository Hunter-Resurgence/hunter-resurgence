// Missions checked again against the harvests and clues already stored: at the server's start (<see cref="ConfirmMissions"/>: what a version that understands more titles
// finishes late), by the operator (<see cref="RollbackMissions"/>: what the lax rules of an earlier version finished wrongly) and by the daily audit (<see cref="AuditMissions"/>:
// the recent finishes that look suspicious) and by the operator's stuck report (<see cref="StuckMissions"/>: the objectives players attempt and nobody completes). docs/server.md, "Missions".
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>A stored harvest (event 3) or clue (event 12) with its kill, its animal's species and gender, and when the server received it (null before schema 14), ready for the rules; or, for a
    /// confirmation, a place entered (event 101: `Arrival`, no kill).</summary>
    sealed record Recorded(long Id, Kind Kind, Kill Kill, long? Species, long? Gender, double? Ts, Arrival? Arrival = null, Hand Hand = Hand.Own)
    {
        public bool Meets(Rule r, long after) => Arrival is { } a ? ArrivesAt(r, a) : IsOf(r) && State.Meets(r, Kill, after);

        /// <summary>What the event says of a counted objective (<see cref="ReadingOf"/>); null for another animal.</summary>
        public Reading? Read(Rule r, long after) => Arrival is null && IsOf(r) ? ReadingOf(r, Kill, after) : null;

        bool IsOf(Rule r) => (r.Species is null || r.Species == Species) && (r.Gender is null || r.Gender == Gender);
    }

    /// <summary>The animal of an event: the sighting (<see cref="SightingId"/>) of its individual before it in its hunt (individual ids are reused by the next hunt); {} when there is none.</summary>
    static JsonObject SpawnBefore(Db con, JsonNode? individual, long eventId) => SpawnRowBefore(con, individual, eventId)?.Body ?? new JsonObject();

    /// <summary><see cref="SpawnBefore"/> with the event's row id; null when there is none.</summary>
    static (long Id, JsonObject Body)? SpawnRowBefore(Db con, JsonNode? individual, long eventId) =>
        con.Rows($"SELECT id, body FROM events WHERE account_id = $a AND id = {SightingId("?1", "?2")} AND id > {HuntStart("?2")}", individual, eventId)
            .Select(r => ((long)r[0], Parse(r[1]))).Cast<(long, JsonObject)?>().FirstOrDefault();

    /// <summary>SQL of the first event of the hunt the event row <paramref name="before"/> is in; 0 without one.</summary>
    static string HuntStart(string before) =>
        $"COALESCE((SELECT first_event FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) < {before} ORDER BY id DESC LIMIT 1), 0)";

    /// <summary>SQL of the row id of the sighting (event 7) that says what the animal <paramref name="individual"/> is at the event row <paramref name="before"/>: the latest living one of that hunt
    /// (<see cref="Facts.AnimalSighting"/>: a carcass can carry a living animal's number, and the living animal wins), else the latest of any kind, since a living animal can match a carcass's rule; null
    /// without any. Not for a carcass's pick-up (<see cref="KillEventRows"/>).</summary>
    internal static string SightingId(string individual, string before)
    {
        var sighted = $"(SELECT MAX(id) FROM events WHERE account_id = $a AND event = 7 AND individual = {individual} AND id < {before}";
        return $"COALESCE({sighted} AND {Facts.AnimalSighting} AND id > {HuntStart(before)}), {sighted}))";
    }

    /// <summary>The harvests and the clues stored after event `after`, in order; with `spots`, the spotted animals (event 11) too, which the stuck report, the daily mission and `missions-backfill` read; with `arrivals`, the places
    /// entered (event 101), which only the confirmation reads. Each with its <see cref="Hand"/> (`events.picked` and `events.hand`): a pick, or an event of a multiplayer session. `noShapeIsIn`: <see cref="InPlace"/>.</summary>
    List<Recorded> RecordedOf(Db con, long after, bool spots = false, bool arrivals = false, bool noShapeIsIn = false) =>
        [.. EventRows(con, after, spots, arrivals).Select(r => RecordedFrom(con, r, noShapeIsIn)).OfType<Recorded>()];

    /// <summary>The stored events <see cref="RecordedOf"/> reads, as rows.</summary>
    static List<object[]> EventRows(Db con, long after, bool spots, bool arrivals) =>
        con.Rows("SELECT id, event, body, ts, picked, hand FROM events WHERE account_id = $a AND event IN (3, 12" + (spots ? ", 11" : "") + (arrivals ? ", 101" : "") + ") AND id > ?"
                 + " AND " + UnflaggedEvent + " ORDER BY id", after);  // a flagged harvest meets no objective (HarvestChecks.cs)

    /// <summary>One row of <see cref="EventRows"/> ready for the rules; null for a place left or an arrival with no name.</summary>
    Recorded? RecordedFrom(Db con, object[] r, bool noShapeIsIn = false)
    {
        var (id, e, ts, hand) = ((long)r[0], Parse(r[2]), r[3] as double?, HandOf(r[4], r[5]));
        if ((long)r[1] == 101)
            return ArrivalOf(con, id, e) is { } arrival ? new Recorded(id, Kind.Arrive, null!, null, null, ts, arrival, hand) : null;  // an arrival has no kill
        if ((long)r[1] is 11 or 12)
        {
            var e7 = SpawnBefore(con, e["individual"], id);
            var (clueSpecies, clueGender) = AnimalOf(e7, e7["species"]);
            return (long)r[1] == 11 ? new Recorded(id, Kind.Spot, SpotOf(con, e, id, e7), clueSpecies, clueGender, ts, Hand: hand) : new Recorded(id, Kind.Track, ClueOf(con, id, e, e7, noShapeIsIn), clueSpecies, clueGender, ts, Hand: hand);
        }
        var kill = KillOf(con, e, id, noShapeIsIn: noShapeIsIn);
        var (species, gender) = AnimalOf(kill.E7, e["extended_species"]);
        return new Recorded(id, Kind.Harvest, kill, species, gender, ts, Hand: hand);
    }

    /// <summary>Is the objective one the rollback checks against the stored events again: a harvest or a clue? A finished spot, place or start objective is never judged again.</summary>
    static bool IsReplayed(MissionDef m, long objective) => m.Objectives.FirstOrDefault(o => o.Id == objective)?.Rule.Kind is Kind.Harvest or Kind.Track;

    /// <summary>The objectives of `m` that `events` meet, in order, each with the event that met it. `start` are the objectives counted as done before the first
    /// (those of other kinds, and the ones a restore brought); `after` is the last event the progress is not owed from. A harvest meets only the objectives its hand counts for (<see cref="Counts"/>). `floor` (<see cref="StartFloor"/>): an objective that waits for a start counts the events after it only; any other counts from `after`.</summary>
    List<(Objective Objective, long At)> Replay(MissionDef m, IEnumerable<long> start, IEnumerable<Recorded> events, long after, long floor = 0, bool? every = null)
    {
        var (done, met) = (start.Distinct().ToList(), new List<(Objective, long)>());
        foreach (var h in events)
            foreach (var kind in h.Arrival is null ? [h.Kind] : new[] { Kind.Start, Kind.Arrive })  // a place entered is a start too when it is a lodge (#1380), first: an ordered arrival after it counts from the same event
                foreach (var o in Meet(m, done, kind, (r, last) => (h.Id > floor || !WaitsForStart(m, r)) && (r.Kind == Kind.Start && h.Arrival is { } a ? StartedBy(r, a) : h.Meets(r, last)), after, h.Hand, every ?? m.FinishAll))  // every objective the event finishes (`together`), each with it
                    met.Add((o, h.Id));
        return met;
    }

    /// <summary>The objectives counted as done before the first event of a replay: those of other kinds and the ones a restore brought; for a confirmation also the ones finished
    /// before the events it checks (an event after them did not finish those, and must not be given to them again).</summary>
    static long[] StartOf(MissionDef m, IEnumerable<long> done, Mark mark, bool confirm) =>
        [.. done.Where(d => !IsReplayed(m, d)).Concat(mark.KeptIds).Concat(confirm ? mark.EarlierIds : []).Distinct()];

    /// <summary>The hunts that began at event `from` or later, in order, with the first event of each and the lodge it started at: null for a hunt started from a tent (one's own or the host's), which is recorded at the
    /// reserve's first location, a lodge it did not start at (#1386).</summary>
    static IEnumerable<(long At, long? Lodge, Hand Hand)> LodgeHunts(Db con, long from) =>
        con.Rows("SELECT first_event, CASE WHEN tent IS NULL AND host_tent IS NULL THEN location_id END, hand FROM expeditions WHERE account_id = $a AND COALESCE(first_event, 0) >= ? ORDER BY id", from)
            .Select(r => (At: r[0] as long? ?? 0, Lodge: r[1] as long?, Hand: HandOf(null, r[2])));  // `expeditions.hand` as `events.hand`: a hunt started in a session (#2000)

    /// <summary>Does the rule wait for a `Start at ...` objective: is it ordered after one (every objective before it, or the one its `After` names)? The heartbeat holds it back until the start is met; no other objective, an
    /// unordered one or one that waits for an arrival only (`After visiting ...`), is held back by it.</summary>
    static bool WaitsForStart(MissionDef m, Rule r) =>
        r.Ordered && Array.FindIndex(m.Objectives, o => ReferenceEquals(o.Rule, r)) is var i and >= 0 && Before(m, i).Any(p => p.Rule.Kind == Kind.Start);

    /// <summary>The event after which the objectives of `m` count, when its `Start at ...` is held and was met by a lodge entered in a hunt (#1380): the first lodge entered after `after`, unless the hunt that started at
    /// the lodge came first (0 then: every event of the hunt counts, as before). The row keeps no event for a start, so it is estimated as the stuck report does (<see cref="FinishedBefore"/>). `events` hold the places entered. Only an objective that waits for the start is held back by it (<see cref="WaitsForStart"/>): the heartbeat counts the others from the activation.</summary>
    long StartFloor(Db con, MissionDef m, List<long> done, List<Recorded> events, long after)
    {
        long floor = 0;
        foreach (var o in m.Objectives.Where(o => o.Rule.Kind == Kind.Start && done.Contains(o.Id)))
        {
            var entered = events.Where(h => h.Id > after && h.Arrival is { } a && StartedBy(o.Rule, a) && Counts(o.Rule, h.Hand)).Select(h => (long?)h.Id).FirstOrDefault();
            if (entered is not { } at)
                continue;
            var started = LodgeHunts(con, after).Where(x => StartsAt(o.Rule, x.Lodge) && Counts(o.Rule, x.Hand)).Select(x => (long?)x.At).FirstOrDefault();
            if (started is not { } hunt || at < hunt)
                floor = Math.Max(floor, at);
        }
        return floor;
    }

    /// <summary>The first event of the account's latest hunt (0 before any).</summary>
    static long LatestHunt(Db con) => con.Scalar("SELECT COALESCE(first_event, 0) FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as long? ?? 0;

    // ---- confirmed later

    /// <summary>At the server's start: every account's active missions are checked again, their open harvest, clue and arrive objectives against the harvests, the clues and the places entered
    /// since they were activated (those of the latest hunt for a single-hunt mission), in order. An objective an event meets under the rules of this version is finished now, with its rewards,
    /// as if the event had finished it: a title the server did not understand when the harvest or the clue was made, or a place it did not match by name or by coordinates when it was
    /// entered, is met once a version understands it. The counts of the open objectives are then made from the same events (<see cref="Recount"/>). Returns how many objectives were finished.</summary>
    // Promise to players: nobody loses anything by waiting for a version that understands a title; the harvests, clues and places entered since the mission was activated count at the next
    // start that runs this check. The exception: a newly understood spot objective counts only from the version that reads it, since this check reads no spots (a `finish_all` mission's earlier sightings: `admin missions-backfill`).
    public int ConfirmMissions()
    {
        if (missions.Count == 0)
            return 0;
        List<long> accounts;
        using (var all = Store.Open())
            accounts = all.Rows("SELECT id FROM accounts").Select(r => (long)r[0]).ToList();
        var confirmed = 0;
        foreach (var account in accounts)
            StartPasses.Retry(() =>
            {
                // judged in read snapshots, which take no lock; only what a round found is written, each mission in its own short transaction (#1219: an account's judging took up to 31 s under BEGIN IMMEDIATE)
                var read = new ConfirmRead();
                using var look = Con(account);
                for (var round = 0; round < 100; round++)  // a round finds what the rows allow; a row a player changed meanwhile is judged again in the next
                {
                    look.BeginRead();  // a fresh snapshot each round: it sees what the last round wrote
                    var found = ConfirmAccountPass(look, read: read, judgeOnly: true, every: false);
                    look.Rollback();
                    if (found == 0)
                        break;
                    AfterConfirmJudged?.Invoke(account);
                    using var con = Con(account);
                    confirmed += ConfirmAccountPass(con, read: read, oneRound: true, commitEach: true, every: false);  // it begins and ends a transaction for each mission it writes
                }
                RecountAtStart(account);
            });
        return confirmed;
    }

    /// <summary>The dry run of <see cref="ConfirmMissions"/> (`admin missions-recheck`): what the start would finish for every account (or `only`), one line per account and mission, with the pay of a mission it completes,
    /// then a total. The start only ever finishes objectives (a stored event that meets an open one under today's rules): it never reopens an objective or a mission, and a finished objective is never checked. Nothing is
    /// written: the account's changes are made in a transaction that is rolled back. The start finishes the first open objective an event meets, also in a mission with `FinishAll`.
    /// `backfill` (`admin missions-backfill`, #2054): the same check for the missions with `FinishAll` only, each event finishing every open objective it meets, which the start never does, and the stored spotted
    /// animals checked too (#2600; the start reads none, so it takes no longer); with `apply` the
    /// accounts' changes are committed (the same lines as the dry run, then a total per mission); a second apply finds nothing.</summary>
    public IEnumerable<string> RecheckMissions(long? only = null, bool backfill = false, bool apply = false)
    {
        bool? every = backfill;
        if (missions.Count == 0)
        {
            yield return "no missions: no catalogue file, or a local server";
            yield break;
        }
        List<long> accounts;
        using (var all = Store.Open())
            accounts = (only is { } one ? all.Rows("SELECT id FROM accounts WHERE id = ?", one) : all.Rows("SELECT id FROM accounts ORDER BY id")).Select(r => (long)r[0]).ToList();
        long objectives = 0, completed = 0, gm = 0, em = 0, touched = 0;
        var perMission = new SortedDictionary<long, (int Accounts, int Objectives)>();
        foreach (var account in accounts)
        {
            var report = new List<(long Mission, List<long> Objectives, bool Completes, long Gm, long Em)>();
            var found = new ConfirmRead();
            using (var look = Con(account))
            {
                look.BeginRead();  // the account is judged in a read snapshot (no lock, no write to go stale): most accounts have nothing to finish, and the judging is the long part (#1199). It stays open to the end of the write pass: the events it loaded read their lazy values from it
                if (ConfirmAccountPass(look, read: found, judgeOnly: true, every: every) == 0)
                    continue;
                using var con = Con(account);
                con.Begin();  // what the start would write is written in this transaction and rolled back: the write lock is held for those writes (and the judging of what they changed, in memory), not for the judging of the account
                ConfirmAccountPass(con, report, found, every: every);
                if (apply)
                {
                    Recount(con);  // a mission it activated counts the events since the one that completed its predecessor
                    con.Commit();
                }
                else
                    con.Rollback();
            }
            if (report.Count == 0)
                continue;
            touched++;
            foreach (var (mission, finished, completes, paidGm, paidEm) in report)
            {
                (objectives, completed, gm, em) = (objectives + finished.Count, completed + (completes ? 1 : 0), gm + paidGm, em + paidEm);
                var (n, o) = perMission.GetValueOrDefault(mission);
                perMission[mission] = (n + 1, o + finished.Count);
            }
            yield return $"account {account}: " + string.Join("; ", report.Select(r => $"mission {r.Mission} finishes objectives {string.Join(", ", r.Objectives)}"
                + (r.Completes ? $" and completes (pays {r.Gm} gm$, {r.Em} em$)" : "")));
        }
        if (backfill)
            foreach (var (mission, (n, o)) in perMission)
                yield return $"mission {mission}: {o} objectives in {n} accounts";
        yield return $"{(apply ? "finished" : "would finish")} {objectives} objectives in {touched} accounts, complete {completed} missions and pay {gm} gm$ and {em} em$; "
            + (apply ? "applied" : "would reopen 0 (the start never reopens); dry run: nothing written");
    }

    /// <summary>A test's hook: called after the read pass of an account found something and before its write pass, where a player's or an operator's write can land (#1219).</summary>
    internal Action<long>? AfterConfirmJudged;

    /// <summary>A test's hook: called with the mission just written, between its transaction and the next mission's (#1219).</summary>
    internal Action<long>? AfterConfirmWrite;

    /// <summary>What a read pass judged of one account (#1219): each active mission's met objectives (with the event that met each), what each was judged with (<see cref="Basis"/>: the row as it was, so that a row that
    /// changed since is judged again, not written from a stale result), and the events they were judged against, from event `From` on (their lazy values read from the connection that loaded them).</summary>
    sealed class ConfirmRead
    {
        public readonly Dictionary<long, List<(Objective Objective, long At)>> Met = [];
        public readonly Dictionary<long, string> Basis = [];
        public List<Recorded> Events = [];
        public long From = long.MaxValue;
    }

    /// <summary>The mission's row as the judging reads it: state, finished objectives, `seen`, `earlier` and `kept`, from the rows a pass has already read (<see cref="MissionRows"/>, <see cref="Marks"/>), and, for a single-hunt mission,
    /// the latest hunt (`hunt`, else 0): the events it is judged against start there. A result judged on one row is written only while the row is still the same (<see cref="RowBasis"/>).</summary>
    static string BasisOf(long state, List<long> done, Mark mark, long hunt) => $"{state}|{string.Join(',', done)}|{mark.Seen}|{mark.Earlier}|{mark.Kept}|{hunt}";

    /// <summary>The same, read from the database (the one query a write pass makes, under the lock, for a mission it is about to write); null when the account has no row of it.</summary>
    static string? RowBasis(Db con, long id, long hunt) =>
        con.Rows("SELECT state, objectives, seen, earlier, kept FROM missions WHERE account_id = $a AND mission_id = ?", id).FirstOrDefault() is { } r
            ? BasisOf((long)r[0], Ids(JsonNode.Parse((string)r[1])).ToList(), new Mark(null, (long)r[2], (string)r[4], (string)r[3]), hunt) : null;

    /// <summary>The check of one account in the caller's transaction, judging and writing as it goes, in as many rounds as the missions it finishes activate (<see cref="MoveMpHarvests"/>; the tests compare the start's passes with it).</summary>
    internal int ConfirmAccount(Db con, List<(long Mission, List<long> Objectives, bool Completes, long Gm, long Em)>? report = null) => ConfirmAccountPass(con, report);

    /// <summary>Check the account's active missions against the harvests, clues and places entered (a backfill: the spotted animals too) stored since they were activated, and finish what they meet (every start checks every open harvest, clue and arrive objective
    /// of every active mission again, whether an event met it earlier or not; a per-mission checked mark if the starts get slow, ponytail; an ordered arrive objective also counts a place entered before the objective before it
    /// was finished: the row keeps no event for it). Without `read` it judges and writes in the caller's transaction (<see cref="MoveMpHarvests"/>).
    /// With `read` it is one of the passes of #1219, which keep the write lock away from the judging (an account of 22,000 events took 27 s): `judgeOnly` is the read pass, in a read snapshot, which writes nothing, judges the
    /// missions whose row differs from what `read` holds (or that it holds nothing of) and keeps the results in `read`; without `judgeOnly` it is the write pass: the dry run (<see cref="RecheckMissions"/>, rolled back) judges
    /// in memory what changed in its own rounds, against the events the read pass loaded; the start (`oneRound`) judges nothing and loads nothing under the lock: it writes a result only while the mission's row, read again
    /// after the transaction began, is the one it was judged on (else the mission waits for the next read pass), each mission in a transaction of its own (`commitEach`). It returns how many objectives it finished.</summary>
    int ConfirmAccountPass(Db con, List<(long Mission, List<long> Objectives, bool Completes, long Gm, long Em)>? report = null, ConfirmRead? read = null, bool judgeOnly = false, bool oneRound = false, bool commitEach = false, bool? every = null)
    {
        if (con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a") is null)
            return 0;
        var confirmed = 0;
        for (var again = true; again;)  // a completed mission may activate another, whose events are then checked too
        {
            again = false;
            var (rows, marks, hunt) = (MissionRows(con), Marks(con), LatestHunt(con));
            var work = rows.Where(r => r.Value.State == 2 && missions.TryGetValue(r.Key, out var m) && (every != true || m.FinishAll)
                                       && m.Objectives.Any(o => (o.Rule.Kind is Kind.Harvest or Kind.Track or Kind.Arrive or Kind.Start || every == true && o.Rule.Kind == Kind.Spot) && !r.Value.Done.Contains(o.Id))).ToList();
            // is the result `read` holds of the mission judged on the row it has now? The judging passes compare with the rows they have just read; the start's write pass reads the row again, under the lock.
            // It compares the mission's row and, for a single-hunt mission, the latest hunt (its `after`), so a hunt a player starts while the start's passes run on a listening server (#1308) never finishes an objective on the
            // events of the hunt before. It does not compare the events stored after the read snapshot: a heartbeat judges them as it stores them, and what it finishes changes the row, which the check sees; a dry run judges what it saw.
            bool Current(long id, bool fresh = false)
            {
                var single = missions[id].SingleExpedition;
                return read is not null && read.Met.ContainsKey(id) && read.Basis.TryGetValue(id, out var basis)
                    && basis == (fresh ? RowBasis(con, id, single ? LatestHunt(con) : 0) : rows.TryGetValue(id, out var row) ? BasisOf(row.State, row.Done, marks[id], single ? hunt : 0) : null);
            }
            var todo = read is null ? work : oneRound ? [] : work.Where(r => !Current(r.Key)).ToList();  // what must be judged now: nothing in the start's write pass
            var judgeIds = todo.Select(t => t.Key).ToHashSet();
            List<Recorded> events = [];
            if (todo.Count > 0)
            {
                var from = todo.Min(r => marks[r.Key].Seen);
                if (read is not null && from >= read.From)
                    events = read.Events;  // the read pass loaded these (the missions judge only the events after their own `Seen`)
                else
                {
                    events = RecordedOf(con, from, spots: every == true, arrivals: true);
                    if (read is not null)
                        (read.Events, read.From) = (events, from);
                }
            }
            foreach (var (id, (_, done)) in work)
            {
                var (m, mark) = (missions[id], marks[id]);
                var after = Math.Max(mark.Seen, m.SingleExpedition ? hunt : 0);
                List<(Objective Objective, long At)> met;
                List<long> doneNow = done;
                if (oneRound && read is not null && !judgeOnly)
                {
                    if (!read.Met.TryGetValue(id, out var judged) || judged.Count == 0)
                        continue;
                    if (commitEach)
                        con.Begin();  // this mission's transaction: the lock is taken here, after the row check below reads it
                    if (!Current(id, fresh: true))  // the row changed since it was judged (a player's write, an operator's): not written from this result; the next read pass judges it again
                    {
                        if (commitEach)
                            con.Rollback();
                        continue;
                    }
                    met = judged;
                    doneNow = [.. Ids(JsonNode.Parse((string)con.Scalar("SELECT objectives FROM missions WHERE account_id = $a AND mission_id = ?", id)!))];  // the row as it is now, in this transaction
                }
                else if (read is not null && read.Met.TryGetValue(id, out var cached) && !judgeIds.Contains(id))
                    met = [.. cached.Where(x => !done.Contains(x.Objective.Id))];  // judged by an earlier pass, and nothing of its row changed since
                else
                {
                    var floor = StartFloor(con, m, done, events, after);  // once, not per event
                    met = [.. Replay(m, StartOf(m, done, mark, confirm: true), events.Where(h => h.Id > after), after, floor, every).Where(x => !done.Contains(x.Objective.Id) && !MissionTexts.NearerObjectives.Contains((id, x.Objective.Id)))];  // #1291: the start never finishes a nearer objective from a harvest made under the old 3 m
                    if (read is not null)
                    {
                        read.Met[id] = met;
                        read.Basis[id] = BasisOf(rows[id].State, rows[id].Done, mark, m.SingleExpedition ? hunt : 0);
                    }
                }
                if (met.Count == 0)
                    continue;
                if (judgeOnly)  // the read pass writes nothing
                {
                    confirmed += met.Count;
                    continue;
                }
                (confirmed, again) = (confirmed + met.Count, true);
                var finished = doneNow.Concat(met.Select(x => x.Objective.Id)).ToList();
                var completes = m.Objectives.All(o => finished.Contains(o.Id));
                var (payGm, payEm) = report is not null && completes ? MissionPay(con, m, met[^1].At) : (0, 0);  // what the start pays, the mission bonus of its event's time included
                report?.Add((id, [.. met.Select(x => x.Objective.Id)], completes, payGm, payEm));
                Stamp(con, m, met.Select(x => x.Objective));
                if (m.Objectives.Any(o => !finished.Contains(o.Id)))
                {
                    con.Exec("UPDATE missions SET objectives = ? WHERE account_id = $a AND mission_id = ?", Py.Dumps(List(finished)), id);
                    foreach (var (o, _) in met)
                        Toast(con, m, o);
                }
                else
                    Complete(con, m, Pending(con), met[^1].At);
                if (commitEach)
                {
                    con.Commit();
                    AfterConfirmWrite?.Invoke(id);
                }
            }
            if (oneRound)
                again = false;
        }
        return confirmed;
    }

    // ---- counted again

    /// <summary>The counts of `m` as the events of `newestFirst` give them (all after `after`): for each open counted objective the readings the heartbeat takes, from the newest back to the first that settles it
    /// (of one hunt's count: the latest hunt's events only; the clues of an animal and one shot: the best of that hunt). Nothing is finished.</summary>
    static JsonObject CountsFrom(MissionDef m, List<long> done, long after, long hunt, Func<Kind, IEnumerable<Recorded>> newestFirst)
    {
        var counts = new JsonObject();
        foreach (var o in m.Objectives)
        {
            if (done.Contains(o.Id) || CountOf(o.Rule) is not { } counted)
                continue;
            var from = CountedFrom(counted, after, hunt);
            var events = newestFirst(o.Rule.Kind).TakeWhile(e => e.Id > from);
            // one shot: only a shot with more harvests than the best count so far can beat it, and each reading loads the hunt's harvests
            Dictionary<double, int>? shots = null;
            if (counted.Check == Check.SameShot)
            {
                var all = events.ToList();
                (events, shots) = (all, all.Select(e => ShotOf(e.Kill)).OfType<double>().CountBy(s => s).ToDictionary());
            }
            var best = 0;
            foreach (var e in events)
            {
                if (!Counts(o.Rule, e.Hand) || shots is not null && !(ShotOf(e.Kill) is { } shot && shots[shot] > best) || e.Read(o.Rule, after) is not { } reading)
                    continue;
                Tally(counts, o, reading, hunt);
                best = Math.Max(best, reading.Count);
                if (!KeepsBest(counted))
                    break;
            }
        }
        return counts;
    }

    /// <summary>The event a count of the test starts after: the mission's mark (`after`), and for a count of one hunt the latest hunt's first event (`hunt`) when that is later.</summary>
    static long CountedFrom(Test counted, long after, long hunt) => counted.Across ? after : Math.Max(after, hunt);

    /// <summary>The account's active missions whose stored counts are not what the stored events give (<see cref="CountsFrom"/>), each with the counts to store (null: none) and what they were counted
    /// from (<see cref="CountBasis"/>). Reads only.</summary>
    List<(long Mission, string Basis, string? Counts)> CountsDue(Db con)
    {
        List<(long, string, string?)> due = [];
        var (rows, marks) = (MissionRows(con), Marks(con));
        var work = rows.Where(r => r.Value.State == 2 && missions.TryGetValue(r.Key, out var m)
                                   && (marks[r.Key].Counts is not null || m.Objectives.Any(o => CountOf(o.Rule) is not null && !r.Value.Done.Contains(o.Id)))).ToList();
        if (work.Count == 0)
            return due;
        var hunt = LatestHunt(con);
        // no event before the first one some open count reads: a count of one hunt needs the latest hunt's events only
        var first = work.SelectMany(r => missions[r.Key].Objectives.Where(o => !r.Value.Done.Contains(o.Id)).Select(o => CountOf(o.Rule)).OfType<Test>()
            .Select(t => CountedFrom(t, marks[r.Key].Seen, hunt))).DefaultIfEmpty(long.MaxValue).Min();
        var events = EventRows(con, first, spots: true, arrivals: false);
        var built = new Recorded?[events.Count];
        IEnumerable<Recorded> NewestFirst(Kind kind)  // each event made ready only when a count of its kind looks that far back
        {
            var type = kind == Kind.Harvest ? 3 : kind == Kind.Spot ? 11 : 12;
            for (var i = events.Count - 1; i >= 0; i--)
                if ((long)events[i][1] == type && (built[i] ??= RecordedFrom(con, events[i])) is { } e)
                    yield return e;
        }
        foreach (var (id, (_, done)) in work)
        {
            var counts = CountsFrom(missions[id], done, marks[id].Seen, hunt, NewestFirst);
            var text = counts.Count == 0 ? null : Py.Dumps(counts);
            if (text != marks[id].Counts)
                due.Add((id, CountBasis(con, id), text));
        }
        return due;
    }

    /// <summary>What a mission row's counts were counted from, as stored: written only while it is still the same.</summary>
    static string CountBasis(Db con, long id) =>
        string.Join('|', con.Rows("SELECT state, objectives, seen, counts FROM missions WHERE account_id = $a AND mission_id = ?", id).SelectMany(r => r));

    static void SaveCounts(Db con, long id, string? counts) =>
        con.Exec("UPDATE missions SET counts = ? WHERE account_id = $a AND mission_id = ?", counts, id);

    /// <summary>Counts the account's active missions, and a daily mission that shows a count, again from the stored events, in the caller's transaction.</summary>
    internal void Recount(Db con)
    {
        foreach (var (mission, _, counts) in CountsDue(con))
            SaveCounts(con, mission, counts);
        DailyRecount(con);
    }

    /// <summary>A test's hook: called after a read of <see cref="RecountAtStart"/> found counts to write and before it writes them, where a heartbeat can land.</summary>
    internal Action<long>? AfterRecountRead;

    /// <summary>The same for the start: counted in a read snapshot, which takes no lock, and written in one short transaction; a mission whose row changed meanwhile is counted again.</summary>
    void RecountAtStart(long account)
    {
        using var look = Con(account);
        for (var round = 0; round < 3; round++)
        {
            look.BeginRead();
            var due = CountsDue(look);
            look.Rollback();
            if (due.Count == 0)
                return;
            AfterRecountRead?.Invoke(account);
            using var con = Con(account);
            con.Begin();
            var changed = false;
            foreach (var (mission, basis, counts) in due)
                if (CountBasis(con, mission) == basis)
                    SaveCounts(con, mission, counts);
                else
                    changed = true;
            con.Commit();
            if (!changed)
                return;  // every due row was written: no second read
        }
    }

    // ---- rolled back

    /// <summary>The operator's rollback of what the lax rules finished: for every account (or `only`), each finished harvest and clue objective of a mission activated here that the
    /// rules of this version fully understand is checked against the harvests and clues made since its mission was activated (since the account's first event when that is not known,
    /// and, for a single-hunt mission, the single hunt that confirms most of the objectives it holds); one that no event meets is reopened, and a completed mission that loses one becomes active again. An
    /// objective whose title has words the server does not read cannot be judged: it stays finished (and is counted as kept). So does one that is met
    /// as soon as a place the game never told of in the hunt, and that has no shape in `mission_areas.json`, is taken as entered: a shape that is not there now may have confirmed it, and reopening it would pay it again
    /// when the shape is back; the account's line lists it. The missions
    /// a reopened one had made available are activated, so nobody is locked out. What the account was paid (gm$, em$, items) is not taken back, and the missions a restore
    /// brought are never touched: no event of theirs exists. With `apply` the rows are changed and a record of what was reopened is kept for the account (table
    /// `mission_rollbacks`); without it nothing is written. One line per account with a change, then a total.</summary>
    // Known limit, to accept before `--apply`: a reopened mission pays its gm$ and em$ again when the player finishes it again (its items and trophy are given once, `mission_rewards`).
    public IEnumerable<string> RollbackMissions(bool apply, long? only = null)
    {
        if (missions.Count == 0)
        {
            yield return "no missions: no catalogue file, or a local server";
            yield break;
        }
        List<long> accounts;
        using (var all = Store.Open())
            accounts = (only is { } one ? all.Rows("SELECT id FROM accounts WHERE id = ?", one) : all.Rows("SELECT id FROM accounts ORDER BY id")).Select(r => (long)r[0]).ToList();
        long objectivesTotal = 0, missionsTotal = 0, notUnderstood = 0, noShapeTotal = 0;
        static string Listed(string what, List<(long Mission, List<long> Objectives)> list) => list.Count == 0 ? "" : what + string.Join("; ", list.Select(k => $"mission {k.Mission} objectives {string.Join(", ", k.Objectives)}"));
        foreach (var account in accounts)
        {
            using var con = Con(account);
            con.Begin(apply);  // a dry run only reads: it never holds the write lock (#1199)
            var (reopened, activated, kept, noShape) = RollbackAccount(con, apply);
            if (apply)
                Recount(con);
            notUnderstood += kept;
            noShapeTotal += noShape.Sum(k => k.Objectives.Count);
            if (reopened.Count == 0)
            {
                if (apply)
                    con.Commit();  // the counts
                if (noShape.Count > 0)
                    yield return $"account {account}: " + Listed("kept, no shape of the place: ", noShape);
                continue;
            }
            if (apply)
            {
                var record = new JsonObject
                {
                    ["reopened"] = new JsonArray([.. reopened.Select(r => (JsonNode?)new JsonObject { ["mission"] = r.Mission, ["was"] = r.Was == 3 ? "completed" : "active", ["objectives"] = List(r.Objectives) })]),
                    ["activated"] = List(activated),
                };
                con.Exec("INSERT INTO mission_rollbacks (account_id, ts, record) VALUES ($a, ?, ?)", (long)Clock(), Py.Dumps(record));
                con.Commit();
            }
            objectivesTotal += reopened.Sum(r => r.Objectives.Count);
            missionsTotal += reopened.Count;
            yield return $"account {account}: " + string.Join("; ", reopened.Select(r => $"mission {r.Mission} ({(r.Was == 3 ? "completed, active again" : "active")}) objectives {string.Join(", ", r.Objectives)}"))
                + (activated.Count > 0 ? $"; activated to stay unlocked: {string.Join(", ", activated)}" : "") + Listed("; kept, no shape of the place: ", noShape);
        }
        yield return $"{(apply ? "reopened" : "would reopen")} {objectivesTotal} objectives in {missionsTotal} missions; kept: not understood {notUnderstood} finished objectives"
            + (noShapeTotal > 0 ? $", no shape of the place in {MissionAreasFile} {noShapeTotal}" : "") + (apply ? "" : " (dry run: nothing written, --apply writes)");
    }

    /// <summary>The rollback of one account. With `moving` (the id of a harvest event that leaves the account, <see cref="MoveMpHarvests"/>; `gone`: the ones that left before it, which a dry run still sees) only the objectives
    /// the stored events meet now and meet no more without that event are reopened: what that harvest finished, not whatever today's rules do not meet.</summary>
    (List<(long Mission, long Was, List<long> Objectives)> Reopened, List<long> Activated, int KeptNotUnderstood, List<(long Mission, List<long> Objectives)> KeptNoShape) RollbackAccount(Db con, bool apply, long? moving = null, ISet<long>? gone = null)
    {
        var reopened = new List<(long Mission, long Was, List<long> Objectives)>();
        var noShape = new List<(long Mission, List<long> Objectives)>();
        if (con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a") is null)
            return (reopened, [], 0, noShape);
        var (rows, marks) = (MissionRows(con), Marks(con));
        var before = Available(rows, []).Select(m => m.Id).ToList();  // an event's mission too, hidden or not: what was unlocked stays unlocked
        var events = new Lazy<List<Recorded>>(() => [.. RecordedOf(con, 0).Where(h => gone is null || !gone.Contains(h.Id))]);
        var without = new Lazy<List<Recorded>>(() => [.. events.Value.Where(h => h.Id != moving)]);
        var placed = new Lazy<List<Recorded>>(() => RecordedOf(con, 0, noShapeIsIn: true));
        var hunts = new Lazy<List<long>>(() => [.. con.Rows("SELECT COALESCE(first_event, 0) FROM expeditions WHERE account_id = $a ORDER BY id").Select(r => (long)r[0])]);
        var notUnderstood = 0;
        foreach (var (id, (state, done)) in rows)
        {
            if (!missions.TryGetValue(id, out var m) || marks[id].Restored)
                continue;
            var mark = marks[id];
            var (held, unreadable, checkable, met) = JudgeMission(m, state, done, mark, events, hunts);
            notUnderstood += unreadable;
            if (checkable.Count == 0)
                continue;
            var drop = checkable.Where(d => !met.Any(x => x.Objective.Id == d)).ToList();
            if (moving is not null)  // what the leaving harvest finished: met with it, not met without it
            {
                var after = JudgeMission(m, state, done, mark, without, hunts).Met;
                drop = checkable.Where(d => met.Any(x => x.Objective.Id == d) && !after.Any(x => x.Objective.Id == d)).ToList();
                met = after;
            }
            else if (drop.Count > 0 && m.Objectives.Any(LacksShape))
            {
                var could = JudgeMission(m, state, done, mark, placed, hunts).Met.Where(x => drop.Contains(x.Objective.Id)).ToList();
                if (could.Count > 0)
                {
                    noShape.Add((id, [.. could.Select(x => x.Objective.Id).Distinct().Order()]));
                    drop = [.. drop.Where(d => !could.Any(x => x.Objective.Id == d))];
                    met = [.. met, .. could];
                }
            }
            if (drop.Count == 0)
                continue;
            reopened.Add((id, state, drop));
            if (apply)  // a row of an earlier schema: what its replay finishes with a harvest up to `seen` is earlier (a later harvest is not given to it again), what is reopened is not
                con.Exec("UPDATE missions SET state = 2, objectives = ?, earlier = ? WHERE account_id = $a AND mission_id = ?", Py.Dumps(List(held.Where(d => !drop.Contains(d)))),
                         Py.Dumps(List(mark.Since is null ? met.Where(x => x.At <= mark.Seen && held.Contains(x.Objective.Id)).Select(x => x.Objective.Id) : mark.EarlierIds.Except(drop))), id);
        }
        var lost = reopened.Where(r => r.Was == 3).Select(r => r.Mission).ToHashSet();
        var kept = before.Where(b => missions[b].Dependencies.Any(lost.Contains)).ToList();
        if (apply)
            foreach (var b in kept)
                Activate(con, b);
        return (reopened, kept, notUnderstood, noShape);
    }

    /// <summary>The objectives a mission row holds as finished: all of a completed mission's, else the ones it lists.</summary>
    static List<long> HeldOf(MissionDef m, long state, List<long> done) => state == 3 ? m.Objectives.Select(o => o.Id).ToList() : done;

    /// <summary>The one judging of a held mission, for the rollback and the audit: the objectives it holds (all of a completed mission), how many of its harvest and clue ones have words the server
    /// does not read, the ones that can be judged, and the objectives the stored events meet under today's rules, each with the event that met it. `met` is empty when nothing can be judged.</summary>
    (List<long> Held, int NotUnderstood, List<long> Checkable, List<(Objective Objective, long At)> Met) JudgeMission(MissionDef m, long state, List<long> done, Mark mark, Lazy<List<Recorded>> events, Lazy<List<long>> hunts)
    {
        var held = HeldOf(m, state, done);
        bool Judged(long d) => !m.Objectives.First(o => o.Id == d).Rule.Unknown;
        var replayedHeld = held.Where(d => IsReplayed(m, d) && !mark.KeptIds.Contains(d)).ToList();
        var notUnderstood = replayedHeld.Count(d => !Judged(d));
        var checkable = replayedHeld.Where(Judged).ToList();
        if (checkable.Count == 0)
            return (held, notUnderstood, checkable, []);
        var mine = events.Value.Where(h => h.Id > (mark.Since ?? 0)).ToList();
        // a single-hunt mission was finished in one hunt: the hunt that confirms most of what the account holds counts (not the one that meets most objectives: an active
        // mission holds what its latest hunt finished, and an earlier hunt that met others would reopen those)
        var runs = m.SingleExpedition ? mine.GroupBy(h => hunts.Value.Count(f => f < h.Id)).Select(g => g.AsEnumerable()).ToList() : [mine];
        var start = StartOf(m, held, mark, confirm: false).Concat(replayedHeld.Where(d => !Judged(d))).ToArray();  // what cannot be judged counts as done: it neither blocks nor takes an event
        var met = runs.Select(r => Replay(m, start, r, mark.Since ?? 0)).OrderByDescending(r => r.Count(x => checkable.Contains(x.Objective.Id))).FirstOrDefault() ?? [];
        return (held, notUnderstood, checkable, met);
    }

    // ---- audited

    static readonly string[] AuditFlags = ["borderline", "unmet", "rule changed", "fast", "shared", "spike"];

    /// <summary>The operator's daily audit, read only: the harvest and clue objectives that every account (or `only`) holds and that the stored events meet under today's rules
    /// (<see cref="JudgeMission"/>, as the rollback judges them) were completed when the server received the event that meets them (`events.ts`); those of the last `hours` that
    /// look suspicious are listed, one line per objective, grouped by flag: `borderline` (the kill's harvest value, distance, weight, score or typical points is within 5% of a
    /// bound of the title; 100% harvest value has nothing above it and is never borderline), `unmet` (no stored event meets it, and its rule is the one it was finished under: a bug; not dated,
    /// so listed when a harvest or clue of the account since the mission's activation is in the window, the only events that finish one), `rule changed` (the same, but the rule it was finished under
    /// is not today's, or was not kept: finished before schema 35; <see cref="Fingerprint"/>), `fast` (less than 2 minutes after the mission's activation, which
    /// is not stored: the first event the server received after it), `shared` (the event met objectives of 3 or more missions), `spike` (one line per mission completed in the
    /// window at least 5 times and more than 3 times its average over the 14 days before; a mission is dated by its latest objective, one with no harvest or clue objective is not).
    /// Then the counts. `discord`: the same as Markdown, cut into messages of at most 2000 characters separated by a line `---8<---`.</summary>
    // Known limit: an objective the earlier rules finished too early and a later harvest or clue really meets is counted as completed at that later event, so a clean audit does not prove the
    // first completion was right.
    public IEnumerable<string> AuditMissions(double hours, long? only = null, bool discord = false)
    {
        if (missions.Count == 0)
        {
            yield return "no missions: no catalogue file, or a local server";
            yield break;
        }
        var from = Clock() - hours * 3600;
        var before = from - 14 * 86400;
        List<long> accounts;
        using (var all = Store.Open())
            accounts = (only is { } one ? all.Rows("SELECT id FROM accounts WHERE id = ?", one) : all.Rows("SELECT id FROM accounts ORDER BY id")).Select(r => (long)r[0]).ToList();
        var flagged = new List<(string Flag, string Line)>();
        var completions = new List<(MissionDef Mission, long Account, double At)>();
        var (finished, finishers) = (0, 0);
        foreach (var account in accounts)
        {
            using var con = Con(account);  // no transaction: it would hold the live server's write lock
            if (con.Scalar("SELECT ts FROM events WHERE account_id = $a ORDER BY id DESC LIMIT 1") is not double last || last < before
                || con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a") is null)
                continue;
            var handle = Store.HandleOf(account) ?? account.ToString();
            string Line(MissionDef m, Objective o, string what) => $"mission {m.Id} {m.Title} | {o.Title} | {handle} | {what}";
            static string What(Recorded e) => $"{(e.Kind == Kind.Track ? "clue" : "harvest")} event {e.Id}";
            var (rows, marks) = (MissionRows(con), Marks(con));
            var stamped = con.Rows("SELECT mission_id, rules FROM missions WHERE account_id = $a").ToDictionary(r => (long)r[0], r => Parse(r[1]));
            var events = new Lazy<List<Recorded>>(() => RecordedOf(con, 0));
            var byId = new Lazy<Dictionary<long, Recorded>>(() => events.Value.ToDictionary(e => e.Id));
            var hunts = new Lazy<List<long>>(() => [.. con.Rows("SELECT COALESCE(first_event, 0) FROM expeditions WHERE account_id = $a ORDER BY id").Select(r => (long)r[0])]);
            var met = new List<(MissionDef M, Objective O, Recorded E)>();
            foreach (var (id, (state, done)) in rows)
            {
                if (!missions.TryGetValue(id, out var m) || marks[id].Restored)
                    continue;
                var mark = marks[id];
                var (_, _, checkable, judged) = JudgeMission(m, state, done, mark, events, hunts);
                var mine = judged.Where(x => checkable.Contains(x.Objective.Id)).Select(x => (M: m, O: x.Objective, E: byId.Value[x.At])).ToList();
                met.AddRange(mine);
                if (state == 3 && mine.Count > 0 && mine.Count == checkable.Count)
                    completions.Add((m, account, mine.Max(x => x.E.Ts ?? 0)));
                if (mine.Count < checkable.Count && events.Value.Any(e => e.Id > (mark.Since ?? 0) && e.Ts >= from))
                    foreach (var o in m.Objectives.Where(o => checkable.Contains(o.Id) && !mine.Any(x => x.O == o)))
                        flagged.Add(((string?)stamped[id][o.Id.ToString()] == Fingerprint(m, o) ? "unmet" : "rule changed", Line(m, o, "no harvest or clue since its activation meets it")));
                if (mark.Since is { } since && con.Scalar("SELECT ts FROM events WHERE account_id = $a AND id > ? ORDER BY id LIMIT 1", since) is double activated)
                    foreach (var (_, o, e) in mine.Where(x => x.E.Ts >= from && x.E.Ts - activated < 120))
                        flagged.Add(("fast", Line(m, o, $"{What(e)}, {e.Ts - activated:0} s after the activation")));
            }
            var missionsOf = met.GroupBy(x => x.E.Id).ToDictionary(g => g.Key, g => g.Select(x => x.M.Id).Distinct().Count());
            var recent = met.Where(x => x.E.Ts >= from).ToList();
            (finished, finishers) = (finished + recent.Count, finishers + (recent.Count > 0 ? 1 : 0));
            foreach (var (m, o, e) in recent)
            {
                var near = (o.Rule.Tests ?? []).SelectMany(t => Measured(t, e.Kill) is { } v
                    ? new[] { (t.Min, "min"), (t.Max, "max") }.Where(b => double.IsFinite(b.Item1) && Math.Abs(v - b.Item1) <= 0.05 * Math.Abs(b.Item1) && !(t.Check == Check.Value && b.Item1 >= 100000))
                        .Select(b => $"{t.Check.ToString().ToLowerInvariant()} {v:0.##} vs {b.Item2} {b.Item1:0.##}")
                    : []).ToList();
                if (near.Count > 0)
                    flagged.Add(("borderline", Line(m, o, $"{What(e)}: {string.Join("; ", near)}")));
                if (missionsOf[e.Id] >= 3)
                    flagged.Add(("shared", Line(m, o, $"{What(e)} met objectives of {missionsOf[e.Id]} missions")));
            }
        }
        foreach (var g in completions.GroupBy(c => c.Mission))
        {
            var (now, earlier) = (g.Count(c => c.At >= from), g.Count(c => c.At >= before && c.At < from));
            if (now >= 5 && now > 3 * earlier / 14.0 * hours / 24)
                flagged.Add(("spike", $"mission {g.Key.Id} {g.Key.Title} | every objective | {g.Where(c => c.At >= from).Select(c => c.Account).Distinct().Count()} accounts"
                    + $" | {now} completions in {hours:0.##} h vs {earlier / 14.0:0.##} a day over the 14 days before"));
        }
        var header = $"missions audit, the last {hours:0.##} h: {finished} objectives completed by {finishers} accounts";
        // the objectives of earlier rules are many: with --discord, one line with their count
        IEnumerable<string> Lines(string f)
        {
            var of = flagged.Where(x => x.Flag == f).ToList();
            if (discord && f == "rule changed")
                return of.Count > 0 ? new[] { $"{f} | {of.Count} objectives finished under another rule" } : [];
            return of.Select(x => $"{f} | {x.Line}");
        }
        var lines = AuditFlags.SelectMany(Lines);
        var counts = string.Join(", ", AuditFlags.Select(f => $"{f} {flagged.Count(x => x.Flag == f)}"));
        foreach (var line in discord ? DiscordChunks([$"**{Escaped(header)}**", .. lines.Select(l => "- " + Escaped(l)), $"**{Escaped(counts)}**"]) : [header, .. lines, counts])
            yield return line;
    }

    // ---- stuck

    /// <summary>What the stuck report knows of one open objective: the accounts that hold it, the candidates (events that have its kind, species and gender), how many each condition
    /// refused, and the values the refused candidates had.</summary>
    sealed class Stuck(MissionDef mission, Objective objective)
    {
        public readonly MissionDef Mission = mission;
        public readonly Objective Objective = objective;
        public readonly List<string> Holders = [];
        public int Candidates;
        public readonly Dictionary<Check, int> Refused = [];
        public readonly Dictionary<Check, Dictionary<string, int>> Values = [];
    }

    /// <summary>Two rules are the same objective when their words are, whatever the order of their parts (`;`-separated) and the case: an operator's entry may write them in another order.</summary>
    static bool SameRule(Rule a, Rule b) => Key(a).SequenceEqual(Key(b));

    static IEnumerable<string> Key(Rule r) => r.Text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(p => p.ToLowerInvariant()).Order(StringComparer.Ordinal);

    /// <summary>For the ordered objective `i` of an open mission: the last event that finished one of the objectives before it (they are all held), or null when one cannot be told. A harvest or a clue
    /// is the event today's replay gives it (`judged`); a spot, a place entered or a hunt started is estimated as the first such event that meets it, searched after the one before it when that
    /// is ordered and from the mission's activation otherwise (the row keeps no event for them); a hunt's event is the one stored before its first.
    /// ponytail: the first matching event, which is not the one that finished it when an earlier objective of the mission took that event; the candidates then begin a little early.</summary>
    long? FinishedBefore(Db con, MissionDef m, int i, long since, List<Recorded> events, List<(Objective Objective, long At)> judged)
    {
        IEnumerable<(long Id, Arrival Arrival, Hand Hand)> Entered(long from) => con.Rows("SELECT id, body, picked, hand FROM events WHERE account_id = $a AND event = 101 AND id > ? ORDER BY id", from)
            .Select(r => (Id: (long)r[0], Arrival: ArrivalOf(con, (long)r[0], Parse(r[1])), Hand: HandOf(r[2], r[3]))).Where(e => e.Arrival is not null).Select(e => (e.Id, Arrival: e.Arrival!, e.Hand));
        var floor = since;
        foreach (var p in Before(m, i))
        {
            var from = p.Rule.Ordered ? floor : since;  // one that is not ordered may have been finished before an earlier one
            long? at = p.Rule.Kind switch
            {
                Kind.Harvest or Kind.Track => judged.Where(x => x.Objective.Id == p.Id).Select(x => (long?)x.At).FirstOrDefault(),
                Kind.Spot => events.FirstOrDefault(e => e.Kind == Kind.Spot && e.Id > from && Counts(p.Rule, e.Hand) && e.Meets(p.Rule, since))?.Id,
                Kind.Arrive => Entered(from).Where(e => ArrivesAt(p.Rule, e.Arrival) && Counts(p.Rule, e.Hand)).Select(e => (long?)e.Id).FirstOrDefault(),
                Kind.Start => new[]  // the hunt that started at the lodge, or the lodge entered in a hunt, whichever came first
                {
                    LodgeHunts(con, from).Where(x => StartsAt(p.Rule, x.Lodge) && Counts(p.Rule, x.Hand)).Select(x => (long?)x.At).FirstOrDefault(),
                    Entered(from).Where(e => StartedBy(p.Rule, e.Arrival) && Counts(p.Rule, e.Hand)).Select(e => (long?)e.Id).FirstOrDefault(),
                }.Min(),
                _ => null,
            };
            if (at is not { } last)
                return null;
            floor = Math.Max(floor, last);
        }
        return floor;
    }

    /// <summary>What a kill had where a condition looked, for the stuck report: the weapon, the ammunition, a species or a reserve by name, the other ids and numbers as they are.</summary>
    string Seen(Test t, Kill k, long after, Rule rule)
    {
        var (hits, e12) = (k.Hits.Value, k.E12);
        var (first, last) = (hits.FirstOrDefault(), hits.LastOrDefault());
        static string Id(double? v) => v is { } x ? ((long)x).ToString(CultureInfo.InvariantCulture) : "none";
        string Named(Dictionary<long, JsonObject> from, long? id) => id is { } i ? from.TryGetValue(i, out var o) && Py.IsStr(o["name"]) ? (string)o["name"]! : $"#{i}" : "none";
        return t.Check switch
        {
            Check.Weapon => Named(items, (long?)NumOf(last, "weapon_id")),
            Check.Ammo or Check.NotAmmo => Named(items, (long?)NumOf(last, "ammunition_id")),
            Check.State or Check.NotState => Id(NumOf(last, "animal_state")),
            Check.FirstState => Id(NumOf(first, "animal_state")),
            Check.Pose => Id(NumOf(last, "pose") % 16),
            Check.Stand => Id(NumOf(last, "location")),
            Check.Scope or Check.NoScope => Id(NumOf(last, "scope_id")),
            Check.Reserve => k.Reserve is { } r ? reserves.GetValueOrDefault(r) ?? $"#{r}" : "none",
            Check.Place => "elsewhere",
            Check.Coat or Check.NotCoat => Id(NumOf(k.E7, "texture")),
            Check.Clue => t.Min > 1 && ClueIs(t, e12, k.E7) ? $"{k.Clues.Value.Count(c => c.Id > after && ClueIs(t, c.Body, k.E7))} of {t.Min} clues" : ClueKindOf(e12, AnimalOf(k.E7, k.E7["species"]).Species)?.ToString() ?? "unknown",
            Check.Within or Check.Each or Check.SameShot or Check.Different => $"{Sequenced(t, k, after, rule).Count} of {t.Min}",
            Check.Named => t.Ids is not null ? Id(NumOf(k.E7, "population")) : double.IsInfinity(t.Min) ? Id(NumOf(k.E7, "special")) : "away from the place",
            Check.Permitted => "not permitted",
            Check.OneShot => $"{hits.Count} shots",
            Check.Organ or Check.OrganOnly or Check.OrganAvoid => Id(NumOf(last, "organ2")),
            _ => Measured(t, k) is { } v ? v.ToString("0", CultureInfo.InvariantCulture) : "none",
        };
    }

    /// <summary>The operator's report of objectives players attempt and nobody completes, read only (no transaction, no lock: it runs in the live container). For every harvest, spot or
    /// clue objective the server understands that is open (and, when ordered, next in line) on an active mission of an account (or `only`) that played in the last `days` days, the
    /// candidates are the events of those days that have the objective's kind, species and gender and that could have finished it: after the mission was activated (a single-hunt mission
    /// forgets its progress when a hunt starts: an event of an earlier hunt counts only when a condition refused it), for an ordered one after the event that finished the one before it, and not one that today's rules give to another objective (<see cref="JudgeMission"/>'s
    /// replay: an event finishes one). Each candidate is judged by the objective's own conditions (<see cref="Meets(Test, Kill, long, Rule)"/>, the test the replay is made of), which counts how
    /// many each refused. An objective is listed with at least
    /// `minCandidates` candidates and no completion (finished by any account here, a restore not counted), or when one condition refused at least `minShare` percent of at least `minSample`
    /// candidates; most candidates first, each with its open accounts, its completions, the refused conditions and the values the most refusing one saw most often.
    /// `discord`: Markdown messages of at most 2000 characters separated by a line `---8<---`.</summary>
    // Reading the report: an objective some players completed is still listed, with the count, for the operator to weigh (a rule can be too strict for most and still pass for a few).
    // It cannot tell a spotted animal that finished one spotting objective from a refused attempt at another spotting objective of the same animal, so such pairs can be listed without
    // a fault. `no condition refused` means a bug, or an event the start's re-check has not reached yet: let the start passes finish before looking for the bug.
    public IEnumerable<string> StuckMissions(double days, long? only = null, bool discord = false, int minCandidates = 5, int minSample = 10, double minShare = 90)
    {
        if (missions.Count == 0)
        {
            yield return "no missions: no catalogue file, or a local server";
            yield break;
        }
        var from = Clock() - days * 86400;
        List<long> accounts;
        using (var all = Store.Open())
            accounts = all.Rows("SELECT id FROM accounts ORDER BY id").Select(r => (long)r[0]).ToList();
        var completed = new Dictionary<(long Mission, long Objective), int>();
        var open = new Dictionary<(long Mission, long Objective), Stuck>();
        var holders = new HashSet<long>();
        foreach (var account in accounts)
        {
            using var con = Con(account);  // no transaction: it would hold the live server's write lock
            if (con.Scalar("SELECT 1 FROM mission_prefs WHERE account_id = $a") is null)
                continue;
            var (rows, marks, latestHunt) = (MissionRows(con), Marks(con), LatestHunt(con));
            var played = (only is null || only == account) && con.Scalar("SELECT 1 FROM events WHERE account_id = $a AND event IN (3, 11, 12) AND ts >= ?", from) is not null;
            var handle = new Lazy<string>(() => Store.HandleOf(account) ?? account.ToString());
            var events = new Lazy<List<Recorded>>(() => RecordedOf(con, 0, spots: true));
            var hunts = new Lazy<List<long>>(() => [.. con.Rows("SELECT COALESCE(first_event, 0) FROM expeditions WHERE account_id = $a ORDER BY id").Select(r => (long)r[0])]);
            foreach (var (id, (state, done)) in rows)
            {
                if (!missions.TryGetValue(id, out var m) || marks[id].Restored)
                    continue;
                var (mark, held) = (marks[id], HeldOf(m, state, done));
                var kept = mark.KeptIds;
                foreach (var o in m.Objectives.Where(o => held.Contains(o.Id) && !kept.Contains(o.Id)))
                    completed[(id, o.Id)] = completed.GetValueOrDefault((id, o.Id)) + 1;
                if (state != 2 || !played)
                    continue;
                // what today's rules make of the events the mission holds: the event that finished each objective it holds, and what an open one would finish now
                var judged = new Lazy<List<(Objective Objective, long At)>>(() => JudgeMission(m, state, done, mark, events, hunts).Met);
                for (var i = 0; i < m.Objectives.Length; i++)
                {
                    var (o, rule) = (m.Objectives[i], m.Objectives[i].Rule);
                    if (held.Contains(o.Id) || rule.Unknown || rule.Kind is not (Kind.Harvest or Kind.Spot or Kind.Track) || (rule.Ordered && Before(m, i).Any(p => !held.Contains(p.Id)))
                        || m.Objectives[..i].Any(p => SameRule(p.Rule, rule) && !held.Contains(p.Id)))  // an equal one before it that is open takes the event first
                        continue;
                    var since = mark.Since ?? mark.Seen;  // a row of before schema 30 has no activation event: the last one its progress is not owed from
                    var floor = since;
                    if (rule.Ordered)
                    {
                        if (FinishedBefore(con, m, i, since, events.Value, judged.Value) is not { } last)
                            continue;  // an event that finished one before it is not told: the candidates would begin too early
                        floor = last;
                    }
                    if (!open.TryGetValue((id, o.Id), out var s))
                        open[(id, o.Id)] = s = new(m, o);
                    s.Holders.Add(handle.Value);
                    holders.Add(account);
                    // the events that could have finished it: after the mission's activation (a single-hunt mission: an earlier hunt's event only when a condition refused it), when ordered after the one before it finished, and none that
                    // another objective took (an event finishes one objective); the one an open objective is met by now stays: that is the bug the report shows as "no condition refused"
                    var taken = judged.Value.Where(x => x.Objective.Id != o.Id).Select(x => x.At).ToHashSet();
                    var tests = rule.Tests ?? [];
                    foreach (var e in events.Value.Where(e => e.Id > floor && !taken.Contains(e.Id) && Counts(rule, e.Hand) && e.Ts >= from && e.Kind == rule.Kind && (rule.Species is null || rule.Species == e.Species) && (rule.Gender is null || rule.Gender == e.Gender)  // a pick is the picker's, never a candidate for the shooter's objective (#2000), and an event of a session none for a single-player mission's
                                                              && tests.Where(t => t.Check == Check.Species).All(t => Meets(t, e.Kill, since))))  // a title naming several species: the species is part of the kind
                    {
                        var refused = tests.Where(t => t.Check != Check.Species && !Meets(t, e.Kill, since, rule)).DistinctBy(t => t.Check).ToList();
                        if (refused.Count == 0 && m.SingleExpedition && e.Id <= latestHunt)
                            continue;  // a single-hunt mission forgets its progress when a hunt starts: what met everything in an earlier hunt was progress, not a refused attempt
                        s.Candidates++;
                        foreach (var t in refused)
                        {
                            s.Refused[t.Check] = s.Refused.GetValueOrDefault(t.Check) + 1;
                            var values = s.Values.TryGetValue(t.Check, out var v) ? v : s.Values[t.Check] = [];
                            var seen = Seen(t, e.Kill, since, rule);
                            values[seen] = values.GetValueOrDefault(seen) + 1;
                        }
                    }
                }
            }
        }
        var listed = open.Values.Where(s => s.Candidates > 0).Select(s => (S: s, Done: completed.GetValueOrDefault((s.Mission.Id, s.Objective.Id)), Top: s.Refused.OrderByDescending(r => r.Value).FirstOrDefault()))
            .Where(x => x.S.Candidates >= minCandidates && x.Done == 0 || x.S.Candidates >= minSample && x.Top.Value * 100.0 >= minShare * x.S.Candidates)
            .OrderByDescending(x => x.S.Candidates).ThenBy(x => x.S.Mission.Id).ThenBy(x => x.S.Objective.Id).ToList();
        var header = $"missions stuck, the last {days:0.##} days: {listed.Count} objectives listed of {open.Values.Count(s => s.Candidates > 0)} with candidates among {open.Count} open on {holders.Count} accounts";
        var lines = listed.Select(x =>
        {
            var (s, done, top) = x;
            var refused = s.Refused.Count == 0 ? "no condition refused" : string.Join(", ", s.Refused.OrderByDescending(r => r.Value).Select(r => $"{r.Key} {r.Value}/{s.Candidates}"));
            var seen = top.Value == 0 ? "" : $" | {top.Key}: " + string.Join(", ", s.Values[top.Key].OrderByDescending(v => v.Value).Take(3).Select(v => $"{v.Key} ({v.Value})"));
            var who = string.Join(", ", s.Holders.Take(5)) + (s.Holders.Count > 5 ? $" and {s.Holders.Count - 5} more" : "");
            return $"mission {s.Mission.Id} {s.Mission.Title} | {s.Objective.Title} | {s.Candidates} candidates, {done} completed | open for {s.Holders.Count} accounts: {who} | {refused}{seen}";
        });
        foreach (var line in discord ? DiscordChunks([$"**{Escaped(header)}**", .. lines.Select(l => "- " + Escaped(l))]) : [header, .. lines])
            yield return line;
    }

    static readonly Regex Markdown = new(@"[\\*_~`]", RegexOptions.CultureInvariant);

    static string Escaped(string text) => Markdown.Replace(text, @"\$0");

    /// <summary>Whole lines in messages of at most 2000 characters (Discord's limit; a longer line is cut), separated by a line `---8<---`.</summary>
    static IEnumerable<string> DiscordChunks(IEnumerable<string> lines)
    {
        var (chunk, size) = (new List<string>(), -1);
        foreach (var line in lines.Select(l => l.Length > 2000 ? l[..2000] : l))
        {
            if (chunk.Count > 0 && size + 1 + line.Length > 2000)
            {
                yield return string.Join('\n', chunk);
                yield return "---8<---";
                (chunk, size) = ([], -1);
            }
            chunk.Add(line);
            size += 1 + line.Length;
        }
        yield return string.Join('\n', chunk);
    }
}
