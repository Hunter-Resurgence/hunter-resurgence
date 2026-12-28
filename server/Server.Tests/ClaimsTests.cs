using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Archive claims: a fake archive.db of two made-up players (alpha, hunterscore 500, with a full profile; bravo, 12,000, with one item),
/// the rules of a claim and the two /account/archive endpoints (a community server, signed in with a cookie).</summary>
public class ClaimsTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    Loopback server = null!;
    string ArchivePath => Path.Combine(tmp, "archive.db");
    int accounts;

    public async ValueTask InitializeAsync()
    {
        var app = APP;
        RestoreKeepTests.AddStoreItems(app);
        app["items"]!.AsArray().Add(O("""
            {"id": 6110, "name": "Claim Ammo", "description": "", "define": "TEST_CLAIM_AMMO", "type": 3, "group": 13, "cat": 3, "client_type": 3, "image": "x", "variationname": null,
             "units": {"count": 10}, "fit": {}, "inventory": {"slots": [0, 8], "capacity": 0, "weight": 1}, "price": 5, "silver_price": 100, "notbuyable": 0, "subcat": {"id": 0}, "hidden": 0}
            """));
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        MakeArchive();
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);  // the server looks for archive.db in the work folder
    }

    const long Acc1 = 2000000001, Acc2 = 2000000002;

    static void AddAccountWithClaim(Db con, long account, long claimId)
    {
        con.Exec("INSERT INTO accounts (id, steam_id64, handle, created_ts, account) VALUES (?, ?, ?, 0, '{}')", account, "7656119000000" + account, "h" + account);
        con.Exec("INSERT INTO claims (id, account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (?, ?, 1, 'a', 0, 'waiting', 0, '', 0)", claimId, account);
    }

    static long NextClaim(Db con, long account)
    {
        con.Exec("INSERT INTO accounts (id, steam_id64, handle, created_ts, account) VALUES (?, '76561190000009999', ?, 0, '{}')", account, "h" + account);
        return con.Insert("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (?, 1, 'a', 0, 'waiting', 0, '', 0)", account);
    }

    [Fact]
    public void TestClaimIdsAreNotReusedAfterTheHighestAccountIsDeleted()
    {
        var store = new Store(Path.Combine(tmp, "ids.db"));
        using var con = store.Open(Acc1);
        AddAccountWithClaim(con, Acc1, 1);
        AddAccountWithClaim(con, Acc2, 2);
        store.DeleteAccount(Acc2);
        Assert.True(NextClaim(con, Acc2 + 1) > 2);
    }

    [Fact]
    public void TestSchemaOfVersion25KeepsTheClaimsAndSeedsTheSequence()
    {
        var file = Path.Combine(tmp, "v25.db");
        var store = new Store(file);
        using (var con = store.Open(Acc1))
        {
            con.Exec("DROP TABLE claims");
            con.Exec("CREATE TABLE claims (id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL UNIQUE REFERENCES accounts (id) ON DELETE CASCADE, archived_uid INTEGER NOT NULL, handle TEXT NOT NULL, hunterscore INTEGER NOT NULL, state TEXT NOT NULL, ts INTEGER NOT NULL, decided_ts INTEGER, note TEXT NOT NULL, keep_handle INTEGER NOT NULL)");
            AddAccountWithClaim(con, Acc1, 1);
            AddAccountWithClaim(con, Acc2, 7);
            con.Exec("PRAGMA user_version = 25");
        }
        var check = new Store(file);
        using var c2 = check.Open(Acc1);
        Assert.Equal([1L, 7L], c2.Rows("SELECT id FROM claims ORDER BY id").Select(r => (long)r[0]));
        check.DeleteAccount(Acc2);
        Assert.True(NextClaim(c2, Acc2 + 1) >= 101);
        Assert.Equal(1L, c2.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'claims_uid'"));
    }

    [Fact]
    public void TestSchemaOfVersion31GetsTheBanAndDeletionTables()
    {
        var file = Path.Combine(tmp, "v31.db");
        using (var con = new Store(file).Open())
        {
            con.Exec("DROP TABLE banned_steam");
            con.Exec("DROP TABLE steam_deletions");
            con.Exec("PRAGMA user_version = 31");
        }
        using var check = new Store(file).Open();
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
        Assert.Equal(2L, check.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('banned_steam', 'steam_deletions')"));
    }

    [Fact]
    public void TestADatabaseAtTheCurrentVersionWithoutTheAdminMessageLogGetsIt()
    {
        var file = Path.Combine(tmp, "current.db");
        using (var con = new Store(file).Open())
            con.Exec("DROP TABLE admin_messages");  // user_version stays at Store.Version
        using var check = new Store(file).Open();
        Assert.Equal(1L, check.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'admin_messages'"));
    }

    [Fact]
    public void TestADatabaseAtTheCurrentVersionWithoutTheHostBansGetsTheTableAndADeletedAccountsBansGo()
    {
        var file = Path.Combine(tmp, "bans.db");
        using (var con = new Store(file).Open())
            con.Exec("DROP TABLE host_bans");  // user_version stays at Store.Version
        var store = new Store(file);
        store.BanFromGames(5, 6);
        Assert.Contains(5L, store.BannedBy(6));
        store.DeleteAccount(5);
        Assert.Empty(store.BannedBy(6));
        store.BanFromGames(7, 5);
        store.DeleteAccount(5);
        Assert.Empty(store.GameBansOf(7));
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    void MakeArchive()
    {
        using var con = new SqliteConnection($"Data Source={ArchivePath};Pooling=False");
        con.Open();
        void Run(string sql, params (string, object)[] ps)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
            cmd.ExecuteNonQuery();
        }
        Run("CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT); INSERT INTO meta VALUES ('format', '1');"
            + "CREATE TABLE player(uid INTEGER PRIMARY KEY, handle TEXT NOT NULL, hostname TEXT NOT NULL, hunterscore INTEGER NOT NULL);"
            + "CREATE UNIQUE INDEX player_hostname ON player(hostname);"
            + "CREATE TABLE reply(uid INTEGER NOT NULL, path TEXT NOT NULL, endpoint TEXT NOT NULL, params TEXT NOT NULL, status INTEGER NOT NULL, body BLOB NOT NULL, PRIMARY KEY(uid, path));");
        void Player(long uid, string handle, long score) =>
            Run("INSERT INTO player VALUES ($u, $h, $k, $s)", ("$u", uid), ("$h", handle), ("$k", handle.ToLowerInvariant()), ("$s", score));
        void Reply(long uid, string path, string endpoint, string body, params (string K, string V)[] ps) =>
            Run("INSERT INTO reply VALUES ($u, $p, $e, $q, 200, $b)", ("$u", uid), ("$p", path), ("$e", endpoint),
                ("$q", new JsonObject([.. ps.Select(p => KeyValuePair.Create(p.K, (JsonNode?)p.V))]).ToJsonString()), ("$b", Encoding.UTF8.GetBytes(body)));

        Player(3001, "Alpha", 500);
        var a = ("user_id", "3001");
        Reply(3001, "Public_user_getByHostname__hostname=Alpha.json", "/v1/Public_user/getByHostname", """{"id":3001,"handle":"Alpha","hostname":"alpha","hunterscore":500}""", ("hostname", "Alpha"));
        Reply(3001, "Inventory_dict__user_id=3001.json", "/v1/Inventory/dict",
              """{"500":[{"id":9001,"slot":1,"units":3,"metadata":{}}],"610":[{"id":9101,"slot":1,"units":0,"metadata":{"dog_name":"Rex"}}]}""", a);
        Reply(3001, "Skill_list__user_id=3001.json", "/v1/Skill/list", $$"""{"weapon":{"200":10.2},"tracking":[{{TestZip.Zeros(59, "1.5")}}],"spotting":[{{TestZip.Zeros(59, "2")}}]}""", a);
        Reply(3001, "Statistics_total__user_id=3001.json", "/v1/Statistics/total",
              """{"duration":3600,"distance":12.5,"data":{"collectables":{},"weapon":{},"animal":{"5":{"kills":2}},"daily_missions":{}}}""", a);
        Reply(3001, "Achievement_stats__user_id=3001.json", "/v1/Achievement/stats", """[{"id":12,"category_id":1,"group_id":2,"value":3,"triggers":{"1":1600000000}}]""", a);
        Reply(3001, "Trophy_list__user_id=3001__offset=0__limit=100000.json", "/v1/Trophy/list", """{"total":1,"trophies":[{"id":81,"trophy_id":3,"ts":1600000000}]}""",
              a, ("offset", "0"), ("limit", "100000"));
        Reply(3001, "game_user_3001_lodges.json", "/game/user/3001/lodges", """[{"id":61,"name":"Lodge"}]""");
        Reply(3001, "game_user_3001_lodges_61.json", "/game/user/3001/lodges/61", """{"id":61,"rooms":[]}""");

        Player(3002, "Bravo", 12000);
        Reply(3002, "Inventory_dict__user_id=3002.json", "/v1/Inventory/dict", """{"500":[{"id":9501,"slot":1,"units":1,"metadata":{}}]}""", ("user_id", "3002"));
        Player(3003, "Charlie", 0);
        Reply(3003, "Inventory_dict__user_id=3003.json", "/v1/Inventory/dict", "{}", ("user_id", "3003"));
    }

    /// <summary>An account the way the first sign-in makes it and its cookie.</summary>
    (long Id, string Cookie) SignedIn(string handle)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, "7656119000000100" + accounts++);
        return (id, state.Store.CreateWebSession(id, TimeSpan.FromDays(1)));
    }

    Claims Make(List<string>? alerts = null, string? archive = null) =>
        new(state, new Archive(archive ?? ArchivePath), tmp) { Alert = alerts is null ? _ => { } : alerts.Add };

    bool Owns(long account, long guid) => state.Inventory(account).Any(i => (string)i!["guid"]! == guid.ToString(CultureInfo.InvariantCulture));

    List<string> Notices(long account)
    {
        using var con = state.Store.Open(account);
        return con.Rows("SELECT content FROM messages WHERE account_id = $a AND sender = ? ORDER BY id", State.SYSTEM_SENDER).Select(r => (string)r[0]).ToList();
    }

    long Count(long account, string table, string where = "1")
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE account_id = $a AND {where}")!;
    }

    async Task<(Reply Reply, JsonNode Body)> Call(string method, string path, string session, string? form = null, bool own = true)
    {
        List<(string, string)> headers = [("Content-Type", "application/x-www-form-urlencoded"), ("Cookie", "hr_session=" + session)];
        if (own) headers.Add(("X-Requested-With", "x"));
        var reply = await server.SendAsync(method, "web.test", path, headers, form is null ? null : Encoding.UTF8.GetBytes(form));
        return (reply, JsonNode.Parse(reply.Body)!);
    }

    [Fact]
    public void TestAClaimWritesTheAccountsNameIntoTheProfilesOtherNameField()
    {
        using (var archive = new SqliteConnection($"Data Source={ArchivePath};Pooling=False"))
        {
            archive.Open();
            using var cmd = archive.CreateCommand();
            cmd.CommandText = "UPDATE reply SET body = CAST($b AS BLOB) WHERE uid = 3001 AND path LIKE 'Public_user_getByHostname%'";
            cmd.Parameters.AddWithValue("$b", """{"id":3001,"handle":"Alpha","hostname":"something-else","hunterscore":500}""");
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: false).Kind);
        Assert.Equal("alpha", (string)state.Store.AccountJson(player)["hostname"]!);
        using var con = state.Store.Open(player);
        Assert.Equal("alpha", (string)JsonNode.Parse((string)con.Scalar("SELECT body FROM profile WHERE account_id = $a")!)!["hostname"]!);
    }

    [Fact]
    public void TestAClaimMakesTheAccountsBoardRowsAgain()
    {
        var (player, _) = SignedIn("player");
        state.Give(player, "gm", 20000 - (double)state.Wallet(player)["gm"]!);
        using (var con = state.Store.Open())  // a row of `bests` no data of the account explains: only a rebuild of the account removes it
            con.Exec("INSERT INTO bests (account_id, season, species, kind, value, kill, ts, weapon, animal) VALUES (?, 0, 99999, 0, 1, 0, 0, NULL, 0)", player);
        Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: false).Kind);
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = ? AND species = 99999", player));
    }

    [Fact]
    public void TestAClaimBelowTenThousandRestoresAtOnceAndTheUserIdStays()
    {
        var (player, _) = SignedIn("player");
        var alerts = new List<string>();
        state.Give(player, "gm", 20000 - (double)state.Wallet(player)["gm"]!);
        var em = (double)state.Wallet(player)["em"]!;
        var done = Make(alerts).Claim(player, "ALPHA", useOldName: true, confirmOverwrite: false);
        Assert.Equal((200, "restored"), (done.Status, done.Kind));
        Assert.Contains("2 items", done.Message);
        Assert.Empty(alerts);
        Assert.True(Owns(player, 9001));
        Assert.True(Owns(player, 9101));
        Assert.True(state.Store.AccountExists(player));  // the user id never changes
        Assert.False(state.Store.AccountExists(3001));
        Assert.Equal("Alpha", state.Store.HandleOf(player));
        Assert.Null(state.Store.RestoredBy(3001));  // no restored_ids row: a zip of the same player can still be approved
        Eq($$"""{"em": {{em.ToString(CultureInfo.InvariantCulture)}}, "gm": 20000}""", state.Wallet(player));  // the wallet stays
        Assert.Equal(1L, Count(player, "trophies"));
        Assert.Equal(2L, Count(player, "lodges"));
        Assert.Equal(1L, Count(player, "restore_audit"));
        var own = Make().Of(player)!;
        Assert.Equal(("restored", "Alpha"), (own.State, own.Handle));
        Assert.Contains("Your old profile was restored", Assert.Single(Notices(player)));
    }

    [Fact]
    public void TestAClaimOfAProfileWithALodgeIdInTheServersRangeIsRefusedAndWritesNothing()
    {
        using (var con = new SqliteConnection($"Data Source={ArchivePath};Pooling=False"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """INSERT INTO reply VALUES (3003, 'game_user_3003_lodges.json', '/game/user/3003/lodges', '{}', 200, CAST('[{"id":10000000,"name":"Lodge"}]' AS BLOB))""";
            cmd.ExecuteNonQuery();
        }
        var (player, _) = SignedIn("player");
        var done = Make().Claim(player, "charlie", useOldName: true, confirmOverwrite: false);
        Assert.Equal((409, "refused", "This profile cannot be restored."), (done.Status, done.Kind, done.Message));
        Assert.Equal(0L, Count(player, "lodges"));
        Assert.Equal(0L, Count(player, "restore_audit"));
    }

    /// <summary>The rows of an account whose own backup was restored (an audit row of mode `my-account`): two trophies, a loadout, a wallet, a profile, an extra, a photo, one item; no lodges, skills, statistics or achievements.</summary>
    void RestoreOwnBackup(long account)
    {
        using var con = state.Store.Open(account);
        con.Begin();
        PlayerRows.ClearModel(con);
        PlayerRows.AddItem(con, 7001, 500, 1, 1, []);
        PlayerRows.SetWallet(con, "em", 50);
        PlayerRows.SetWallet(con, "gm", 20000);
        PlayerRows.SetProfile(con, new JsonObject { ["handle"] = "player", ["hunterscore"] = 7 });
        PlayerRows.AddTrophy(con, "Trophy_list", "1", new JsonObject { ["id"] = 1 });
        PlayerRows.AddTrophy(con, "Trophy_list", "2", new JsonObject { ["id"] = 2 });
        con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, 'mine', 3, '[]')");
        con.Exec("INSERT INTO missions (account_id, mission_id, state, objectives) VALUES ($a, 7, 3, '[]')");
        PlayerRows.SetExtra(con, "Backup_only.json", new JsonObject { ["kept"] = true });
        con.Exec("INSERT INTO photos (account_id, file, saved) VALUES ($a, 'p.jpg', '{}')");
        PlayerRows.AddAudit(con, new string('b', 64), "my-account", "restored: 1");
        con.Commit();
        Directory.CreateDirectory(Path.Combine(tmp, "photos", account.ToString(CultureInfo.InvariantCulture)));
        File.WriteAllBytes(Path.Combine(tmp, "photos", account.ToString(CultureInfo.InvariantCulture), "p.jpg"), [1, 2, 3]);
    }

    /// <summary>The claim page warns of it (#2190): an archived profile has no loadouts, so the account's own go.</summary>
    [Fact]
    public void TestAClaimRemovesTheAccountsOwnLoadouts()
    {
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))
            con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, 'mine', 3, ?)", """[{"slot_id": 3, "item_id": 812}]""");

        ClaimLines(player, mayBeEmpty: true);

        using var after = state.Store.Open(player);
        Assert.Equal(0L, after.Scalar("SELECT COUNT(*) FROM loadouts WHERE account_id = $a AND (name = 'mine' OR entries != '[]')"));
    }

    void ClaimPlayed(long player) => Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: true).Kind);

    /// <summary>The state with missions: the event mission 1201 (two First Aid Kits, a Wind Indicator, a trophy, 100 gm$), 11 (10 gm$), 12 (two objectives) and 13, and an event daily trophy.</summary>
    void WithMissions(bool oneIndicator = false, SeasonalEvent? season = null, long? kitLimit = null)
    {
        var app = APP;
        RestoreKeepTests.AddStoreItems(app);
        foreach (var (id, name, units) in new[] { (9002, "First Aid Kit", """{"count": 25, "name": "uses"}"""), (9005, "Wind Indicator", "null") })  // the kit is used up, the indicator is not
            app["items"]!.AsArray().Add(O($$$"""{"id": {{{id}}}, "name": "{{{name}}}", "units": {{{units}}}, "inventory": {"weight": 0, "capacity": 0, "slots": []}, "fit": {}}"""));
        app["species"]!.AsArray().Add(O("""{"id": 18, "name": "Test Reindeer"}"""));
        if (kitLimit is { } most)
            app["items"]!.AsArray().First(i => (long)i!["id"]! == 9002)!["ownLimit"] = most;
        if (oneIndicator)  // no second Wind Indicator, and a present of one the account holds pays 40 % of this price
            (app["items"]!.AsArray()[^1]!["ownLimit"], app["items"]!.AsArray()[^1]!["silver_price"]) = (1, 1000);
        app["missions"] = JsonNode.Parse("""
            [{"id": 1201, "title": "Event", "dependencies": [], "rewards": [{"text": "100 gm$"}, {"text": "First Aid Kit"}, {"text": "First Aid Kit"}, {"text": "Wind Indicator"}, {"text": "Halloween 2026 Mission"}],
              "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
             {"id": 11, "title": "Done", "dependencies": [], "rewards": [{"text": "10 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
             {"id": 12, "title": "Active", "dependencies": [], "rewards": [], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}, {"id": 1, "title": "Harvest a Test Deer"}]},
             {"id": 13, "title": "Untouched", "dependencies": [11], "rewards": [], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}]
            """);
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: Facts.Parse("""
            {"format": 1, "events": {"halloween_2026": {"title": "Halloween 2026", "missions": [1201], "items": [], "community": [], "mission_trophy": "Halloween 2026 Mission",
               "ethical": {"ammo": [1], "species": [18]}, "coats": {"18": {"possessed": [45], "normal": []}},
               "campaign": {"species": 18, "qualify": 1, "tiers": [{"level": 1, "min": 1, "em": 150, "trophy_id": null, "name": "Season Lantern", "image": "season_lantern"}]},
               "presents": {"label": "Test present", "qualify": 1, "types": {"1032": {"colour": "Green", "count": 100, "gm": 10}}, "tiers": [{"level": 1, "min": 1, "items": [9005]}]}}},
             "daily_missions": {"event_trophies": {"halloween_2026": {"count": 3, "name": "Halloween Days", "image": "halloween_days"}}}}
            """), seasonal: season ?? new("halloween_2026", "HALLOWEEN", [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200)));  // 1201 is there only while its event runs
    }

    void Activate(long player, long mission) => Assert.True(state.MissionCall(player, "activate", Encoding.ASCII.GetBytes($"mission_id={mission}")));

    void Harvest(long player, int individual) => state.HeartbeatReply(player, Events(AccountIsolationTests.Harvest(individual, 72270)));

    List<string> Lines(long account, string sql)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows(sql).Select(r => string.Join("|", r))];
    }

    const string MissionRows = "SELECT mission_id, state, objectives, since, seen, kept, earlier, rules FROM missions WHERE account_id = $a ORDER BY mission_id";

    /// <summary>The item ids (of the mission rewards) and the named trophies the account holds, one line each.</summary>
    List<string> Rewarded(long account) => Lines(account, "SELECT item_id FROM items WHERE account_id = $a AND item_id IN (9002, 9005) UNION ALL "
        + "SELECT json_extract(node, '$.name') FROM trophies WHERE account_id = $a AND source = '/v1/Trophy/list' AND json_extract(node, '$.name') IS NOT NULL ORDER BY 1");

    [Fact]
    public void TestAClaimKeepsTheMissionsChallengesAndDailyMissionsMadeHere()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        Activate(player, 11);
        Harvest(player, 71);
        Activate(player, 12);
        using (var con = state.Store.Open(player))
        {
            con.Exec("UPDATE missions SET objectives = '[0]' WHERE account_id = $a AND mission_id = 12");  // one of its two objectives is done
            con.Exec("INSERT INTO challenges (account_id, challenge_id, objectives, objectives_hash, challenge_date) VALUES ($a, 5, '[]', 'h', '2026-12-01')");
            con.Exec("""INSERT INTO daily_missions (account_id, body) VALUES ($a, '{"frozen":false,"day":3,"days":{"1":3},"events":{"halloween_2026":3}}')""");
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "1", new JsonObject { ["id"] = 1, ["name"] = "Halloween Days", ["ts"] = 1700000000 });
        }
        string[] kept = [MissionRows, "SELECT body FROM mission_prefs WHERE account_id = $a", "SELECT challenge_id, challenge_date FROM challenges WHERE account_id = $a", "SELECT body FROM daily_missions WHERE account_id = $a"];
        var before = kept.Select(sql => Lines(player, sql)).ToList();
        Assert.Equal(["11|3", "12|2"], before[0].Select(l => string.Join('|', l.Split('|')[..2])));

        ClaimPlayed(player);

        Assert.Equal(before, kept.Select(sql => Lines(player, sql)).ToList());
        Assert.Equal(["Halloween Days"], Rewarded(player));  // the event's daily trophy stays with the days it counts
        Activate(player, 13);  // the untouched one, open because 11 stays completed
    }

    [Fact]
    public void TestAClaimKeepsTheRewardItemsAndTrophyOfAMissionOnceAndPaysNothingAgain()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        Activate(player, 1201);
        Harvest(player, 71);
        using (var con = state.Store.Open(player))
        {
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = (SELECT MAX(guid) FROM items WHERE account_id = $a AND item_id = 9002)");  // one kit is used up
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 800, 9005, 0, '{}', NULL)");  // and one indicator was bought
            con.Exec("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 800, 9005, 'gm', 170, 1, 0)");
        }
        List<string> held = ["9002", "9005", "9005", "Halloween 2026 Mission"];
        Assert.Equal(held, Rewarded(player));
        var wallet = state.Wallet(player).ToJsonString();

        ClaimPlayed(player);

        Assert.Equal(held, Rewarded(player));
        Assert.Equal(1L, Count(player, "mission_rewards"));
        Assert.Equal(["1201|3"], Lines(player, "SELECT mission_id, state FROM missions WHERE account_id = $a"));
        Assert.Equal(1L, Count(player, "purchases", "restored = 0"));  // the bought copy's mark, and none for the reward copies
        Harvest(player, 72);
        state.MissionRewardsCatchUp(apply: true);
        Assert.Equal(held, Rewarded(player));
        Assert.Equal(wallet, state.Wallet(player).ToJsonString());
    }

    [Fact]
    public void TestAClaimNeitherLosesNorPaysAgainAPresentGiftThatIsAlsoAMissionsReward()
    {
        WithMissions(oneIndicator: true);
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))  // a hunt of its own placed the presents and it picked one up: the gift tier is due
            con.Exec("INSERT INTO present_hunts (account_id, hunt, event) VALUES ($a, 1, 'halloween_2026@2026'); "
                + "INSERT INTO present_pickups (account_id, hunt, collectable, event, type, event_id) VALUES ($a, 1, 'c', 'halloween_2026@2026', 1032, 1)");
        void Beat() => state.HeartbeatReply(player, Events());
        Beat();  // the present gives the indicator
        Activate(player, 1201);
        Harvest(player, 71);  // so the mission, done next, has none to give
        Assert.Equal(1L, Count(player, "items", "item_id = 9005"));
        var wallet = state.Wallet(player).ToJsonString();

        ClaimPlayed(player);
        Beat();

        Assert.Equal(1L, Count(player, "items", "item_id = 9005"));
        Assert.Equal(wallet, state.Wallet(player).ToJsonString());
    }

    [Fact]
    public void TestAClaimThatKeepsMissionsDoesNotDoubleWhatTheArchiveBrings()
    {
        using (var con = new SqliteConnection($"Data Source={ArchivePath};Pooling=False"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                UPDATE reply SET body = CAST('{"9005":[{"id":9201,"slot":1,"units":null,"metadata":{}}]}' AS BLOB) WHERE uid = 3001 AND path LIKE 'Inventory_dict%';
                UPDATE reply SET body = CAST('{"total":1,"trophies":[{"id":81,"name":"Halloween 2026 Mission","ts":1600000000}]}' AS BLOB) WHERE uid = 3001 AND path LIKE 'Trophy_list%';
                INSERT INTO reply VALUES (3001, 'Challenge_get_user_challenges__user_id=3001.json', '/v1/Challenge/get_user_challenges', '{"user_id":"3001"}', 200,
                    CAST('{"5":{"completed":1,"challenge_date":"2020-01-01"},"6":{"completed":1,"challenge_date":"2020-01-02"}}' AS BLOB));
                """;
            cmd.ExecuteNonQuery();
        }
        WithMissions(oneIndicator: true);
        var (player, _) = SignedIn("player");
        Activate(player, 1201);
        Harvest(player, 71);
        using (var con = state.Store.Open(player))
            con.Exec("INSERT INTO challenges (account_id, challenge_id, objectives, objectives_hash, challenge_date) VALUES ($a, 5, '[]', 'h', '2026-12-01')");
        var gm = state.Wallet(player)["gm"]!.ToJsonString();

        ClaimPlayed(player);

        Assert.Equal(1L, Count(player, "items", "item_id = 9005"));  // the archive's fills the limit, the mission's copy is left out
        Assert.Equal(gm, state.Wallet(player)["gm"]!.ToJsonString());
        Assert.Equal(["1600000000"], Lines(player, "SELECT json_extract(node, '$.ts') FROM trophies WHERE account_id = $a AND json_extract(node, '$.name') = 'Halloween 2026 Mission'"));
        Assert.Equal(["5|2026-12-01", "6|2020-01-02"], Lines(player, "SELECT challenge_id, challenge_date FROM challenges WHERE account_id = $a ORDER BY challenge_id"));  // its own row wins
    }

    static readonly JsonNode Bounty = O("""{"repository": "o/r", "forum": "100000000000000001", "closers": ["c"], "skip_reporters": [], "secret": "0123456789abcdef0123456789abcdef", "levels": {"P3": {"items": [{"id": 9002, "count": 2}]}, "P2": {"items": [{"id": 9002, "count": 1}, {"id": 9005, "count": 1}]}}}""");

    [Theory]
    [InlineData("referral")]
    [InlineData("bug bounty")]
    [InlineData("daily link")]
    [InlineData("admin grant")]
    public void TestAClaimKeepsTheItemsWonOrGivenHereThatAreNotUsedUpAndPaysNothingAgain(string kind)
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        var (friend, _) = SignedIn("friend");
        Action earn;  // two First Aid Kits, once: a second call gives nothing
        if (kind == "referral")
        {
            state.LoadReferral(O("""{"recruit_reward": {"items": [{"id": 9002, "count": 2}]}}"""));
            var code = (string)state.ReferralStatus(friend, "https://site.test")["code"]!;
            earn = () => state.EnterReferralCode(player, code);
        }
        else if (kind == "bug bounty")
        {
            state.LoadBugBounty(Bounty);
            earn = () => state.PayBounty(1, null, player, null, "P3");
        }
        else if (kind == "daily link")
        {
            state.LoadDailyLinks(JsonNode.Parse("""[{"key": "a", "url": "https://example.test/a", "label": "A", "reward": {"items": [{"id": 9002, "count": 2}]}}]"""));
            earn = () => state.ClaimDailyLink(player, "a");
        }
        else earn = () => { };
        if (kind == "admin grant") Assert.True(state.GrantItems(player, 9002, 2));
        earn();
        Assert.Equal(["9002", "9002"], Rewarded(player));
        using (var con = state.Store.Open(player))
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = (SELECT MAX(guid) FROM items WHERE account_id = $a AND item_id = 9002)");  // one kit is used up
        var wallet = state.Wallet(player).ToJsonString();

        ClaimPlayed(player);
        earn();

        Assert.Equal(["9002"], Rewarded(player));
        Assert.Equal(wallet, state.Wallet(player).ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]  // the archive brings the item too, and the account may own one: the claim makes no second copy
    public void TestAClaimKeepsADailyMissionsSpecialItemOnce(bool archived)
    {
        if (archived)
        {
            using var con = new SqliteConnection($"Data Source={ArchivePath};Pooling=False");
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """UPDATE reply SET body = CAST('{"9002":[{"id":9201,"slot":1,"units":null,"metadata":{}}]}' AS BLOB) WHERE uid = 3001 AND path LIKE 'Inventory_dict%'""";
            cmd.ExecuteNonQuery();
        }
        WithMissions(kitLimit: 1);
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))
            state.GiveSpecialItem(con, 9002);

        ClaimPlayed(player);

        Assert.Equal(["9002"], Rewarded(player));
    }

    [Fact]
    public void TestAClaimOfAProfileWithoutSkillsKeepsTheAccountsSkillsAndGivenItems()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))
        {
            PlayerRows.SetSkill(con, "weapon", 200, 300);
            PlayerRows.SetSkill(con, "tracking", 5, 500);
        }
        Assert.True(state.GrantItems(player, 6101));

        Assert.Equal("restored", Make().Claim(player, "charlie", useOldName: true, confirmOverwrite: true).Kind);  // an inventory reply only

        Assert.Equal(["tracking|5|500", "weapon|200|300"], Lines(player, "SELECT kind, key, CAST(xp AS INTEGER) FROM skills WHERE account_id = $a AND xp > 1 ORDER BY kind, key"));
        Assert.Equal(1L, Count(player, "items", "item_id = 6101"));
        var report = Assert.Single(Lines(player, "SELECT report FROM restore_audit WHERE account_id = $a"));
        Assert.Contains("got here, put back: 1", report);
        Assert.Contains("skills: kept 2 higher rows of the account", report);
    }

    [Fact]
    public void TestRestoringABackupTwiceAndClaimingAfterItDoublesNothingGotHere()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        Activate(player, 1201);
        Harvest(player, 71);
        Assert.True(state.GrantItems(player, 6101));
        var won = Rewarded(player);
        Assert.Equal(["9002", "9002", "9005", "Halloween 2026 Mission"], won);
        var zip = TestZip.Public().Write(tmp);

        Restorer.Import(state, zip, player, tmp);
        Restorer.Import(state, zip, player, tmp);
        Assert.Equal(won, Rewarded(player));
        Assert.Equal(1L, Count(player, "mission_rewards"));  // completing the mission again gives nothing more
        ClaimPlayed(player);

        Assert.Equal(won, Rewarded(player));
        Assert.Equal(1L, Count(player, "items", "item_id = 6101"));
    }

    [Fact]
    public void TestARestoreAfterARevokeBringsNothingTheRevokeRemoved()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        var kit = Lines(player, "SELECT item_id FROM items WHERE account_id = $a ORDER BY item_id");
        Assert.True(state.GrantItems(player, 6101));
        ClaimPlayed(player);
        Assert.True(Make().Revoke(player, delete: false, force: true, apply: true, reason: null, new Uploads(state, tmp)).Applied);
        Assert.Equal(kit, Lines(player, "SELECT item_id FROM items WHERE account_id = $a ORDER BY item_id"));

        Restorer.Import(state, TestZip.Public().Write(tmp), player, tmp);

        Assert.Equal(0L, Count(player, "items", "item_id = 6101"));
    }

    [Fact]
    public void TestAClaimLeavesOutAGivenItemOverTheLimitTheArchivesCopyFills()
    {
        using (var con = new SqliteConnection($"Data Source={ArchivePath};Pooling=False"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """UPDATE reply SET body = CAST('{"9005":[{"id":9201,"slot":1,"units":null,"metadata":{}}]}' AS BLOB) WHERE uid = 3001 AND path LIKE 'Inventory_dict%'""";
            cmd.ExecuteNonQuery();
        }
        WithMissions(oneIndicator: true);
        var (player, _) = SignedIn("player");
        Assert.True(state.GrantItems(player, 9005));
        state.LoadBugBounty(Bounty);
        state.PayBounty(1, null, player, null, "P2");  // the indicator is paid in gm$, so the wallet row's summary says so and lists the kit
        var wallet = state.Wallet(player).ToJsonString();

        ClaimPlayed(player);

        Assert.Equal(["9002", "9005"], Rewarded(player));
        Assert.Equal(wallet, state.Wallet(player).ToJsonString());
    }

    [Theory]
    [InlineData("admin grant")]
    [InlineData("mission")]
    public void TestAClaimKeepsTheFullestStacksOfAWonItemNotTheOldest(string kind)
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))  // a start kit's stack, older than the won ones and nearly used
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 800, 9002, 0, '{}', 1)");
        if (kind == "admin grant")
            Assert.True(state.GrantItems(player, 9002, 2));
        else
        {
            Activate(player, 1201);
            Harvest(player, 71);
        }
        using (var con = state.Store.Open(player))
            con.Exec("UPDATE items SET units = 25 WHERE account_id = $a AND item_id = 9002 AND guid > 800");

        ClaimPlayed(player);

        Assert.Equal(["25", "25"], Lines(player, "SELECT units FROM items WHERE account_id = $a AND item_id = 9002"));
    }

    [Fact]
    public void TestAClaimKeepsTheFullestStackWhereTheLimitHasRoomForOne()
    {
        using (var con = new SqliteConnection($"Data Source={ArchivePath};Pooling=False"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """UPDATE reply SET body = CAST('{"9002":[{"id":9201,"slot":1,"units":null,"metadata":{}}]}' AS BLOB) WHERE uid = 3001 AND path LIKE 'Inventory_dict%'""";
            cmd.ExecuteNonQuery();
        }
        WithMissions(kitLimit: 2);
        var (player, _) = SignedIn("player");
        Assert.True(state.GrantItems(player, 9002, 2));
        using (var con = state.Store.Open(player))
            con.Exec("UPDATE items SET units = CASE WHEN guid = (SELECT MIN(guid) FROM items WHERE account_id = $a AND item_id = 9002) THEN 1 ELSE 25 END WHERE account_id = $a AND item_id = 9002");

        ClaimPlayed(player);

        Assert.Equal(["25", ""], Lines(player, "SELECT units FROM items WHERE account_id = $a AND item_id = 9002 ORDER BY units DESC"));
    }

    [Fact]
    public void TestAClaimRunAgainKeepsTheNewerRecordedLodgeWithItsNameTrophyAndWeapon()
    {
        var app = APP;
        RestoreKeepTests.AddStoreItems(app);
        app["items"]!.AsArray().First(i => (long)i!["id"]! == 780)!["ownMultiple"] = true;  // two of the same lodge
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        var (player, _) = SignedIn("player");
        Assert.True(state.GrantItems(player, 780));  // lodge 10,000,000
        Assert.True(state.GrantItems(player, 780));  // lodge 10,000,001
        Assert.True(state.GrantItems(player, 6101));
        using (var con = state.Store.Open(player))
        {
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = (SELECT MIN(guid) FROM items WHERE account_id = $a AND item_id = 780)");  // one copy for two lodges
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 30, ?)", """{"species": 2, "score": 5, "taxidermized": true}""");
        }
        Assert.Equal(200, state.SaveLodge(player, 10000001, Encoding.UTF8.GetBytes(
            $$"""{"name": "newer", "animal_slots": [{"slot_id": 1, "trophy_id": 30, "pose_id": 0}], "weapon_slots": [{"slot_id": 500, "weapon_id": 6101, "rotation": 0}]}""")));

        ClaimPlayed(player);
        Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: true, byOperator: true).Kind);  // run again: the same lodge is kept

        using (var con = state.Store.Open(player))
        {
            Assert.Empty(con.Rows("SELECT id FROM lodges WHERE account_id = $a AND id = '10000000'"));  // one copy is put back: the empty lodge goes, the used one stays
            var node = JsonNode.Parse((string)con.Scalar("SELECT node FROM lodges WHERE account_id = $a AND id = '10000001' AND source = ?", State.LodgeOne)!)!;
            Assert.Equal("newer", (string)node["name"]!);
            Assert.Equal(30L, node["animal_slots"]![0]!["trophy_id"]!.GetValue<long>());
            Assert.Equal(6101L, node["weapon_slots"]![0]!["weapon_id"]!.GetValue<long>());
        }
    }

    [Fact]
    public void TestAClaimKeepsTheLodgeThatStillHoldsATrophyNotTheOneWhoseTrophiesItTakes()
    {
        var app = APP;
        RestoreKeepTests.AddStoreItems(app);
        app["items"]!.AsArray().First(i => (long)i!["id"]! == 780)!["ownMultiple"] = true;
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        var (player, _) = SignedIn("player");
        Assert.True(state.GrantItems(player, 780));  // lodge 10,000,000
        Assert.True(state.GrantItems(player, 780));  // lodge 10,000,001
        using (var con = state.Store.Open(player))
        {
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = (SELECT MIN(guid) FROM items WHERE account_id = $a AND item_id = 780)");  // one copy is put back
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 30, ?)", """{"species": 2, "score": 5, "taxidermized": true}""");
            foreach (var id in new[] { "41", "42", "43" })  // trophies of an earlier public zip, which the archive does not hold
                con.Exec("INSERT INTO trophies (account_id, source, id, node) VALUES ($a, '/game/user/trophies', ?, '{}')", id);
        }
        Assert.Equal(200, state.SaveLodge(player, 10000000, """{"name": "mine", "animal_slots": [{"slot_id": 1, "trophy_id": 30, "pose_id": 0}], "weapon_slots": []}"""u8.ToArray()));
        Assert.Equal(200, state.SaveLodge(player, 10000001,
            """{"animal_slots": [{"slot_id": 1, "trophy_id": 41, "pose_id": 0}, {"slot_id": 2, "trophy_id": 42, "pose_id": 0}, {"slot_id": 3, "trophy_id": 43, "pose_id": 0}], "weapon_slots": []}"""u8.ToArray()));

        ClaimPlayed(player);

        using (var con = state.Store.Open(player))
        {
            Assert.Empty(con.Rows("SELECT id FROM lodges WHERE account_id = $a AND id = '10000001'"));
            var node = JsonNode.Parse((string)con.Scalar("SELECT node FROM lodges WHERE account_id = $a AND id = '10000000' AND source = ?", State.LodgeOne)!)!;
            Assert.Equal(30L, node["animal_slots"]![0]!["trophy_id"]!.GetValue<long>());
        }
    }

    [Fact]
    public void TestAClaimThatBringsALodgeItemWithoutItsLodgeThenRunAgainKeepsTheUsedLodge()
    {
        using (var con = new SqliteConnection($"Data Source={ArchivePath};Pooling=False"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = """UPDATE reply SET body = CAST('{"780":[{"id":9201,"slot":0,"units":null,"metadata":{}}]}' AS BLOB) WHERE uid = 3001 AND path LIKE 'Inventory_dict%'""";
            cmd.ExecuteNonQuery();
        }
        var app = APP;
        RestoreKeepTests.AddStoreItems(app);
        app["items"]!.AsArray().First(i => (long)i!["id"]! == 780)!["ownMultiple"] = true;
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        var (player, _) = SignedIn("player");
        Assert.True(state.GrantItems(player, 780));  // lodge 10,000,000
        Assert.Equal(200, state.SaveLodge(player, 10000000, """{"name": "mine", "animal_slots": [], "weapon_slots": []}"""u8.ToArray()));

        ClaimPlayed(player);  // the archive's copy gets a new empty lodge
        // weapons of restored items mounted in it: the next claim empties those slots, so they are no use of the lodge
        Assert.Equal(200, state.SaveLodge(player, 10000001,
            """{"animal_slots": [], "weapon_slots": [{"slot_id": 500, "weapon_id": 901, "rotation": 0}, {"slot_id": 501, "weapon_id": 902, "rotation": 0}, {"slot_id": 502, "weapon_id": 903, "rotation": 0}]}"""u8.ToArray()));
        Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: true, byOperator: true).Kind);

        using (var con = state.Store.Open(player))
            Assert.Equal("mine", con.Scalar("SELECT json_extract(node, '$.name') FROM lodges WHERE account_id = $a AND id = '10000000' AND source = ?", State.LodgeOne));
    }

    [Theory]
    [InlineData("referral")]
    [InlineData("bug bounty")]
    [InlineData("daily link")]
    public void TestAnItemsOnlyRewardAfterAClaimIsPlayForARevoke(string kind)
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        var (friend, _) = SignedIn("friend");
        ClaimPlayed(player);
        if (kind == "referral")
        {
            state.LoadReferral(O("""{"recruit_reward": {"items": [{"id": 9002, "count": 2}]}}"""));
            state.EnterReferralCode(player, (string)state.ReferralStatus(friend, "https://site.test")["code"]!);
        }
        else if (kind == "bug bounty")
        {
            state.LoadBugBounty(Bounty);
            state.PayBounty(1, null, player, null, "P3");
        }
        else
        {
            state.LoadDailyLinks(JsonNode.Parse("""[{"key": "a", "url": "https://example.test/a", "label": "A", "reward": {"items": [{"id": 9002, "count": 2}]}}]"""));
            state.ClaimDailyLink(player, "a");
        }

        var done = Revoke(player, apply: true);

        Assert.Equal((409, false), (done.Status, done.Applied));
        Assert.Equal(["9002", "9002"], Rewarded(player));
    }

    [Fact]
    public void TestAnItemGrantAfterAClaimIsNoPlayForARevoke()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        ClaimPlayed(player);
        Assert.True(state.GrantItems(player, 9002));

        var done = Revoke(player, apply: true);

        Assert.Equal((200, true), (done.Status, done.Applied));
    }

    [Fact]
    public void TestAClaimKeepsAGrantOfAnAccountThatHadNoGmWallet()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))
            con.Exec("DELETE FROM wallet WHERE account_id = $a AND currency = 'gm'");
        Assert.True(state.GrantItems(player, 9002));

        ClaimPlayed(player);

        Assert.Equal(["9002"], Rewarded(player));
    }

    [Fact]
    public void TestAClaimKeepsACompetitionTrophyAndThePlaceIsNotPaidAgain()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        var (rival, _) = SignedIn("rival");
        state.LoadCompetitions(JsonNode.Parse("""[{"id": 1000001, "name": "Test Cup", "from": "2026-01-01T00:00:00Z", "until": "2026-01-08T00:00:00Z", "rule": {"species": 18, "metric": "score"}, "prizes": [{"place": 1, "em": 400, "trophy": "test_cup"}]}]"""));
        using (var con = state.Store.Open(player))
            con.Exec("INSERT INTO competition_entries (competition, account_id, kill, value, ts) VALUES (1000001, $a, 1, 100, 1767312000)");
        using (var con = state.Store.Open(rival))  // as good and earlier: the player's row is the shared place's second (place 1 + 2^32)
            con.Exec("INSERT INTO competition_entries (competition, account_id, kill, value, ts) VALUES (1000001, $a, 1, 100, 1767311000)");
        state.CompetitionPrizes(true);
        Assert.Equal(["Test Cup: 1st place"], Rewarded(player));
        var wallet = state.Wallet(player).ToJsonString();

        ClaimPlayed(player);
        state.CompetitionPrizes(true);

        Assert.Equal(["Test Cup: 1st place"], Rewarded(player));
        Assert.Equal(wallet, state.Wallet(player).ToJsonString());
    }

    [Fact]
    public void TestAClaimKeepsACommunityPrizeTrophyAndItIsNotGivenAgain()
    {
        var end = DateTimeOffset.UtcNow.AddMinutes(-1);
        WithMissions(season: new("halloween_2026", "HALLOWEEN", [], end.AddDays(-10), end));
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))
        {
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, 1, ?)",
                     $$"""{"species": 18, "texture_id": 45, "timestamp": "{{end.AddDays(-1):yyyy-MM-ddTHH:mm:ssZ}}", "score": 1}""");
            Aggregates.OnHarvest(con, 1);
        }
        state.EventPrizes(true);
        Assert.Equal(["Season Lantern"], Rewarded(player));
        var wallet = state.Wallet(player).ToJsonString();

        ClaimPlayed(player);

        Assert.Equal(["Season Lantern"], Rewarded(player));  // before the next run, which would only give it back
        state.EventPrizes(true);
        Assert.Equal(["Season Lantern"], Rewarded(player));
        Assert.Equal(wallet, state.Wallet(player).ToJsonString());
    }

    [Fact]
    public void TestRevokingAClaimThatKeptMissionsRemovesThemWithWhatTheyGave()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        Activate(player, 1201);
        Harvest(player, 71);
        using (var con = state.Store.Open(player))
            con.Exec("UPDATE expeditions SET start_ts = 0 WHERE account_id = $a; UPDATE events SET ts = 0 WHERE account_id = $a; UPDATE wallet_log SET ts = 0 WHERE account_id = $a");  // before the claim
        ClaimPlayed(player);

        var done = Revoke(player, apply: true);

        Assert.Equal((200, true), (done.Status, done.Applied));
        Assert.Equal((1L, 1L), (done.Counts["missions"], done.Counts["mission_prefs"]));
        foreach (var table in new[] { "missions", "mission_prefs", "mission_rewards" }) Assert.Equal(0L, Count(player, table));
        Assert.Empty(Rewarded(player));
        Activate(player, 1201);  // open again, and it gives its items once
        Harvest(player, 72);
        Assert.Equal(["9002", "9002", "9005", "Halloween 2026 Mission"], Rewarded(player));
    }

    [Fact]
    public void TestAnOwnBackupRestoredAfterAClaimBringsItsOwnMissions()
    {
        WithMissions();
        var (player, _) = SignedIn("player");
        Activate(player, 1201);
        Harvest(player, 71);
        var won = Rewarded(player);
        ClaimPlayed(player);
        Assert.Equal(1L, Count(player, "missions"));
        var account = Restorer.Import(state, TestZip.Own().Write(tmp), player, tmp).Account;

        Assert.DoesNotContain("1201|3", Lines(account, "SELECT mission_id, state FROM missions WHERE account_id = $a"));
        Assert.Equal(1L, Count(account, "mission_rewards"));  // what the mission gave stays, so does its record: done again, it gives nothing
        Assert.Equal(won, Rewarded(account));
    }

    /// <summary>The console lines of a claim by `player`'s account, fresh.</summary>
    List<string> ClaimLines(long player, bool mayBeEmpty = false) => ConsoleLines(() => Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: false).Kind), mayBeEmpty);

    [Fact]
    public void TestAClaimOverABackupThatHasItemsDoesNotLogASlotWrite()
    {
        var (player, _) = SignedIn("player");
        RestoreOwnBackup(player);  // an item of its own: the claim's fill leaves the items alone
        Assert.DoesNotContain(ClaimLines(player, mayBeEmpty: true), l => l.StartsWith("equipped set changed"));
    }

    [Fact]
    public void TestAClaimOverABackupWithNoItemsLogsTheRestoreOfTheArchivedItems()
    {
        var (player, _) = SignedIn("player");
        RestoreOwnBackup(player);
        using (var con = state.Store.Open(player))
            con.Exec("DELETE FROM items WHERE account_id = $a");  // the backup left the items empty: the fill takes the archive's
        var lines = ClaimLines(player);
        long equipped;
        using (var con = state.Store.Open(player))
            equipped = (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND slot NOT IN (0, 23)")!;
        Assert.True(equipped > 0);
        Assert.Contains($"equipped set changed: account {player} source restore items {equipped}", lines);
    }

    [Fact]
    public void TestAClaimOverARestoredBackupReplacesNothingAndFillsOnlyWhatItLacks()
    {
        var (player, _) = SignedIn("player");
        RestoreOwnBackup(player);
        var done = Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: false);
        Assert.Equal((200, "restored"), (done.Status, done.Kind));
        Assert.Contains("nothing of the backup was replaced", done.Message);
        // what the backup restored stays
        Assert.True(Owns(player, 7001));
        Assert.False(Owns(player, 9001));
        Assert.Equal(2L, Count(player, "trophies"));
        Assert.Equal(1L, Count(player, "loadouts"));
        Assert.Equal(1L, Count(player, "missions"));  // the backup's completed mission stays
        Eq("""{"em": 50, "gm": 20000}""", state.Wallet(player));
        Assert.Equal("player", state.Store.HandleOf(player));  // the archived name is not taken
        using (var con = state.Store.Open(player))
        {
            Assert.Equal("player", con.Scalar("SELECT json_extract(body, '$.handle') FROM profile WHERE account_id = $a"));  // (its hunterscore is the computed one: UpdateHunterscore)
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM extras WHERE account_id = $a AND path = 'Backup_only.json'"));
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM photos WHERE account_id = $a AND file = 'p.jpg' AND saved IS NOT NULL"));
        }
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(tmp, "photos", player.ToString(CultureInfo.InvariantCulture), "p.jpg")));
        // what the backup lacked comes from the archive
        Assert.Equal(2L, Count(player, "lodges"));
        using (var con = state.Store.Open(player))
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM achievements WHERE account_id = $a AND id = 12"));  // the archive's achievement
        Assert.Equal(1L, Count(player, "statistics"));
        Assert.NotEqual(0L, Count(player, "skills"));
        Assert.Equal("restored", Make().Of(player)!.State);
        Assert.Equal(2L, Count(player, "restore_audit"));
    }

    [Fact]
    public void TestABackupApprovedAfterTheClaimLookedIsNotReplaced()
    {
        var (player, _) = SignedIn("player");
        var hits = 0;
        var claims = new Claims(state, new Archive(ArchivePath), tmp) { BeforeWrite = () => { if (hits++ == 0) RestoreOwnBackup(player); } };  // the backup lands between the check and the write
        var done = claims.Claim(player, "alpha", useOldName: true, confirmOverwrite: false);
        Assert.Equal((200, "restored"), (done.Status, done.Kind));
        Assert.Contains("nothing of the backup was replaced", done.Message);
        Assert.Equal(2, hits);  // decided again after the write found the backup
        Assert.True(Owns(player, 7001));
        Assert.False(Owns(player, 9001));
        Assert.Equal(2L, Count(player, "trophies"));
        Assert.Equal(1L, Count(player, "loadouts"));
        Eq("""{"em": 50, "gm": 20000}""", state.Wallet(player));
        Assert.Equal("player", state.Store.HandleOf(player));
        Assert.Equal(1L, Count(player, "photos"));
        Assert.Equal(2L, Count(player, "lodges"));  // what the backup lacked is filled
        Assert.Equal("restored", claims.Of(player)!.State);
    }

    [Fact]
    public void TestTheReviewOfAClaimShowsAnEarlierBackupAndApprovingItReplacesNothing()
    {
        var (player, _) = SignedIn("player");
        var (other, _) = SignedIn("other");
        RestoreOwnBackup(player);
        var alerts = new List<string>();
        var claims = Make(alerts);
        Assert.Equal("review", claims.Claim(player, "bravo", true, false).Kind);
        Assert.Equal("review", claims.Claim(other, "bravo", true, false).Kind);
        Assert.Contains("backup restored: yes", alerts[0]);
        Assert.DoesNotContain("backup restored", alerts[1]);
        Assert.Equal([true, false], claims.Waiting().Select(c => c.BackupRestored));
        Assert.Equal("restored", claims.Approve(claims.Waiting()[0].Id).Kind);
        Assert.True(Owns(player, 7001));
        Assert.False(Owns(player, 9501));
        Assert.Equal("player", state.Store.HandleOf(player));
        Assert.Equal("restored", claims.Of(player)!.State);
        Assert.Equal("restored", claims.Approve(claims.Waiting().Single().Id).Kind);  // an account without a backup is replaced as before
        Assert.True(Owns(other, 9501));
    }

    [Fact]
    public void TestAClaimKeepsTheItemsBoughtHereAndALodgeBoughtHereUnderItsOwnIdAndLeavesTheWalletAlone()
    {
        var (player, _) = SignedIn("player");
        var (other, _) = SignedIn("other");
        state.Give(player, "em", 1000);
        Assert.NotNull(state.WebBuy(player, 6101, false, 1));
        Assert.NotNull(state.WebBuy(player, 780, false, 1));  // lodge 10,000,000
        Assert.NotNull(state.WebBuy(other, 780, false, 1));   // 10,000,001
        var wallet = state.Wallet(player)!.ToJsonString();
        Assert.Equal("restored", Make().Claim(player, "alpha", false, false).Kind);
        Assert.True(Owns(player, 9001));  // the archived items are there
        using (var con = state.Store.Open(player))
        {
            Assert.Equal([6101L, 780L], con.Rows("SELECT item_id FROM items WHERE account_id = $a AND item_id IN (6101, 780) ORDER BY guid").Select(r => (long)r[0]).Order().Reverse());
            Assert.Equal(["61", "10000000"], con.Rows("SELECT id FROM lodges WHERE account_id = $a AND source = ? ORDER BY CAST(id AS INTEGER)", State.LodgeList).Select(r => (string)r[0]));  // the archived lodge's id as it was, the bought lodge's own
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM (SELECT id FROM lodges WHERE account_id IS NOT NULL AND $a IS NOT NULL AND source = ? GROUP BY id HAVING COUNT(DISTINCT account_id) > 1)", State.LodgeList));  // unique on the whole server
        }
        Assert.Equal(wallet, state.Wallet(player)!.ToJsonString());  // a claim leaves the wallet as it is, and nothing was refunded
    }

    [Fact]
    public void TestAClaimLeavesAWalletBelowTheOldFloorAsItIs()
    {
        var (player, _) = SignedIn("player");
        state.Give(player, "gm", 1 - (double)state.Wallet(player)["gm"]!);
        Assert.Equal("restored", Make().Claim(player, "alpha", false, false).Kind);
        Assert.Equal(1.0, (double)state.Wallet(player)["gm"]!);  // no wallet floor (#1473)
        Assert.Equal("player", state.Store.HandleOf(player));  // useOldName false: the account's own name
    }

    [Fact]
    public void TestAClaimWithin24HoursOfDeletingTheSteamIdsAccountIsRefusedAndAfterThatAllowed()
    {
        var now = 1_800_000_000.0;
        state.Clock = () => now;
        var (first, _) = SignedIn("first");
        var steam = state.Store.SteamId64(first)!;
        new Uploads(state, tmp).Delete(first);  // POST /account/delete: the Steam id and the time stay
        Assert.Equal((long)now, state.Store.DeletedAt(steam));
        var again = state.Store.NextServerId();
        state.CreateAccount(again, "second", steam);  // the same Steam id signs in again
        var claims = Make();

        now += 23 * 3600;
        var refused = claims.Claim(again, "alpha", true, false);
        Assert.Equal((409, "refused"), (refused.Status, refused.Kind));
        Assert.Contains(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000 + 24 * 3600).ToString("yyyy-MM-dd HH:mm 'UTC'"), refused.Message);  // it says when the claim is possible
        Assert.False(Owns(again, 9001));
        Assert.Null(claims.Of(again));
        Assert.Equal(0L, Count(again, "claim_lookups"));  // the refusal costs no lookup

        now += 2 * 3600;  // 25 hours after the delete
        Assert.Equal("restored", claims.Claim(again, "alpha", true, false).Kind);
        Assert.True(Owns(again, 9001));
    }

    [Fact]
    public void TestTheOperatorsClaimAndAnAccountOfAnotherSteamIdIgnoreTheCooldown()
    {
        state.Clock = () => 1_800_000_000;
        var (first, _) = SignedIn("first");
        var steam = state.Store.SteamId64(first)!;
        new Uploads(state, tmp).Delete(first);
        var again = state.Store.NextServerId();
        state.CreateAccount(again, "second", steam);
        var (other, _) = SignedIn("other");
        Assert.Equal("restored", Make().Claim(other, "alpha", true, false).Kind);
        Assert.Equal("restored", Make().Claim(again, "alpha", true, false, byOperator: true).Kind);
    }

    [Fact]
    public void TestOnlyTheSteamIdAndTheTimeOfADeleteAreKeptAndOldOnesArePurged()
    {
        var (account, _) = SignedIn("gone");
        var steam = state.Store.SteamId64(account)!;
        new Uploads(state, tmp).Delete(account);
        using var con = state.Store.Open();
        Assert.Equal([steam], con.Rows("SELECT steam_id64 FROM steam_deletions").Select(r => (string)r[0]));
        Assert.Equal(2L, (long)con.Scalar("SELECT COUNT(*) FROM pragma_table_info('steam_deletions')")!);  // Steam id and time, nothing else
        var recorded = (long)con.Scalar("SELECT ts FROM steam_deletions")!;
        state.Store.PurgeDeletions(recorded + Claims.CooldownHours * 3600L - 1);  // the daily purge: a record younger than 24 h stays
        Assert.NotNull(state.Store.DeletedAt(steam));
        state.Store.PurgeDeletions(recorded + Claims.CooldownHours * 3600L + 1);  // older than 24 h: gone, without a restart
        Assert.Null(state.Store.DeletedAt(steam));
        Assert.NotNull(AdminApi.Ban(state, steam, "kept").Done);
        Assert.NotNull(AdminApi.Unban(state, steam).Done);
        state.Store.PurgeDeletions(recorded + 100 * 86400L);
        Assert.NotNull(state.Store.BanOf(steam));  // a lifted ban record is not purged
    }

    [Fact]
    public void TestAClaimOfASteamIdBannedBeforeSaysSoInTheAlertAndTheReviewList()
    {
        state.Clock = () => 1_800_000_000;
        var (player, _) = SignedIn("player");
        var steam = state.Store.SteamId64(player)!;
        Assert.NotNull(AdminApi.Ban(state, steam, "test").Done);
        Assert.NotNull(AdminApi.Unban(state, steam).Done);
        var alerts = new List<string>();
        var claims = Make(alerts);
        Assert.Equal("review", claims.Claim(player, "bravo", true, false).Kind);
        Assert.Contains("\nearlier ban: 2027-01-15, lifted 2027-01-15", Assert.Single(alerts));
        Assert.Equal("2027-01-15, lifted 2027-01-15", Assert.Single(claims.Waiting()).EarlierBan);
    }

    [Fact]
    public void TestAClaimOfAProfileWithoutAnAvatarFetchesTheUploadedOneByTheArchivedUid()
    {
        var (player, _) = SignedIn("player");
        var host = new AvatarHost();
        var claims = new Claims(state, new Archive(ArchivePath), tmp) { Pictures = new PictureLinks(["avatar.test"], host) };
        Assert.Equal("restored", claims.Claim(player, "alpha", false, false).Kind);
        Assert.Equal(["/uploads/thumb/242x242/3001.jpg"], host.Asked);
        Assert.Equal($"{BASE}/photos/{player}/avatar.jpg", (string)state.Store.AccountJson(player)["avatar_url"]!);
        Assert.Equal(TestZip.Jpeg("avatar3001"), state.PhotoBytes($"/photos/{player}/avatar.jpg")!);
        Assert.Empty(Directory.GetFiles(tmp, "claim-*"));  // the temporary pictures zip is gone
    }

    [Fact]
    public void TestAClaimLeavesTheStartingKitOnceEachItemId()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", false, false).Kind);
        var kit = state.StartItems().Select(i => Py.L(i!["item_id"])).ToHashSet();
        using var con = state.Store.Open(player);
        var ids = con.Rows("SELECT item_id FROM items WHERE account_id = $a").Select(r => Convert.ToInt64(r[0])).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(kit.Union([500L, 610L]).Order(), ids.Order());  // alpha's two items plus the kit, no duplicate
    }

    [Fact]
    public void TestAClaimWithoutItemsLeavesExactlyTheStartingKit()
    {
        var (player, _) = SignedIn("player");
        var (fresh, _) = SignedIn("fresh");
        Assert.Equal("restored", Make().Claim(player, "charlie", false, false).Kind);
        List<(long, long?)> Kit(long account)
        {
            using var con = state.Store.Open(account);
            return con.Rows("SELECT item_id, units FROM items WHERE account_id = $a ORDER BY item_id").Select(r => (Convert.ToInt64(r[0]), r[1] is DBNull ? (long?)null : Convert.ToInt64(r[1]))).ToList();
        }
        Assert.Equal(Kit(fresh), Kit(player));
        Assert.NotEmpty(Kit(player));
    }

    [Fact]
    public void TestAHandleAnotherAccountHoldsIsNotTaken()
    {
        var (player, _) = SignedIn("player");
        SignedIn("ALPHA");  // taken, in any case
        var claims = Make();
        Assert.False(claims.Lookup(player, "alpha").NameFree);
        var done = claims.Claim(player, "alpha", useOldName: true, confirmOverwrite: false);
        Assert.Equal("restored", done.Kind);
        Assert.Contains("The old name was not used", done.Message);
        Assert.Equal("player", state.Store.HandleOf(player));
        Assert.True(Owns(player, 9001));
    }

    // #1268: a claim that gives the account the archived name reserves the name it leaves, like a rename, without starting his own cooldown
    [Fact]
    public void TestAClaimThatChangesTheNameReservesTheNameItLeaves()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: false).Kind);
        Assert.Equal("Alpha", state.Store.HandleOf(player));
        Assert.Equal("player", state.Store.FormerHandle(player, (long)state.Clock(), 30));
        Assert.True(state.Store.Reserved("player", null, (long)state.Clock(), 30));
        Assert.Null(state.Store.LastSelfRename(player));
    }

    // #1268: a handle another player left by a rename lately is his; the archive's name is not taken from him, and he may take it back
    [Fact]
    public void TestAHandleAnotherPlayerLeftByARenameIsNotTakenForTheArchivedName()
    {
        var (player, _) = SignedIn("player");
        var (owner, _) = SignedIn("ALPHA");
        Assert.Equal("ok", Handles.Own(state, owner, "Elsewhere", apply: true).Status);  // "alpha" is free now, and reserved for its owner
        var claims = Make();
        Assert.False(claims.Lookup(player, "alpha").NameFree);
        Assert.True(claims.Lookup(owner, "alpha").NameFree);
        Assert.Contains("The old name was not used", claims.Claim(player, "alpha", useOldName: true, confirmOverwrite: false).Message);
        Assert.Equal("player", state.Store.HandleOf(player));
    }

    // #1709: an archived player's name is taken only by the account that restored that profile; the others get `taken`, as for a held name
    [Fact]
    public void TestARenameToAnUnclaimedArchivedNameIsTakenAndTheAccountThatRestoredItMayTakeItAfterARenameAway()
    {
        var claims = Make();
        var (stranger, _) = SignedIn("stranger");
        var (owner, _) = SignedIn("owner");
        Assert.Equal(("taken", 0), Handles.Own(state, stranger, "alpha", apply: false, claims));  // any case, as a held name answers
        Assert.Equal(("taken", 0), Handles.Own(state, stranger, "Alpha", apply: true, claims));
        Assert.Equal("stranger", state.Store.HandleOf(stranger));
        Assert.Equal("ok", Handles.Own(state, stranger, "Alpha", apply: false).Status);  // without the archive the name is free, as before

        Assert.Equal("restored", claims.Claim(owner, "alpha", useOldName: true, confirmOverwrite: true).Kind);
        Assert.Equal("Alpha", state.Store.HandleOf(owner));  // the claim gave him the name
        Assert.Equal(("taken", 0), Handles.Own(state, stranger, "ALPHA", apply: true, claims));  // restored by another: still taken
        Assert.Equal("ok", Handles.Own(state, owner, "Elsewhere", apply: true, claims).Status);  // he leaves it: reserved for him for the cooldown
        Assert.Equal(("taken", 0), Handles.Own(state, stranger, "Alpha", apply: true, claims));  // the reservation and the archive both keep the stranger out
        Assert.Equal("cooldown", Handles.Own(state, owner, "Alpha", apply: true, claims).Status);  // the archive does not refuse him: only his own cooldown waits

        var later = state.Clock() + 40 * 86400;
        state.Clock = () => later;  // the cooldown and the reservation are over: the name is free of any reservation
        Assert.False(state.Store.Reserved("Alpha", null, (long)state.Clock(), 30));
        Assert.Equal(("taken", 0), Handles.Own(state, stranger, "Alpha", apply: true, claims));  // still the archive's: not free for a stranger
        Assert.Equal("ok", Handles.Own(state, owner, "Alpha", apply: true, claims).Status);
        Assert.Equal("Alpha", state.Store.HandleOf(owner));
    }

    // #1709: the archive answers before the cooldown, so a stranger who just renamed is told `taken`, not when he may try again
    [Fact]
    public void TestAStrangerInHisCooldownIsTakenForAnArchivedNameNotCooldown()
    {
        var claims = Make();
        var (stranger, _) = SignedIn("stranger");
        Assert.Equal("ok", Handles.Own(state, stranger, "Another", apply: true, claims).Status);
        Assert.Equal(("taken", 0), Handles.Own(state, stranger, "Alpha", apply: true, claims));
        Assert.Equal("cooldown", Handles.Own(state, stranger, "Third", apply: true, claims).Status);  // a name no archived player has
    }

    // #1709: a name the account holds, or left lately and so has reserved, is his whether or not the archive has it
    [Fact]
    public void TestAnAccountKeepsItsOwnArchivedNameAndMayChangeItsCaseOrTakeItBackWhileReserved()
    {
        var claims = Make();
        var (held, _) = SignedIn("alpha");  // holds the archived name without having restored it
        Assert.Equal("ok", Handles.Own(state, held, "Alpha", apply: true, claims).Status);  // only the case changes
        Assert.Equal("Alpha", state.Store.HandleOf(held));
        var (leaver, _) = SignedIn("Charlie");  // another archived name, held without a restore
        foreach (var next in new[] { "Bravo", "Zed" })  // the operator moves him twice (Bravo is an archived name too); both names he left are reserved for him and his cooldown has not started
            Assert.NotNull(AdminApi.Rename(state, leaver.ToString(CultureInfo.InvariantCulture), next, apply: true).Done);
        Assert.Equal("ok", Handles.Own(state, leaver, "Charlie", apply: false, claims).Status);  // he may take back any of them
        Assert.Equal("ok", Handles.Own(state, leaver, "Bravo", apply: false, claims).Status);
        var (stranger, _) = SignedIn("stranger");
        Assert.Equal("taken", Handles.Own(state, stranger, "Charlie", apply: false, claims).Status);
    }

    [Fact]
    public void TestARestoredBackupOfTheUserIdAlsoAllowsTheArchivedName()
    {
        var claims = Make();
        var (zipped, _) = SignedIn("zipped");
        var (stranger, _) = SignedIn("stranger");
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO restored_ids (user_id, account_id, ts) VALUES (3001, ?, ?)", zipped, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.Equal("ok", Handles.Own(state, zipped, "Alpha", apply: false, claims).Status);
        Assert.Equal("taken", Handles.Own(state, stranger, "Alpha", apply: false, claims).Status);
        Assert.Equal("ok", Handles.Own(state, stranger, "Nothing", apply: false, claims).Status);  // a name that is no archived player's
    }

    [Fact]
    public void TestWithoutAnArchiveARenameIsNotRefusedAndTheOperatorsRenameIsFree()
    {
        var (stranger, _) = SignedIn("stranger");
        var (other, _) = SignedIn("other");
        Assert.Equal("ok", Handles.Own(state, stranger, "alpha", apply: false, Make(archive: Path.Combine(tmp, "none.db"))).Status);
        var done = AdminApi.Rename(state, other.ToString(CultureInfo.InvariantCulture), "Alpha", apply: true);  // `admin rename` fixes cases: it never looks at the archive
        Assert.Equal(200, done.Status);
        Assert.Equal("Alpha", state.Store.HandleOf(other));
    }

    [Fact]
    public void TestAClaimFromTenThousandWaitsForTheOperatorWhoApprovesOrRejects()
    {
        var (player, _) = SignedIn("player");
        var (other, _) = SignedIn("other");
        var alerts = new List<string>();
        var claims = Make(alerts);
        var done = claims.Claim(player, "bravo", true, false);
        Assert.Equal((200, "review"), (done.Status, done.Kind));
        Assert.False(Owns(player, 9501));  // nothing restored yet
        var waiting = Assert.Single(claims.Waiting());
        Assert.Equal((player, 3002L, "Bravo", 12000L), (waiting.Account, waiting.Uid, waiting.Handle, waiting.Hunterscore));
        Assert.Equal($"\U0001F4DC **Claim waiting for review**\nclaim: c{waiting.Id}\nhandle: `Bravo`\naccount: {player}\narchived id: 3002\nhunterscore: 12000\nsteam: {Alerts.Steam(state.Store.SteamId64(player))}\nrun: `review list`", Assert.Single(alerts));
        Assert.Contains("waits for an operator", Assert.Single(Notices(player)));
        Assert.Equal("waiting", claims.Of(player)!.State);
        Assert.Equal("refused", claims.Claim(player, "alpha", true, false).Kind);  // the one claim is taken

        var second = claims.Claim(other, "bravo", true, false);  // the same archived player, another account: waits too
        Assert.Equal("review", second.Kind);
        var otherId = claims.Waiting().Single(c => c.Account == other).Id;

        var approved = claims.Approve(waiting.Id, keepHandle: true);
        Assert.Equal((200, "restored"), (approved.Status, approved.Kind));
        Assert.True(Owns(player, 9501));
        Assert.Equal("player", state.Store.HandleOf(player));  // --keep-handle
        Assert.Equal("restored", claims.Of(player)!.State);
        Assert.Equal("unknown", claims.Approve(waiting.Id).Kind);  // it no longer waits

        Assert.True(claims.Reject(otherId, "not yours"));
        Assert.False(claims.Reject(otherId));
        Assert.Equal("unknown", claims.Approve(otherId).Kind);
        Assert.False(Owns(other, 9501));
        Assert.Equal("rejected", claims.Of(other)!.State);
        Assert.Equal("Your claim of an old profile was rejected by the operator: not yours", Notices(other).Last());
        Assert.Equal("refused", claims.Claim(other, "alpha", true, false).Kind);  // a rejected claim is still the account's one
        Assert.Empty(claims.Waiting());
    }

    [Fact]
    public void TestApprovingTakesTheArchivedNameUnlessTheOperatorKeepsTheAccountsOwn()
    {
        var (player, _) = SignedIn("player");
        var claims = Make();
        claims.Claim(player, "bravo", true, false);
        Assert.Equal("restored", claims.Approve(claims.Waiting().Single().Id).Kind);
        Assert.Equal("Bravo", state.Store.HandleOf(player));
    }

    [Fact]
    public void TestASecondClaimByTheSameAccountIsRefused()
    {
        var (player, _) = SignedIn("player");
        var claims = Make();
        Assert.Equal("restored", claims.Claim(player, "alpha", true, false).Kind);
        var again = claims.Claim(player, "alpha", true, false);
        Assert.Equal((409, "refused"), (again.Status, again.Kind));
        Assert.Equal("refused", claims.Claim(player, "bravo", true, false).Kind);
        Assert.False(Owns(player, 9501));
    }

    [Fact]
    public void TestAProfileAnotherAccountClaimedGoesToReview()
    {
        var (first, _) = SignedIn("first");
        var (second, _) = SignedIn("second");
        var alerts = new List<string>();
        var claims = Make(alerts);
        Assert.Equal("restored", claims.Claim(first, "alpha", false, false).Kind);
        var done = claims.Claim(second, "alpha", false, false);  // hunterscore 500, but already claimed
        Assert.Equal("review", done.Kind);
        Assert.False(Owns(second, 9001));
        Assert.Contains("archived id: 3001", Assert.Single(alerts));
        Assert.Contains("already claimed", Assert.Single(claims.Waiting()).Note);
    }

    [Fact]
    public void TestAPlayedAccountNeedsTheOverwriteConfirmedAndKeepsWhatItPlayed()
    {
        var (player, _) = SignedIn("player");
        state.ConnectReply(player);  // a hunt was opened: the account has played
        Assert.True(state.Store.Played(player));
        var hunts = Count(player, "expeditions");
        var claims = Make();
        var ask = claims.Claim(player, "alpha", true, confirmOverwrite: false);
        Assert.Equal((409, "confirm"), (ask.Status, ask.Kind));
        Assert.False(Owns(player, 9001));
        Assert.Null(claims.Of(player));  // asking is not a claim
        var done = claims.Claim(player, "alpha", true, confirmOverwrite: true);
        Assert.Equal("restored", done.Kind);
        Assert.True(Owns(player, 9001));
        Assert.Equal(hunts, Count(player, "expeditions"));
        Assert.True(state.Store.AccountExists(player));
    }

    [Fact]
    public void TestTheOperatorClaimSkipsReviewLimitsAndConfirmation()
    {
        var (player, _) = SignedIn("player");
        var (other, _) = SignedIn("other");
        state.ConnectReply(player);
        var alerts = new List<string>();
        var claims = Make(alerts);
        for (var i = 0; i < Claims.LookupsPerDay; i++) claims.Lookup(player, "nobody");
        Assert.True(claims.Lookup(player, "alpha").Limited);
        var done = claims.Claim(player, "bravo", true, confirmOverwrite: false, byOperator: true);  // 12,000, played, over the limit
        Assert.Equal((200, "restored"), (done.Status, done.Kind));
        Assert.True(Owns(player, 9501));
        Assert.Empty(alerts);
        Assert.Equal("Bravo", state.Store.HandleOf(player));
        Assert.Equal("restored", claims.Claim(other, "3001", false, false, byOperator: true).Kind);  // by user id
        Assert.True(Owns(other, 9001));
        Assert.Equal("other", state.Store.HandleOf(other));  // useOldName false
        // an operator's claim replaces the account's earlier row
        Assert.Equal("restored", claims.Claim(other, "bravo", false, false, byOperator: true).Kind);
        Assert.Equal("Bravo", claims.Of(other)!.Handle);
        Assert.Equal("unknown", claims.Claim(other, "nobody", false, false, byOperator: true).Kind);
    }

    [Fact]
    public void TestWithoutAnArchiveNothingIsFound()
    {
        var (player, _) = SignedIn("player");
        var claims = Make(archive: Path.Combine(tmp, "missing.db"));
        Assert.False(claims.Enabled);
        var lookup = claims.Lookup(player, "alpha");
        Assert.Null(lookup.Player);
        Assert.False(lookup.Limited);
        Assert.Equal("unknown", claims.Claim(player, "alpha", true, false).Kind);
        Assert.Null(claims.Of(player));
    }

    [Fact]
    public async Task TestTheSixthLookupOfTheDayIs429AndTheCountIsInTheDatabase()
    {
        var (player, cookie) = SignedIn("player");
        var (reply, body) = await Call("GET", "/account/archive?name=aLpHa", cookie);
        Assert.Equal(200, reply.Status);
        Eq("""
           {"found": true, "handle": "Alpha", "hunterscore": 500, "items": 2, "trophies": 1, "lodges": 2, "skills": true, "skillsEstimated": false, "statistics": true, "achievements": true, "nameFree": true}
           """, body);
        Eq("""{"found": true, "handle": "Bravo", "hunterscore": 12000, "items": 1, "trophies": 0, "lodges": 0, "skills": false, "skillsEstimated": false, "statistics": false, "achievements": false, "nameFree": true}""",
           (await Call("GET", "/account/archive?name=bravo", cookie)).Body);
        for (var i = 0; i < 3; i++)
            Eq("""{"found": false}""", (await Call("GET", "/account/archive?name=nobody", cookie)).Body);
        var sixth = await Call("GET", "/account/archive?name=alpha", cookie);
        Assert.Equal(429, sixth.Reply.Status);
        Assert.Equal("limit", (string)sixth.Body["status"]!);
        using (var con = state.Store.Open())
            Assert.Equal(5L, con.Scalar("SELECT n FROM claim_lookups WHERE account_id = ?", player));
        // the limit is per account; the claim itself is not a lookup of a name that exists
        var (_, otherCookie) = SignedIn("other");
        Assert.True((bool)(await Call("GET", "/account/archive?name=alpha", otherCookie)).Body["found"]!);
        var claim = await Call("POST", "/account/archive/claim", cookie, "name=alpha&old_name=1");
        Assert.Equal((200, "restored"), (claim.Reply.Status, (string)claim.Body["status"]!));
        // the day's count is gone tomorrow
        using (var con = state.Store.Open())
            con.Exec("UPDATE claim_lookups SET day = day - 1");
        Assert.Equal(200, (await Call("GET", "/account/archive?name=alpha", cookie)).Reply.Status);
        using (var con = state.Store.Open())
            Assert.Equal(1L, con.Scalar("SELECT n FROM claim_lookups WHERE account_id = ?", player));
    }

    [Fact]
    public async Task TestTheClaimNoticeIsInTheGamesLanguageElseTheWebsitesElseEnglish()
    {
        var (web, webCookie) = SignedIn("web");  // never started the game: the website's language
        await Call("POST", "/account/archive/claim?lang=de-DE", webCookie, "name=bravo&old_name=1");
        Assert.Equal("Ihre Anfrage zu einem alten Profil wartet auf einen Betreiber. Bisher wurde nichts wiederhergestellt.", Assert.Single(Notices(web)));

        var (played, playedCookie) = SignedIn("played");  // the game's language wins over the website's
        state.NoteLanguage(played, "fr_FR");
        await Call("POST", "/account/archive/claim?lang=de-DE", playedCookie, "name=bravo&old_name=1");
        Assert.Equal("Votre demande d'ancien profil attend un op\u00E9rateur. Rien n'a encore \u00E9t\u00E9 restaur\u00E9.", Assert.Single(Notices(played)));

        var (plain, plainCookie) = SignedIn("plain");
        await Call("POST", "/account/archive/claim", plainCookie, "name=bravo&old_name=1");
        Assert.Equal("Your claim of an old profile waits for an operator. Nothing was restored yet.", Assert.Single(Notices(plain)));

        // fixed when sent: the old message stays, the next one is in the language of then; the operator's reason stays as typed
        var claims = Make();
        state.NoteLanguage(web, "fr_FR");
        Assert.True(claims.Reject(claims.Waiting().Single(c => c.Account == web).Id, "not yours"));
        Assert.StartsWith("Ihre Anfrage", Notices(web)[0]);
        Assert.Equal("Votre demande d'ancien profil a \u00E9t\u00E9 rejet\u00E9e par l'op\u00E9rateur : not yours", Notices(web)[1]);
    }

    [Fact]
    public async Task TestTheEndpointsNeedASignInAndTheClaimNeedsOurOwnPage()
    {
        var (player, cookie) = SignedIn("player");
        Assert.Equal(401, (await Call("GET", "/account/archive?name=alpha", "nope")).Reply.Status);
        Assert.Equal(401, (await Call("GET", "/account/archive", "nope")).Reply.Status);
        Assert.Equal(401, (await Call("POST", "/account/archive/claim", "nope", "name=alpha&old_name=1")).Reply.Status);
        Assert.Equal(400, (await Call("POST", "/account/archive/claim", cookie, "name=alpha&old_name=1", own: false)).Reply.Status);
        Assert.Null(Make().Of(player));
        Eq("""{"enabled": true, "claimed": null}""", (await Call("GET", "/account/archive", cookie)).Body);
    }

    [Fact]
    public async Task TestTheClaimEndpointAnswersEachOutcomeAndTheStatusShowsTheClaim()
    {
        var (player, cookie) = SignedIn("player");
        var (other, otherCookie) = SignedIn("other");
        var (third, thirdCookie) = SignedIn("third");
        var unknown = await Call("POST", "/account/archive/claim", cookie, "name=nobody&old_name=1");
        Assert.Equal((404, "unknown"), (unknown.Reply.Status, (string)unknown.Body["status"]!));
        state.ConnectReply(other);
        var confirm = await Call("POST", "/account/archive/claim", otherCookie, "name=alpha&old_name=0");
        Assert.Equal((409, "confirm"), (confirm.Reply.Status, (string)confirm.Body["status"]!));
        var review = await Call("POST", "/account/archive/claim", thirdCookie, "name=bravo&old_name=1");
        Assert.Equal((200, "review"), (review.Reply.Status, (string)review.Body["status"]!));
        var done = await Call("POST", "/account/archive/claim", otherCookie, "name=alpha&old_name=0&confirm=overwrite");
        Assert.Equal((200, "restored"), (done.Reply.Status, (string)done.Body["status"]!));
        var again = await Call("POST", "/account/archive/claim", otherCookie, "name=alpha&old_name=0&confirm=overwrite");
        Assert.Equal((409, "refused"), (again.Reply.Status, (string)again.Body["status"]!));
        Assert.True(Owns(other, 9001));
        Assert.Equal("other", state.Store.HandleOf(other));
        var status = (await Call("GET", "/account/archive", otherCookie)).Body;
        Assert.Equal(("restored", "Alpha"), (((string)status["claimed"]!["state"]!), (string)status["claimed"]!["handle"]!));
        Assert.Equal("waiting", (string)(await Call("GET", "/account/archive", thirdCookie)).Body["claimed"]!["state"]!);
        Assert.False(Owns(third, 9501));
        Assert.Null(Make().Of(player));
    }

    Claims.Revocation Revoke(long account, bool apply, string? reason = null, bool delete = false, bool force = false) =>
        Make().Revoke(account, delete, force, apply, reason, new Uploads(state, tmp));

    List<long> Kit(long account) => [.. state.Inventory(account).Select(i => (long)i!["item_id"]!).Order()];

    string PhotoDir(long account) => Path.Combine(tmp, "photos", account.ToString(CultureInfo.InvariantCulture));

    [Fact]
    public void TestAClaimKeepsTheEventPrizeRowsBecauseItKeepsTheWalletAndAReplacingRestoreClearsThem()
    {
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))
            con.Exec("INSERT INTO event_prizes (event, account_id, level, em, ts) VALUES ('season', $a, 1, 800, 1)");  // `admin event-prizes --apply` paid it
        Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: false).Kind);
        Assert.Equal(1L, Count(player, "event_prizes"));  // its em$ are in the wallet the claim kept: a second run must not pay them again
        using (var con = state.Store.Open(player))
        {
            con.Begin();
            PlayerRows.ClearModel(con);  // a restore that replaces the wallet
            con.Commit();
        }
        Assert.Equal(0L, Count(player, "event_prizes"));
    }

    [Fact]
    public async Task TestRevokingAnArchiveRestoreFreesTheProfileResetsTheAccountRecordsRevokedAndTellsThePlayer()
    {
        var (first, cookie) = SignedIn("player");
        var (fourth, _) = SignedIn("fourth");
        var (fresh, _) = SignedIn("fresh");
        var claims = Make();
        using (var con = state.Store.Open(first)) PlayerRows.SetWallet(con, "gm", 20000);  // earned here, before the claim
        var em = ((double)state.Wallet(first)["em"]!).ToString(CultureInfo.InvariantCulture);
        Assert.Equal("restored", claims.Claim(first, "alpha", useOldName: true, confirmOverwrite: false).Kind);
        Directory.CreateDirectory(PhotoDir(first));
        File.WriteAllBytes(Path.Combine(PhotoDir(first), "p.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(PhotoDir(first), "mine.jpg"), [2]);
        using (var con = state.Store.Open(first))
        {
            con.Exec("INSERT INTO photos (account_id, file, saved) VALUES ($a, 'p.jpg', '{}')");  // a restored gallery picture
            con.Exec("INSERT INTO photos (account_id, file) VALUES ($a, 'mine.jpg')");  // a photo taken here
            con.Exec("INSERT INTO friends (account_id, other_id, state) VALUES ($a, ?, 'friend')", fresh);
            con.Exec("INSERT INTO bests (account_id, season, species, kind, value, kill, ts, weapon, animal) VALUES (?, 0, 99999, 0, 1, 0, 0, NULL, 0)", first);  // a board row no data explains: only a rebuild removes it
        }
        Assert.True(Owns(first, 9001));
        Assert.Equal("Alpha", state.Store.HandleOf(first));

        var done = Revoke(first, apply: true, "not yours");
        Assert.Equal((200, true), (done.Status, done.Applied));
        Assert.False(Owns(first, 9001));
        Assert.False(Owns(first, 9101));
        Assert.Equal(Kit(fresh), Kit(first));  // the starting kit, as a new account has it
        Eq($$"""{"em": {{em}}, "gm": 20000}""", state.Wallet(first));  // a claim never replaced the wallet: what the player earned here stays
        Assert.Equal(Count(fresh, "skills"), Count(first, "skills"));
        foreach (var table in new[] { "trophies", "lodges", "achievements", "extras", "restore_audit", "loadouts" }) Assert.Equal(Count(fresh, table), Count(first, table));
        Assert.Equal(0.0, (double)state.Store.AccountJson(first)["hunterscore"]!);
        Assert.Equal($"user-{first}", state.Store.HandleOf(first));  // the archived name is free
        Assert.Equal(["mine.jpg"], PhotoFiles(first));  // the restored picture and its file are gone, the one taken here stays
        Assert.False(File.Exists(Path.Combine(PhotoDir(first), "p.jpg")));
        Assert.True(File.Exists(Path.Combine(PhotoDir(first), "mine.jpg")));
        using (var con = state.Store.Open())
        {
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = ? AND species = 99999", first));
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM friends WHERE account_id = ?1 OR other_id = ?1", first));
            Assert.Equal(("revoked", "not yours"), ((string)con.Scalar("SELECT state FROM claims WHERE account_id = ?", first)!, (string)con.Scalar("SELECT note FROM claims WHERE account_id = ?", first)!));
        }
        Assert.Equal("revoked", claims.Of(first)!.State);
        Assert.Contains("not yours", Notices(first).Last());
        Assert.Contains($"user-{first}", Notices(first).Last());
        Assert.Equal("rejected", (string)(await Call("GET", "/account/archive", cookie)).Body["claimed"]!["state"]!);  // the page shows a revoked claim as a rejected one
        Assert.Equal("refused", claims.Claim(first, "bravo", true, false).Kind);  // the account's one claim is used

        var again = Revoke(first, apply: true);  // nothing left to revoke
        Assert.Equal((409, false), (again.Status, again.Applied));

        Assert.Equal("restored", claims.Claim(fourth, "alpha", true, false).Kind);  // the profile is free: the revoked row blocks nobody
        Assert.True(Owns(fourth, 9001));
        Assert.Equal("Alpha", state.Store.HandleOf(fourth));  // and so is its name
    }

    List<string> PhotoFiles(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT file FROM photos WHERE account_id = $a ORDER BY id").Select(r => (string)r[0])];
    }

    [Fact]
    public void TestTheDryRunPrintsTheCountsAndWritesNothing()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", true, false).Kind);
        var items = Kit(player);
        var notices = Notices(player);
        var done = Revoke(player, apply: false, "why");
        Assert.Equal((200, false), (done.Status, done.Applied));
        Assert.Contains("Dry run", done.Message);
        Assert.Equal((Count(player, "items"), Count(player, "trophies"), Count(player, "lodges")), (done.Counts["items"], done.Counts["trophies"], done.Counts["lodges"]));
        Assert.Equal((0L, 0L), (done.Counts["restoredIds"], done.Counts["huntsSinceRestore"]));
        Assert.False(done.Counts.ContainsKey("hunts"));
        foreach (var table in PlayerRows.ModelTables.Where(t => t != "wallet")) Assert.Equal(Count(player, table), done.Counts[table]);  // every table the apply clears is counted
        Assert.False(done.Counts.ContainsKey("wallet"));  // a claim keeps the wallet: nothing of it goes
        foreach (var key in new[] { "gallery", "restoredFiles", "friends", "restoreAudit", "uploadResults", "keptZips", "ownBackups", "walletChangesSinceRestore" }) Assert.True(done.Counts.ContainsKey(key), key);
        Assert.Equal(1L, done.Counts["restoreAudit"]);
        Assert.Contains("renamed user-", done.Message);  // the new name is shown before it is written
        Assert.Equal(items, Kit(player));
        Assert.Equal("Alpha", state.Store.HandleOf(player));
        Assert.Equal("restored", Make().Of(player)!.State);
        Assert.Equal(notices, Notices(player));
        Assert.Equal(1L, Count(player, "restore_audit"));
        Assert.Equal(1L, Count(player, "trophies"));
        // with --delete the counts add what goes with the account
        var dry = Revoke(player, apply: false, delete: true);
        Assert.True(dry.Counts.ContainsKey("hunts"));
        Assert.True(state.Store.AccountExists(player));
    }

    [Fact]
    public void TestARefundTheRestoreMadeIsNotPlayAndDoesNotRefuseTheRevoke()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", true, false).Kind);
        using (var con = state.Store.Open(player))  // what a restore that dropped an over-limit copy wrote, in the restore's own second
            con.Exec("INSERT INTO wallet_log (account_id, ts, currency, amount, after, summary, item_ids) VALUES ($a, ?, 'em', 100, 100, ?, '[6101]')", Store.Now(), State.REFUNDED + "Test Bow");
        var done = Revoke(player, apply: true, "why");
        Assert.Equal((200, true, 0L), (done.Status, done.Applied, done.Counts["walletChangesSinceRestore"]));
    }

    [Fact]
    public void TestAnAccountThatPlayedSinceTheRestoreIsRefusedUnlessForcedAndKeepsItsHunts()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", true, false).Kind);
        state.ConnectReply(player);  // a hunt after the restore
        var hunts = Count(player, "expeditions");
        var refused = Revoke(player, apply: true);
        Assert.Equal((409, false), (refused.Status, refused.Applied));
        Assert.Contains("--force", refused.Message);
        Assert.True(refused.Counts["huntsSinceRestore"] >= 1);  // what would be lost is listed
        Assert.Equal(Count(player, "items"), refused.Counts["items"]);
        Assert.True(Owns(player, 9001));
        Assert.Equal("restored", Make().Of(player)!.State);
        Assert.Equal(409, Revoke(player, apply: false).Status);  // a dry run says the same

        var forced = Revoke(player, apply: true, force: true);
        Assert.Equal((200, true), (forced.Status, forced.Applied));
        Assert.False(Owns(player, 9001));
        Assert.Equal(hunts, Count(player, "expeditions"));  // the hunt stays
    }

    [Fact]
    public void TestRevokingWithDeleteDeletesTheAccountKeepsTheClaimCooldownAndEmptiesTheBoards()
    {
        var now = 1_800_000_000.0;
        state.Clock = () => now;
        var (player, _) = SignedIn("player");
        var (other, _) = SignedIn("other");
        var steam = state.Store.SteamId64(player)!;
        Assert.Equal("restored", Make().Claim(player, "alpha", true, false).Kind);
        Directory.CreateDirectory(PhotoDir(player));
        File.WriteAllBytes(Path.Combine(PhotoDir(player), "mine.jpg"), [2]);
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO bests (account_id, season, species, kind, value, kill, ts, weapon, animal) VALUES (?, 0, 99999, 0, 1, 0, 0, NULL, 0)", player);

        var done = Revoke(player, apply: true, "stolen name", delete: true);
        Assert.Equal((200, true), (done.Status, done.Applied));
        Assert.False(state.Store.AccountExists(player));
        Assert.DoesNotContain(player, state.Store.AccountIds());
        Assert.False(Directory.Exists(PhotoDir(player)));
        Assert.Equal((long)now, state.Store.DeletedAt(steam));  // the Steam id's cooldown
        using (var con = state.Store.Open())
        {
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM bests WHERE account_id = ?", player));  // the boards read this table
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM claims WHERE account_id = ?", player));
        }
        var again = state.Store.NextServerId();
        state.CreateAccount(again, "second", steam);  // the same Steam id signs in again
        var refused = Make().Claim(again, "alpha", true, false);
        Assert.Equal((409, "refused"), (refused.Status, refused.Kind));
        Assert.Equal("restored", Make().Claim(other, "alpha", false, false).Kind);  // the profile is free for another account
        Assert.Equal(404, Revoke(player, apply: true).Status);
    }

    [Fact]
    public void TestRevokingNeedsARestoreAndFreesARestoredBackupsUserId()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal((409, "This account has no restore to revoke."), (Revoke(player, apply: true).Status, Revoke(player, apply: true).Message));
        var (zip, _) = SignedIn("zipper");
        using (var con = state.Store.Open())
        {
            con.Exec("INSERT INTO restored_ids (user_id, account_id, ts) VALUES (777, ?, ?)", player, DateTimeOffset.UtcNow.ToUnixTimeSeconds());  // a backup restored onto the account, which kept its own id
            con.Exec("INSERT INTO restored_ids (user_id, account_id, ts) VALUES (?, ?, ?)", zip, zip, DateTimeOffset.UtcNow.ToUnixTimeSeconds());  // another whose id the backup gave
        }
        using (var mine = state.Store.Open(player))
            mine.Exec("INSERT INTO upload_results (account_id, ts, kind, user_id, handle, handle_kept, reason) VALUES ($a, ?, 'restored', 777, 'Gone', 0, '')", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.Equal(player, state.Store.RestoredBy(777));
        Assert.Equal(409, Revoke(zip, apply: true).Status);  // its own id is the restored one: only a delete undoes it
        Assert.Contains("--delete", Revoke(zip, apply: false).Message);
        Assert.Equal(1L, Revoke(player, apply: false).Counts["restoredIds"]);
        Assert.Equal(200, Revoke(player, apply: true, "wrong zip").Status);
        Assert.Null(state.Store.RestoredBy(777));
        Assert.Equal(0L, Count(player, "upload_results"));
        Assert.Contains("wrong zip", Notices(player).Last());
        Assert.Equal(200, Revoke(zip, apply: true, delete: true).Status);
        Assert.Null(state.Store.RestoredBy(zip));
    }

    [Fact]
    public void TestRevokingABackupZipResetsTheWalletButAClaimKeepsIt()
    {
        var (player, _) = SignedIn("player");
        var (fresh, _) = SignedIn("fresh");
        using (var wallet = state.Store.Open(player)) PlayerRows.SetWallet(wallet, "gm", 40000);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO restored_ids (user_id, account_id, ts) VALUES (777, ?, ?)", player, now);
        using (var mine = state.Store.Open(player))
            mine.Exec("INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, ?, 'abc', 'replace', '')", now);
        var dry = Revoke(player, apply: false);
        Assert.Equal((200, 1L, 2L), (dry.Status, dry.Counts["ownBackups"], dry.Counts["wallet"]));  // the zip's wallet (a row each of em and gm) goes
        Assert.Equal(200, Revoke(player, apply: true).Status);
        Eq(state.Wallet(fresh), state.Wallet(player));
    }

    [Fact]
    public void TestAClaimOverABackupRestoreIsRefusedUnlessForcedAndAWalletChangeCountsAsPlay()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", true, false).Kind);
        using (var mine = state.Store.Open(player))
            mine.Exec("INSERT INTO restore_audit (account_id, ts, zip_sha256, mode, report) VALUES ($a, ?, 'abc', 'my-account', '')", DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5);  // a backup restored earlier than the claim
        var refused = Revoke(player, apply: true);
        Assert.Equal((409, false), (refused.Status, refused.Applied));
        Assert.Contains("backup of its own", refused.Message);
        Assert.True(Owns(player, 9001));
        Assert.Equal(200, Revoke(player, apply: true, force: true).Status);
        Assert.False(Owns(player, 9001));

        var (spender, _) = SignedIn("spender");
        Assert.Equal("restored", Make().Claim(spender, "charlie", true, false).Kind);
        state.Give(spender, "gm", 5);  // earned after the restore
        var played = Revoke(spender, apply: false);
        Assert.Equal(409, played.Status);
        Assert.True(played.Counts["walletChangesSinceRestore"] >= 1);
        Assert.Equal(200, Revoke(spender, apply: true, force: true).Status);
    }

    [Fact]
    public async Task TestTheAdminEndpointRevokesInsideTheServer()
    {
        var (player, _) = SignedIn("player");
        Assert.Equal("restored", Make().Claim(player, "alpha", true, false).Kind);
        var dry = JsonNode.Parse(await (await server.Http.PostAsync($"http://localhost/admin/accounts/Alpha/revoke?reason=x", null)).Content.ReadAsStringAsync())!;
        Assert.Equal((200, false, Count(player, "items")), ((int)dry["status"]!, (bool)dry["applied"]!, (long)dry["counts"]!["items"]!));
        Assert.True(Owns(player, 9001));
        var done = await server.Http.PostAsync($"http://localhost/admin/accounts/{player}/revoke?apply=true&reason=not%20yours", null);
        Assert.Equal(System.Net.HttpStatusCode.OK, done.StatusCode);
        Assert.False(Owns(player, 9001));
        Assert.Equal("revoked", Make().Of(player)!.State);
        Assert.Contains("not yours", Notices(player).Last());
        var again = await server.Http.PostAsync($"http://localhost/admin/accounts/{player}/revoke?apply=true", null);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await server.Http.PostAsync("http://localhost/admin/accounts/nobody/revoke", null)).StatusCode);
    }

    [Fact]
    public void TestTheRevokeArgumentsAreTheAccountTheFlagsAndTheReason()
    {
        Assert.Equal(("Alpha", false, false, false, ""), AdminApi.ParseRevokeArgs(["Alpha"]));
        Assert.Equal(("12", true, true, true, "not yours at all"), AdminApi.ParseRevokeArgs(["12", "--apply", "not", "--delete", "yours", "--force", "at all"]));
        Assert.Null(AdminApi.ParseRevokeArgs([]));
        Assert.Null(AdminApi.ParseRevokeArgs(["--apply", "12"]));
        Assert.Null(AdminApi.ParseRevokeArgs(["12", "--apply", "--apply"]));
        Assert.Null(AdminApi.ParseRevokeArgs(["12", "--nope"]));
        Assert.Null(AdminApi.ParseRevokeArgs(["12", new string('x', AdminApi.MaxReason + 1)]));
    }

    [Fact]
    public async Task TestNoRequestOfAPlayerWaitsForARestoreOfTheAccount()
    {
        var (player, cookie) = SignedIn("player");
        var (_, other) = SignedIn("other");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var restore = new Thread(() =>
        {
            using var one = state.RestoreLock(player).Enter();
            held.Set();
            release.Wait();
        });
        restore.Start();
        held.Wait(TestContext.Current.CancellationToken);
        try
        {
            var asked = Enumerable.Range(0, 100).Select(_ => Call("POST", "/account/archive/claim", cookie, "name=nobody"))
                .Append(Call("POST", "/account/delete", cookie, "confirm=delete"))
                .Append(Call("POST", "/account/avatar", cookie, "id=imported"))
                .Append(Call("POST", "/account/gallery/delete", cookie, "id=1"))
                .ToList();
            var answers = await Task.WhenAll(asked).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.All(answers, a => Assert.Equal((429, "busy"), (a.Reply.Status, (string?)a.Body["status"])));
            var (reply, _) = await Call("GET", "/account/archive", other).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal(200, reply.Status);
            Assert.True(state.Store.AccountExists(player));
        }
        finally
        {
            release.Set();
            restore.Join();
        }
    }

    [Fact]
    public async Task TestAClaimWaitingForTheStoreHoldsNoOtherPlayersClaim()
    {
        var store = new PhotoStoreRestoreTests.Hooked(new MemoryPhotoStore());
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        var (first, _) = SignedIn("first");
        var (second, _) = SignedIn("second");
        var (third, _) = SignedIn("third");
        var claims = Make();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.BeforeList = account =>
        {
            if (account != first || reached.IsSet) return;
            reached.Set();
            release.Wait(TimeSpan.FromSeconds(60));
        };
        var slow = Task.Run(() => claims.Claim(first, "alpha", true, true).Kind, TestContext.Current.CancellationToken);
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        var limit = TimeSpan.FromSeconds(20);
        Assert.Equal("restored", await Task.Run(() => claims.Claim(second, "charlie", true, true).Kind).WaitAsync(limit, TestContext.Current.CancellationToken));
        Assert.Equal("busy", await Task.Run(() => claims.Claim(first, "charlie", true, true).Kind).WaitAsync(limit, TestContext.Current.CancellationToken));
        Assert.Equal("busy", await Task.Run(() => claims.Claim(third, "alpha", true, true).Kind).WaitAsync(limit, TestContext.Current.CancellationToken));  // the same profile
        release.Set();
        Assert.Equal("restored", await slow);
    }

    [Fact]
    public void TestAClaimKeepsTheBoughtBoxThatStayedWhenTheEmptyOnesWent()  // #1746
    {
        var (player, _) = SignedIn("player");
        using (var con = state.Store.Open(player))
        {
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 800, 6110, 0, '{}', 0), ($a, 801, 6110, 0, '{}', 0)");
            con.Exec("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts, restored) VALUES ($a, 801, 6110, 'gm', 100, 1, 0)");
        }
        state.DeleteEmptyAmmo(apply: true, only: player, undo: TextWriter.Null);
        Assert.Equal("restored", Make().Claim(player, "alpha", useOldName: true, confirmOverwrite: true).Kind);
        Assert.Equal(1L, Count(player, "items", "item_id = 6110"));
    }
}
