// Daily missions on a community server (docs/server.md, "Daily missions"): the day's mission is picked from the facts file's templates by the date, the same for
// everyone; the account's streak is one JSON row of `daily_missions`; the objectives are the missions' (Missions.cs), and a completed day pays, tells the game
// (update 17) and adds a day to the statistics.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    sealed record Daily(Facts.DailyTemplate Template, MissionDef Def);

    const string DailyPath = "Daily_Mission_get_daily_missions_calendar.json";
    const string DateFormat = "yyyy-MM-dd";
    const string DailyRewardSummary = "Reward for Daily Mission";
    const int CalendarDays = 7, MaxBonusCycles = 10, ProtectionDays = 14, ResumeDays = 14;

    /// <summary>The longest streak a restored backup's `streak_larger` may claim (ten years of days). It is the day a Resume Streak card goes on at and a backup cannot be checked, so the value is kept inside what the calendar,
    /// the website's `int` fields and the reward (which stops growing at day 160) take; a real streak is far shorter.</summary>
    const double MaxStreakDays = 3650;

    /// <summary>The catalogue's Resume Streak card (store item 1051): a copy is one row of `items`, used up by <see cref="DailyResume"/>.</summary>
    internal const long ResumeItem = 1051;

    readonly List<Daily> dailies = [];

    static DateOnly DayOf(double now) => DateOnly.FromDateTime(DateTime.UnixEpoch.AddSeconds(now));

    static DateOnly DateOf(JsonObject state) => DateOnly.ParseExact(Py.Str(state["date"]), DateFormat, CultureInfo.InvariantCulture);

    /// <summary>The facts file's templates as missions whose objectives are read by the same rules as the catalogue's (their ids are 1, 2, ... in order). A template
    /// with an objective that is no harvest, spot or clue, or that names no species of the catalogue, would never complete or accept any animal: it is left out and logged.</summary>
    // Known limit: a daily mission is not reset by a new hunt, so an objective that says `in the same hunt` (template 381) counts in either order and from any hunt of the day, less strictly than its text says.
    void LoadDailyMissions(Func<string, Rule> ruleOf)
    {
        if (facts.DailyCycle.Length == 0)
            return;
        List<long> skipped = [];
        foreach (var t in facts.DailyTemplates)
        {
            var objectives = t.Objectives.Select((title, i) => new Objective(i + 1, title, ruleOf(title))).ToArray();
            if (objectives.Length > 0 && objectives.All(o => o.Rule.Kind is Kind.Harvest or Kind.Spot or Kind.Track && o.Rule.Species is not null))
                dailies.Add(new(t, new MissionDef(t.Id, t.Title, false, [], 0, 0, objectives)));
            else
                skipped.Add(t.Id);
        }
        if (skipped.Count > 0)
            Console.WriteLine($"daily missions: templates {string.Join(", ", skipped)} are left out: an objective is no harvest, spot or clue, or names no species of the catalogue");
    }

    /// <summary>The difficulty of the streak's day (0 is the first), by the cycle.</summary>
    Facts.DailyDifficulty DifficultyAt(long day) => facts.DailyDifficulties.Single(d => d.Id == facts.DailyCycle[day % facts.DailyCycle.Length]);

    /// <summary>The gm$ of the streak's day: the difficulty's reward, 10 % more for each completed cycle, up to 10 cycles.</summary>
    long DailyReward(long day) => DifficultyAt(day).Reward * (10 + Math.Min(day / facts.DailyCycle.Length, MaxBonusCycles)) / 10;

    /// <summary>Is the calendar day `today` (UTC) a whole day inside the event's window: from the first midnight at or after its start to the last midnight at or before its end (Christmas, 2026-12-20 13:00 to 2027-01-10 23:00: the
    /// 21st to the 9th). A day that the window cuts is never an event day, so an event template is never on offer outside the event's whole days; a day already finished on one keeps it until the date changes, even when the operator cut the event short (<see cref="DailyState"/>'s keep rule).</summary>
    bool EventDay(string name, DateOnly today) =>
        Seasonal is { } e && e.Name == name && today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) is var begin && begin >= e.Start && begin.AddDays(1) <= e.End;

    /// <summary>The event whose daily templates are offered on `today`: the server's seasonal event on a day it runs, for every account (the player's "Play seasonal events" does not matter here); else null.</summary>
    string? EventDailies(DateOnly today) => Seasonal is { } e && EventDay(e.Name, today) ? e.Name : null;

    /// <summary>The account's pool of a difficulty on `today`: while an event runs, its templates alone (#2027); else, or when it has none of that difficulty for the account, the year-round ones. A template that `needs_content` is in only for an
    /// account with a game that has the event's content and that plays events (without the switch the event's animals do not spawn, <see cref="PlaysEvent"/>). No template is in it whose coat the game's content version does not show (<see cref="Facts.NeededVersion"/>).</summary>
    // The content is what the newest launch reported: an account that reads its daily before that launch has reported gets a template without event content, and the pick stays for the day
    // (so two players can differ on an event day).
    List<Daily> DailyPool(Db con, DateOnly today, long difficulty)
    {
        var configured = Seasonal;
        var running = dailies.Any(d => d.Template.Event is not null) && configured is not null && EventDay(configured.Name, today) ? configured.Name : null;
        var content = running is not null && PlaysEvent(configured, con.Account!.Value) && AccountHasSpeciesContent(con.Account!.Value);
        int? version = null;  // asked only when a template names a coat that needs one
        bool Showable(Daily d) => d.Def.Objectives.All(o => o.Rule.Tests?.All(t => t.Check != Check.Coat
            || t.Ids!.Any(c => facts.NeededVersion(o.Rule.Species!.Value, c) is var needed && (needed == 0 || (version ??= NewestContentVersion(con.Account!.Value)) == 0 || needed <= version))) != false);
        var inDifficulty = dailies.Where(d => d.Template.Difficulty == difficulty && Showable(d)).ToList();
        var pool = running is null ? [] : inDifficulty.Where(d => d.Template.Event == running && (content || !d.Template.NeedsContent)).ToList();
        return pool.Count > 0 ? pool : [.. inDifficulty.Where(d => d.Template.Event is null)];
    }

    /// <summary>The mission of a date and difficulty: the templates of the account's pool of the difficulty on `today` (<see cref="DailyPool"/>) in the file's order, one per day in turn; null when it has none.</summary>
    Daily? DailyOf(Db con, DateOnly today, DateOnly date, long difficulty)
    {
        var pool = DailyPool(con, today, difficulty);
        return pool.Count == 0 ? null : pool[date.DayNumber % pool.Count];
    }

    /// <summary>The template the state's `mission` names; null when there is none.</summary>
    Daily? MissionOf(JsonObject state) => state["mission"] is { } id ? dailies.FirstOrDefault(d => d.Template.Id == Py.L(id)) : null;

    /// <summary>A new account's row, or a restored one's: `is_frozen` and `broken_streak_info` of the saved calendar (`extras`) as they were. A streak's length is not in a backup, so a running one starts
    /// at the first day; a frozen one, and a row without a saved calendar, is frozen here only until <see cref="DailyState"/> starts a streak (a broken one it had is kept resumable). `days` are the days already counted here (a restore keeps them).</summary>
    static JsonObject NewDaily(Db con, DateOnly today, JsonObject? kept)
    {
        var saved = con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = ?", DailyPath) is string text ? JsonNode.Parse(text) as JsonObject : null;
        var info = saved?["broken_streak_info"] as JsonObject;
        var frozen = saved is null || Py.Truthy(saved["is_frozen"]);
        var larger = Py.IsNum(info?["streak_larger"]) ? (long)Math.Clamp(Py.D(info!["streak_larger"]), 0, MaxStreakDays) : 0;
        var row = new JsonObject
        {
            ["frozen"] = frozen, ["day"] = 0, ["date"] = today.ToString(DateFormat), ["done"] = false, ["objectives"] = new JsonArray(),
            ["has_broken"] = Py.Truthy(info?["has_broken_streak"]) && larger > 0, ["larger"] = larger,  // a streak of no days is not one to resume
            ["days"] = kept?["days"]?.DeepClone() ?? new JsonObject(),
            ["hard"] = 0, ["hard_paid"] = kept?["hard_paid"]?.DeepClone(),
        };
        if (kept?["events"] is JsonObject counted)
            row["events"] = counted.DeepClone();
        return row;
    }

    /// <summary>The daily mission's counts (<see cref="Tally"/>), kept in the row's `counts` with the date and template they are of: another day's or mission's count nothing (a server before them keeps the key whatever follows).</summary>
    static JsonObject DailyCounts(JsonObject s) =>
        s["counts"] is JsonObject c && Py.Str(c["date"]) == Py.Str(s["date"]) && s["mission"] is { } mission && Py.L(c["mission"]) == Py.L(mission) ? (JsonObject)c["of"]!.DeepClone() : new JsonObject();

    static void SetDailyCounts(JsonObject s, JsonObject counts)
    {
        if (counts.Count == 0)
            s.Remove("counts");
        else
            s["counts"] = new JsonObject { ["date"] = s["date"]!.DeepClone(), ["mission"] = s["mission"]!.DeepClone(), ["of"] = counts };
    }

    static void SaveDaily(Db con, JsonObject state) =>
        con.Exec("INSERT INTO daily_missions (account_id, body) VALUES ($a, ?1) ON CONFLICT (account_id) DO UPDATE SET body = ?1", Py.Dumps(state));

    /// <summary>The first date a missed day is protected again: 14 days after the account's last protected day; null when it never had one (the protection is ready).</summary>
    static DateOnly? ProtectionFrom(JsonObject s) =>
        s["protected"] is { } p && Py.IsStr(p) ? DateOnly.ParseExact((string)p!, DateFormat, CultureInfo.InvariantCulture).AddDays(ProtectionDays) : null;

    /// <summary>The account's daily state, brought to today and saved when that changed it: `day` (the streak's day today's mission belongs to, 0 first), `date` (that day's date), `mission` (the template of the day: picked by
    /// the date when the day begins from the account's pool (the event's templates while an event runs, else the year-round ones)), `done` and the finished `objectives`, `resume` (the broken streak a Resume Streak card
    /// can still bring back, <see cref="KeepBroken"/>), `days` (the days completed here by difficulty id), `protected` and `protected_day` (the date of the last protected day and its streak day). A completed day is followed by the next one on the next date.
    /// One date missed (the last one the account read ended undone, or it read nothing on the day after a completed one) is a protected day when none was within the 14 days
    /// before it: it pays nothing and counts for nothing, and the streak goes on from the day after it. Else a day that ends without its mission completed, or a date skipped,
    /// breaks the streak, and a new one starts at once. A row without `frozen` (a restore keeps only `days` and `events`) is made again. `before`: the event being stored, which a start at it still counts.
    /// Call inside a transaction.</summary>
    // `frozen`, `has_broken` and `larger` are what a server before #2521 keeps: there a broken streak waits, frozen, for a Resume Streak card or ACTIVATE. Such a row (and a restored one) is
    // turned into a running streak at its next read here. The keys stay in the body, and the broken streak is kept under `resume`, which an older server neither reads nor overwrites.
    JsonObject DailyState(Db con, double? at = null, long? before = null)
    {
        var today = DayOf(at ?? Clock());
        var text = con.Scalar("SELECT body FROM daily_missions WHERE account_id = $a") as string;
        var kept = text is null ? null : Parse(text);
        var s = kept?["frozen"] is null ? NewDaily(con, today, kept) : kept;
        if (kept?["frozen"] is null)
            GiveBackTrophies(con, s);
        if (s["hard"] is null)  // a row from before the special rewards: the streak's Hard days count, and are not paid afterwards
            s["hard"] = HardAtStart(con, s);
        if (s["resume"] is JsonObject old && DateOnly.ParseExact(Py.Str(old["until"]), DateFormat, CultureInfo.InvariantCulture) < today)
            s.Remove("resume");
        if (!Py.Truthy(s["frozen"]) && DateOf(s) is var date && date < today)
        {
            if (s["since"] is not null)  // the hunt the account started in is still unjudged: its events of the date that is over count for it (<see cref="DailyJudge"/>)
                DailyJudge(con, s, Pending(con));
            var done = Py.Truthy(s["done"]);
            var day = Py.L(s["day"]);
            var missed = today.DayNumber - date.DayNumber - (done ? 1 : 0);  // the dates since the last one the account read that no mission of a streak was done on
            var length = day + (done ? 1 : 0);
            var yesterday = today.AddDays(-1);
            if (missed == 0)
            {
                s["day"] = day + 1;
                s["date"] = today.ToString(DateFormat);
            }
            else if (missed == 1 && length > 0 && (ProtectionFrom(s) is not { } again || again <= yesterday))
            {
                var protectedDay = day + (yesterday.DayNumber - date.DayNumber);  // the streak day of the missed date: it went by as a day of the streak, unpaid
                s["protected"] = yesterday.ToString(DateFormat);
                s["protected_day"] = protectedDay;
                s["day"] = protectedDay + 1;
                s["date"] = today.ToString(DateFormat);
            }
            else
            {
                if (length > 0)
                {
                    s["has_broken"] = true;
                    s["larger"] = length;
                }
                s["frozen"] = true;
                s["day"] = 0;
            }
            s["mission"] = null;
            s["done"] = false;
            s["objectives"] = new JsonArray();
            s.Remove("since");
            s.Remove("from");
            s.Remove("counts");
        }
        if (Py.Truthy(s["frozen"]))  // a new streak, a broken one, a restored one: a streak starts by itself today
        {
            if (Py.Truthy(s["has_broken"]))
                KeepBroken(s, today);
            if (DateOf(s) != today)
                s["mission"] = null;  // a row an older server froze shows the mission of the date it froze on
            StartStreak(s, today);
            var now = at ?? Clock();
            // what counts from here: this first contact, plus the hunt that is running now (its first event on; a hunt whose heartbeats stopped is over, as everywhere else) and its events of today at its next event (<see cref="DailyAdvance"/>)
            var hunt = con.Rows("SELECT COALESCE(first_event, 0), end_ts IS NULL AND COALESCE(last_seen, start_ts) >= ? FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1", SilenceCut(now, HEARTBEAT_TIMEOUT)).FirstOrDefault();
            var running = hunt is not null && Py.L(Py.FromSql(hunt[1])) == 1;
            s["from"] = running ? Py.L(Py.FromSql(hunt![0])) : (long)con.Scalar("SELECT COALESCE(MAX(id), 0) FROM events WHERE account_id = $a AND id < ?", before ?? long.MaxValue)!;
            if (running)
                s["since"] = s["from"]!.DeepClone();
        }
        var shown = MissionOf(s);
        // an event's template is never kept outside the event's whole days, nor a year-round one on an event day that has the difficulty's event pool; a day finished on it keeps it, so the page shows the day done
        if (shown is null || !Py.Truthy(s["done"]) && (shown.Template.Event is { } ev ? !EventDay(ev, today) : DailyPool(con, today, shown.Template.Difficulty).Any(d => d.Template.Event is not null)))
        {
            if (shown is not null)
            {
                s["objectives"] = new JsonArray();  // the objectives done belong to the template that goes
                s.Remove("counts");
            }
            s["mission"] = DailyOf(con, today, DateOf(s), DifficultyAt(Py.L(s["day"])).Id)?.Template.Id;
        }
        if (Py.Dumps(s) != text)
            SaveDaily(con, s);
        return s;
    }

    /// <summary>Today's daily mission meets an event (<see cref="Advance"/>): an objective of the kind that `meets` accepts is finished (a count of clues and a sequence of harvests add up those
    /// since the day began); the last one completes the day: its gm$ are paid (update 15 and a wallet row), the game is told (update 17) and the day is counted.</summary>
    void DailyAdvance(Db con, Kind kind, Func<Rule, long, bool> meets, Action<JsonObject> now, long eventId, Recorded? read = null)
    {
        if (dailies.Count == 0)
            return;
        var s = DailyState(con, before: eventId);  // an account that starts at this event counts it
        if (Py.Truthy(s["done"]) || MissionOf(s) is not { } d)
            return;
        if (s["since"] is not null)  // an account that started by itself in a running hunt: the hunt's events of today, this one included, are judged now
        {
            DailyJudge(con, s, now);
            return;
        }
        var finished = Ids(s["objectives"]).ToList();
        // a clue count and a sequence of harvests look back to the day's start; the day an account started by itself, to its first contact (or its running hunt's start) only
        var from = kind is Kind.Track or Kind.Harvest ? Math.Max(DayStartEvent(con, s), s["from"] is { } first ? Py.L(first) : 0) : 0;
        var met = Meet(d.Def, finished, kind, meets, from).Count > 0;
        var counts = DailyCounts(s);
        var counted = read is not null && CountInto(counts, d.Def, finished, read, from, () => LatestHunt(con));
        if (counted)
            SetDailyCounts(s, counts);
        if (met)
        {
            DailyFinish(con, s, d, finished, now);
            con.Counted?.Add(new JsonObject { ["daily"] = d.Template.Id, ["done"] = Py.Truthy(s["done"]) });
        }
        else if (counted)
            SaveDaily(con, s);
    }

    /// <summary>A daily mission with a counted objective is counted again from the day's stored events: one of them started or stopped counting. Nothing is finished.</summary>
    void DailyRecount(Db con)
    {
        if (dailies.Count == 0 || con.Scalar("SELECT body FROM daily_missions WHERE account_id = $a") is not string text)
            return;
        var s = Parse(text).AsObject();
        if (Recount(con, s))
            SaveDaily(con, s);
    }

    /// <summary>The counts of the row's mission taken from the day's stored events; true when the row changed (not saved here).</summary>
    bool Recount(Db con, JsonObject s)
    {
        // a row with `since` has its day judged, and counted, at its next event (<see cref="DailyJudge"/>)
        if (Py.Truthy(s["frozen"]) || Py.Truthy(s["done"]) || s["since"] is not null || MissionOf(s) is not { } d || !d.Def.Objectives.Any(o => CountOf(o.Rule) is not null))
            return false;
        var from = Math.Max(DayStartEvent(con, s), s["from"] is { } first ? Py.L(first) : 0);
        var (begun, hunt) = (BeginOf(s), LatestHunt(con));
        var seen = RecordedOf(con, from, spots: true).Where(e => e.Ts >= begun && e.Ts < begun + 86400).ToList();
        var counts = CountsFrom(d.Def, Ids(s["objectives"]).ToList(), from, hunt, kind => Enumerable.Reverse(seen).Where(e => e.Kind == kind));
        if (Py.Dumps(counts) == Py.Dumps(DailyCounts(s)))
            return false;
        SetDailyCounts(s, counts);
        return true;
    }

    /// <summary>The last event stored before the row's day began (0 before any).</summary>
    static long DayStartEvent(Db con, JsonObject s) => (long)con.Scalar("SELECT COALESCE(MAX(id), 0) FROM events WHERE account_id = $a AND ts < ?", BeginOf(s))!;

    static double BeginOf(JsonObject s) => (DateOf(s).DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0;

    static Action<JsonObject> Pending(Db con) => u => con.Exec("INSERT INTO pending (account_id, body) VALUES ($a, ?)", Py.Dumps(u));

    /// <summary>The row's `since` (the first event of the hunt that was running when the account started by itself) is judged: the harvests, spots and clues stored since, of the row's own day, are
    /// replayed on its mission, and the day is completed when they finish it. Run at the hunt's next event, when the hunt ends (<see cref="DailyHuntEnded"/>) and when the date changes under it
    /// (<see cref="DailyState"/>); `since` is dropped here, so a day is judged and paid once.</summary>
    void DailyJudge(Db con, JsonObject s, Action<JsonObject> now)
    {
        if (Py.Truthy(s["done"]) || MissionOf(s) is not { } d)
            return;
        var (begun, since) = (BeginOf(s), Py.L(s["since"]));
        var finished = Ids(s["objectives"]).ToList();
        var count = finished.Count;
        var from = Math.Max(DayStartEvent(con, s), s["from"] is { } first ? Py.L(first) : 0);
        s.Remove("since");
        var seen = RecordedOf(con, since, spots: true).Where(h => h.Ts >= begun && h.Ts < begun + 86400 && h.Kind is Kind.Harvest or Kind.Spot or Kind.Track).ToList();  // a harvest picked up counts, as it does live (Counts: the daily mission's rules are no mission's)
        var replayed = Replay(d.Def, finished, seen, from);
        finished.AddRange(replayed.Select(m => m.Objective.Id));
        SetDailyCounts(s, CountsFrom(d.Def, finished, from, LatestHunt(con), kind => Enumerable.Reverse(seen).Where(e => e.Kind == kind)));
        if (finished.Count == count)
            SaveDaily(con, s);
        else
            DailyFinish(con, s, d, finished, now, EventTime(con, replayed.Max(m => m.At)));  // paid by the time of the harvest that finished the day, not of the judging (a date change or a hunt's end, hours later)
    }

    /// <summary>A hunt ended (closed by the game, or at its last heartbeat when they stopped): an account that started by itself in it has the hunt judged now, whatever else happens that day.
    /// A row without `since` is left as it is: this is no first contact of the account. Call inside the transaction that closes the hunt.</summary>
    void DailyHuntEnded(Db con)
    {
        if (dailies.Count > 0 && con.Scalar("SELECT body FROM daily_missions WHERE account_id = $a AND json_extract(body, '$.since') IS NOT NULL") is string text)
            DailyJudge(con, Parse(text), Pending(con));
    }

    /// <summary>`finished` objectives of the row's mission are stored; when they are all, the day is completed: its gm$ are paid (update 15 and a wallet row), the game is told (update 17) and the day is counted.</summary>
    // Update 17 only makes the client count the day for its achievements; the original showed the player nothing for it, and no saved reply shows a completed daily mission.
    void DailyFinish(Db con, JsonObject s, Daily d, List<long> finished, Action<JsonObject> now, double? paidAt = null)
    {
        var day = Py.L(s["day"]);
        var difficulty = DifficultyAt(day);
        s["objectives"] = List(finished);
        if (d.Def.Objectives.All(o => finished.Contains(o.Id)))
        {
            s["done"] = true;
            s.Remove("counts");
            var days = (JsonObject)s["days"]!;
            var key = difficulty.Id.ToString();
            days[key] = Py.IsNum(days[key]) ? Py.L(days[key]) + 1 : 1;
            if (PayMission(con, "gm", DailyReward(day), DailyRewardSummary, paidAt ?? Clock(), Pays.Daily) is { } balance)
                now(new JsonObject { ["amount"] = balance, ["type"] = "gm", ["update"] = 15 });
            now(new JsonObject { ["update"] = 17, ["mission_id"] = d.Template.Id, ["difficulty_id"] = difficulty.Id });
            Toast(con, lang => MissionTexts.DailyDone(lang, Texts.Text(lang, $"d{d.Template.Id}.title", d.Template.Title)));
            CountForEvent(con, s, paidAt ?? Clock());
            GiveSpecialReward(con, s, day, now);
        }
        SaveDaily(con, s);
    }

    /// <summary>A day completed at `at` (Unix seconds) counts for the event that runs then (`daily_missions.event_trophies` of the facts), in the row's `events` (event name to days). The day that makes `count` gives the event's daily trophy,
    /// a `Trophy/list` row, once: from `count` days on it is given when the account has no trophy of that name (a restore or a revoked claim clears the trophies, and the count stays: <see cref="GiveBackTrophies"/> gives it back; a plain archive claim puts the trophy back itself). Every account is counted, whatever its "Play seasonal events" says (#2027).
    /// Call inside the transaction that saves the row.</summary>
    void CountForEvent(Db con, JsonObject s, double at)
    {
        if (Seasonal is not { } e || !e.Running(at) || !facts.DailyTrophies.TryGetValue(e.Name, out var trophy))
            return;
        var counts = s["events"] as JsonObject ?? (JsonObject)(s["events"] = new JsonObject())!;
        var days = Py.IsNum(counts[e.Name]) ? Py.L(counts[e.Name]) + 1 : 1;
        counts[e.Name] = days;
        GiveBackTrophies(con, s);
    }

    /// <summary>The event daily trophies the row's `events` counts have reached and the account does not hold are given (after a restore or a revoked claim cleared the trophies; the counts stay), also after the event ended.</summary>
    void GiveBackTrophies(Db con, JsonObject s)
    {
        if (s["events"] is not JsonObject counts)
            return;
        foreach (var (name, trophy) in facts.DailyTrophies)
            if (Py.IsNum(counts[name]) && Py.L(counts[name]) >= trophy.Count && con.Scalar("SELECT 1 FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list' AND json_extract(node, '$.name') = ?", trophy.Name) is null)
                AddEventTrophy(con, trophy.Name, trophy.Image, null);
    }

    /// <summary>The streak that just broke (`larger` days) stays resumable while a new one runs: under `resume` its `larger`, its count of Hard missions and `until`, the last date a card works (14 dates, `today` the first).
    /// One broken streak is kept: when an earlier one is still resumable, the longer of the two (the newer on a tie, with its own 14 dates), so that a short new streak that breaks does not throw away a long one.</summary>
    void KeepBroken(JsonObject s, DateOnly today)
    {
        var length = Py.L(s["larger"]);
        if (length <= 0 || s["resume"] is JsonObject old && Py.L(old["larger"]) > length)  // a row from before #1518 can hold a broken streak of no days
            return;
        var kept = new JsonObject
        {
            ["larger"] = length, ["hard"] = facts.Special is { } special ? HardDone(s, length, special.Difficulty) : 0,
            ["until"] = today.AddDays(ResumeDays - 1).ToString(DateFormat),
        };
        if (s["protected_day"] is { } shielded && Py.IsNum(shielded) && Py.L(shielded) < length)
            kept["protected_day"] = shielded.DeepClone();
        s["resume"] = kept;
    }

    /// <summary>A new streak at its first day, today, with no protected day (the date of the last one stays for the 14 days): the mission it shows stays.</summary>
    static void StartStreak(JsonObject s, DateOnly today)
    {
        s["frozen"] = false;
        s["day"] = 0;
        s["date"] = today.ToString(DateFormat);
        s["done"] = false;
        s["objectives"] = new JsonArray();
        s["has_broken"] = false;
        s["larger"] = 0;
        s["hard"] = 0;
        s.Remove("counts");
        s.Remove("protected_day");
        s.Remove("since");
        s.Remove("from");
    }

    /// <summary>Daily_Mission/activate_user_progress (the game's call): the streak is active by itself, so this only brings the row to today. True; null when the server has no daily missions.</summary>
    public bool? DailyActivate(long account)
    {
        if (dailies.Count == 0)
            return null;
        using var con = Con(account);
        con.Begin();
        DailyState(con);
        con.Commit();
        return true;
    }

    /// <summary>The Resume Streak cards the account can use (rows of `items` in the lodge, slot 0, as <see cref="DailyResume"/> takes them); inside a transaction.</summary>
    long ResumeCards(Db con) => (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = ? AND slot = 0", ResumeItem)!;

    /// <summary>The in-game page counts the Resume Streak cards from Me/me's `items` (`{<item id>: [count]}`) to show USE or BUY: the account's own rows, whatever a restored profile held.</summary>
    void OwnedResumeCards(Db con, JsonObject me)
    {
        if (dailies.Count == 0)
            return;
        if (me["items"] is not JsonObject held)
            me["items"] = held = new JsonObject();
        var owned = ResumeCards(con);
        held.Remove(ResumeItem.ToString(CultureInfo.InvariantCulture));
        if (owned > 0)
            held[ResumeItem.ToString(CultureInfo.InvariantCulture)] = new JsonArray(owned);
    }

    /// <summary>Resume Streak (the game's `Inventory/activate` of item 1051, the website's `POST /account/missions/daily/resume`): an account with a resumable broken streak uses up one card, and that streak goes on
    /// from the day after the last one it reached, with the days of the running streak added: today becomes streak day `larger` + the running streak's day, and its reward and cycle follow. Today's done flag stays, so a day is
    /// paid once. The days counted and the protection stay. False, with nothing used, without a resumable streak (<see cref="ResumeDays"/>) or a card; null when the server has no daily missions.</summary>
    public bool? DailyResume(long account)
    {
        if (dailies.Count == 0)
            return null;
        using var con = Con(account);
        con.Begin();
        var now = Clock();
        var s = DailyState(con, now);
        // a copy in the lodge only (slot 0): the game's page runs while a hunt is connected, so a running hunt does not refuse it
        var card = s["resume"] is JsonObject broken ? con.Scalar("SELECT MIN(guid) FROM items WHERE account_id = $a AND item_id = ? AND slot = 0", ResumeItem) : null;
        if (card is long guid)
        {
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = ?", guid);
            con.Exec("DELETE FROM purchases WHERE account_id = $a AND guid = ?", guid);
            if (s["since"] is not null)
                DailyJudge(con, s, Pending(con));  // the events so far count on the mission they were made on
            var (kept, ran, done) = ((JsonObject)s["resume"]!, Py.L(s["day"]), Py.Truthy(s["done"]));
            var (length, day) = (Py.L(kept["larger"]), Py.L(kept["larger"]) + ran);
            s.Remove("resume");
            s["day"] = day;
            if (s["protected_day"] is { } shielded)
                s["protected_day"] = Py.L(shielded) + length;
            else if (kept["protected_day"] is { } before)
                s["protected_day"] = before.DeepClone();
            if (done)  // what today's mission was paid as: today's card shows that, not the resumed day's difficulty and gm$ (<see cref="Calendar"/>)
                s["paid"] = new JsonObject { ["date"] = s["date"]!.DeepClone(), ["day"] = ran };
            // another difficulty is another mission; a day already done keeps the one it was done on
            if (!done && MissionOf(s)?.Template.Difficulty != DifficultyAt(day).Id)
            {
                s["mission"] = DailyOf(con, DayOf(now), DayOf(now), DifficultyAt(day).Id)?.Template.Id;
                s["objectives"] = new JsonArray();
                s.Remove("counts");
                Recount(con, s);  // what was tracked today counts for the new mission too
            }
            ResumeHardCount(con, s, Py.L(kept["hard"]), ran + (done ? 1 : 0), Pending(con));
            SaveDaily(con, s);
        }
        con.Commit();
        return card is long;
    }

    /// <summary>Inventory/activate `item_id`: the game's page uses a service item; only the Resume Streak card is one here. `{"success": true}` when it was used, else `{"success": false}`.</summary>
    public byte[] ActivateItemReply(long account, byte[] formBody) =>
        Form1(Py.ParseQs(Encoding.UTF8.GetString(formBody)), "item_id") == ResumeItem.ToString(CultureInfo.InvariantCulture) && DailyResume(account) is true
            ? Py.DumpBytes(new JsonObject { ["success"] = true }) : BUY_FAILED;

    static string EventType(Kind kind) => kind switch { Kind.Harvest => "CONFIRMKILL", Kind.Spot => "SPOT", Kind.Track => "CLUE", _ => "" };

    /// <summary>The page's objective entry: its title (<paramref name="title"/>, in the player's language) and the condition the rule stands for. The rule checks the clue's kind as a catalogue mission does; the page's condition names
    /// droppings when the English title does, else footsteps (a call or a blood trail is shown as footsteps: for the page only).</summary>
    JsonObject DailyObjective(Objective o, bool finished, string title)
    {
        var rule = o.Rule;
        var parts = new List<string>();
        if (rule.Kind == Kind.Harvest)
            parts.AddRange(["a.ethical()", "a.killedBy(e.getUserId())"]);
        if (rule.Species is { } id)
            parts.Add($"a.species() == c.species.{Py.Str(species.GetValueOrDefault(id)?["define"])}");
        if (rule.Kind == Kind.Track)
            parts.Add($"e.trackType() == c.clue.{(o.Title.Contains("droppings", StringComparison.OrdinalIgnoreCase) ? "DROPPINGS" : "FOOTSTEPS")}");
        if (rule.Gender is { } gender)  // a harvest's is written without the space before `==`, as the original does
            parts.Add($"a.gender(){(rule.Kind == Kind.Harvest ? "" : " ")}== c.gender.{(gender == 0 ? "MALE" : "FEMALE")}");
        var data = new JsonObject { ["id"] = o.Id, ["title"] = title, ["update_message"] = "", ["conditions"] = string.Join(" and ", parts) };
        if (finished)
            data["completed"] = true;
        return new JsonObject { ["objective_data"] = data, ["event_type"] = EventType(rule.Kind) };
    }

    /// <summary>Daily_Mission/get_daily_missions_calendar: `{is_frozen, mission_end, broken_streak_info, calendar}`. The calendar is the 7 days of the streak's block (the days 1 to 7, then 8 to 14
    /// and so on) with each day's difficulty and reward, `day_number` the streak day itself (a streak on its 9th day shows the days 8 to 14, today the 2nd of them); a new streak starts at day 1. `protected` is true for a day the
    /// streak's protection carried over (a missed day, unpaid). Only today's entry holds a mission. Null when the server has no daily missions (the empty reply of EmptyReplies stands).</summary>
    // The current game build's Missions page has no Daily Missions tab: its script holds the views but never shows them (#1347). Players use the website's and launcher's page; the game's
    // calendar and activate calls are still answered.
    public byte[]? DailyCalendarReply(long account, string? lang = null) => Calendar(account, lang, Clock()) is { } calendar ? Py.DumpBytes(calendar) : null;

    /// <param name="now">The second the reply is made at: the state, the end of the day and the countdown all read this one, so a read across midnight is one day's.</param>
    JsonObject? Calendar(long account, string? lang, double now)
    {
        if (dailies.Count == 0)
            return null;
        lang = MissionTexts.Code(lang);  // the request's language, read once: each text asks for it again
        using var con = Con(account);
        con.Begin();
        var s = DailyState(con, now);
        con.Commit();
        var day = Py.L(s["day"]);
        var finished = Ids(s["objectives"]);
        var protectedDay = s["protected_day"] is { } shielded && Py.IsNum(shielded) ? Py.L(shielded) : -1;
        // a day done before a Resume Streak moved the streak day shows what it was paid as
        var paidAs = Py.Truthy(s["done"]) && s["paid"] is JsonObject paid && Py.Str(paid["date"]) == Py.Str(s["date"]) ? Py.L(paid["day"]) : day;
        var calendar = new JsonArray();
        for (var number = 1; number <= CalendarDays; number++)
        {
            var index = day - day % CalendarDays + number - 1;
            var pays = index == day ? paidAs : index;
            var difficulty = DifficultyAt(pays);
            // what a mission bonus makes of it, shown as it is paid: for today (not done yet) by the bonus running now, for a day to come by the one running when that UTC day starts; a day that is past, or done today, was paid at its time
            var (reward, mark) = index > day ? Boosted(DailyReward(index), BeginOf(s) + (index - day) * 86400.0, Pays.Daily) : index == day && !Py.Truthy(s["done"]) ? Boosted(DailyReward(index), now, Pays.Daily) : (DailyReward(pays), "");
            var entry = new JsonObject
            {
                ["day_number"] = index + 1, ["today"] = index == day, ["protected"] = index == protectedDay, ["date"] = null, ["species"] = null, ["image"] = null,
                ["difficulty"] = new JsonObject
                {
                    ["id"] = difficulty.Id, ["title"] = difficulty.Title, ["alias"] = difficulty.Alias, ["mission_cooldown"] = difficulty.Cooldown, ["color"] = difficulty.Color,
                },
                ["rewards"] = new JsonArray(new JsonObject
                {
                    ["id"] = difficulty.RewardId, ["root_type"] = "difficulty", ["root_id"] = difficulty.Id, ["reward_type"] = "SILVER", ["amount"] = reward,
                    ["item_id"] = null, ["bundle_id"] = null, ["trophy_define"] = null,
                }),
                ["rewards_translations"] = new JsonArray(), ["character"] = null, ["mission"] = null, ["objectives"] = null,
            };
            if (index == day && MissionOf(s) is { } d)
            {
                var title = Texts.Text(lang, $"d{d.Template.Id}.title", d.Template.Title);
                var objectives = Py.Dumps(new JsonArray([.. d.Def.Objectives.Select(o => (JsonNode?)DailyObjective(o, finished.Contains(o.Id), Texts.Text(lang, $"d{d.Template.Id}.o{o.Id}", o.Title)))]), compact: true);
                var animal = d.Def.Objectives[0].Rule.Species is { } id ? species.GetValueOrDefault(id) : null;
                var namedReserves = d.Def.Objectives.SelectMany(o => (o.Rule.Tests ?? []).Where(t => t.Check == Check.Reserve).SelectMany(t => t.Ids!)).Distinct().Select(id => reserves.GetValueOrDefault(id)).Where(n => !string.IsNullOrEmpty(n)).ToArray();
                var name = d.Template.GiverName ?? string.Join(' ', d.Template.GiverAlias.Split('_').Select(w => w[..1] + w[1..].ToLowerInvariant()));
                entry["date"] = s["date"]!.DeepClone();
                entry["species"] = animal is null ? null : Py.Str(animal["define"]);
                entry["rewards_translations"] = new JsonArray(new JsonObject { ["text"] = $"{reward} gm${mark}" });
                entry["character"] = new JsonObject
                {
                    ["id"] = d.Template.Giver, ["name"] = name, ["alias"] = d.Template.GiverAlias, ["description"] = name, ["image"] = d.Template.GiverImage,
                };
                entry["mission"] = new JsonObject
                {
                    ["id"] = d.Template.Id, ["title"] = title, ["description"] = title + ".", ["gender"] = d.Def.Objectives[0].Rule.Gender is null or 0 ? 0 : 1, ["species"] = entry["species"]?.DeepClone(),
                    ["image"] = null, ["update_message"] = "",
                    ["reserves"] = namedReserves.Length > 0 ? string.Join(", ", namedReserves) : d.Def.Objectives[0].Rule is { Species: { } sp } first ? facts.ReserveNames(sp, first.Tests?.FirstOrDefault(t => t.Check == Check.Coat)?.Ids) : "", ["objectives"] = objectives,
                };
                entry["objectives"] = objectives;
            }
            calendar.Add(entry);
        }
        // Always the original's running state: a streak is never frozen, and the game knows no broken streak beside a running one (the website's page tells of it, `resume_until`).
        return new JsonObject
        {
            ["is_frozen"] = 0,
            ["mission_end"] = (DayOf(now).DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber + 1L) * 86400 - 1,
            ["broken_streak_info"] = new JsonObject { ["has_broken_streak"] = false, ["streak_larger"] = 0 },
            ["calendar"] = calendar,
        };
    }

    /// <summary>The website's daily missions page (GET /account/missions/daily): `today` (the streak day of today: the 7 `days` are its block and hold it, by `number`), `ends_in` (seconds until the UTC day ends), `resume_until` (the last date a Resume Streak card brings the broken streak back, null without one), `streak_longer` (true once the running streak's completed days outnumber the broken one's: the page then drops its note), `days`
    /// (`number`, `stars` the difficulty id, `gms`) and `missions` in the order of the days (`title`, `desc`, `objectives` titles, `objectives_done` (a flag for each, true once finished), `reserve`, `rewards` texts, `species` the species define or null, `gender` 0 male or 1 female, `giver` the alias of the giver in lower case or null, `done`; empty
    /// for a day without a mission). Today's mission also has `objective_counts` (<see cref="CountsOnPage"/>) while a counted objective is open. Null when the server has no daily missions.</summary>
    public JsonObject? WebDaily(long account, string? lang = null)
    {
        var now = Clock();
        if (Calendar(account, lang, now) is not { } c)
            return null;
        var days = c["calendar"]!.AsArray().OfType<JsonObject>().ToList();
        var today = days.Single(d => (bool)d["today"]!);
        var objectives = today["objectives"] is { } text ? JsonNode.Parse((string)text!)!.AsArray().OfType<JsonObject>().ToList() : [];
        JsonNode? resume = null;  // the card is offered when the catalogue has it: the page shows BUY or USE while the streak is broken
        string? ready = null;  // the date the protection is ready again, null while it is ready
        string? until = null;  // the last date the broken streak can be resumed, null without one
        var longer = false;  // the running streak is longer than that broken one
        string? special = null;  // the next item or trophy of the streak's Hard missions, a line under today's rewards
        JsonArray? far = null;  // the counts of today's mission: the website's only, never in the game's calendar
        using (var con = Con(account))
        {
            // a card `store_items` took out of the store is offered to who owns one, for USE; without one there is nothing to buy
            if (items.GetValueOrDefault(ResumeItem) is { } card && StillExists(ResumeItem) && ResumeCards(con) is var cards && (cards > 0 || !Py.Truthy(G(card, "hidden", null))))
                resume = new JsonObject { ["id"] = ResumeItem, ["name"] = ItemTexts.ShownName(card) ?? Py.Str(card["name"]), ["owned"] = cards };
            if (con.Scalar("SELECT body FROM daily_missions WHERE account_id = $a") is string body)
            {
                var row = Parse(body);
                if (ProtectionFrom(row) is { } again && again > DayOf(now))
                    ready = again.ToString(DateFormat);
                special = NextSpecialReward(row, MissionTexts.Code(lang));
                if (row["resume"] is JsonObject kept)
                    (until, longer) = (Py.Str(kept["until"]), Py.L(row["day"]) + (Py.Truthy(row["done"]) ? 1 : 0) > Py.L(kept["larger"]));
                if (MissionOf(row) is { } d && Py.Str(row["date"]) == Py.Str(today["date"]))
                    far = CountsOnPage(d.Def, Ids(row["objectives"]).ToList(), DailyCounts(row), LatestHunt(con), now);
            }
        }
        var reply = new JsonObject
        {
            ["resume"] = resume, ["protection_from"] = ready,
            ["today"] = today["day_number"]!.DeepClone(), ["ends_in"] = Math.Max(0, (long)(Py.D(c["mission_end"]) + 1 - now)), ["resume_until"] = until, ["streak_longer"] = longer,
            ["days"] = new JsonArray([.. days.Select(d => (JsonNode?)new JsonObject
            {
                ["number"] = d["day_number"]!.DeepClone(), ["stars"] = d["difficulty"]!["id"]!.DeepClone(), ["gms"] = d["rewards"]![0]!["amount"]!.DeepClone(), ["protected"] = d["protected"]!.DeepClone(),
            })]),
            ["missions"] = new JsonArray([.. days.Select(d => (JsonNode?)(d["mission"] is JsonObject m ? new JsonObject
            {
                ["title"] = m["title"]!.DeepClone(), ["desc"] = m["description"]!.DeepClone(), ["species"] = m["species"]?.DeepClone(), ["gender"] = m["gender"]!.DeepClone(),
                ["giver"] = d["character"]?["alias"] is { } alias ? Py.Str(alias).ToLowerInvariant() : null,
                ["objectives"] = new JsonArray([.. objectives.Select(o => (JsonNode?)Py.Str(o["objective_data"]!["title"]))]),
                ["objectives_done"] = new JsonArray([.. objectives.Select(o => (JsonNode?)(o["objective_data"]!["completed"] is not null))]),
                ["reserve"] = m["reserves"]!.DeepClone(), ["rewards"] = new JsonArray([.. d["rewards_translations"]!.AsArray().Select(t => (JsonNode?)Py.Str(t!["text"])), .. special is not null && (bool)d["today"]! ? [(JsonNode?)special] : Array.Empty<JsonNode?>()]),
                ["done"] = objectives.Count > 0 && objectives.All(o => o["objective_data"]!["completed"] is not null),
            } : new JsonObject { ["title"] = "", ["desc"] = "", ["objectives"] = new JsonArray(), ["objectives_done"] = new JsonArray(), ["reserve"] = "", ["rewards"] = new JsonArray(), ["species"] = null, ["gender"] = 0, ["giver"] = null, ["done"] = false }))]),
        };
        if (far is not null)
            reply["missions"]![days.IndexOf(today)]!["objective_counts"] = far;
        return reply;
    }
}
