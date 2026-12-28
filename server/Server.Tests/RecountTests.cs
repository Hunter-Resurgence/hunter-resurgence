using System.Text.Json.Nodes;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The start's recount reads an account without the write lock (#2080): it writes what the recount under the lock writes, never over something newer, and other writers get their turn.</summary>
public class RecountTests : StateTestBase
{
    const long Plain = 101, Restored = 102, Archived = 103, Unethical = 104, Disqualified = 105, Brought = 106, Carcass = 107, Open = 108, Uncounted = 109,
        Banned = 110, Locked = 111, Nothing = 112;

    // animal species 1, animal species 17 (not with ammunition 10), weapon item 5
    static readonly Facts Ranks = FactsNotJudgingAmmo("""
        {"format": 1, "ranks": {"cap": 1000, "rows": [
            {"id": 1, "category": "animal", "species": 1, "title": "one"},
            {"id": 2, "category": "animal", "species": 17, "title": "two"},
            {"id": 3, "category": "weapon", "items": [5], "title": "gun"}]},
         "species_rules": {"17": {"ammo": [241, 14]}}}
        """);

    readonly double now = 1_800_000_000;
    long individual = 100;

    State Online(string db)
    {
        var connect = CONNECT;
        connect["achievements"] = new JsonArray(new[] { "animal.*.ethical_kills", "weapon.*.*.ethical_kills", "animal.1.ethical_kills", "distance" }
            .Select((path, i) => (JsonNode?)new JsonObject { ["id"] = i + 1, ["category"] = 1, ["group"] = 1, ["value"] = path, ["triggers"] = new JsonArray(1, 3, 1000) }).ToArray());
        return new(db, Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: Ranks, recount: false) { Clock = () => now };
    }

    long Stored(long account) => Py.L(state.Store.AccountJson(account)["hunterscore"]!);

    void Kill(long account, long species = 1, long texture = 0) => Kill(state, account, ++individual, species, texture);

    static void Kill(State on, long account, long individual, long species = 1, long texture = 0) => on.HeartbeatReply(account, Events(
        O($$"""{"event": 7, "individual": {{individual}}, "species": {{species}}, "gender": 0, "weight_grams": 1000, "texture": {{texture}}}"""),
        O($$"""{"event": 1, "individual": {{individual}}, "weapon_id": 5, "ammunition_id": 10}"""),
        O($$"""{"event": 3, "individual": {{individual}}, "extended_species": {{species}}}""")));

    void Hunt(long account, params long[] species)
    {
        state.ConnectReply(account);
        foreach (var s in species)
            Kill(account, s, s == Facts.CarcassSpecies ? Facts.CarcassCoat : 0);
        state.Disconnect(account, "{}"u8.ToArray());
    }

    void Sql(long account, string sql, params object[] args)
    {
        using var con = state.Store.Open(account);
        con.Exec(sql, args);
    }

    void Seed()
    {
        state = Online(Db);
        foreach (var id in new[] { Plain, Restored, Archived, Unethical, Disqualified, Brought, Carcass, Open, Uncounted, Banned, Locked, Nothing })
            state.CreateAccount(id, "player" + id);
        foreach (var id in new[] { Plain, Restored, Archived, Disqualified, Brought, Uncounted, Banned, Locked })
        {
            Hunt(id, 1, 1);
            Hunt(id, 1, 17);
        }
        Sql(Restored, "INSERT INTO statistics (account_id, user_stats, distance, duration) VALUES ($a, ?, 5000, 100)",
            """{"animal": {"1": {"ethical_kills": 40}}, "weapon": {"5": {"10": {"ethical_kills": 30}}}, "collectables": {}, "daily_missions": {}}""");
        Sql(Restored, "INSERT INTO daily_missions (account_id, body) VALUES ($a, ?)", """{"days": {"1": 3}}""");
        Sql(Archived, "INSERT INTO extras (account_id, path, body) VALUES ($a, 'game_user_3001_ranks.json', ?)", """[{"category_id": 1, "id": 1, "value": 7}]""");
        Hunt(Unethical, 17, 17);
        Hunt(Carcass, 1, Facts.CarcassSpecies);
        state.ConnectReply(Open);
        Kill(Open);
    }

