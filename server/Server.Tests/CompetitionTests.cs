using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The operator's competitions (#1976): the rule of what counts, the board, the aggregate kept right by the hook points, the reload of settings.json, the game's notice, the reads and `admin competition-prizes`.</summary>
public class CompetitionTests : StateTestBase
{
    const long A = 12, B = 8, C = 9, D = 10, E = 11;  // E's id is lower than A's: of two equal values at the same time, E ranks first
    const long Reindeer = 18, Moose = 8, Rifle = 50, Longbow = 62, Crossbow = 64, Hemmeldal = 6;
    static readonly long W0 = RewardEvents.ParseTime("2031-03-10T00:00:00Z")!.Value, W1 = W0 + 7 * 86400;
    static readonly JsonObject WebCfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    int kills;

    State New(SeasonalEvent? season = null)
    {
        var app = APP;
        foreach (var species in new[] { """{"id": 18, "name": "Test Reindeer"}""", """{"id": 8, "name": "Test Moose"}""", """{"id": 49, "name": "Test Lynx"}""" })
            app["species"]!.AsArray().Add(JsonNode.Parse(species));
        foreach (var item in new[]
                 {
                     """{"id": 50, "name": "Test Carbine", "cat": 1, "subcat": {"name": "Rifles"}}""", """{"id": 62, "name": "Test Longbow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""",
                     """{"id": 64, "name": "Test Crossbow", "cat": 1, "subcat": {"name": "Bows & Crossbows"}}""", """{"id": 52, "name": "Test Round", "cat": 3}""",
                 })
            app["items"]!.AsArray().Add(JsonNode.Parse(item));
        var s = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, new() { [2] = "albino", [90] = "clarice", [87] = "hearth", [109] = "yule_grey", [110] = "yule_melanistic" }, offline: false, seasonal: season);
        s.Clock = () => W0 + 3600;
        foreach (var (id, handle) in new[] { (A, "alpha"), (B, "bravo"), (C, "charlie"), (D, "delta"), (E, "echo") })
            s.CreateAccount(id, handle);
        return s;
    }

    static string Iso(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>A harvest of this server stored as State.StoreHarvest stores it: the shot (`cm` away with `weapon`), the kill and the page, then the aggregates (unless not `counted`). Returns the kill id.</summary>
    long Kill(long account, double score = 100, long? at = null, long species = Reindeer, long? client = null, long coat = 0, long gender = 0, long reserve = Hemmeldal, double grams = 100000, long cm = 5000,
              long weapon = Rifle, bool counted = true, Action? beforeCommit = null)
    {
        var kill = ++kills;
        var e3 = $$"""{"event": 3, "individual": {{kill}}, "extended_species": {{species}}}""";
        using var con = state.Store.Open(account);
        if (beforeCommit is not null) con.Begin();
        con.Exec("INSERT INTO events (account_id, event, body) VALUES ($a, 1, ?)", $$"""{"event": 1, "individual": {{kill}}, "distance_cms": {{cm}}, "weapon_id": {{weapon}}, "ammunition_id": 52}""");
        con.Exec("INSERT INTO events (account_id, event, body) VALUES ($a, 3, ?)", e3);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)", kill, kill, species, e3);
        var page = JsonNode.Parse($$"""
            {"score": {{score}}, "species": {{species}}, "timestamp": "{{Iso(at ?? W0 + 60)}}", "texture_id": {{coat}}, "gender": {{gender}}, "reserve_id": {{reserve}}, "weight": {{grams}}}
            """)!;
        if (client is { } cs)
            page["content"] = new JsonObject { ["species"] = cs, ["event"] = "christmas" };
        con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", kill, page.ToJsonString());
        if (counted)
            Aggregates.OnHarvest(con, kill);
        if (beforeCommit is not null)
        {
            beforeCommit();
            con.Commit();
        }
        return kill;
    }

    static string Def(long id, string rule, string name = "Test Cup", long? from = null, long? until = null, string prizes = "[]", string? visibleFrom = null) =>
        $$"""{"id": {{id}}, "name": "{{name}}", "from": "{{Iso(from ?? W0)}}", "until": "{{Iso(until ?? W1)}}", {{(visibleFrom is null ? "" : $"\"visible_from\": \"{visibleFrom}\", ")}}"rule": {{rule}}, "prizes": {{prizes}}}""";

    void Load(params string[] defs) => state.LoadCompetitions(JsonNode.Parse("[" + string.Join(",", defs) + "]"));

    [Fact]
    public void TestACompetitionNameTheToastFontCannotDrawIsEnglishInTheTranslatedNotice()
    {
        state = New();
        state.Texts = new([], new() { ["cs"] = new() { ["k1000001.name"] = "Poh\u00E1r zv\u011B\u0159e", ["toast.comp"] = "\u00DAlovek zaps\u00E1n: {0}", ["toast.comp.place"] = ", m\u00EDsto {0}" } });
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        state.NoteLanguage(A, "cs_CZ");
        Kill(B, 100);
        Kill(A, 50);
        var toasts = Reply(state.HeartbeatReply(A, "{\"events\": []}"u8.ToArray()))["updates"]!.AsArray().Where(u => Py.Eq(u!["update"], 3)).Select(u => (string)u!["text"]!);
        Assert.Contains("\u00DAlovek zaps\u00E1n: Test Cup, m\u00EDsto 2", toasts);
    }

    /// <summary>The board of a competition, "handle:value" in rank order.</summary>
    string Board(long id) => string.Join(" ", state.CompetitionDetails(id, A, 1, "")!["rows"]!.AsArray().Select(r => $"{r!["handle"]}:{r["value"]!.GetValue<double>().ToString(System.Globalization.CultureInfo.InvariantCulture)}"));

    // a rare Yule Cat (coat 109) counts where a rule lists it (the operator adds 109 to 111 to the Yule Cat rule); a coat the rule does not list does not
    [Fact]
    public void TestARareCoatCountsOnlyWhereTheRuleListsIt()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 49, "coats": [2, 109], "metric": "score"}""", "Yule Cat"));
        Kill(A, 10, species: 49, coat: 109);
        Kill(B, 20, species: 49, coat: 110);
        Kill(C, 30, species: 49, coat: 2);
        Assert.Equal("charlie:30 alpha:10", Board(1_000_001));
    }

    [Fact]
    public void TestNamesComeBackInTheRequestsLanguageAndStayEnglishWhereTheTextsLackThem()
    {
        state = New(new("season", "SEASON", [], DateTimeOffset.FromUnixTimeSeconds(W0), DateTimeOffset.FromUnixTimeSeconds(W1)));
        state.Texts = new([], new()
        {
            ["fr"] = new()
            {
                ["k1000001.name"] = "Coupe d'essai", ["kplace.1"] = "{0} : 1re place", ["t.Test Medal"] = "Médaille d'essai", ["coat.87"] = "Foyer",
                ["toast.comp"] = "Récolte comptée : {0}", ["toast.comp.place"] = " : place {0}",
            },
        });
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""), Def(1_000_002, """{"species": 8, "coats": [87], "metric": "score"}""", name: "Other Cup"));
        string Names(string? lang) => string.Join("|", state.CompetitionsList(A, lang)["competitions"]!.AsArray().OrderBy(c => (long)c!["id"]!).Select(c => (string)c!["name"]!));
        Assert.Equal("Coupe d'essai|Other Cup", Names("fr"));  // a missing key: English
        Assert.Equal("Test Cup|Other Cup", Names(null));  // an old launcher sends no language
        Assert.Equal("Test Cup|Other Cup", Names("de"));
        var details = state.CompetitionDetails(1_000_002, A, 1, "", "fr")!;
        Assert.Equal("Foyer", (string)details["rule"]!["coats"]![0]!["name"]!);
        Assert.Equal("Hearth", (string)state.CompetitionDetails(1_000_002, A, 1, "")!["rule"]!["coats"]![0]!["name"]!);
        Assert.Equal("Coupe d'essai", (string)state.CompetitionDetails(1_000_001, A, 1, "", "fr")!["name"]!);
        Assert.Equal("Coupe d'essai|Other Cup", string.Join("|", state.EventPanel(A, "fr", "https://web.test")!["competitions"]!.AsArray().Select(c => (string)c!["name"]!)));
        Assert.Equal("Test Cup|Other Cup", string.Join("|", state.EventPanel(A, null, "https://web.test")!["competitions"]!.AsArray().Select(c => (string)c!["name"]!)));

        using (var con = state.Store.Open(A))
        {
            // an OLD row (no place of its own): the place is the account's row of competition_prizes
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "1", O("""{"id": 1, "name": "Test Cup: 1st place", "competition_id": 1000001, "competition_name": "Test Cup", "ts": 1}"""));
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "2", O("""{"id": 2, "name": "Test Medal", "ts": 2}"""));
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "3", O("""{"id": 3, "name": "Other Cup: 3rd place", "competition_id": 1000002, "competition_name": "Other Cup", "ts": 3}"""));
            con.Exec("INSERT INTO competition_prizes (competition, place, account_id, kill, value, em, gm, ts) VALUES (1000001, 4294967297, $a, 1, 1, 0, 0, 1)");  // a shared first place's second hunter
        }
        string Trophies(string? lang) => string.Join("|", state.PublicTrophies(A, 1, lang)["rows"]!.AsArray().OrderBy(r => (string)r!["date"]!).Select(r => $"{r!["name"]}/{r["competition"]}"));
        // the medal (t.), place 1 (template) and a trophy whose competition has no row in competition_prizes (English name)
        Assert.Equal(3, Trophies("fr").Split('|').Intersect(["Médaille d'essai/", "Coupe d'essai : 1re place/Coupe d'essai", "Other Cup: 3rd place/Other Cup"]).Count());
        Assert.Equal(3, Trophies(null).Split('|').Intersect(["Test Medal/", "Test Cup: 1st place/Test Cup", "Other Cup: 3rd place/Other Cup"]).Count());

        // the game's Trophy/list sends no language: the account's latest launch language
        string Game(string? lang) => string.Join("|", Reply(state.TrophyListReply(A, [], lang)!)["trophies"]!.AsArray().Select(t => (string)t!["name"]!).Order());
        Assert.Equal("Other Cup: 3rd place|Test Cup: 1st place|Test Medal", Game(null));
        state.NoteLanguage(A, "fr_FR");
        Assert.Equal("Coupe d'essai : 1re place|Médaille d'essai|Other Cup: 3rd place", Game(null));
        Assert.Equal("Other Cup: 3rd place|Test Cup: 1st place|Test Medal", Game("de"));  // a language the request names wins over the launch's

        // the toast: the launch language, the name and the place in it
        Kill(B, 100);
        Kill(A, 50);
        var notice = Reply(state.HeartbeatReply(A, "{\"events\": []}"u8.ToArray()))["updates"]!.AsArray().Where(u => Py.Eq(u!["update"], 3)).Select(u => (string)u!["text"]!).First(t => t.Contains("Récolte"));
        Assert.Equal("Récolte comptée : Coupe d'essai : place 2", notice);
    }

    [Fact]
    public void TestTheBestScoreRanksHighestFirstTiesGoToTheEarlierKillThenTheLowerAccountAndTheWindowExcludesItsEnd()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        Kill(A, 100, at: W0);  // the window's first second counts
        Kill(A, 90);
        Kill(B, 100, at: W0 + 10);  // as good as A, later
        Kill(E, 100, at: W0);  // as good as A, at the same time: the lower account id first
        Kill(C, 150, at: W1);  // the window's end does not count
        Kill(C, 120, at: W0 - 1);
        Kill(D, 200, species: Moose);  // another species
        Kill(D, 180, species: Reindeer + 100);  // a non-typical rack counts for its species
        Assert.Equal("delta:180 echo:100 alpha:100 bravo:100", Board(1_000_001));
    }

    [Fact]
    public void TestLowestLeavesOutAValueOf0AndTheMetricsReadWeightAndDistanceAndASumAddsTheBestN()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "distance", "order": "lowest"}""", "Closest"),
             Def(1_000_002, """{"species": 18, "metric": "score", "order": "lowest"}""", "Smallest"),
             Def(1_000_003, """{"species": 18, "metric": "weight", "pick": {"sum": 2}}""", "Heaviest two"));
        Kill(A, 40, cm: 5000, grams: 100000);
        Kill(A, 30, cm: 0, grams: 80000);  // no distance: on no distance board
        Kill(A, 0, cm: 100, grams: 500000);  // no score (refused or disqualified): on no board at all
        Kill(B, 50, cm: 3000, grams: 150000);
        Assert.Equal("bravo:30 alpha:50", Board(1_000_001));
        Assert.Equal("alpha:30 bravo:50", Board(1_000_002));
        Assert.Equal("alpha:180 bravo:150", Board(1_000_003));
    }

    [Fact]
    public void TestTheAntlersKeyKeepsOnlyTheTypicalOrTheNonTypicalWhitetail()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 0, "antlers": "typical", "metric": "score"}"""), Def(1_000_002, """{"species": 0, "antlers": "non_typical", "metric": "score"}""", "Cup 2"), Def(1_000_003, """{"species": 0, "metric": "score"}""", "Cup 3"));
        Kill(A, 10, species: 0);
        Kill(B, 20, species: 100);
        Assert.Equal("alpha:10", Board(1_000_001));
        Assert.Equal("bravo:20", Board(1_000_002));
        Assert.Equal("bravo:20 alpha:10", Board(1_000_003));
    }

    [Fact]
    public void TestTheRuleLeavesOutAnotherClientSpeciesCoatGenderReserveAndWeaponAndACrossbowFromABowRule()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "client_species": 62, "coats": [90], "gender": "male", "reserves": [6], "weapons": {"include": ["bow"], "exclude": ["crossbow"]}, "metric": "score"}"""));
        Kill(A, 10, client: 62, coat: 90, weapon: Longbow);
        Kill(B, 20, client: 162, coat: 90, weapon: Longbow, species: Reindeer + 100);  // a non-typical rack of the client species
        Kill(C, 99, client: 62, coat: 90, weapon: Crossbow);
        Kill(C, 98, client: 62, coat: 90, weapon: Rifle);
        Kill(C, 97, client: 62, coat: 2, weapon: Longbow);
        Kill(C, 96, client: 62, coat: 90, weapon: Longbow, gender: 1);
        Kill(C, 95, client: 62, coat: 90, weapon: Longbow, reserve: 2);
        Kill(C, 94, coat: 90, weapon: Longbow);  // no content record: not the client species
        Assert.Equal("bravo:20 alpha:10", Board(1_000_001));
    }

    [Fact]
    public void TestAHiddenDisqualifiedBannedOrRescoredHarvestLeavesOrMovesAtOnceAndTheCheckFindsNoDifference()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        var ka = Kill(A, 100);
        var kb = Kill(B, 90);
        Kill(C, 80);
        var kd = Kill(D, 70);
        Assert.Equal("alpha:100 bravo:90 charlie:80 delta:70", Board(1_000_001));
        void Change(long account, string sql, params object?[] args)
        {
            using var con = state.Store.Open(account);
            con.Exec(sql, args);
            Aggregates.Rebuild(con, account);  // as the hook point that made the change does
        }
        Change(A, "UPDATE harvests SET hidden = 1 WHERE account_id = $a AND kill_id = ?", ka);  // State.HideTrophy
        Change(B, "UPDATE harvests SET body = json_set(body, '$.score', 0) WHERE account_id = $a AND kill_id = ?", kb);  // admin ethics --apply
        Change(C, "UPDATE accounts SET banned = 1 WHERE id = $a");  // Store.Ban
        Change(D, "UPDATE harvests SET body = json_set(body, '$.score', 75) WHERE account_id = $a AND kill_id = ?", kd);  // a rescore
        Assert.Equal("delta:75", Board(1_000_001));
        var output = new StringWriter();
        Assert.Equal(0, CompetitionCheck.Run(state, output));
        Assert.Contains("1 rows recounted, 1 in competition_entries, 0 differ", output.ToString());
    }

    /// <summary>An aggregate whose rebuilds wait, to hold a refill open: every rebuild waits for <c>go</c> once done, and <c>started</c> is set when the first one is (#2055).</summary>
    sealed class SlowFill(IAggregate inner, ManualResetEventSlim started, ManualResetEventSlim go) : IAggregate
    {
        public string Table => inner.Table;
        public string Schema => inner.Schema;
        public string? Own => inner.Own;
        public string? Fingerprint(Db con) => inner.Fingerprint(con);
        public void OnHarvest(Db con, long kill) => inner.OnHarvest(con, kill);
        public int InTheSwap;  // rebuilds made after the temporary table is gone: the ones under the write lock

        public void Rebuild(Db con)
        {
            inner.Rebuild(con);
            if (con.Scalar("SELECT COUNT(*) FROM temp.sqlite_master WHERE name = ?", Table) is 0L)
                InTheSwap++;
            started.Set();  // after the first rebuild, so the build's snapshot is taken
            go.Wait();
        }
    }

    /// <summary>A blocking step on a thread of its own: on a busy machine a pool thread can come later than the wait for it allows.</summary>
    static Task OnOwnThread(Action step) => Task.Factory.StartNew(step, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [Fact]
    public void TestARefillSlowedDuringTheStartPassesFailsNoRequestStopsNoPassAndKeepsTheKillMadeMeanwhile()
    {
        state = New();
        Kill(A, 100);
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        using var started = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var fill = OnOwnThread(() => Aggregates.FillSwapped(state.Store, new SlowFill(CompetitionEntriesTable.Instance, started, go), "forced"));
        Assert.True(started.Wait(10_000));
        Kill(B, 50);  // a harvest's own transaction, while the refill is building
        state.RecountHunterscores();  // a start pass writes each account, and none waits for the refill
        go.Set();
        Assert.True(fill.Wait(30_000));
        Assert.Equal("alpha:100 bravo:50", Board(1_000_001));
    }

    [Fact]
    public void TestAHarvestOpenWhenTheRefillStartsIsNotLost()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        using var open = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim(true);
        var harvest = OnOwnThread(() => Kill(A, 100, beforeCommit: () => { open.Set(); release.Wait(); }));
        Assert.True(open.Wait(10_000));
        var fill = OnOwnThread(() => Aggregates.FillSwapped(state.Store, new SlowFill(CompetitionEntriesTable.Instance, new(), go), "forced"));
        Thread.Sleep(300);  // the refill is waiting for the harvest's transaction
        release.Set();
        Assert.True(Task.WhenAll(harvest, fill).Wait(30_000));
        Assert.Equal("alpha:100", Board(1_000_001));
    }

    [Fact]
    public void TestAFailedSwapClearsTheMarkSoTheNextReadRefillsTheTable()
    {
        state = New();
        Kill(A, 100);
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        using (var con = state.Store.Open())
            con.Exec("ALTER TABLE competition_voids RENAME TO voids_away");
        Assert.ThrowsAny<Exception>(() => Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""), Def(1_000_002, """{"species": 18, "metric": "score"}""", "Second Cup")));
        using (var con = state.Store.Open())
        {
            Assert.Null(con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'competition_entries'"));
            con.Exec("ALTER TABLE voids_away RENAME TO competition_voids");
        }
        Kill(B, 50, counted: false);
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));  // the settings are reverted: the table still has no mark, so it is filled again
        Assert.Equal("alpha:100 bravo:50", Board(1_000_001));
    }

    [Fact]
    public void TestAPassStepIsDoneAgainOnADatabaseLockedAndAnotherErrorStopsIt()
    {
        var runs = 0;
        StartPasses.Retry(() => { if (++runs == 1) throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5); });
        Assert.Equal(2, runs);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => StartPasses.Retry(() => throw new Microsoft.Data.Sqlite.SqliteException("constraint", 19)));
    }

    [Fact]
    public void TestManyAccountsHarvestingDuringTheBuildAreAllInTheTableAfterTheSwap()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        for (var i = 0; i < 40; i++)
            state.CreateAccount(100 + i, "h" + i);
        using var started = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var slow = new SlowFill(CompetitionEntriesTable.Instance, started, go);
        var fill = OnOwnThread(() => Aggregates.FillSwapped(state.Store, slow, "forced"));
        Assert.True(started.Wait(10_000));
        for (var i = 0; i < 40; i++)
            Kill(100 + i, 10 + i);  // more accounts than the swap's own catch-up takes
        go.Set();
        Assert.True(fill.Wait(30_000));
        Assert.Equal(0, slow.InTheSwap);  // a round outside the lock took all 40
        using var con = state.Store.Open();
        Assert.Equal(40L, con.Scalar("SELECT COUNT(*) FROM competition_entries"));
    }

    [Fact]
    public void TestAVoidAndADeletionByAnotherProcessDuringTheBuildSurviveTheSwap()
    {
        state = New();
        var voided = Kill(A, 100);
        Kill(B, 50);
        Kill(C, 40);
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        using var started = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var fill = OnOwnThread(() => Aggregates.FillSwapped(state.Store, new SlowFill(CompetitionEntriesTable.Instance, started, go), "forced"));
        Assert.True(started.Wait(10_000));  // the build holds its snapshot, with all three kills
        AnotherProcess(A, $"INSERT INTO competition_voids (competition, account_id, kill, reason, ts) VALUES (1000001, $a, {voided}, 'test', 0)");
        AnotherProcess(B, "DELETE FROM accounts WHERE id = $a");
        go.Set();
        Assert.True(fill.Wait(30_000));
        using var con = state.Store.Open();
        Assert.Equal($"{C}", string.Join(",", con.Rows("SELECT account_id FROM competition_entries").Select(r => (long)r[0])));
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM aggregate_touched"));
    }

    /// <summary>What an admin command run beside the server does: <paramref name="sql"/> and the account's rebuild in one transaction, by a second copy of the server assembly, which shares no static with this one, only the database.</summary>
    [Fact]
    public void TestAShadowedEntryIsOffTheBoardAndTheDryRunNamesItAndTheHeldOne()
    {
        state = New();
        var shadowed = Kill(A, 100);
        Kill(A, 60);
        var held = Kill(B, 80);
        foreach (var (account, kill, mark) in ((long, long, int)[])[(A, shadowed, 1), (B, held, 2)])
        {
            using var con = state.Store.Open(account);
            con.Exec("INSERT INTO expeditions (account_id, id, start_ts, shadowed) VALUES ($a, ?, ?, ?)", 70 + mark, W0, mark);
            con.Exec("UPDATE harvests SET body = json_set(body, '$.expedition_id', ?) WHERE account_id = $a AND kill_id = ?", 70 + mark, kill);
        }
        state.Store.Filter(true);
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", prizes: """[{"place": 1, "em": 400}]"""));
        string Board(long viewer) => string.Join(" ", state.CompetitionsList(viewer)["competitions"]![0]!["own"]!.ToJsonString());
        Assert.Contains("\"value\":100", Board(A));
        state.Clock = () => W1;
        var dry = state.CompetitionPrizes(false);
        Assert.Contains($"1000001 Test Cup: left off the board: account {A} kill {shadowed}", dry);
        Assert.Contains($"1000001 Test Cup: held, look before its prizes: account {B} kill {held}", dry);
        Assert.Contains(dry, l => l.StartsWith($"1000001 Test Cup: place 1: {B} "));
    }

    void AnotherProcess(long account, string sql)
    {
        var context = new AssemblyLoadContext("another process", isCollectible: true);
        var server = context.LoadFromAssemblyPath(typeof(Store).Assembly.Location);
        var store = Activator.CreateInstance(server.GetType(typeof(Store).FullName!)!, Db, null, false, false, null)!;
        var open = store.GetType().GetMethod("Open")!;
        using var con = (IDisposable)open.Invoke(store, [(long?)account])!;
        var db = con.GetType();
        db.GetMethod("Begin", [typeof(string), typeof(string)])!.Invoke(con, ["test", "test"]);
        db.GetMethod("Exec")!.Invoke(con, [sql, Array.Empty<object>()]);
        server.GetType(typeof(Aggregates).FullName!)!.GetMethod("Rebuild")!.Invoke(null, [con, account]);
        db.GetMethod("Commit")!.Invoke(con, null);
        context.Unload();
    }

    [Fact]
    public void TestTheNextStartClearsWhatAnEventCountsRefillLeftWhenTheServerWasKilled()
    {
        state = New();
        using var con = state.Store.Open();
        con.Exec("DELETE FROM aggregate_marks WHERE name = 'event_counts'");
        con.Exec("INSERT INTO aggregate_touched (aggregate, account_id, fill) VALUES ('event_counts', 0, 1), ('event_counts', 12345, NULL)");
        con.Begin();
        Aggregates.Migrate(con);  // the next start's schema step fills the table, which has no mark
        con.Commit();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM aggregate_touched"));
    }

    [Fact]
    public void TestAFillThatFollowsOneThatDiedClearsWhatItLeft()
    {
        state = New();
        Kill(A, 100);
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        using var con = state.Store.Open();
        con.Exec("INSERT INTO aggregate_touched (aggregate, account_id, fill) VALUES ('competition_entries', 0, 1), ('competition_entries', 12345, NULL)");
        state.FillCompetitions(true);
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM aggregate_touched"));
        Assert.Equal("alpha:100", Board(1_000_001));
    }

    [Fact]
    public void TestAKillMadeBeforeTheDefinitionCountsOnceItIsReadAndAChangeOrRemovalRefillsTheBoard()
    {
        state = New();
        Kill(A, 100);
        Kill(B, 50, coat: 90);
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        Assert.Equal("alpha:100 bravo:50", Board(1_000_001));
        Load(Def(1_000_001, """{"species": 18, "coats": [90], "metric": "score"}"""));
        Assert.Equal("bravo:50", Board(1_000_001));
        Load();
        Assert.Null(state.CompetitionDetails(1_000_001, A, 1, ""));
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM competition_entries"));
    }

    /// <summary>From now on another process takes every refill of competition_entries over, and leaves the table marked <paramref name="mark"/>.</summary>
    void TakeOverRefills(string mark)
    {
        using var con = state.Store.Open();
        con.Script($"CREATE TRIGGER taken AFTER INSERT ON aggregate_touched WHEN NEW.account_id = 0 BEGIN UPDATE aggregate_touched SET fill = 0 WHERE account_id = 0; INSERT OR REPLACE INTO aggregate_marks (name, fingerprint) VALUES ('competition_entries', '{mark.Replace("'", "''")}'); END");
    }

    void EndTakeOvers()
    {
        using var con = state.Store.Open();
        con.Script("DROP TRIGGER taken");
    }

    string? EntriesMark()
    {
        using var con = state.Store.Open();
        return con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'competition_entries'") as string;
    }

    [Theory]
    [InlineData(false)]  // the next look applies the edit
    [InlineData(true)]  // the edit is taken back meanwhile
    public void TestARefillTakenOverWithOtherDefinitionsIsTriedAgainAtTheNextLook(bool takenBack)
    {
        state = New();
        Kill(A, 100);
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file, null) { Log = log.Add };
        void Look(string? def)
        {
            if (def is not null)
            {
                File.WriteAllText(file, SettingsJson($$"""{"competitions": [{{def}}]}"""));
                File.SetLastWriteTimeUtc(file, new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
            }
            watch.Check();
        }
        var before = Def(1_000_001, """{"species": 18, "metric": "score"}""");
        Look(before);
        var mark = EntriesMark();
        TakeOverRefills("other definitions");

        Look(Def(1_000_002, """{"species": 18, "metric": "score"}"""));

        Assert.Equal([1_000_001L], state.Competitions.Select(c => c.Id));
        Assert.Contains(log, l => l.Contains("tried again at the next look") && l.Contains("another refill took over"));
        EndTakeOvers();
        Look(takenBack ? before : null);
        Assert.Equal(takenBack ? 1_000_001 : 1_000_002, state.Competitions.Single().Id);
        Assert.Equal("alpha:100", Board(state.Competitions.Single().Id));
        Assert.Equal(takenBack, EntriesMark() == mark);
        Assert.NotNull(EntriesMark());
    }

    [Fact]
    public void TestAfterARefillThatFailedTheNextReadFillsAgainEvenWhenTheMarkIsThere()
    {
        state = New();
        Kill(A, 100);
        var before = Def(1_000_001, """{"species": 18, "metric": "score"}""");
        Load(before);
        var mark = EntriesMark()!;
        TakeOverRefills("other definitions");
        Assert.ThrowsAny<InvalidOperationException>(() => Load(Def(1_000_002, """{"species": 18, "metric": "score"}""")));
        EndTakeOvers();
        using (var con = state.Store.Open())  // the other process writes the previous list's mark after all, without the harvests made meanwhile
        {
            con.Exec("DELETE FROM competition_entries");
            con.Exec("INSERT OR REPLACE INTO aggregate_marks (name, fingerprint) VALUES ('competition_entries', ?)", mark);
        }

        Load(before);

        Assert.Equal("alpha:100", Board(1_000_001));
    }

    [Fact]
    public void TestTheStartTriesARefillThatWasTakenOverOnceMore()
    {
        state = New();
        Kill(A, 100);
        using (var con = state.Store.Open())  // takes over the first refill only
            con.Script("CREATE TRIGGER taken AFTER INSERT ON aggregate_touched WHEN NEW.account_id = 0 AND NOT EXISTS (SELECT 1 FROM aggregate_marks WHERE name = 'taken once') BEGIN UPDATE aggregate_touched SET fill = 0 WHERE account_id = 0; INSERT INTO aggregate_marks (name, fingerprint) VALUES ('taken once', ''); END");

        state.LoadCompetitions(JsonNode.Parse($"[{Def(1_000_001, """{"species": 18, "metric": "score"}""")}]"), again: true);

        Assert.Equal("alpha:100", Board(1_000_001));
    }

    [Fact]
    public void TestARefillTakenOverByOneOfTheSameDefinitionsIsASuccessAndNothingToDoRefillsNothing()
    {
        state = New();
        var def = Def(1_000_001, """{"species": 18, "metric": "score"}""");
        Load(def);
        var mark = EntriesMark()!;
        Load();
        TakeOverRefills(mark);

        Load(def);  // taken over, by the same definitions

        Assert.Equal([1_000_001L], state.Competitions.Select(c => c.Id));
        EndTakeOvers();
        using (var con = state.Store.Open())
            con.Script("CREATE TRIGGER refilled BEFORE INSERT ON aggregate_touched BEGIN SELECT RAISE(ABORT, 'refilled'); END");
        Assert.Null(state.FillCompetitions(false));
    }

    [Fact]
    public void TestAnEditOfSettingsJsonIsAppliedByTheWatchAndAWrongDefinitionKeepsThePreviousListAndSaysWhy()
    {
        state = New();
        Kill(A, 100);
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        void Write(string json)
        {
            File.WriteAllText(file, SettingsJson(json));
            File.SetLastWriteTimeUtc(file, new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file, null) { Log = log.Add };
        Write($$"""{"competitions": [{{Def(1_000_001, """{"species": 18, "metric": "score"}""")}}]}""");
        watch.Check();
        Assert.Equal("alpha:100", Board(1_000_001));
        Write($$"""{"competitions": [{{Def(1_000_001, """{"species": 18, "metric": "score"}""")}}, {{Def(5, """{"species": 18, "metric": "score"}""", "Bad id")}}]}""");
        watch.Check();
        Write($$"""{"competitions": [{{Def(1_000_002, """{"species": 18, "coats": [12345], "metric": "score"}""", "Unknown coat")}}]}""");
        watch.Check();
        Assert.Equal([1_000_001L], state.Competitions.Select(c => c.Id));
        Assert.Contains(log, l => l.StartsWith("settings: not applied, every setting in force stays: competitions") && l.Contains("at least 1000000"));  // the file's own check
        Assert.Contains(log, l => l.StartsWith("competitions: not applied") && l.Contains("coat 12345 is not known"));  // the catalogue's, as at the start
        Write($$"""{"competitions": [{{Def(1_000_004, """{"species": 18, "metric": "score"}""", "Late reveal", visibleFrom: "2d ")}}]}""");
        watch.Check();
        Assert.Equal([1_000_001L], state.Competitions.Select(c => c.Id));
        Assert.Contains(log, l => l.StartsWith("settings: not applied, every setting in force stays: competitions") && l.Contains("1000004") && l.Contains("visible_from"));
        using (var con = state.Store.Open())
            con.Exec("ALTER TABLE competition_voids RENAME TO voids_away");  // the refill of the next edit fails halfway
        Write($$"""{"competitions": [{{Def(1_000_003, """{"species": 18, "metric": "score"}""", "Refill fails")}}]}""");
        watch.Check();
        Assert.Contains(log, l => l.StartsWith("settings: not applied") && l.Contains("tried again at the next look"));
        Assert.Equal([1_000_001L], state.Competitions.Select(c => c.Id));  // the list in force is the one the table was filled under, as the log says
        Assert.Equal("alpha:100", Board(1_000_001));  // the fill was rolled back
        using (var con = state.Store.Open())
            con.Exec("ALTER TABLE voids_away RENAME TO competition_voids");
        Kill(B, 50, counted: false);
        Write($$"""{"competitions": [{{Def(1_000_001, """{"species": 18, "metric": "score"}""")}}]}""");  // the edit is taken back: the table, which lost its mark, is filled again
        watch.Check();
        Assert.Equal("alpha:100 bravo:50", Board(1_000_001));
        Write("{}");
        watch.Check();
        Assert.Empty(state.Competitions);
    }

    [Fact]
    public void TestTheHeartbeatAfterACountedKillCarriesTheNoticeAndOneThatDoesNotCountNone()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Top Reindeer"));
        JsonNode[] Notices(long account) => [.. Reply(state.HeartbeatReply(account, "{\"events\": []}"u8.ToArray()))["updates"]!.AsArray()
            .Where(u => Py.Eq(u!["update"], 3) && ((string?)u["text"])?.Contains("competition") == true).Select(u => u!)];
        Kill(B, 100);
        Kill(A, 50);
        Assert.Equal("Harvest counted for competition Top Reindeer: you are now in place 2", (string?)Assert.Single(Notices(A))["text"]);
        Kill(A, 40);  // counted, the place stays
        Assert.Equal("Harvest counted for competition Top Reindeer", (string?)Assert.Single(Notices(A))["text"]);
        Kill(A, 40, species: Moose);
        Assert.Empty(Notices(A));
        Kill(C, 100);
        Assert.Equal("Harvest counted for competition Top Reindeer: you are now in place 1", (string?)Assert.Single(Notices(C))["text"]);  // as good as bravo: the place is shared
    }

    /// <summary>The first page's rows as `place:handle`.</summary>
    string Places(long id, int page = 1) => string.Join(" ", state.CompetitionDetails(id, A, page, "")!["rows"]!.AsArray().Select(r => $"{r!["rank"]}:{r["handle"]}"));

    [Fact]
    public void TestEqualResultsShareAPlaceAndATieUsesOnePlaceForEveryRead()
    {
        state = New(new("season", "SEASON", [], DateTimeOffset.FromUnixTimeSeconds(W0), DateTimeOffset.FromUnixTimeSeconds(W1)));
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        Kill(A, 100, at: W0 + 10);
        Kill(B, 100, at: W0 + 20);
        Kill(C, 90, at: W0 + 10);
        Kill(D, 90, at: W0 + 20);
        Kill(E, 80);
        Assert.Equal("1:alpha 1:bravo 2:charlie 2:delta 3:echo", Places(1_000_001));
        var details = state.CompetitionDetails(1_000_001, B, 1, "")!;
        Eq("""{"rank": 1, "value": 100, "row": 2}""", details["own"]!);
        Assert.Equal(80, details["podium"]!.GetValue<double>());
        Eq("""{"rank": 2, "value": 90, "row": 4}""", state.CompetitionsList(D)["competitions"]![0]!["own"]!);
        var panel = state.EventPanel(D, null, "https://web.test")!["competitions"]![0]!;
        Assert.Equal("1,1,2", string.Join(",", panel["top"]!.AsArray().Select(r => (int)r!["rank"]!)));
        Assert.Equal((2, 80), ((int)panel["own"]!["rank"]!, panel["podium"]!.GetValue<double>()));
    }

    [Fact]
    public void TestLowestSumsAndValuesAlikeOnlyOnThePageAreRankedByTheStoredResult()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 49, "metric": "score", "order": "lowest"}""", "Smallest"), Def(1_000_002, """{"species": 18, "metric": "weight", "pick": {"sum": 2}}""", "Heaviest two"));
        Kill(A, 10, species: 49, at: W0 + 1);
        Kill(B, 10, species: 49, at: W0 + 2);
        Kill(C, 10.000001, species: 49);  // shown as 10 too
        Assert.Equal("1:alpha 1:bravo 2:charlie", Places(1_000_001));
        // 100.1 + 200.2 and 100.2 + 200.1 differ in the last bit of a double
        Kill(A, grams: 100100, at: W0 + 1);
        Kill(A, grams: 200200, at: W0 + 1);
        Kill(B, grams: 100200, at: W0 + 2);
        Kill(B, grams: 200100, at: W0 + 2);
        Kill(C, grams: 100000);
        Kill(C, grams: 200000);
        Assert.Equal("1:alpha 1:bravo 2:charlie", Places(1_000_002));
    }

    [Fact]
    public void TestABannedOrVoidedHunterLeavesATieAndTheOthersKeepTheirPlace()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        foreach (var account in (long[])[A, B, C])
            Kill(account, 100);
        Kill(D, 90);
        using (var con = state.Store.Open(B))
        {
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = $a");
            Aggregates.Rebuild(con, B);
        }
        Assert.True(state.CompetitionVoid(1_000_001, "charlie", null, "").Ok);
        Assert.Equal("1:alpha 2:delta", Places(1_000_001));
    }

    [Fact]
    public void TestATieOverTheBorderOfTwoPagesKeepsItsPlaceAndTheRowNamesThePage()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        for (var i = 1; i <= 22; i++)
        {
            state.CreateAccount(100 + i, $"hunter{i}");
            Kill(100 + i, i <= 19 ? 200 - i : 100, at: W0 + 60 + i);  // 19 places of one, then three share the 20th
        }
        Assert.EndsWith("19:hunter19 20:hunter20", Places(1_000_001));
        Assert.Equal("20:hunter21 20:hunter22", Places(1_000_001, 2));
        var second = state.CompetitionDetails(1_000_001, 122, 2, "")!;
        Eq("""{"rank": 20, "value": 100, "row": 22}""", second["own"]!);
        Assert.Equal(197, second["podium"]!.GetValue<double>());
    }

    [Fact]
    public void TestEveryHunterOfASharedPlaceIsPaidOnceInFullAndACompetitionWithARowIsPaid()
    {
        state = New();
        const string Prizes = """[{"place": 1, "em": 400, "trophy": "test_comp_gold"}, {"place": 2, "em": 200, "gm": 50}, {"place": 3, "em": 100}]""";
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Top Reindeer", prizes: Prizes), Def(1_000_002, """{"species": 49, "metric": "score"}""", "Old Cup", prizes: Prizes));
        const long F = 21, G = 22;
        state.CreateAccount(F, "foxtrot");
        state.CreateAccount(G, "golf");
        long[] all = [A, B, C, D, E, F, G];
        foreach (var (i, score) in new[] { 100, 100, 100, 90, 80, 80, 70 }.Index())
            Kill(all[i], score, at: W0 + 60 + i);  // within a shared place the earlier first
        Kill(A, 5, species: 49);
        using (var con = state.Store.Open())  // paid before by hand: the place went to nobody
            con.Exec("INSERT INTO competition_prizes (competition, place, account_id, kill, value, em, gm, ts) VALUES (1000002, 3, 0, 0, 0, 0, 0, 1)");
        double Em(long account) => Py.D(state.Wallet(account)["em"]);
        var before = all.Select(Em).ToArray();
        state.Clock = () => W1;
        string[] Winners(List<string> lines) => [.. lines.Where(l => l.StartsWith("1000001")).Select(l => l["1000001 Top Reindeer: ".Length..])];

        Assert.Equal(
            ["place 1: 12 alpha, 100 (score): would give 400 em$, the trophy test_comp_gold", "place 1 (shared): 8 bravo, 100 (score): would give 400 em$, the trophy test_comp_gold",
             "place 1 (shared): 9 charlie, 100 (score): would give 400 em$, the trophy test_comp_gold", "place 2: 10 delta, 90 (score): would give 200 em$, 50 gm$",
             "place 3: 11 echo, 80 (score): would give 100 em$", "place 3 (shared): 21 foxtrot, 80 (score): would give 100 em$"],
            Winners(state.CompetitionPrizes(false)));
        state.CompetitionPrizes(true);

        Assert.Equal([400, 400, 400, 200, 100, 100, 0], all.Select((a, i) => Em(a) - before[i]));
        using (var con = state.Store.Open())
            Assert.Equal([$"1:{A}", $"2:{D}", $"3:{E}", $"4294967297:{B}", $"4294967299:{F}", $"8589934593:{C}"],
                         con.Rows("SELECT place, account_id FROM competition_prizes WHERE competition = 1000001 ORDER BY place").Select(r => $"{r[0]}:{r[1]}"));
        foreach (var account in all)
        {
            using var con = state.Store.Open(account);
            Assert.Equal(account == G ? 0L : 1L, con.Scalar("SELECT COUNT(*) FROM messages WHERE account_id = $a AND sender = ?", State.SYSTEM_SENDER));
            Assert.Equal(account is A or B or C ? 1L : 0L, con.Scalar("SELECT COUNT(*) FROM trophies WHERE account_id = $a AND json_extract(node, '$.name') = 'Top Reindeer: 1st place'"));
        }

        Kill(G, 500);  // the board changes after the payment
        var after = all.Select(Em).ToArray();
        var again = state.CompetitionPrizes(true);
        Assert.Equal(
            ["place 1: paid already (account 12)", "place 1 (shared): paid already (account 8)", "place 1 (shared): paid already (account 9)", "place 2: paid already (account 10)",
             "place 3: paid already (account 11)", "place 3 (shared): paid already (account 21)"],
            Winners(again));
        Assert.Contains("1000002 Old Cup: place 3: paid already (nobody)", again);
        Assert.Equal(after, all.Select(Em));
    }

    [Fact]
    public void TestOnePrizeRunWritesToEachWinnerInHisOwnLanguage()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Top Reindeer", prizes: """[{"place": 1, "em": 400}, {"place": 2, "gm": 50}]"""));
        state.NoteLanguage(A, "de_DE");
        state.NoteLanguage(B, "fr_FR");
        Kill(A, 100);
        Kill(B, 90);
        state.Clock = () => W1;
        state.CompetitionPrizes(true);
        string Inbox(long account)
        {
            using var con = state.Store.Open(account);
            return (string)con.Scalar("SELECT content FROM messages WHERE account_id = $a AND sender = ?", State.SYSTEM_SENDER)!;
        }
        Assert.Equal("Herzlichen Gl\u00FCckwunsch: Sie haben im Wettbewerb \u201ETop Reindeer\u201C den 1. Platz erreicht. Ihr Preis: 400 em$.", Inbox(A));
        Assert.Equal("F\u00E9licitations : vous avez obtenu la 2e place dans la comp\u00E9tition \u00AB Top Reindeer \u00BB. Votre prix : 50 gm$.", Inbox(B));
    }

    [Fact]
    public void TestThePrizesArePaidOnceAfterTheEndAndTheDryRunListsTheSame()
    {
        state = New();
        const string Prizes = """[{"place": 1, "em": 400, "trophy": "test_comp_gold"}, {"place": 2, "em": 200, "gm": 50}, {"place": 3, "em": 100}]""";
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Top Reindeer", prizes: Prizes));
        Kill(A, 100);
        Kill(B, 90);
        Kill(C, 80);
        using (var con = state.Store.Open(C))
            con.Exec("DELETE FROM wallet WHERE account_id = $a");  // no wallet row: not paid, in the dry run as with --apply
        double Em(long account) => Py.D(state.Wallet(account)["em"]);
        var (emA, emB) = (Em(A), Em(B));

        Assert.Contains("ends at", Assert.Single(state.CompetitionPrizes(true), l => l.StartsWith("1000001")));
        state.Clock = () => W1;
        state.Store.ReadOnly();  // as `admin competition-prizes` opens the database for a dry run
        var dry = state.CompetitionPrizes(false);
        Assert.Contains("1000001 Top Reindeer: place 1: 12 alpha, 100 (score): would give 400 em$, the trophy test_comp_gold", dry);
        Assert.Contains(dry, l => l.StartsWith("  kill 1 at ") && l.Contains("weapon 50 Test Carbine, ammunition 52 Test Round, distance 50 m, hits 1, flags: none"));
        Assert.Contains("1000001 Top Reindeer: place 3: 9 charlie, 80 (score): would NOT be given, the account has no wallet", dry);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => state.CompetitionPrizes(true));  // the dry run's database cannot be written
        state.Store.ReadOnly(false);
        Assert.Equal(emA, Em(A));

        var refused = state.CompetitionPrizes(true);  // all or nothing: a row would mark the whole competition paid
        Assert.Contains("1000001 Top Reindeer: place 3: 9 charlie, 80 (score): NOT given, the account has no wallet", refused);
        Assert.DoesNotContain(refused, l => l.Contains(": gave "));
        Assert.Equal((emA, emB), (Em(A), Em(B)));
        Assert.True(state.CompetitionVoid(1_000_001, "charlie", null, "no wallet").Ok);

        var applied = state.CompetitionPrizes(true);
        Assert.Contains("1000001 Top Reindeer: place 1: 12 alpha, 100 (score): gave 400 em$, the trophy test_comp_gold", applied);
        Assert.Contains("1000001 Top Reindeer: place 2: 8 bravo, 90 (score): gave 200 em$, 50 gm$", applied);
        Assert.Equal((emA + 400, emB + 200), (Em(A), Em(B)));
        using (var con = state.Store.Open(A))
        {
            var trophy = JsonNode.Parse((string)con.Scalar("SELECT node FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list'")!)!;
            Eq("""[1000001, "Top Reindeer", "Top Reindeer: 1st place"]""", T(trophy["competition_id"], trophy["competition_name"], trophy["name"]));
            Assert.Contains(con.Rows("SELECT body FROM pending WHERE account_id = $a").Select(r => JsonNode.Parse((string)r[0])!), u => Py.Eq(u["update"], 15) && Py.Eq(u["type"], "em"));
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM wallet_log WHERE account_id = $a AND summary = 'Top Reindeer prize'"));
        }
        Assert.Contains("1000001 Top Reindeer: place 3: nobody", applied);
        Assert.Equal(["1000001 Top Reindeer: place 1: paid already (account 12)", "1000001 Top Reindeer: place 2: paid already (account 8)", "1000001 Top Reindeer: place 3: nobody", "applied"], state.CompetitionPrizes(true));
        Assert.Equal((emA + 400, emB + 200), (Em(A), Em(B)));
    }

    [Fact]
    public void TestABalanceThatWouldStayBelowZeroRefusesTheWholeCompetition()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Top Reindeer", prizes: """[{"place": 1, "em": 400}, {"place": 2, "em": 200}]"""));
        Kill(A, 100);
        Kill(B, 90);
        using (var con = state.Store.Open(B))
            con.Exec("UPDATE wallet SET amount = -500 WHERE account_id = $a AND currency = 'em'");
        double Em(long account) => Py.D(state.Wallet(account)["em"]);
        var emA = Em(A);
        state.Clock = () => W1;
        Assert.Contains("1000001 Top Reindeer: place 2: 8 bravo, 90 (score): would NOT be given, the balance would stay below 0", state.CompetitionPrizes(false));
        var applied = state.CompetitionPrizes(true);
        Assert.Contains("1000001 Top Reindeer: place 2: 8 bravo, 90 (score): NOT given, the balance would stay below 0", applied);
        Assert.DoesNotContain(applied, l => l.Contains(": gave "));
        Assert.Equal((emA, -500), (Em(A), Em(B)));
        using var check = state.Store.Open();
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM competition_prizes"));
    }

    [Fact]
    public void TestSumsAreComparedExactlyHoweverBig()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score", "pick": {"sum": 2}}"""));
        // 17 digits, past a decimal cast's 15; both round to the double 1e16
        Kill(A, 1e16, at: W0 + 1);
        Kill(A, 0.5, at: W0 + 1);
        Kill(B, 1e16, at: W0 + 2);
        Kill(B, 1, at: W0 + 2);
        Kill(C, 1000000000000001);
        Kill(C, 1);
        Kill(D, 1000000000000000);
        Kill(D, 1);
        Assert.Equal("1:bravo 2:alpha 3:charlie 4:delta", Places(1_000_001));
    }

    [Fact]
    public async Task TestAnApplyThatWaitsForTheWriteLockPaysTheBoardAsItIsThen()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Top Reindeer", prizes: """[{"place": 1, "em": 400}]"""));
        Kill(A, 100);
        Kill(B, 90);
        state.Clock = () => W1;
        Task<List<string>> pay;
        using (var writer = state.Store.Open(A))
        {
            writer.Begin();
            pay = Task.Run(() => state.CompetitionPrizes(true));
            await Task.Delay(500);  // the command now waits for the lock
            writer.Exec("UPDATE accounts SET banned = 1 WHERE id = $a");
            writer.Commit();
        }
        Assert.Equal(["1000001 Top Reindeer: place 1: 8 bravo, 90 (score): gave 400 em$", "applied"], await pay);
    }

    [Fact]
    public void TestAPartlyRecordedCompetitionPaysNobodyAndNamesThePlacesWithoutARow()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Top Reindeer", prizes: """[{"place": 1, "em": 400}, {"place": 2, "em": 200}, {"place": 3, "em": 100}]"""));
        Kill(A, 100);
        Kill(B, 90);
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO competition_prizes (competition, place, account_id, kill, value, em, gm, ts) VALUES (1000001, 1, 12, 1, 100, 400, 0, 1)");
        var emB = Py.D(state.Wallet(B)["em"]);
        state.Clock = () => W1;
        Assert.Equal(
            ["1000001 Top Reindeer: place 1: paid already (account 12)",
             "1000001 Top Reindeer: place 2: no payment recorded, nobody is paid: a competition with a recorded payment counts as paid as a whole. On the board at this place now: 8 bravo; give by hand what is still owed",
             "1000001 Top Reindeer: place 3: nobody", "applied"],
            state.CompetitionPrizes(true));
        Assert.Equal(emB, Py.D(state.Wallet(B)["em"]));
    }

    [Fact]
    public void TestAbsurdClientValuesAreSummedWithoutThrowing()
    {
        state = New();
        Kill(A, grams: 1e34);  // made before the definition is read: no place is asked for them
        Kill(A, grams: 1e34);
        Kill(B, grams: 100000);
        Kill(B, grams: 100000);
        Load(Def(1_000_001, """{"species": 18, "metric": "weight", "pick": {"sum": 2}}""", prizes: """[{"place": 1, "em": 400}]"""));
        Assert.Equal("1:alpha 2:bravo", Places(1_000_001));
        Kill(C, grams: double.MaxValue);
        Kill(C, grams: double.MaxValue);
        Assert.Equal("1:charlie 2:alpha 3:bravo", Places(1_000_001));
        Assert.NotEmpty(state.CompetitionsList(C).ToJsonString());
        state.Clock = () => W1;
        Assert.Contains(state.CompetitionPrizes(false), l => l.Contains("place 1: 9 charlie"));
    }

    [Fact]
    public void TestAVoidedKillOrAccountLeavesTheBoardForGood()
    {
        state = New();
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}"""));
        var ka = Kill(A, 100);
        Kill(A, 60);
        Kill(B, 90);
        Assert.True(state.CompetitionVoid(1_000_001, "alpha", ka, "photo shows another animal").Ok);
        Assert.Equal("bravo:90 alpha:60", Board(1_000_001));
        Assert.True(state.CompetitionVoid(1_000_001, "bravo", null, "").Ok);
        Kill(B, 95);  // a later kill of a voided account does not count either
        Assert.Equal("alpha:60", Board(1_000_001));
        Assert.False(state.CompetitionVoid(1_000_009, "alpha", null, "").Ok);
        Assert.Equal(0, CompetitionCheck.Run(state, new StringWriter()));
    }

    [Fact]
    public async Task TestAHiddenCompetitionCountsButIsNotShownOrToldUntilItsVisibleFromByTimeAlone()
    {
        var reveal = W0 + 7200;
        state = New(new("season", "SEASON", [], DateTimeOffset.FromUnixTimeSeconds(W0), DateTimeOffset.FromUnixTimeSeconds(W1)));
        Load(Def(1_000_001, """{"species": 18, "metric": "score"}""", "Open Cup"), Def(1_000_002, """{"species": 18, "metric": "score"}""", "Hidden Cup", visibleFrom: Iso(reveal)));
        JsonNode[] Notices(long account) => [.. Reply(state.HeartbeatReply(account, "{\"events\": []}"u8.ToArray()))["updates"]!.AsArray()
            .Where(u => Py.Eq(u!["update"], 3) && ((string?)u["text"])?.Contains("competition") == true).Select(u => u!)];
        Kill(B, 100);
        Kill(A, 50);
        Assert.Equal("Harvest counted for competition Open Cup: you are now in place 2", (string?)Assert.Single(Notices(A))["text"]);  // nothing of the hidden one
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, state, tmp), tmp);
        Task<Reply> Get(string path) => server.SendAsync("GET", "web.test", path, [("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(A, TimeSpan.FromHours(1))}")]);
        async Task<string> Shown() => string.Join(" ", JsonNode.Parse((await Get("/account/competitions")).Body)!["competitions"]!.AsArray().Select(c => (long)c!["id"]!))
                                      + " / " + string.Join(" ", state.EventPanel(A, null, "https://web.test")!["competitions"]!.AsArray().Select(c => (long)c!["id"]!));
        Assert.Equal("1000001 / 1000001", await Shown());
        var hidden = await Get("/account/competitions/1000002");
        Assert.Equal(404, hidden.Status);
        Assert.Contains("no_competition", System.Text.Encoding.UTF8.GetString(hidden.Body));

        state.Clock = () => reveal;  // by time alone: no reload
        Assert.Equal("1000001 1000002 / 1000001 1000002", await Shown());
        Assert.Equal(200, (await Get("/account/competitions/1000002")).Status);
        Assert.Equal("bravo:100 alpha:50", Board(1_000_002));  // counted while hidden
        Kill(A, 70);
        Assert.Contains("Hidden Cup", string.Join(" ", Notices(A).Select(n => (string?)n["text"])));
        Assert.Equal(0, CompetitionCheck.Run(state, new StringWriter()));
    }

    [Fact]
    public void TestVisibleFromIsATimeOrAnAmountOfTimeBeforeFromAndAWrongOneIsRefusedWithTheCompetitionNamed()
    {
        long At(string visible) => Competition.Parse(JsonNode.Parse("[" + Def(1_000_001, """{"species": 18, "metric": "score"}""", visibleFrom: visible) + "]")).Single().VisibleFrom!.Value;
        Assert.Equal(W0 - 2 * 86400, At("2d"));
        Assert.Equal(W0 - 36 * 3600, At("36h"));
        Assert.Equal(W0 - 90 * 60, At("90m"));
        Assert.Equal(W0, At("0"));
        Assert.Equal(W0, At("0h"));
        Assert.Equal(W0 + 5, At(Iso(W0 + 5)));
        Assert.Null(Competition.Parse(JsonNode.Parse("[" + Def(1_000_001, """{"species": 18, "metric": "score"}""") + "]")).Single().VisibleFrom);
        foreach (var (bad, why) in new[] { ("2 days", "visible_from"), ("1.5h", "visible_from"), ("-2d", "visible_from"), ("2w", "visible_from"), ("", "visible_from"), ("1d12h", "visible_from"), ("2d\\n", "visible_from"), ("2.5", "visible_from"), ("10:30", "visible_from"), ("2031-01-01", "visible_from"), (Iso(W1 + 1), "must not be after until") })
        {
            var message = Assert.Throws<InvalidDataException>(() => Settings.ParseCompetitions(JsonNode.Parse("[" + Def(1_000_077, """{"species": 18, "metric": "score"}""", visibleFrom: bad) + "]"))).Message;
            Assert.Contains(why, message);
            Assert.Contains("1000077", message);
        }
    }

    [Theory]
    [InlineData("""[{"id": 1000001, "name": "x", "from": "2031-01-01T00:00:00Z", "until": "2031-02-01T00:00:00Z", "rule": {"species": 0, "metric": "score", "antlers": "big"}}]""", "antlers")]
    [InlineData("""[{"id": 1000001, "name": "x", "from": "2031-01-01T00:00:00Z", "until": "2031-02-01T00:00:00Z", "rule": {"species": 18, "metric": "score", "antlers": "typical"}}]""", "antlers")]
    [InlineData("""[{"id": 5, "name": "x", "from": "2031-01-01T00:00:00Z", "until": "2031-02-01T00:00:00Z", "rule": {"species": 18, "metric": "score"}}]""", "at least 1000000")]
    [InlineData("""[{"id": 1000001, "name": "x", "from": "2031-01-01T00:00:00Z", "until": "2031-02-01T00:00:00Z", "rule": {"species": 18, "metric": "size"}}]""", "metric")]
    [InlineData("""[{"id": 1000001, "name": "x", "from": "2031-01-01T00:00:00Z", "until": "2031-02-01T00:00:00Z", "rule": {"species": 18, "metric": "score", "colour": 1}}]""", "colour: not a key")]
    [InlineData("""[{"id": 1000001, "name": "x", "from": "2031-02-01T00:00:00Z", "until": "2031-01-01T00:00:00Z", "rule": {"species": 18, "metric": "score"}}]""", "must be after from")]
    [InlineData("""[{"id": 1000001, "name": "x", "from": "2031-01-01T00:00:00Z", "until": "2031-02-01T00:00:00Z", "rule": {"species": 18, "metric": "score", "pick": {"sum": 0}}}]""", "pick")]
    public void TestAWrongDefinitionIsRefusedWithWhatIsWrong(string json, string why) =>
        Assert.Contains(why, Assert.Throws<InvalidDataException>(() => Settings.ParseCompetitions(JsonNode.Parse(json))).Message);

    [Fact]
    public async Task TestTheReadsNeedASessionAndGiveTheListTheBoardAndTheEventPanelsBlock()
    {
        state = New(new("season", "SEASON", [], DateTimeOffset.FromUnixTimeSeconds(W0), DateTimeOffset.FromUnixTimeSeconds(W1)));
        Load(Def(1_000_001, """{"species": 18, "client_species": 62, "coats": [90], "gender": "male", "weapons": {"include": ["bow"], "exclude": ["crossbow", 64]}, "metric": "distance", "order": "lowest"}""",
                 "Closest", prizes: """[{"place": 1, "em": 400, "trophy": "test_comp_gold"}]"""),
             Def(1_000_002, """{"species": 8, "metric": "weight"}""", "Later", from: W1, until: W1 + 86400));
        Kill(A, 10, client: 62, coat: 90, weapon: Longbow, cm: 2550);
        Kill(B, 10, client: 62, coat: 90, weapon: Longbow, cm: 3000);
        await using var server = await Loopback.StartAsync(new Replay.Game(WebCfg, state, tmp), tmp);
        Task<Reply> Get(string path, params (string, string)[] headers) => server.SendAsync("GET", "web.test", path, headers);
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(B, TimeSpan.FromHours(1))}");

        Assert.Equal(401, (await Get("/account/competitions")).Status);
        var list = JsonNode.Parse((await Get("/account/competitions", cookie)).Body)!["competitions"]!.AsArray();
        Eq("""[1000002, 1000001]""", new JsonArray([.. list.Select(c => c!["id"]!.DeepClone())]));
        var closest = list[1]!;
        Eq($$$"""
            {"id": 1000001, "name": "Closest", "from": {{{W0}}}, "until": {{{W1}}}, "state": "running",
             "rule": {"species": 18, "species_name": "Test Reindeer", "client_species": 62, "coats": [{"id": 90, "name": "Clarice"}], "gender": "male", "reserves": [],
                      "weapons": {"include": [{"category": "bow"}], "exclude": [{"category": "crossbow"}, {"id": 64, "name": "Test Crossbow"}]}, "metric": "distance", "order": "lowest", "pick": {"best": 1}},
             "prizes": [{"place": 1, "em": 400, "gm": 0, "trophy": "trophy-test-comp-gold"}], "own": {"rank": 2, "value": 30, "row": 2}}
            """, closest);
        Assert.Equal("upcoming", (string?)list[0]!["state"]);

        var details = JsonNode.Parse((await Get("/account/competitions/1000001?page=1", cookie)).Body)!;
        Eq("""[1, 1, 2, "alpha", 25.5, 1, "bravo", 30]""", T(details["page"], details["pages"], details["total"], details["rows"]![0]!["handle"], details["rows"]![0]!["value"], details["rows"]![0]!["kill"],
                                                         details["rows"]![1]!["handle"], details["rows"]![1]!["value"]));
        Assert.Equal(404, (await Get("/account/competitions/1000009", cookie)).Status);

        var block = state.EventPanel(B, null, "https://web.test")!["competitions"]!.AsArray();
        Eq("""[[1000001, "running", {"rank": 2, "value": 30, "row": 2}, ["alpha", "bravo"]], [1000002, "upcoming", null, []]]""",
           new JsonArray([.. block.Select(c => (JsonNode?)T(c!["id"], c["state"], c["own"], new JsonArray([.. c["top"]!.AsArray().Select(t => t!["handle"]!.DeepClone())])))]));
    }
}
