using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#2673: a restore of a backup made here does not add again the copies the backup already holds.</summary>
public partial class RestoreKeepTests
{
    /// <summary>A backup made now (<see cref="TestZip.Here"/>) by an account that has hunted here.</summary>
    string Here(string name = "here.zip")
    {
        Hunted();
        return TestZip.Here(state, ME).Write(tmp, name);
    }

    /// <summary>A hunt played here, once: what a backup made here lists and no other zip can.</summary>
    void Hunted()
    {
        if (One("SELECT 1 FROM expeditions WHERE account_id = $a") is null)
            Sql("INSERT INTO expeditions (account_id, reserve, location_id, start_ts, end_ts) VALUES ($a, 1, 101, 1800000000.5, 1800000600)");
    }

    void RestoreHere(string zip) => Restorer.Import(state, zip, ME, tmp);

    long Loadouts() => (long)One("SELECT COUNT(*) FROM loadouts WHERE account_id = $a")!;

    [Theory]
    [InlineData(false, 1)]  // given
    [InlineData(false, 2)]
    [InlineData(true, 1)]  // bought
    [InlineData(true, 2)]
    public void TestAFreshBackupMadeHereRestoredAgainAndAgainAddsNoCopy(bool bought, int owned)
    {
        if (bought) Buy(6106, count: owned);
        else Assert.True(state.GrantItems(ME, 6106, owned));
        var copies = Owned(6106);
        var marks = Marks(copies);
        var zip = Here();

        RestoreHere(zip);
        Assert.Equal(copies, Owned(6106));
        RestoreHere(Here("again.zip"));
        RestoreHere(zip);

        Assert.Equal(copies, Owned(6106));
        Assert.Equal(marks, Marks(copies));  // a bought copy stays bought, at its price; a given one stays without a row
    }

    [Theory]
    [InlineData("bought")]
    [InlineData("given")]
    [InlineData("rewarded")]
    public void TestABackupFromBeforeKeepsWhatCameSinceOnceThroughEveryLaterRestore(string how)
    {
        var before = Here("before.zip");
        if (how == "bought") Buy(6102);
        else if (how == "given") Assert.True(state.GrantItems(ME, 6102));
        else
        {
            Sql("INSERT INTO mission_rewards (account_id, mission_id, ts) VALUES ($a, 1201, ?)", Store.Now());  // the Test Sight
            Sql("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 700, 6102, 0, '{}', NULL)");
        }
        var copy = Assert.Single(Owned(6102));
        var after = Here("after.zip");

        foreach (var zip in new[] { before, before, after, before, after })
        {
            RestoreHere(zip);
            Assert.Equal([copy], Owned(6102));
        }
        RestoreHere(Here("last.zip"));
        Assert.Equal([copy], Owned(6102));
        Assert.Single(state.RepairRestores(apply: false));  // the totals line: nothing is owed
    }

    [Fact]
    public void TestACopyBoughtSinceTheBackupStaysBesideTheOneItHolds()
    {
        Buy(6106);
        var zip = Here();
        Buy(6106);
        var both = Owned(6106);

        RestoreHere(zip);
        RestoreHere(zip);

        Assert.Equal(both, Owned(6106));
    }

    [Theory]
    [InlineData(false)]  // sold and no other
    [InlineData(true)]  // sold, then bought again
    public void TestACopySoldSinceTheBackupLeavesTheAccountWithTheOneItHolds(bool again)
    {
        Buy(6106);
        var zip = Here();
        Assert.NotNull(state.WebSell(ME, Owned(6106).Single()).Balance);
        if (again) Buy(6106);

        RestoreHere(zip);
        RestoreHere(zip);

        Assert.Single(Owned(6106));
    }

    [Fact]
    public void TestAStackKeepsTheAccountsUnitsAndAStackBoughtSinceStaysBesideIt()
    {
        Buy(6103);
        Sql("UPDATE items SET units = 20 WHERE account_id = $a AND item_id = 6103");
        var zip = Here();
        Sql("UPDATE items SET units = 5 WHERE account_id = $a AND item_id = 6103");  // used since
        Buy(6103);

        RestoreHere(zip);
        RestoreHere(zip);

        Assert.Equal([5L, 25L], Held().Where(i => i.Item == 6103).Select(i => Convert.ToInt64(i.Units)).Order());
    }

    [Theory]
    [InlineData(false)]  // the backup holds the bundle's copies
    [InlineData(true)]  // it is from before the bundle
    public void TestABundleIsOwnedOnceAfterRestores(bool earlier)
    {
        var before = Here("before.zip");
        Assert.NotNull(state.WebBuy(ME, 21, true, 1));
        var zip = earlier ? before : Here();

        RestoreHere(zip);
        RestoreHere(Here("again.zip"));

        Assert.Equal((1, 1), (Owned(6109).Length, Owned(6110).Length));
    }

    [Fact]
    public void TestAnItemHeldOnceStaysBoughtAtItsPriceAndIsNotRefunded()
    {
        Buy(6104);
        var lamp = Owned(6104).Single();
        var mark = Marks(lamp);
        var zip = Here();
        var (em, gm) = (One("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'em'"), One("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'gm'"));

        var report = Restorer.Import(state, zip, ME, tmp).Report;
        RestoreHere(zip);

        Assert.Contains("already in the backup, not added again: 1", report);
        Assert.Contains("0 kept, 0 ", report);
        Assert.Equal([lamp], Owned(6104));
        Assert.Equal(mark, Marks(lamp));
        Assert.Equal((em, gm), (One("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'em'"), One("SELECT amount FROM wallet WHERE account_id = $a AND currency = 'gm'")));
    }

