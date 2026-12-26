using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A start after a change of the variant bounds recounts in `bests` only the accounts with a restored rack the change can move, and any other change of the rule every account.</summary>
[Collection("ProcessState")]  // swaps `Scoring.Variants`
public class BestsRangeTests : SeasonTestBase
{
    // 20: a restored rack of the deer; 21: a harvest of the deer only; 22: neither; 23: banned, with a restored rack; 24 and 26: a mounted rack only, in the list of lodges and in one lodge;
    // 25: a restored rack and a harvest left out for others; 27: saved bests, a rack, and rows that are no JSON
    static readonly long[] Racked = [20, 23, 24, 25, 26, 27], Rackless = [21, 22];
    const long Marker = 99999;  // a row no data explains: only a recount removes it

    readonly Dictionary<int, (double Lo, double Hi, double Mult)> pinned = Scoring.Variants;

    public override void Dispose()
    {
        Scoring.Variants = pinned;
        base.Dispose();
    }

    Dictionary<int, (double Lo, double Hi, double Mult)> Table(params (int Species, (double, double)? Bounds)[] changes)
    {
        var table = new Dictionary<int, (double Lo, double Hi, double Mult)>(pinned);
        foreach (var (species, bounds) in changes)
            if (bounds is var (lo, hi))
                table[species] = (lo, hi, 1);
            else
                table.Remove(species);
        return table;
    }

    void Rack(long account, long species, double score)
    {
        using var con = state.Store.Open(account);
        PlayerRows.AddTrophy(con, "/game/user/trophies", "1", O($$"""{"id": 1, "species": {{species}}, "score": {{score}}, "gender": 0, "texture_id": 0, "timestamp": "2025-06-01T00:00:00Z"}"""));
        Aggregates.Rebuild(con, account);
    }

    /// <summary>A deer of score 100 mounted in a lodge the backup gave as <paramref name="source"/>, in no trophy list.</summary>
    void Mounted(long account, string source)
    {
        using var con = state.Store.Open(account);
        PlayerRows.AddLodge(con, source, "1", O("""{"id": 1, "animal_slots": [{"trophy_id": 7, "trophy_details": {"species": 1, "score": 100, "gender": 0, "texture_id": 0, "timestamp": "2025-06-01T00:00:00Z"}}]}"""));
        Aggregates.Rebuild(con, account);
    }

    /// <summary>The accounts, their rows and the mark as a server with <paramref name="table"/> left them, decisions applied.</summary>
    void Written(Dictionary<int, (double Lo, double Hi, double Mult)> table)
    {
        Scoring.Variants = table;
        state.Store.Filter(true);
        foreach (var id in Racked.Concat(Rackless).Where(id => id != 27))
            state.CreateAccount(id, "p" + id);
        Rack(20, Deer, 300);
        Harvest(21, 1, Deer, "300", Second, cm: 5000);
        Rack(22, Rabbit, 700);
        Harvest(22, 1, Rabbit, "800", Second);
        Rack(23, Deer, 300);
        using (var con = state.Store.Open(23))
        {
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = $a");
            Aggregates.Rebuild(con, 23);
        }
        Mounted(24, State.LodgeList);
        Mounted(26, State.LodgeOne);
        Restored(27, "p27", Deer, "60.0000", 120000, Second - 1);
        Rack(27, Deer, 300);
        using (var con = state.Store.Open(27))
        {
            con.Exec("INSERT INTO trophies (account_id, source, id, node) VALUES ($a, '/game/user/trophies', '2', 'no json')");
            con.Exec("INSERT INTO lodges (account_id, source, id, node) VALUES ($a, ?, '2', '{\"animal_slots\": [')", State.LodgeOne);
        }
        Rack(25, Deer, 280);
        Harvest(25, 1, Deer, "90", Second);
        using (var con = state.Store.Open(25))
        {
            con.Exec("INSERT INTO brought_harvests (account_id, kill_id, ts, hidden) VALUES ($a, 1, 0, 1)");
            Aggregates.Rebuild(con, 25);
        }
        using (var con = state.Store.Open())
        {
            foreach (var id in Racked.Concat(Rackless))
                con.Exec($"INSERT INTO bests (account_id, season, species, kind, value, kill, ts, animal) VALUES (?, 0, {Marker}, 0, 1, 0, 0, 0)", id);
            con.Exec("UPDATE aggregate_marks SET fingerprint = ? WHERE name = 'bests'", BestsTable.Instance.Fingerprint(con));
        }
    }

    static List<string> Dump(Store store, string table)
    {
        using var con = store.Open();
        return [.. con.Rows($"SELECT * FROM {table} WHERE species <> {Marker} ORDER BY account_id, season, species, kind").Select(r => string.Join('|', r))];
    }

    static List<long> Marked(Store store)
    {
        using var con = store.Open();
        return [.. con.Rows($"SELECT account_id FROM bests WHERE species = {Marker} ORDER BY account_id").Select(r => (long)r[0])];
    }

    static string? Mark(Db con) => con.Scalar("SELECT fingerprint FROM aggregate_marks WHERE name = 'bests'") as string;

