using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A bonus period that leaves the settings before its end does not stay in the events log, at a reload or at a start (docs/server.md#reward-bases-and-events).</summary>
public class BonusCorrectionTests : StateTestBase
{
    // the long bonus and what replaced it: x2 weekends and x1.25 weeks
    const string Long = """{"multiplier": 2, "from": "2026-12-18T15:00:00Z", "until": "2027-01-04T07:00:00Z"}""";
    const string FirstWeekend = """{"multiplier": 2, "from": "2026-12-18T15:00:00Z", "until": "2026-12-21T07:00:00Z"}""";
    const string Week = """{"multiplier": 1.25, "from": "2026-12-21T07:00:00Z", "until": "2026-12-25T15:00:00Z"}""";
    const string NextWeekend = """{"multiplier": 2, "from": "2026-12-25T15:00:00Z", "until": "2026-12-28T07:00:00Z"}""";
    const string Replacement = $"[{FirstWeekend}, {Week}, {NextWeekend}]";

    readonly List<string> log = [];
    int edits;
    double now;

    string SettingsFile => Path.Combine(tmp, "settings.json");

    static long T(string iso) => RewardEvents.ParseTime(iso)!.Value;

    /// <summary>A server's state at `at`; `serving` false is a server of before the correction, or an admin command.</summary>
    State Start(string at, string bonuses, bool serving = true, string missions = "[]")
    {
        now = T(at);
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES) { CorrectsBonusRows = serving };
        state.Clock = () => now;
        File.WriteAllText(SettingsFile, SettingsJson($$"""{"harvest_gm_bonus": {{bonuses}}, "mission_reward_bonus": {{missions}}}"""));
        var cfg = Settings.Load(SettingsFile, (long)now).Cfg;
        log.AddRange(state.LoadHarvestGmBonuses(cfg["harvest_gm_bonus"]));
        log.AddRange(state.LoadMissionBonuses(cfg["mission_reward_bonus"]));
        return state;
    }

    GmBonusWatch Watch() => new(state, SettingsFile, null) { Log = line => { if (line.StartsWith("events log:", StringComparison.Ordinal)) log.Add(line); } };

    void Reload(GmBonusWatch watch, string at, string json)
    {
        now = T(at);
        File.WriteAllText(SettingsFile, SettingsJson(json));
        File.SetLastWriteTimeUtc(SettingsFile, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        watch.Check();
    }

    static string Harvest(string bonuses) => $$"""{"harvest_gm_bonus": {{bonuses}}}""";

    /// <summary>The events log, one `kind xM start .. end` per row, by start.</summary>
    string[] Events()
    {
        using var con = state.Store.Open();
        return [.. con.Rows("SELECT kind, multiplier, start_ts, end_ts FROM events_log ORDER BY start_ts, kind, end_ts")
            .Select(r => $"{r[0]} x{(r[1] is double m ? m.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-")} {Stamp((long)r[2])} .. {Stamp((long)r[3])}")];
    }

    static string Stamp(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).ToString("MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A harvest payment under the bonus in force at `at`; returns its event id.</summary>
    long Pay(string at)
    {
        var id = state.GmAt(T(at)).Event!.Value;
        using var con = state.Store.Open(ME);
        con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base, bonus_event) VALUES ($a, ?, 'gm', 200, 0, 'CSS Reward (Animal Id: 1)', '[]', 100, ?)", T(at), id);
        return id;
    }

    long[] PaidEvents()
    {
        using var con = state.Store.Open(ME);
        return [.. con.Rows("SELECT bonus_event FROM wallet_log WHERE account_id = $a AND base = 100 ORDER BY n").Select(r => (long)r[0])];
    }

    /// <summary>The highest bonus of each day on the statistics' timeline (what the band draws).</summary>
    double[] Band(string from, int days)
    {
        var first = DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture);
        var markers = state.HuntingDays(new(first, first.AddDays(days - 1))).Markers.Where(m => m.Kind == "bonus").ToList();
        return [.. Enumerable.Range(0, days).Select(i => first.AddDays(i).ToDateTime(default, DateTimeKind.Utc))
            .Select(day => markers.Where(m => m.At < day.AddDays(1) && m.End > day).Select(m => m.Multiplier ?? 1).DefaultIfEmpty(1).Max())];
    }

    [Fact]
    public void AReloadEndsTheReplacedBonusNowAndItsSuccessorsStartThere()
    {
        Start("2026-12-18T12:00:00Z", $"[{Long}]");
        var watch = Watch();
        Reload(watch, "2026-12-18T12:00:00Z", Harvest($"[{Long}]"));
        var old = Pay("2026-12-22T10:00:00Z");
        now = T("2026-12-22T12:00:00Z");
        Assert.Equal([1.0, 2, 2], Band("2026-12-17", 3));  // the kept figures are made before the edit

        Reload(watch, "2026-12-23T12:00:00Z", Harvest(Replacement));

        Assert.Equal(["gm_bonus x2 12-18 15:00:00 .. 12-23 12:00:00", "gm_bonus x1.25 12-23 12:00:00 .. 12-25 15:00:00", "gm_bonus x2 12-25 15:00:00 .. 12-28 07:00:00"], Events());
        Assert.Equal([old], PaidEvents());  // the payment keeps its event and base
        Assert.Single(log);
        Assert.Contains("ends 2026-12-23T12:00:00Z", log[0]);
        now = T("2026-12-27T12:00:00Z");
        Assert.Equal([2.0, 2, 1.25, 2, 2], Band("2026-12-22", 5));
        Assert.Equal(1.25, state.GmAt(T("2026-12-24T00:00:00Z")).Multiplier);
    }

    [Fact]
    public void ARestartEndsTheReplacedBonusAtItsLastPaymentAndItsSuccessorsStartThere()
    {
        Start("2026-12-18T12:00:00Z", $"[{Long}]");
        var old = Pay("2026-12-19T10:00:00Z");
        Pay("2026-12-22T10:00:00Z");

        Start("2026-12-23T12:00:00Z", Replacement);

        Assert.Equal(["gm_bonus x2 12-18 15:00:00 .. 12-22 10:00:01", "gm_bonus x1.25 12-22 10:00:01 .. 12-25 15:00:00", "gm_bonus x2 12-25 15:00:00 .. 12-28 07:00:00"], Events());
        Assert.Equal([old, old], PaidEvents());
        Assert.Single(log);
        Start("2026-12-23T13:00:00Z", Replacement);  // the next start finds nothing to correct
        Assert.Single(log);
    }

    // the live case: replaced before it began by a server that kept every row; the weekends and weeks since have their own rows and payments
    [Fact]
    public void ARowLeftOverFromBeforeWithNoPaymentIsRemovedAtTheStartAndTheOthersStay()
    {
        Start("2026-12-17T12:00:00Z", $"[{Long}]", serving: false);
        Start("2026-12-18T12:00:00Z", Replacement, serving: false);
        Pay("2026-12-19T10:00:00Z");
        Start("2026-12-21T08:00:00Z", Replacement, serving: false);
        Pay("2026-12-22T10:00:00Z");
        Assert.Equal(4, Events().Length);

        Start("2026-12-23T12:00:00Z", Replacement);

        Assert.Equal(["gm_bonus x2 12-18 15:00:00 .. 12-21 07:00:00", "gm_bonus x1.25 12-21 07:00:00 .. 12-25 15:00:00", "gm_bonus x2 12-25 15:00:00 .. 12-28 07:00:00"], Events());
        Assert.Contains("removed", Assert.Single(log));
        Assert.Equal([2.0, 2, 2, 2, 1.25, 1.25], Band("2026-12-18", 6));
    }

    [Fact]
    public void AnAbsentBlockCorrectsEveryBonusThatHasNotEndedAndNothingElse()
    {
        const string missions = """[{"multiplier": 2, "from": "2026-12-20T00:00:00Z", "until": "2027-01-10T00:00:00Z"}]""";
        Start("2026-12-18T12:00:00Z", Replacement, missions: missions);
        Pay("2026-12-19T10:00:00Z");
        RewardEvents.Add(state.Store, "Test season", RewardEvents.Seasonal, T("2026-12-01T00:00:00Z"), T("2027-01-06T00:00:00Z"));
        RewardEvents.Add(state.Store, "By hand", RewardEvents.GmBonus, T("2026-12-24T00:00:00Z"), T("2026-12-26T00:00:00Z"));

        Start("2026-12-23T12:00:00Z", "[]");

        Assert.Equal(["seasonal x- 12-01 00:00:00 .. 01-06 00:00:00", "gm_bonus x2 12-18 15:00:00 .. 12-21 07:00:00", "gm_bonus x- 12-24 00:00:00 .. 12-26 00:00:00"], Events());  // the ended weekend keeps its row
        Assert.Equal(3, log.Count);  // the week, the coming weekend, the mission bonus
    }

    [Fact]
    public void AMovedEndOrStartLeavesOneRowPerPeriodAndAKeptOneStaysAsItIs()
    {
        const string coming = """{"multiplier": 3, "from": "2026-12-30T00:00:00Z", "until": "2027-01-01T00:00:00Z"}""";
        Start("2026-12-23T12:00:00Z", $"[{Week}, {NextWeekend}, {coming}]");
        var watch = Watch();
        Reload(watch, "2026-12-23T12:00:00Z", Harvest($"[{Week}, {NextWeekend}, {coming}]"));

        // the weekend starts later, the x3 ends later, the running week is as it was
        Reload(watch, "2026-12-23T13:00:00Z", Harvest($"[{Week}, {NextWeekend.Replace("12-25T15", "12-26T00")}, {coming.Replace("2027-01-01", "2027-01-02")}]"));
        Assert.Equal(["gm_bonus x1.25 12-21 07:00:00 .. 12-25 15:00:00", "gm_bonus x2 12-26 00:00:00 .. 12-28 07:00:00", "gm_bonus x3 12-30 00:00:00 .. 01-02 00:00:00"], Events());

        // the running week's start moves: what was paid stays; its end moves: one row ends where the next begins
        Reload(watch, "2026-12-23T14:00:00Z", Harvest($"[{Week.Replace("12-21T07", "12-22T00")}]"));
        Reload(watch, "2026-12-23T15:00:00Z", Harvest($"[{Week.Replace("12-25T15", "12-24T15")}]"));
        Assert.Equal(["gm_bonus x1.25 12-21 07:00:00 .. 12-23 15:00:00", "gm_bonus x1.25 12-23 15:00:00 .. 12-24 15:00:00"], Events());
    }

    [Fact]
    public void APeriodTakenOutAndPutBackCountsFromItsReturnAndAWrongFileChangesNoRow()
    {
        Start("2026-12-23T12:00:00Z", $"[{Week}]");
        var watch = Watch();
        Reload(watch, "2026-12-23T12:00:00Z", Harvest($"[{Week}]"));
        Reload(watch, "2026-12-23T13:00:00Z", "{ not json");
        Reload(watch, "2026-12-23T14:00:00Z", Harvest("""[{"multiplier": 0, "until": "2027-01-01T00:00:00Z"}]"""));
        Assert.Equal(["gm_bonus x1.25 12-21 07:00:00 .. 12-25 15:00:00"], Events());

        Reload(watch, "2026-12-23T15:00:00Z", Harvest("[]"));
        Reload(watch, "2026-12-23T18:00:00Z", Harvest($"[{Week}]"));

        Assert.Equal(["gm_bonus x1.25 12-21 07:00:00 .. 12-23 15:00:00", "gm_bonus x1.25 12-23 18:00:00 .. 12-25 15:00:00"], Events());
    }

    [Fact]
    public void AnAdminCommandCorrectsNothingAndABackfilledRowWithPaymentsEndsAtTheLast()
    {
        Start("2026-12-23T12:00:00Z", "[]");
        long id;
        using (var con = state.Store.Open())
            id = RewardEvents.Record(con, "Backfilled", RewardEvents.GmBonus, T("2026-12-20T00:00:00Z"), T("2026-12-30T00:00:00Z"), 2, RewardEvents.HarvestGm);
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base, bonus_event) VALUES ($a, ?, 'gm', 200, 0, 'CSS Reward (Animal Id: 1)', '[]', 100, ?)", T("2026-12-22T00:00:00Z"), id);

        Start("2026-12-23T13:00:00Z", $"[{NextWeekend}]", serving: false);  // another settings file, read by a command
        Assert.Contains("gm_bonus x2 12-20 00:00:00 .. 12-30 00:00:00", Events());
        Start("2026-12-23T14:00:00Z", "[]");
        Assert.Equal(["gm_bonus x2 12-20 00:00:00 .. 12-22 00:00:01"], Events());
        Assert.Equal([id], PaidEvents());
    }

    /// <summary>Every column of every row, by id.</summary>
    Dictionary<long, string> Rows()
    {
        using var con = state.Store.Open();
        return con.Rows("SELECT id, name, kind, start_ts, end_ts, multiplier, applies_to FROM events_log ORDER BY id").ToDictionary(r => (long)r[0], r => string.Join('|', r));
    }

    // a server that kept every row: the long x2 has the multiplier and end of the last weekend still to come, so that period's row is the long one. Corrected before the weekend, or only once it runs
    [Theory]
    [InlineData(false, "2026-12-26T21:00:00Z")]
    [InlineData(true, "2026-12-26T21:00:00Z")]
    [InlineData(false, "2027-01-02T12:00:00Z")]
    [InlineData(true, "2027-01-02T12:00:00Z")]
    public void ALeftOverRowWithTheMultiplierAndEndOfALaterWeekendStartsWithThatWeekend(bool reload, string at)
    {
        const string bonuses = """
            [{"multiplier": 1.25, "from": "2026-12-14T07:00:00Z", "until": "2026-12-18T15:00:00Z"},
             {"multiplier": 2, "from": "2026-12-18T15:00:00Z", "until": "2026-12-21T07:00:00Z"},
             {"multiplier": 1.25, "from": "2026-12-21T07:00:00Z", "until": "2026-12-25T15:00:00Z"},
             {"multiplier": 2, "from": "2026-12-25T15:00:00Z", "until": "2026-12-28T07:00:00Z"},
             {"multiplier": 1.25, "from": "2026-12-28T07:00:00Z", "until": "2027-01-01T15:00:00Z"},
             {"multiplier": 2, "from": "2027-01-01T15:00:00Z", "until": "2027-01-04T07:00:00Z"}]
            """;
        const string missions = """[{"multiplier": 2, "from": "2026-12-20T13:00:00Z", "until": "2027-01-10T23:00:00Z"}]""";
        var late = T(at) > T("2027-01-01T15:00:00Z");
        Start(at, "[]", serving: false);
        long Row(string kind, double multiplier, string start, string end)
        {
            using var con = state.Store.Open();
            var harvest = kind == RewardEvents.GmBonus;
            return RewardEvents.Record(con, harvest ? "Harvest gm$" : "Mission rewards", kind, T(start), T(end), multiplier, harvest ? RewardEvents.HarvestGm : RewardEvents.MissionReward);
        }
        Row(RewardEvents.GmBonus, 1.25, "2026-12-14T07:00:00Z", "2026-12-18T15:00:00Z");
        var leftOver = Row(RewardEvents.GmBonus, 2, "2026-12-18T15:00:00Z", "2027-01-04T07:00:00Z");
        Row(RewardEvents.GmBonus, 2, "2026-12-18T15:00:00Z", "2026-12-21T07:00:00Z");
        Row(RewardEvents.GmBonus, 1.25, "2026-12-21T07:00:00Z", "2026-12-25T15:00:00Z");
        var weekend = Row(RewardEvents.GmBonus, 2, "2026-12-25T15:00:00Z", "2026-12-28T07:00:00Z");
        Row(RewardEvents.GmBonus, 1.25, "2026-12-28T07:00:00Z", "2027-01-01T15:00:00Z");
        var mission = Row(RewardEvents.MissionBonus, 2, "2026-12-20T13:00:00Z", "2027-01-10T23:00:00Z");
        using (var con = state.Store.Open(ME))
            foreach (var (paidAt, id) in new[] { ("2026-12-26T10:00:00Z", weekend), ("2026-12-26T11:00:00Z", mission) }
                         .Concat(late ? [("2027-01-01T16:00:00Z", leftOver), ("2027-01-02T10:00:00Z", leftOver)] : []))
                con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base, bonus_event) VALUES ($a, ?, 'gm', 200, 0, 'CSS Reward (Animal Id: 1)', '[]', 100, ?)", T(paidAt), id);
        var before = Rows();

        if (reload)
        {
            state.CorrectsBonusRows = true;  // the rows were not in force in this process
            var watch = Watch();
            Reload(watch, at, $$"""{"harvest_gm_bonus": {{bonuses}}, "mission_reward_bonus": {{missions}}}""");
        }
        else Start(at, bonuses, missions: missions);

        var after = Rows();
        var changed = before.Keys.Union(after.Keys).Where(id => before.GetValueOrDefault(id) != after.GetValueOrDefault(id)).ToArray();
        Assert.Contains(leftOver, changed);
        Assert.Equal(late ? 1 : 2, changed.Length);  // late: the same row moves; else it goes and the coming weekend gets a row of its own
        Assert.Single(log);
        Assert.Equal(["gm_bonus x1.25 12-14 07:00:00 .. 12-18 15:00:00", "gm_bonus x2 12-18 15:00:00 .. 12-21 07:00:00", "mission_bonus x2 12-20 13:00:00 .. 01-10 23:00:00",
                      "gm_bonus x1.25 12-21 07:00:00 .. 12-25 15:00:00", "gm_bonus x2 12-25 15:00:00 .. 12-28 07:00:00", "gm_bonus x1.25 12-28 07:00:00 .. 01-01 15:00:00",
                      "gm_bonus x2 01-01 15:00:00 .. 01-04 07:00:00"], Events());
        Assert.Equal([1.25, 2], new[] { "2026-12-23", "2026-12-26" }.Select(d => Band(d, 1)[0]));  // the mission x2 runs on both days
        if (late) Assert.Equal([1.25, 2, 1.25, 2], new[] { "2026-12-17", "2026-12-19", "2026-12-30", "2027-01-02" }.Select(d => Band(d, 1)[0]));

        Start(at, bonuses, missions: missions);
        Assert.Equal(after, Rows());
        Assert.Single(log);
    }

    // a payment in a transaction that is open when the settings are put in force is seen: the correction waits for the write lock
    [Fact]
    public async Task APaymentBeingWrittenWhileTheSettingsArePutInForceIsNotLostToTheCorrection()
    {
        Start("2026-12-23T12:00:00Z", $"[{Week}]", serving: false);
        var id = state.GmAt(now).Event!.Value;
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES) { CorrectsBonusRows = true };  // a start: the row was never in force in it
        state.Clock = () => now;
        using var con = state.Store.Open(ME);
        con.Begin();
        con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base, bonus_event) VALUES ($a, ?, 'gm', 200, 0, 'CSS Reward (Animal Id: 1)', '[]', 100, ?)", (long)now, id);
        var start = Task.Run(() => state.LoadHarvestGmBonuses(new JsonArray()), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        con.Commit();
        Assert.Single(await start);
        Assert.Equal(["gm_bonus x1.25 12-21 07:00:00 .. 12-23 12:00:01"], Events());  // ends with the payment, not removed
    }
}