    /// <summary>What the recount has to put right, the same on every copy: decisions, a ban and a lock, hunts without final statistics, stale scores and achievements not awarded.</summary>
    void Stale()
    {
        state.Store.Filter(true);
        Sql(Disqualified, "UPDATE expeditions SET shadowed = 1 WHERE account_id = $a AND id = (SELECT MIN(id) FROM expeditions WHERE account_id = $a)");
        foreach (var id in new[] { Brought, Uncounted })
            Sql(id, "INSERT INTO brought_harvests (account_id, kill_id, ts, hidden) SELECT $a, MIN(kill_id), 0, 1 FROM harvests WHERE account_id = $a");
        Sql(Banned, "UPDATE accounts SET banned = 1 WHERE id = $a");
        Sql(Locked, "UPDATE accounts SET banned = 2 WHERE id = $a");
        Sql(Uncounted, "UPDATE expeditions SET stats = NULL WHERE account_id = $a AND id = (SELECT MIN(id) FROM expeditions WHERE account_id = $a)");
        Sql(Uncounted, "UPDATE expeditions SET stats = json_set(stats, '$.open', json('true')) WHERE account_id = $a AND id = (SELECT MAX(id) FROM expeditions WHERE account_id = $a)");
        foreach (var id in state.Store.AccountIds())
        {
            Sql(id, "UPDATE accounts SET account = json_set(account, '$.hunterscore', 999999), shown_hunterscore = 999999 WHERE id = $a");
            Sql(id, "DELETE FROM achievements WHERE account_id = $a");
        }
    }

    /// <summary>Every row of every table, and the ranks replies.</summary>
    List<string> Everything()
    {
        using var con = state.Store.Open();
        var lines = new List<string>();
        foreach (var table in con.UncheckedRows("SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name").Select(r => (string)r[0]))
            lines.AddRange(con.UncheckedRows($"SELECT * FROM \"{table}\"")
                .Select(r => table + " " + string.Join(" | ", r.Select(v => v is byte[] b ? Convert.ToHexString(b) : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture))))
                .Order(StringComparer.Ordinal));
        lines.AddRange(state.Store.AccountIds().Order().Select(id => $"ranks {id} {System.Text.Encoding.UTF8.GetString(state.RanksReply(id))}"));
        return lines;
    }

    [Fact]
    public void TestTheRecountWritesWhatTheRecountUnderTheLockWrites()
    {
        Seed();
        using (var con = state.Store.Open())
            foreach (var copy in new[] { "locked.db", "beside.db" })
                con.Script($"VACUUM INTO '{Path.Combine(tmp, copy)}'");

        state = Online(Path.Combine(tmp, "locked.db"));
        Stale();
        var stale = Everything();
        foreach (var id in state.Store.AccountIds())
        {
            using var con = state.Store.Open(id);
            state.UpdateHunterscore(con, id);
        }
        var locked = Everything();
        Assert.NotEqual(stale, locked);
        Assert.NotEqual(Stored(Plain), Stored(Restored));

        state = Online(Path.Combine(tmp, "beside.db"));
        Stale();
        var reads = 0;
        state.AfterScoreRead = _ => reads++;
        state.RecountHunterscores();
        Assert.Equal(state.Store.AccountIds().Count(), reads);  // nothing changed, so no account twice
        Assert.Equal(locked, Everything());
    }

    [Theory]
    [InlineData(1)]  // changed once: read again
    [InlineData(int.MaxValue)]  // changes at every read: finished under the lock
    public void TestAChangeBetweenReadingAndWritingIsNeverWrittenOver(int changes)
    {
        state = Online(Db);
        state.CreateAccount(Plain, "player");
        state.ConnectReply(Plain);
        Kill(Plain);
        var reads = 0;
        state.AfterScoreRead = id =>
        {
            if (id == Plain && ++reads <= changes)
                Kill(Plain);  // a heartbeat: it stores the newer score itself
        };
        state.RecountHunterscores();
        var kills = 1 + Math.Min(changes, 3);
        Assert.Equal(changes == 1 ? 2 : 3, reads);
        Assert.Equal(2 * kills, Stored(Plain));  // the species row and the weapon row
    }

    [Fact]
    public void TestAWaitingWriterGetsTheLockBeforeThePassTakesItAgain()
    {
        state = Online(Db);
        foreach (var id in new[] { Plain, Restored, Archived })
            state.CreateAccount(id, "player" + id);
        var wrote = new ManualResetEventSlim();
        Thread? writer = null;
        var later = new List<bool>();
        state.BeforeScoreWrite = _ =>
        {
            if (writer is not null)
            {
                later.Add(wrote.IsSet);
                return;
            }
            writer = new Thread(() =>
            {
                using var con = state.Store.Open(Plain);
                con.Begin();
                wrote.Set();
                con.Commit();
            });
            writer.Start();
            using var probe = state.Store.Open();
            Assert.True(SpinWait.SpinUntil(() => probe.WritersWaiting > 0, 10_000));
            Thread.Sleep(400);  // the writer now sleeps 100 ms between two looks at the lock
        };
        state.RecountHunterscores();
        writer!.Join();
        Assert.NotEmpty(later);
        Assert.All(later, Assert.True);
    }
}