    /// <summary>A start on <paramref name="file"/>: the store and what it logged about `bests`.</summary>
    static (Store Store, List<string> Log) Start(string file)
    {
        Store? store = null;
        var lines = ConsoleLines(() => store = new Store(file, upkeep: false), mayBeEmpty: true);  // the data passes could rebuild rows on their own
        return (store!, [.. lines.Where(l => l.StartsWith("bests:", StringComparison.Ordinal))]);
    }

    /// <summary>The rows of every account counted again, on a copy of <paramref name="file"/>.</summary>
    static Store Full(string file)
    {
        var copy = new Store(file, upkeep: false, migrate: false).Backup();
        using (var con = new Store(copy, upkeep: false, migrate: false).Open())
            con.Exec("DELETE FROM aggregate_marks WHERE name = 'bests'");
        return new Store(copy, upkeep: false);
    }

    [Theory]
    [InlineData("added")]
    [InlineData("typical maximum")]
    [InlineData("non-typical minimum")]
    [InlineData("removed")]
    public void TestAChangeOfBoundsRecountsTheHoldersOfARackAlone(string change)
    {
        var without = Table((101, null));
        var (before, after) = change switch
        {
            "added" => (without, pinned),
            "typical maximum" => (pinned, Table((1, (30, 320)))),
            "non-typical minimum" => (pinned, Table((101, (150, 355)))),
            _ => (pinned, without),
        };
        Written(before);
        var file = state.Store.Backup();
        var old = Dump(state.Store, "bests");
        Scoring.Variants = after;
        using (var con = new Store(file, upkeep: false, migrate: false).Open())
            Assert.False(Aggregates.Due(con));  // a few accounts are not worth the database read ahead
        var full = Full(file);

        var (store, log) = Start(file);
        var line = Assert.Single(log);
        Assert.StartsWith($"bests: {Racked.Length} accounts recounted in ", line);
        Assert.EndsWith("(1 species entries changed)", line);
        Assert.Equal(Rackless, Marked(store));
        Assert.Equal(Dump(full, "bests"), Dump(store, "bests"));
        Assert.Equal(Dump(full, "bests_own"), Dump(store, "bests_own"));
        Assert.NotEmpty(Dump(store, "bests_own"));
        Assert.NotEqual(old, Dump(store, "bests"));  // the change moved something
        using (var con = store.Open())
            Assert.Equal(BestsTable.Instance.Fingerprint(con), Mark(con));

        var (again, silent) = Start(file);
        Assert.Empty(silent);
        Assert.Equal(Rackless, Marked(again));
    }

    [Fact]
    public void TestManyAccountsToRecountAreWorthTheReadAhead()
    {
        Written(Table((101, null)));
        for (var id = 100; id < 150; id++)
        {
            state.CreateAccount(id, "p" + id);
            Rack(id, Deer, 300);
        }
        var file = state.Store.Backup();
        Scoring.Variants = pinned;
        using var con = new Store(file, upkeep: false, migrate: false).Open();
        Assert.True(Aggregates.Due(con));
    }

    [Fact]
    public void TestASpeciesNoRackCanMoveByRecountsNobodyAndReadsNothingAhead()
    {
        Written(Table((40, null)));  // a species with no non-typical variant: every rack of it stays on its own board
        var file = state.Store.Backup();
        Scoring.Variants = pinned;
        using (var con = new Store(file, upkeep: false, migrate: false).Open())
            Assert.False(Aggregates.Due(con));
        var (store, log) = Start(file);
        Assert.StartsWith("bests: 0 accounts recounted in ", Assert.Single(log));
        Assert.Equal(Racked.Concat(Rackless).Order(), Marked(store));
        using var check = store.Open();
        Assert.Equal(BestsTable.Instance.Fingerprint(check), Mark(check));
    }

    [Theory]
    [InlineData("UPDATE aggregate_marks SET fingerprint = replace(fingerprint, 'candidates-1', 'candidates-0') WHERE name = 'bests'")]
    [InlineData("UPDATE aggregate_marks SET fingerprint = replace(fingerprint, ';counted', '') WHERE name = 'bests'")]
    [InlineData("UPDATE aggregate_marks SET fingerprint = replace(fingerprint, '101:', '101;') WHERE name = 'bests'")]
    [InlineData("UPDATE aggregate_marks SET fingerprint = 'candidates-1;counted' WHERE name = 'bests'")]
    [InlineData("DELETE FROM aggregate_marks WHERE name = 'bests'")]
    [InlineData("DROP TABLE bests")]
    [InlineData("DROP TABLE bests_own")]
    public void TestAnyOtherDifferenceRecountsEveryAccount(string sql)
    {
        Written(pinned);
        Scoring.Variants = Table((101, (150, 355)));
        var file = state.Store.Backup();
        using (var con = new Store(file, upkeep: false, migrate: false).Open())
        {
            con.Exec(sql);
            Assert.True(Aggregates.Due(con));
        }
        var (store, log) = Start(file);
        Assert.StartsWith("bests: filled from every account's data in ", Assert.Single(log));
        Assert.Empty(Marked(store));
        using var check = store.Open();
        Assert.Equal(BestsTable.Instance.Fingerprint(check), Mark(check));
    }
}
