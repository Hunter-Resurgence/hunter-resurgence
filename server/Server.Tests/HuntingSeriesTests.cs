using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The hunting statistics over time (the daily series, the last week, the other views, the markers), on invented hunts written straight into the tables.</summary>
public class HuntingSeriesTests : StateTestBase
{
    const long First = 8;
    const int Hour = 3600, Day = 86400;
    /// <summary>Tuesday 2026-12-22, noon: 40 days after the server opened.</summary>
    static readonly double Noon = State.DefaultPlaytimeSince + 40 * Day + 12 * Hour;
    static readonly DateOnly Today = new(2026, 12, 22);
    double now = Noon;
    long kills;

    public HuntingSeriesTests()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
    }

    void Players(int count)
    {
        for (var i = 0; i < count; i++)
            state.CreateAccount(First + i, "hunter" + i);
    }

    /// <summary>Unix seconds of the time of day <paramref name="hour"/>, <paramref name="daysAgo"/> days before today.</summary>
    static double On(int daysAgo, double hour) => Noon - 12 * Hour - daysAgo * Day + hour * Hour;

    long Hunt(long account, long reserve, double start, double hours)
    {
        using var con = state.Store.Open(account);
        return con.Insert("INSERT INTO expeditions (account_id, reserve, start_ts, end_ts, last_seen) VALUES ($a, ?, ?, ?, ?)", reserve, start, start + hours * Hour, start + hours * Hour);
    }

    void Harvest(long account, long hunt, long species, double at, double paid, double? baseGm = null, long coat = 0, double score = 0)
    {
        var kill = ++kills;
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, '{}')", kill, kill, species);
        var stamp = DateTimeOffset.FromUnixTimeSeconds((long)at).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", kill, FormattableString.Invariant($$"""{"expedition_id": {{hunt}}, "timestamp": "{{stamp}}", "texture_id": {{coat}}, "score": {{score}}}"""));
        con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids, base) VALUES ($a, ?, 'gm', ?, 0, ?, '[]', ?)", (long)at, paid, $"CSS Reward (Animal Id: {kill})", baseGm ?? paid);
    }

    void Markers(params string[] entries) => state.LoadStatsMarkers(JsonNode.Parse($"[{string.Join(',', entries)}]"));

    static string Entry(int id, string at, string title, string more = "", string kind = "payout") => $$"""{"id": {{id}}, "at": "{{at}}", "kind": "{{kind}}", "title": "{{title}}"{{more}}}""";

    [Fact]
    public void AHuntAcrossMidnightSplitsItsHoursAndAHarvestCountsOnTheDayOfItsKill()
    {
        Players(5);
        for (var i = 0; i < 5; i++)
        {
            var hunt = Hunt(First + i, 0, On(2, 23), 2.5);
            Harvest(First + i, hunt, 1, On(1, 0.5), 100);
        }
        var days = state.HuntingDays(new(Today.AddDays(-2), Today.AddDays(-1))).Days;
        Assert.Equal([(Today.AddDays(-2), 5.0, 5, 5, 0), (Today.AddDays(-1), 7.5, 5, 5, 5)], days.Select(d => (d.Day, d.Hours!.Value, d.Hunters!.Value, d.Hunts!.Value, d.Harvests!.Value)));
        Assert.Equal((0.0, (double?)null), (days[0].BasePerHour, days[0].BasePerHarvest));
        Assert.Equal((66.67, 100.0, 0.67, 500.0), (days[1].BasePerHour, days[1].BasePerHarvest, days[1].HarvestsPerHour, days[1].Base));
    }

    [Fact]
    public void ADayOfFewerThanFiveHuntersIsHiddenUnderItsFiltersAndTheOperatorSeesIt()
    {
        Players(5);
        for (var i = 0; i < 5; i++)
        {
            var hunt = Hunt(First + i, i < 4 ? 0 : 1, On(1, 10), 1);
            if (i < 4) Harvest(First + i, hunt, 1, On(1, 10.5), 100);
        }
        var yesterday = Today.AddDays(-1);
        StatsDay Public(long? reserve = null, long? species = null) => state.HuntingDays(new(yesterday, yesterday, reserve, species)).Days.Single();
        Assert.Equal((false, 5, 4), (Public().Hidden, Public().Hunters, Public().Harvests));
        var hidden = new StatsDay(yesterday, true, false);
        Assert.Equal(hidden, Public(reserve: 0));
        Assert.Equal(hidden, Public(species: 1));
        Assert.Equal(hidden, Public(reserve: 1));
        var seen = state.HuntingDays(new(yesterday, yesterday, null, 1), operatorView: true).Days.Single();
        Assert.Equal((false, 4, 4.0, 400.0, 100.0), (seen.Hidden, seen.Hunters, seen.Hours, seen.Base, seen.MedianBasePerHour));
        // a day nobody hunted
        var empty = state.HuntingDays(new(Today, Today), operatorView: true).Days.Single();
        Assert.Equal((0, 0.0, (double?)null, true), (empty.Hunters, empty.Hours, empty.BasePerHour, empty.Partial));
    }

    [Fact]
    public void PaidAndBaseGmDifferOnABonusDayAndTheMedianIsNotPulledByOneLongHunt()
    {
        Players(5);
        for (var i = 0; i < 5; i++)
        {
            // four hunters of one hour at 100 to 130 gm$, the fifth twelve hours for 120
            var hours = i == 4 ? 12 : 1;
            foreach (var (daysAgo, bonus) in new[] { (2, 1), (1, 2) })
                Harvest(First + i, Hunt(First + i, 0, On(daysAgo, 1), hours), 1, On(daysAgo, 1.5), bonus * (i == 4 ? 120 : 100 + 10 * i), i == 4 ? 120 : 100 + 10 * i);
        }
        var days = state.HuntingDays(new(Today.AddDays(-2), Today.AddDays(-1))).Days;
        Assert.Equal(days[0].Base, days[0].Paid);
        Assert.Equal(days[0].BasePerHour, days[0].PaidPerHour);
        Assert.Equal((580.0, 1160.0, 36.25, 72.5), (days[1].Base, days[1].Paid, days[1].BasePerHour, days[1].PaidPerHour));
        Assert.Equal((110.0, 220.0), (days[1].MedianBasePerHour, days[1].MedianPaidPerHour));
    }

    [Fact]
    public void TheRangeStartsAtTheOpeningAndDefaultsToThirtyDays()
    {
        var all = state.HuntingDays(new(new DateOnly(2000, 1, 1)));
        Assert.Equal((new DateOnly(2026, 11, 12), Today, new DateOnly(2026, 11, 12), 41), (all.From, all.To, all.Since, all.Days.Count));
        var usual = state.HuntingDays(new());
        Assert.Equal((Today.AddDays(-29), Today, 30), (usual.From, usual.To, usual.Days.Count));
        Assert.Equal(Today, state.HuntingDays(new(To: Today.AddDays(5))).To);
    }

    [Fact]
    public void MarkersOfTheSettingAreFilteredAndBonusesAndSalesNeedNone()
    {
        Markers(Entry(1, "2026-12-20", "Deer pay more", ", \"species\": 1, \"issue\": 7"), Entry(2, "2026-12-21T08:30:00Z", "Bigger flocks", ", \"reserve\": 2", "behaviour"),
            Entry(3, "2026-12-19", "  For everyone ", "", "other"), Entry(4, "2026-12-23", "Not yet", "", "store"));
        using (var con = state.Store.Open())
            RewardEvents.Record(con, "Weekend", RewardEvents.GmBonus, (long)On(4, 0), (long)On(2, 0), 2, RewardEvents.HarvestGm);
        state.LoadStoreSales(SALES(19, 50));

        var markers = state.HuntingDays(new()).Markers;
        Assert.Equal(["Test sale/sale", "Weekend/bonus", "For everyone/other", "Deer pay more/payout", "Bigger flocks/behaviour"], markers.Select(m => $"{m.Title}/{m.Kind}"));
        Assert.Equal((DateTimeOffset.FromUnixTimeSeconds((long)On(4, 0)), DateTimeOffset.FromUnixTimeSeconds((long)On(2, 0)), 2.0), (markers[1].At, markers[1].End, markers[1].Multiplier));
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), markers[3].At);
        Assert.Equal((1L, 7L, (long?)null), (markers[3].Species, markers[3].Issue, markers[3].Reserve));
        Assert.Equal([null, null, 3L, 1L, 2L], markers.Select(m => m.Id));
        string[] Titles(long? reserve, long? species) => [.. state.HuntingDays(new(Reserve: reserve, Species: species)).Markers.Where(m => m.Kind is not ("sale" or "bonus")).Select(m => m.Title)];
        Assert.Equal(["For everyone", "Bigger flocks"], Titles(null, 3));
        Assert.Equal(["For everyone", "Deer pay more"], Titles(0, null));
        Assert.Equal(["Bigger flocks"], state.HuntingDays(new(Today.AddDays(-1), Today.AddDays(-1))).Markers.Where(m => m.Kind is not "sale").Select(m => m.Title));
    }

    [Fact]
    public void MarkersAreAddedChangedAndRemovedByEditingTheSettingsWithoutARestart()
    {
        var file = Path.Combine(tmp, "settings.json");
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file, null) { Log = log.Add };
        var edits = 0;
        void Edit(string settings)
        {
            File.WriteAllText(file, SettingsJson(settings));
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
            log.Clear();
            watch.Check();
        }
        void Set(params string[] entries) => Edit($$"""{"stats_markers": [{{string.Join(',', entries)}}]}""");
        string[] Shown() => [.. state.HuntingDays(new()).Markers.Select(m => $"{m.Id} {m.Title}")];
        var kept = state.HuntingLastWeek();
        Assert.Empty(kept.Species);

        Set(Entry(5, "2026-12-20", "Rabbits", ", \"species\": 17"));
        Assert.Equal(["5 Rabbits"], Shown());
        Assert.Contains($"stats_markers: 1 read from {file}", log);
        // the kept answer of the last week has its row for the newly marked species, and is not worked out again
        var last = state.HuntingLastWeek();
        var row = Assert.Single(last.Species);
        Assert.Equal((17L, "Test Rabbit", true), (row.Id, row.Name, row.Hidden));
        Assert.Same(kept.Server, last.Server);

        Set(Entry(5, "2026-12-20", "Rabbits pay more", ", \"reserve\": 2"), Entry(6, "2026-12-21", "Second"));
        Assert.Equal(["5 Rabbits pay more", "6 Second"], Shown());
        Assert.Contains($"stats_markers: 2 read from {file}", log);

        // an unknown species or reserve refuses this block alone: the rest of the file is applied
        foreach (var (unknown, said, days) in new[] { (", \"species\": 3", "species 3", 20), (", \"reserve\": 9", "reserve 9", 21) })
        {
            Edit($$"""{"stats_markers": [{{Entry(7, "2026-12-20", "Odd", unknown)}}], "rename_cooldown_days": {{days}}}""");
            Assert.Contains($"stats_markers: not applied, the markers in force stay: stats_markers: marker 7: {said} is not in the catalogue", log);
            Assert.Equal(days, state.RenameCooldownDays);
            Assert.Equal(["5 Rabbits pay more", "6 Second"], Shown());
        }

        // a wrong value refuses the whole file
        Edit($$"""{"stats_markers": [{{Entry(5, "2026-12-20", "A")}}, {{Entry(5, "2026-12-20", "B")}}], "rename_cooldown_days": 40}""");
        Assert.Equal("settings: not applied, every setting in force stays: stats_markers[1].id: 5 is used by another marker", Assert.Single(log));
        Assert.Equal(21, state.RenameCooldownDays);
        Assert.Equal(["5 Rabbits pay more", "6 Second"], Shown());

        Set(Entry(6, "2026-12-21", "Second"));
        Assert.Equal(["6 Second"], Shown());
        Set();
        Assert.Empty(Shown());
        Set(Entry(6, "2026-12-21", "Second"));
        Edit("{}");  // the key removed
        Assert.Empty(Shown());
        Assert.Contains($"stats_markers: 0 read from {file}", log);
    }

    [Theory]
    [InlineData("""{"a": 1}""", "stats_markers: a list of markers")]
    [InlineData("[1]", "stats_markers[0]: an object")]
    [InlineData("""[{"at": "2026-12-20", "kind": "payout", "title": "A"}]""", "stats_markers[0].id: missing")]
    [InlineData("""[{"id": 0, "at": "2026-12-20", "kind": "payout", "title": "A"}]""", "stats_markers[0].id: a whole number")]
    [InlineData("""[{"id": 2147483648, "at": "2026-12-20", "kind": "payout", "title": "A"}]""", "stats_markers[0].id: a whole number")]
    [InlineData("""[{"id": 1.5, "at": "2026-12-20", "kind": "payout", "title": "A"}]""", "stats_markers[0].id: a whole number")]
    [InlineData("""[{"id": 1, "kind": "payout", "title": "A"}]""", "stats_markers[0].at:")]
    [InlineData("""[{"id": 1, "at": "soon", "kind": "payout", "title": "A"}]""", "stats_markers[0].at:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "rewards", "title": "A"}]""", "stats_markers[0].kind:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "  "}]""", "stats_markers[0].title:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": 4}]""", "stats_markers[0].title:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "species": "1"}]""", "stats_markers[0].species:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "reserve": 1.5}]""", "stats_markers[0].reserve:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "issue": 0}]""", "stats_markers[0].issue:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "issue": 2147483648}]""", "stats_markers[0].issue:")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "specie": 1}]""", "stats_markers[0].specie: unknown key")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "titles": ["B"]}]""", "stats_markers[0].titles: an object")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "titles": {"xx": "B"}}]""", "stats_markers[0].titles.xx: not a language code")]
    [InlineData("""[{"id": 1, "at": "2026-12-20", "kind": "payout", "title": "A", "titles": {"de": " "}}]""", "stats_markers[0].titles.de: 1 to 200")]
    public void AWrongMarkerIsRefusedByName(string setting, string message) =>
        Assert.StartsWith(message, Assert.Throws<InvalidDataException>(() => Settings.ParseStatsMarkers(JsonNode.Parse(setting))).Message);

    [Fact]
    public void AMarkerHasItsTitleInTheLanguageAskedForElseInEnglish()
    {
        Markers(Entry(1, "2026-12-20", "Deer pay more", """, "titles": {"de": " Hirsche zahlen mehr ", "pt-BR": "Cervos pagam mais"}"""), Entry(2, "2026-12-21", "Second"));
        string[] Titles(string? lang) => [.. state.HuntingDays(new(), lang: lang).Markers.Select(m => m.Title)];
        Assert.Equal(["Hirsche zahlen mehr", "Second"], Titles("de"));
        Assert.Equal(["Hirsche zahlen mehr", "Second"], Titles("de-AT"));
        Assert.Equal(["Cervos pagam mais", "Second"], Titles("pt-BR"));
        foreach (var english in new[] { null, "", "en", "fr", "xx" }) Assert.Equal(["Deer pay more", "Second"], Titles(english));
    }

    [Fact]
    public void MarkersOfOneMomentKeepTheirOrderInEveryLanguage()
    {
        Markers(Entry(2, "2026-12-20", "Alpha", """, "titles": {"de": "Zebra"}"""), Entry(1, "2026-12-20", "Beta", """, "titles": {"de": "Affe"}"""), Entry(3, "2026-12-20", "Aardvark"));
        foreach (var lang in new[] { null, "de" }) Assert.Equal([1L, 2, 3], state.HuntingDays(new(), lang: lang).Markers.Select(m => (long)m.Id!));
    }

    [Fact]
    public void ATitleHasAtMostTwoHundredCharacters()
    {
        Markers(Entry(int.MaxValue, "2026-12-20", " " + new string('a', 200) + " "));
        Assert.Equal(200, Assert.Single(state.HuntingDays(new()).Markers).Title.Length);
        Assert.Throws<InvalidDataException>(() => Markers(Entry(1, "2026-12-20", new string('a', 201))));
    }

    [Fact]
    public void TheLastWeekHidesRowsAndPairsOfFewerThanFiveHunters()
    {
        Players(5);
        for (var i = 0; i < 5; i++)
        {
            Harvest(First + i, Hunt(First + i, 0, On(1, 1), 1), 1, On(1, 1.5), 200);
            Harvest(First + i, Hunt(First + i, 0, On(8, 1), 1), 1, On(8, 1.5), 100);
            if (i < 4) Harvest(First + i, Hunt(First + i, 2, On(2, 1), 1), 3, On(2, 1.5), 900);
            Harvest(First + i, Hunt(First + i, 0, On(0, 1), 1), 1, On(0, 1.5), 5000);  // today is not a full day
        }
        var last = state.HuntingLastWeek();
        Assert.Equal((Today.AddDays(-7), Today.AddDays(-1)), (last.From, last.To));
        Assert.Equal([new StatsPair(1, 0, 200)], last.Pairs);
        var deer = last.Species.Single(r => r.Id == 1);
        Assert.Equal((false, 200.0, 100.0), (deer.Hidden, deer.BasePerHour, deer.Before));
        Assert.Equal((200.0, 100.0, (double?)null), (deer.Line[^1], deer.Line[^8], deer.Line[^2]));
        var few = last.Species.Single(r => r.Id == 3);
        Assert.Equal((true, (double?)null, (double?)null), (few.Hidden, few.BasePerHour, few.Before));
        Assert.All(few.Line, Assert.Null);
        Assert.True(last.Reserves.Single(r => r.Id == 2).Hidden);
        Assert.Equal((0L, false, 100.0), (last.Server.Id, last.Server.Hidden, last.Server.Before));
        // nine harvests' base over the nine hours of the last week, the four hunters' among them: the server row has five hunters
        Assert.Equal(511.11, last.Server.BasePerHour);
        Assert.Equal(30, last.Server.Line.Count);
    }

    [Fact]
    public void TheHoursOfTheWeekAreOfTwentyEightFullDaysSoEveryWeekdayCountsAsOften()
    {
        Players(5);
        for (var i = 0; i < 5; i++)
            for (var daysAgo = -1; daysAgo < 36; daysAgo++)
                Hunt(First + i, 0, On(daysAgo, 10), 1);
        void EveryWeekdayAlike()
        {
            var hours = state.HuntingMoreViews().HoursByWeekHour;
            Assert.Equal(Enumerable.Repeat(20.0, 7), Enumerable.Range(0, 7).Select(day => hours[day * 24 + 10]));
            Assert.Equal(140.0, hours.Sum());
        }
        EveryWeekdayAlike();
        now += Day;  // the kept days move on: the oldest leaves, yesterday joins
        EveryWeekdayAlike();
    }

    [Fact]
    public void ASpeciesSinceTheOpeningCountsTheSameHoursAsItsDays()
    {
        Players(5);
        for (var i = 0; i < 5; i++)
            for (var daysAgo = 1; daysAgo <= 7; daysAgo++)
            {
                var hunt = Hunt(First + i, 0, On(daysAgo, 10), 1);
                if (daysAgo == 1) Harvest(First + i, hunt, 1, On(1, 10.5), 100);
            }
        var deer = state.HuntingLastWeek().Species.Single();
        Assert.Equal(new StatsTotal(100, 100, 1, 5, 5), deer.Since);
        Assert.Equal((100.0, 100.0), (deer.BasePerHour, deer.Line[^1]));
    }

    [Fact]
    public void TheOtherViewsNeedFiveHuntersForEveryFigure()
    {
        Players(6);
        // yesterday (Monday) 10:00 to 11:00: five hunters; 11:00 to 12:00: four of them
        for (var i = 0; i < 5; i++)
        {
            var hunt = Hunt(First + i, 0, On(1, 10), i < 4 ? 2 : 1);
            Harvest(First + i, hunt, 18, On(1, 10.5), 100, coat: i == 0 ? 85 : 0);  // one rare coat
            if (i < 4) Harvest(First + i, hunt, 0, On(1, 10.6), 100, score: 214);  // four hunters only: hidden
        }
        // the week before, five days: the same five
        for (var i = 0; i < 5; i++)
            Harvest(First + i, Hunt(First + i, 0, On(8, 10), 1), 18, On(8, 10.5), 100);
        // today: they return, and a sixth hunts for the first time
        for (var i = 0; i < 6; i++)
            Hunt(First + i, 0, On(0, 1), 1);

        var more = state.HuntingMoreViews();
        const int monday10 = 10, monday11 = 11;
        Assert.Equal(10.0, more.HoursByWeekHour[monday10]);  // this Monday's five hours and last week's
        Assert.DoesNotContain(monday10, more.HiddenWeekHours);
        Assert.Equal(0.0, more.HoursByWeekHour[monday11]);
        Assert.Contains(monday11, more.HiddenWeekHours);
        Assert.Equal(168, more.HoursByWeekHour.Count);

        var share = Assert.Single(more.Shares);
        Assert.Equal((18L, 30), (share.Species, share.Share.Count));
        Assert.Equal((55.6, 100.0, (double?)null), (share.Share[^2], share.Share[^9], share.Share[^1]));

        Assert.Equal([new StatsRareWeek(Today.AddDays(-1), 18, 1, 0, true)], more.Rare);
        Assert.Equal([new StatsHunterDay(Today.AddDays(-8), 5, 0, false), new(Today.AddDays(-1), 0, 5, false), new(Today, 1, 5, true)], more.Hunters.Where(d => d.New is not null));
        Assert.Equal(30, more.Hunters.Count);
    }

    [Fact]
    public void FinishedDaysAreComputedOnceAndTodayOnceAnHourAndABanCountsEverythingAgain()
    {
        Players(6);
        for (var i = 0; i < 6; i++)
            Hunt(First + i, 0, On(3, 1), 1);
        double? Hours(int daysAgo) => state.HuntingDays(new(Today.AddDays(-daysAgo), Today.AddDays(-daysAgo)), operatorView: true).Days.Single().Hours;
        Assert.Equal((6.0, 0.0), (Hours(3), Hours(0)));
        Hunt(First, 0, On(3, 5), 2);
        Hunt(First, 0, On(0, 1), 1);
        now += Hour - 1;
        Assert.Equal((6.0, 0.0), (Hours(3), Hours(0)));
        now += 1;
        Assert.Equal((6.0, 1.0), (Hours(3), Hours(0)));
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", First + 5);
        now += Hour;
        Assert.Equal((7.0, 1.0), (Hours(3), Hours(0)));  // the hunt added above counts now, the banned one's is gone
    }

    [Fact]
    public void TheExportWritesTheOperatorsFiguresSinceTheOpening()
    {
        Players(1);
        Harvest(First, Hunt(First, 0, On(1, 1), 2), 1, On(1, 1.5), 300, 200);
        var file = Path.Combine(tmp, "hunting.csv");
        var export = HuntingExport.Parse(["--csv", file], out _)!;
        Assert.Equal(0, export.Write(state, TextWriter.Null, TextWriter.Null));
        var lines = File.ReadAllLines(file);
        Assert.Equal(42, lines.Length);
        Assert.Equal("day,partial,hours,hunters,hunts,harvests,base,paid,basePerHour,paidPerHour,basePerHarvest,paidPerHarvest,medianBasePerHour,medianPaidPerHour,harvestsPerHour", lines[0]);
        Assert.Equal("2026-12-21,false,2,1,1,1,200,300,100,150,200,300,100,150,0.5", lines[^2]);
        Assert.Equal("2026-12-22,true,0,0,0,0,0,0,,,,,,,", lines[^1]);
        Assert.Null(HuntingExport.Parse(["--from", "2026-12-01"], out _));
        Assert.Null(HuntingExport.Parse(["--csv", "-", "--from", "yesterday"], out var problem));
        Assert.Equal("--from: a date as yyyy-MM-dd", problem);
    }
}