    [Theory]
    [InlineData(false)]  // the backup holds the lodge's item
    [InlineData(true)]  // a second lodge came after the backup
    public void TestALodgeItemTheBackupHoldsKeepsTheAccountsOwnLodge(bool second)
    {
        AllowManyLodges();
        Buy(780);  // lodge 10,000,000
        Assert.Equal(200, state.SaveLodge(ME, 10000000, """{"name": "mine", "animal_slots": [], "weapon_slots": []}"""u8.ToArray()));
        var zip = Here();
        if (second) Buy(780);  // lodge 10,000,001
        var copies = Owned(780);
        var lodges = LodgeIds();

        RestoreHere(zip);
        RestoreHere(zip);

        Assert.Equal(copies, Owned(780));
        Assert.Equal(lodges, LodgeIds());  // one row per lodge
        Assert.Equal("mine", (string)JsonNode.Parse(Node("10000000"))!["name"]!);
    }

    /// <summary>The inventory loadout item (811), which a delivered copy brings one saved loadout for.</summary>
    void SellLoadouts() => ChangeCatalogue(app => app["items"]!.AsArray().Add(Item((int)State.LoadoutItem, "Test Loadout", "\"price\": 5, \"ownMultiple\": true")));

    string[] LoadoutRows()
    {
        using var con = state.Store.Open(ME);
        return [.. con.Rows("SELECT name, json(entries) FROM loadouts WHERE account_id = $a ORDER BY name").Select(r => $"{r[0]} {r[1]}")];
    }

    [Theory]
    [InlineData(false)]  // the backup holds the second copy and its loadout
    [InlineData(true)]  // the backup is from before it
    public void TestEveryLoadoutItemHasItsOwnSavedLoadoutAfterRestores(bool earlier)
    {
        SellLoadouts();
        Assert.True(state.GrantItems(ME, State.LoadoutItem));
        Sql("UPDATE loadouts SET name = 'first', entries = '[{\"slot_id\":2,\"item_id\":10}]' WHERE account_id = $a");
        var before = Here("before.zip");
        Assert.True(state.GrantItems(ME, State.LoadoutItem));
        Sql("UPDATE loadouts SET name = 'second', entries = '[{\"slot_id\":1,\"item_id\":512}]' WHERE account_id = $a AND name <> 'first'");
        var copies = Owned(State.LoadoutItem);
        var saved = LoadoutRows();
        var zip = earlier ? before : Here();

        RestoreHere(zip);
        RestoreHere(zip);

        Assert.Equal(copies, Owned(State.LoadoutItem));
        Assert.Equal(saved, LoadoutRows());
        Assert.Equal(2, Loadouts());
    }

    void Loadout(string name) => Sql("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, ?, 3, ?)", name, Filled(1));

    static string Filled(int slot) => $$"""[{"slot_id":{{slot}},"item_id":10}]""";

    [Theory]
    [InlineData("first", "renamed", "second", 2, "first|second")]  // renamed since the backup: the one got since comes back, not the new name
    [InlineData("A|B|C", null, "D", 2, "A|B|C|D")]  // more loadouts than items
    [InlineData("AA", null, "AA", 1, "AA|AA")]  // two alike
    [InlineData("first", "renamed", "gift", 0, "first|renamed")]  // an empty one (slot 0) got since does not push out an older filled one
    public void TestNoLoadoutGotSinceTheBackupIsLost(string saved, string? rename, string later, int laterSlot, string after)
    {
        SellLoadouts();
        Assert.True(state.GrantItems(ME, State.LoadoutItem));
        Sql("DELETE FROM loadouts WHERE account_id = $a");
        foreach (var name in saved.Split('|')) Loadout(name);
        var zip = Here();
        if (rename is not null) Sql("UPDATE loadouts SET name = ? WHERE account_id = $a", rename);
        Assert.True(state.GrantItems(ME, State.LoadoutItem));  // a second one, with its loadout
        Sql("UPDATE loadouts SET name = ?, color = 3, entries = ? WHERE account_id = $a AND id = (SELECT MAX(id) FROM loadouts WHERE account_id = $a)", later, laterSlot == 0 ? "[]" : Filled(laterSlot));

        RestoreHere(zip);
        RestoreHere(zip);

        using var con = state.Store.Open(ME);
        Assert.Equal(after.Split('|'), con.Rows("SELECT name FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => (string)r[0]));
    }

    [Fact]
    public void TestAHuntNumberTooLargeProvesNothing()
    {
        Buy(6106);
        var bought = Owned(6106).Single();
        Hunted();
        var zip = TestZip.Here(state, ME);
        zip.Replace("Expedition_list.json", """{"total":1,"expeditions":[{"id":99999999999999999999,"kills":0,"start_ts":1800000000}]}""");

        RestoreHere(zip.Write(tmp, "big.zip"));

        Assert.Equal(2, Owned(6106).Length);
        Assert.Contains(bought, Owned(6106));
    }

    [Fact]
    public void TestAZipNotProvenMadeHereKeepsTheCopiesGotHereBesideItsOwn()
    {
        Buy(6106);
        var bought = Owned(6106).Single();

        RestoreWith(Copy(6106, bought));  // another server's zip: the same item under the same number
        Assert.Equal(2, Owned(6106).Length);
        Hunted();
        var other = TestZip.Here(state, ME);  // of another account here: the same numbers, its own hunts
        other.Replace("Expedition_list.json", """{"total":1,"expeditions":[{"id":99999,"kills":0,"start_ts":1800000000}]}""");
        RestoreHere(other.Write(tmp, "other.zip"));
        Assert.Equal(3, Owned(6106).Length);  // its two, and the one bought here
    }
}
