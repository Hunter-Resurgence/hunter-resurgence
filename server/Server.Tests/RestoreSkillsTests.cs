using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Tracking and spotting estimated from the statistics (#1512): at an archive claim without a Skill/list, and by `admin restore-skills` for the claims made before.</summary>
public class RestoreSkillsTests : StateTestBase
{
    string ArchivePath => Path.Combine(tmp, "archive.db");
    int accounts;

    /// <summary>Species 5: 100 spots and 100 tracks; species 7: 10,000 tracks and species 8: 5,000 spots (over the top level); species 9: kills only.</summary>
    const string Stats = """
        {"duration":371470,"distance":237589,"data":{
          "collectables":{},"weapon":{},
          "animal":{"5":{"ethical_kills":3,"tracks":100,"spots":100,"kills":3},"7":{"ethical_kills":0,"tracks":10000,"kills":0,"spots":0},
                    "8":{"ethical_kills":0,"tracks":0,"spots":5000,"kills":0},"9":{"ethical_kills":2,"tracks":0,"spots":0,"kills":2}}}}
        """;

    [Fact]
    public void TestSpotsAndTracksOfOneHundredGiveTheMeasuredXp()
    {
        Assert.Equal((184.9, 200.1), Skills.Estimate(O("""{"spots":100,"tracks":100,"kills":3}""")));
        Assert.Equal((2850.0, 2850.0), Skills.Estimate(O("""{"spots":5000,"tracks":10000}""")));  // the XP of level 20
        Assert.Equal((null, null), Skills.Estimate(O("""{"spots":0,"tracks":"x","kills":9}""")));  // no count, no estimate
        Assert.Equal((null, null), Skills.Estimate(null));
        Assert.Equal((null, 2.1), Skills.Estimate(O("""{"spots":1}""")));
        Assert.Equal((null, null), Skills.Estimate(O("""{"spots":"5","tracks":"5"}""")));  // a count in text is none
    }

    /// <summary>The preview and the report (HasSkillCounts) and the estimate read the counts and the slot keys the same way: JSON numbers only, canonical slot keys 0 to 60.</summary>
    [Fact]
    public void TestThePreviewAndTheEstimateAgreeOnTextCountsAndOddSlotKeys()
    {
        static Resurgence.Restore.StatsBlock Block(string animal) => new(O("{\"animal\":" + animal + "}"), 0, 0, null, null);
        string[] none =
        [
            """{"5":{"spots":"5","tracks":"5"}}""",  // counts in text
            """{"05":{"spots":5,"tracks":5}}""",  // a key the restore never looks up
            """{"61":{"spots":5}}""",  // no skill slot
            """{"5":{"spots":0,"tracks":-3,"kills":9}}""",
            """{"5":{"spots":true}}""",
        ];
        foreach (var animal in none)
        {
            var block = Block(animal);
            Assert.False(block.HasSkillCounts(), animal);
            Assert.Equal((null, null), Skills.Estimate(block.UserStats["animal"]!["5"]));  // the restore's lookup of slot 5: no estimate either
        }
        Assert.True(Block("""{"5":{"spots":2}}""").HasSkillCounts());
        Assert.Equal((null, 4.1), Skills.Estimate(O("""{"spots":2}""")));
    }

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
        void Reply(long uid, string path, string endpoint, string body, string key, string value) =>
            Run("INSERT INTO reply VALUES ($u, $p, $e, $q, 200, $b)", ("$u", uid), ("$p", path), ("$e", endpoint),
                ("$q", new JsonObject { [key] = value }.ToJsonString()), ("$b", Encoding.UTF8.GetBytes(body)));
        void Player(long uid, string handle, string? stats, string? skills)
        {
            Run("INSERT INTO player VALUES ($u, $h, $k, 500)", ("$u", uid), ("$h", handle), ("$k", handle.ToLowerInvariant()));
            Reply(uid, $"Public_user_getByHostname__hostname={handle}.json", "/v1/Public_user/getByHostname",
                  $$"""{"membership":"Hunter","handle":"{{handle}}","online":false,"hostname":"{{handle.ToLowerInvariant()}}","id":{{uid}},"rank":119139,"hunterscore":500{{(stats is null ? "" : ",\"stats\":" + stats)}}}""", "hostname", handle);
            Reply(uid, $"Inventory_dict__user_id={uid}.json", "/v1/Inventory/dict", """{"500":[{"id":9001,"slot":1,"units":3,"metadata":{}}]}""", "user_id", uid.ToString());
            if (skills is not null) Reply(uid, $"Skill_list__user_id={uid}.json", "/v1/Skill/list", skills, "user_id", uid.ToString());
        }
        Player(3001, "Alpha", Stats, $$"""{"weapon":{"200":10.2},"tracking":[{{TestZip.Zeros(59, "1.5")}}],"spotting":[{{TestZip.Zeros(59, "2")}}]}""");  // a Skill/list: it wins
        Player(3002, "Bravo", Stats, null);  // only the final crawl: statistics in the profile reply, no Skill/list
        Player(3003, "Charlie", null, null);  // profile only
        Player(3004, "Delta", """{"duration":1,"distance":2,"data":{"collectables":{},"weapon":{},"animal":{"5":{"kills":9,"ethical_kills":9,"spots":0,"tracks":0}}}}""", null);  // kills only
    }

    long Claim(string name)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, "player" + id, "7656119000000100" + accounts++);
        var done = new Claims(state, new Archive(ArchivePath), tmp).Claim(id, name, useOldName: false, confirmOverwrite: false);
        Assert.Equal("restored", done.Kind);
        return id;
    }

    Dictionary<string, double> Skill(long account)
    {
        using var con = state.Store.Open(account);
        return con.Rows("SELECT kind, key, xp FROM skills WHERE account_id = $a AND kind <> 'weapon'").ToDictionary(r => $"{r[0]}{r[1]}", r => Convert.ToDouble(r[2]));
    }

    string Report(long account)
    {
        using var con = state.Store.Open(account);
        return (string)con.Scalar("SELECT report FROM restore_audit WHERE account_id = $a ORDER BY id DESC LIMIT 1")!;
    }

    void Online()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        MakeArchive();
    }

    /// <summary>What a claim made before the estimate left: every species slot at level 1 (0 XP) plus the XP the account earned here since, and a report that says the skills were not in the zip.</summary>
    void MadeBeforeTheEstimate(long account, params (string Kind, int Key, double Earned)[] earned)
    {
        using var con = state.Store.Open(account);
        con.Begin();
        for (var k = 0; k < 59; k++)
            foreach (var kind in new[] { "tracking", "spotting" })
                PlayerRows.SetSkill(con, kind, k, earned.FirstOrDefault(e => e.Kind == kind && e.Key == k).Earned);
        con.Exec("UPDATE restore_audit SET report = replace(replace(report, ?, ''), ?, ?) WHERE account_id = $a", "  skills: tracking and spotting estimated from statistics", Restorer.SkillsNotInTheZipEstimated, Restorer.SkillsNotInTheZip);
        con.Commit();
    }

    static string[] Lines(IEnumerable<string> lines) => [.. lines];

    [Fact]
    public void TestAClaimWithoutASkillListEstimatesTrackingAndSpottingAndARealSkillListWins()
    {
        Online();
        var estimated = Claim("Bravo");
        var skills = Skill(estimated);
        Assert.Equal((184.9, 200.1), (skills["tracking5"], skills["spotting5"]));
        Assert.Equal((2850.0, 2850.0, 0.0), (skills["tracking7"], skills["spotting8"], skills["tracking9"]));  // clamped to level 20; kills only: a new player's level
        Assert.Equal((0.0, 0.0), (skills["spotting7"], skills["tracking8"]));
        var report = Report(estimated);
        Assert.Contains("  skills: tracking and spotting estimated from statistics", report);
        Assert.Contains(Restorer.SkillsNotInTheZipEstimated, report);

        var real = Claim("Alpha");
        var own = Skill(real);
        Assert.Equal((7.5, 15.0), (own["tracking5"], own["spotting5"]));  // Skills.Xp(1.5) and Skills.Xp(2): the statistics' counts are not read
        Assert.DoesNotContain("estimated from statistics", Report(real));

        var none = Claim("Charlie");  // no statistics: a new player's levels, as before
        Assert.All(Skill(none).Values, v => Assert.Equal(0.0, v));
        Assert.Contains(Restorer.SkillsNotInTheZip, Report(none));
    }

    [Fact]
    public void TestTheCommandEstimatesPlusWhatWasEarnedSinceAndNeverLowersASkill()
    {
        Online();
        var account = Claim("Bravo");
        MadeBeforeTheEstimate(account, ("spotting", 5, 4.1), ("tracking", 9, 3.1), ("tracking", 7, 2900));  // 2900 is over the top level's XP: only a hand-made row is
        var wallet = state.Wallet(account).ToJsonString();

        var dry = Lines(state.RestoreSkills(false));
        Assert.Equal("""{"accounts":1,"rows":3,"skipped":0,"applied":false}""", dry[^1]);
        Assert.Equal(2, dry.Length - 1);  // a line for species 5 (tracking and spotting) and one for 8 (spotting); 7 stays (never lowered); 9 has no count
        var five = JsonNode.Parse(dry[0])!;
        Assert.Equal((5, 1.0, Py.D(Skills.Value(184.9)), Py.D(Skills.Value(4.1)), Py.D(Skills.Value(204.2))),
                     ((int)five["species"]!, Py.D(five["trackingBefore"]), Py.D(five["trackingAfter"]), Py.D(five["spottingBefore"]), Py.D(five["spottingAfter"])));
        Assert.Equal(0.0, Skill(account)["tracking5"]);  // the dry run wrote nothing
        Assert.DoesNotContain("estimated from statistics", Report(account));

        Assert.Equal("""{"accounts":1,"rows":3,"skipped":0,"applied":true}""", state.RestoreSkills(true).Last());
        var skills = Skill(account);
        Assert.Equal((184.9, 204.2), (skills["tracking5"], skills["spotting5"]));  // the estimate plus the 4.1 earned here
        Assert.Equal((2900.0, 2850.0, 3.1), (skills["tracking7"], skills["spotting8"], skills["tracking9"]));
        Assert.Contains("skills: tracking and spotting estimated from statistics (admin restore-skills)", Report(account));
        Assert.Equal(wallet, state.Wallet(account).ToJsonString());

        var after = Skill(account);
        Assert.Equal(["""{"accounts":0,"rows":0,"skipped":0,"applied":true}"""], Lines(state.RestoreSkills(true)));  // the restore is marked: a second run adds nothing
        Assert.Equal(after, Skill(account));
        Assert.Equal(["""{"accounts":0,"rows":0,"skipped":0,"applied":false}"""], Lines(state.RestoreSkills(false)));
    }

    /// <summary>A claimant who later uploads his own backup gets a `merge` row after the claim's: the account still qualifies and the mark lands on the claim's row.</summary>
    [Fact]
    public void TestAMergeRestoreAfterTheClaimDoesNotMoveTheMark()
    {
        Online();
        var account = Claim("Bravo");
        MadeBeforeTheEstimate(account);
        using (var con = state.Store.Open(account))
        {
            con.Begin();
            PlayerRows.AddAudit(con, "merged", "merge", "account: archive claim kept, missing parts added");
            con.Commit();
        }

        Assert.Equal("""{"accounts":1,"rows":4,"skipped":0,"applied":true}""", state.RestoreSkills(true).Last());
        using var check = state.Store.Open(account);
        var reports = check.Rows("SELECT mode, report FROM restore_audit WHERE account_id = $a ORDER BY id").Select(r => ((string)r[0], (string)r[1])).ToList();
        Assert.Equal(["public by handle", "merge"], reports.Select(r => r.Item1));
        Assert.Contains("(admin restore-skills)", reports[0].Item2);  // the claim's row
        Assert.DoesNotContain("(admin restore-skills)", reports[1].Item2);
        Assert.Equal(["""{"accounts":0,"rows":0,"skipped":0,"applied":true}"""], state.RestoreSkills(true).ToList());
    }

    [Fact]
    public void TestAfterARestoreThatKeptHigherRowsTheEstimateIsNotAddedToThem()
    {
        Online();
        var account = Claim("Bravo");
        MadeBeforeTheEstimate(account, ("tracking", 5, 1000));
        using (var con = state.Store.Open(account))
            con.Exec("UPDATE restore_audit SET report = report || 'skills: kept 1 higher rows of the account' WHERE account_id = $a");

        state.RestoreSkills(true).Last();

        Assert.Equal((1000.0, 200.1), (Skill(account)["tracking5"], Skill(account)["spotting5"]));
    }

    [Fact]
    public void TestAnAccountWithoutStatisticsIsCountedAndAnAccountThatEstimatedAtItsClaimIsLeftAlone()
    {
        Online();
        var estimated = Claim("Bravo");  // its restore estimated them itself
        var none = Claim("Charlie");  // skills not in the zip and no statistics row
        var before = Skill(estimated);
        Assert.Equal(["""{"accounts":0,"rows":0,"skipped":1,"applied":true}"""], Lines(state.RestoreSkills(true)));
        Assert.Equal(before, Skill(estimated));
        Assert.All(Skill(none).Values, v => Assert.Equal(0.0, v));
    }

    [Fact]
    public void TestTheClaimPreviewShowsEstimatedSkillsAndSeparatesThemFromASavedSkillListAndKillsOnly()
    {
        Online();
        var archive = new Archive(ArchivePath);
        string Flags(string name) => archive.Find(name) is { } p ? $"{p.Skills} {p.SkillsEstimated}" : "none";
        Assert.Equal(["True True", "True False", "False False", "False False"], [Flags("Bravo"), Flags("Alpha"), Flags("Charlie"), Flags("Delta")]);

        var delta = Claim("Delta");  // kills only: no estimate in the report, a new player's levels stored
        Assert.DoesNotContain("estimated from statistics", Report(delta));
        Assert.Contains(Restorer.SkillsNotInTheZip, Report(delta));
        Assert.All(Skill(delta).Values, v => Assert.Equal(0.0, v));
    }
}
