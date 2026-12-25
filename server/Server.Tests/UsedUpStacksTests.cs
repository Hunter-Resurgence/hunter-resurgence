using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#1802: a consumable stack whose last unit goes (event 6, event 33) is deleted, and so is a 0-unit one the game reports with quantity 0 at a connect; the free items, rows that are no stacks and the
/// last empty box of an ammunition keep their rows (a spare empty box goes, #1746: EmptyAmmoTests). `admin used-up-stacks` deletes the old ones. 801 is a first aid kit (3 uses), 802 a scent eliminator, 803 an ammunition (10), 812 the free water bottle (3),
/// 804 an item with no stack size, 805 a weapon.</summary>
public class UsedUpStacksTests : StateTestBase
{
    const string FactsJson = """{"format": 1, "start": {"items": [], "free_items": [812], "wallet": {"em": 1, "gm": 1}}}""";

    static JsonObject Catalogue()
    {
        var app = APP;
        foreach (var (id, cat, units) in new[] { (801, 4, """{"count": 3}"""), (802, 4, """{"count": 50}"""), (803, 3, """{"count": 10}"""), (812, 4, """{"count": 3}"""), (804, 4, "null"), (805, 1, "null") })
            app["items"]!.AsArray().Add(O($$"""
                {"id": {{id}}, "name": "Test Item {{id}}", "description": "", "define": "TEST_ITEM_{{id}}", "type": {{cat}}, "group": 13, "cat": {{cat}}, "client_type": {{cat}},
                 "image": "x", "variationname": null, "units": {{units}}, "fit": {}, "inventory": {"slots": [0, 1, 2, 8, 15], "capacity": 0, "weight": 1},
                 "price": 5, "silver_price": 100, "notbuyable": 0, "subcat": {"id": 0}, "hidden": 0}
                """));
        return app;
    }

    /// <summary>The account starts with: guid 1 a full kit in the lodge; 2 a kit with 1 use in the backpack; 3 a kit with 2 uses in the lodge; 4 a 0-unit kit in the backpack; 5 a 0-unit scent eliminator in slot 15;
    /// 6 a 0-unit ammunition; 7 a 0-unit water bottle; 8 an item with no stack size at 0; 9 a scent eliminator with 1 use in slot 15; 10 a weapon with no units; 11 an ammunition with 1 unit.</summary>
    State Make()
    {
        var connect = CONNECT;
        connect["inventory"]!["items"] = JsonNode.Parse("""
            [{"item_id": 801, "slot": 0, "guid": "1", "metadata": {}, "units": 3}, {"item_id": 801, "slot": 1, "guid": "2", "metadata": {}, "units": 1},
             {"item_id": 801, "slot": 0, "guid": "3", "metadata": {}, "units": 2}, {"item_id": 801, "slot": 1, "guid": "4", "metadata": {}, "units": 0},
             {"item_id": 802, "slot": 15, "guid": "5", "metadata": {}, "units": 0}, {"item_id": 803, "slot": 0, "guid": "6", "metadata": {}, "units": 0},
             {"item_id": 812, "slot": 0, "guid": "7", "metadata": {}, "units": 0}, {"item_id": 804, "slot": 0, "guid": "8", "metadata": {}, "units": 0},
             {"item_id": 802, "slot": 16, "guid": "9", "metadata": {}, "units": 1}, {"item_id": 805, "slot": 2, "guid": "10", "metadata": {}, "units": null},
             {"item_id": 803, "slot": 8, "guid": "11", "metadata": {}, "units": 1}]
            """);
        connect["inventory"]!["infos"] = JsonNode.Parse("""[{"item_id": 801, "units": 3}, {"item_id": 802, "units": 50}, {"item_id": 803, "units": 10}, {"item_id": 812, "units": 3}]""");
        return state = new State(Db, Py.DumpBytes(connect), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse(FactsJson));
    }

    /// <summary>`slot/units` of the account's row, null when it is gone.</summary>
    string? Row(long guid)
    {
        using var con = state.Store.Open(ME);
        return con.Rows("SELECT slot, units FROM items WHERE account_id = $a AND guid = ?", guid).Select(r => $"{r[0]}/{r[1]}").SingleOrDefault();
    }

    /// <summary>The guids the connect reply lists.</summary>
    string Listed() => string.Join(" ", Items().Select(i => long.Parse(i.Key)).Order());

    /// <summary>`guid:slot/units` of every row.</summary>
    string All()
    {
        using var con = state.Store.Open(ME);
        return string.Join(" ", con.Rows("SELECT guid, slot, units FROM items WHERE account_id = $a ORDER BY guid").Select(r => $"{r[0]}:{r[1]}/{r[2]}"));
    }

    const string Kept = "1:0/3 2:1/1 3:0/2 6:0/0 7:0/0 8:0/0 9:16/1 10:2/ 11:8/1";  // the rows of Make that no rule of #1802 may delete

    [Fact]
    public void TheLastUnitUsedByEvent6KeepsTheRowAtZeroInTheHuntAndTheNextConnectsReportDeletesIt()
    {
        Make();
        Hb(O("""{"event": 6, "item": "2", "parent_item": "", "quantity": 1}"""), O("""{"event": 6, "item": "3", "parent_item": "", "quantity": 1}"""));
        Assert.Equal("0/0", Row(2));  // the game still holds the record: the guid is not freed for the next delivery
        Assert.Equal("0/1", Row(3));  // 1 unit left
        Hb(O("""{"event": 6, "item": "3", "parent_item": "", "quantity": 1}"""), O("""{"event": 6, "item": "9", "parent_item": "", "quantity": 1}"""));
        Assert.Equal("0/0 0/0", $"{Row(3)} {Row(9)}");  // 9 was equipped: slot 0, no dangling equipped item
        Hb(O("""{"event": 6, "item": "2", "parent_item": "", "quantity": 0}"""), O("""{"event": 6, "item": "3", "parent_item": "", "quantity": 0}"""), O("""{"event": 6, "item": "9", "parent_item": "", "quantity": 0}"""));
        Assert.Equal("1 4 5 6 7 8 10 11", Listed());  // the next connect lists the rest (4 and 5 are reported the same way)
    }

    [Fact]
    public void AmmunitionAndTheFreeItemsStayAtZeroWhenUsedUp()
    {
        Make();
        Hb(O("""{"event": 6, "item": "11", "parent_item": "", "quantity": 1}"""));
        Assert.Equal("0/0", Row(11));
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET units = 1, slot = 1 WHERE account_id = $a AND guid = 7");  // the free bottle's last use
        Hb(O("""{"event": 6, "item": "7", "parent_item": "", "quantity": 1}"""));
        Assert.Equal("0/0", Row(7));
    }

    [Fact]
    public void AQuantityZeroReportAtConnectDeletesTheZeroUnitConsumablesWhereverTheySitAndNothingElse()
    {
        Make();
        Assert.Contains("4", Listed().Split(' '));  // the server still sends them: the game drops them and reports each
        Hb(Enumerable.Range(1, 11).Select(g => O($$"""{"event": 6, "item": "{{g}}", "parent_item": "", "quantity": 0}""")).ToArray());
        Assert.Equal(Kept.Replace(" 6:0/0", ""), All());  // 4 (backpack), 5 (slot 15) and 6 (an empty box beside the one with rounds, #1746) are gone; the free bottle, the non-stack, the weapon and every row with units stay
        Assert.Equal("1 2 3 7 8 9 10 11", Listed());
    }

    [Fact]
    public void AnEvent33ThatTakesTheLastUnitLeavesTheSourceAtZeroUntilItsReport()
    {
        Make();
        Hb(O("""{"event": 33, "item_from": "3", "quantity": 1, "item_to": "1"}"""));
        Assert.Equal("0/1", Row(3));
        Assert.Equal("0/4", Row(1));
        Hb(O("""{"event": 33, "item_from": "3", "quantity": 1, "item_to": "1"}"""));
        Assert.Equal("0/0", Row(3));
        Assert.Equal("0/5", Row(1));
        Hb(O("""{"event": 6, "item": "3", "parent_item": "", "quantity": 0}"""));
        Assert.Null(Row(3));
    }

    [Fact]
    public void AnEvent6ThatTakesMoreThanTheStackHoldsStopsAConsumableAtZeroAndItsReportDeletesIt()
    {
        Make();
        Hb(O("""{"event": 6, "item": "2", "parent_item": "", "quantity": 5}"""), O("""{"event": 6, "item": "11", "parent_item": "", "quantity": 5}"""));
        Assert.Equal("0/0", Row(2));  // the game reports exactly 0 at a connect: a negative count would stay
        Assert.Equal("0/0", Row(11));  // nor below 0: -1 is an unlimited stack to the game
        Hb(O("""{"event": 6, "item": "2", "parent_item": "", "quantity": 0}"""), O("""{"event": 6, "item": "11", "parent_item": "", "quantity": 0}"""));
        Assert.Null(Row(2));  // a consumable below 0 goes
        Assert.Equal((null, "0/0"), (Row(11), Row(6)));  // no box has rounds left: the oldest empty one, 6, is the one kept
    }

    [Fact]
    public void OnlyAnExplicitZeroQuantityIsTheGamesReport()
    {
        Make();
        Hb(O("""{"event": 6, "item": "4", "parent_item": ""}"""), O("""{"event": 6, "item": "4", "parent_item": "", "quantity": null}"""), O("""{"event": 6, "item": "4", "quantity": false}"""));
        Assert.Equal("1/0", Row(4));
        Hb(O("""{"event": 6, "item": "4", "parent_item": "", "quantity": 0}"""));
        Assert.Null(Row(4));
    }

    [Fact]
    public void ADeletedRowTakesItsPurchaseRecordWithItAndAKeptRowKeepsIt()
    {
        Make();
        using (var con = state.Store.Open(ME))
            foreach (var guid in new long[] { 1, 2, 4, 5 })
                PlayerRows.MarkBought(con, guid, 801, "gm", 100, 1);
        Hb(O("""{"event": 6, "item": "2", "parent_item": "", "quantity": 1}"""));  // used up: the row waits for the game's report
        Assert.Equal([1, 2, 4, 5], Purchases());
        Hb(O("""{"event": 6, "item": "2", "parent_item": "", "quantity": 0}"""));
        Assert.Equal([1, 4, 5], Purchases());
        state.DeleteUsedUpStacks(apply: false);
        Assert.Equal([1, 4, 5], Purchases());
        state.DeleteUsedUpStacks(apply: true);  // 4 and 5 are 0-unit rows
        Assert.Equal([1], Purchases());
    }

    List<long> Purchases()
    {
        using var con = state.Store.Open(ME);
        return con.Rows("SELECT guid FROM purchases WHERE account_id = $a ORDER BY guid").Select(r => Convert.ToInt64(r[0])).ToList();
    }

    [Fact]
    public void TheCleanupAlsoTakesAConsumableRowBelowZero()
    {
        Make();
        using (var con = state.Store.Open(ME))
            con.Exec("UPDATE items SET units = -2 WHERE account_id = $a AND guid IN (1, 11)");
        var lines = state.DeleteUsedUpStacks(apply: true);
        Assert.Contains(lines, l => l.Contains("stack 1:"));
        Assert.Null(Row(1));
        Assert.Equal("8/-2", Row(11));
    }

    [Fact]
    public void ALoadoutKeepsTheOldestFreeBottleAtZeroAheadOfABoughtOneWithAUse()
    {
        Make();
        long id;
        using (var con = state.Store.Open(ME))
        {
            con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, 'mine', 0, ?)", """[{"slot_id": 3, "item_id": 812}]""");
            id = (long)con.Scalar("SELECT MAX(id) FROM loadouts WHERE account_id = $a")!;
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata, units) VALUES ($a, 30, 812, 0, '{}', 1)");  // bought, 1 use; the free one is guid 7 at 0
        }
        state.NoteLaunch(ME, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        Assert.Equal("3/3", Row(7));  // the free bottle was equipped and then refilled
        Assert.Equal("0/1", Row(30));  // the bought one stays where it was
    }

    [Fact]
    public void TheCleanupListsTheUsedUpConsumablesTwiceAlikeAndDeletesThemOnlyWithApply()
    {
        Make();
        var before = All();
        var dry = state.DeleteUsedUpStacks(apply: false);
        Assert.Equal(before, All());
        Assert.Equal(dry, state.DeleteUsedUpStacks(apply: false));
        Assert.Equal([$"account {ME} slot 1: item 801 (Test Item 801) stack 4: would delete", $"account {ME} slot 15: item 802 (Test Item 802) stack 5: would delete",
                      "2 stack(s) to delete: dry run, nothing written; add --apply to write"], dry);
        Assert.Equal("2 stack(s) deleted", state.DeleteUsedUpStacks(apply: true)[^1]);
        Assert.Equal(Kept, All());
        Assert.Equal(["0 stack(s) deleted"], state.DeleteUsedUpStacks(apply: true));
    }

    [Fact]
    public void ALoadoutTakesTheRowWithUnitsNeverAUsedUpConsumableAndStillTheFreeBottleAtZero()
    {
        Make();
        long id;
        using (var con = state.Store.Open(ME))
        {
            con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, 'mine', 0, ?)", """[{"slot_id": 1, "item_id": 801}, {"slot_id": 15, "item_id": 802}, {"slot_id": 3, "item_id": 812}]""");
            id = (long)con.Scalar("SELECT MAX(id) FROM loadouts WHERE account_id = $a")!;
            con.Exec("UPDATE items SET units = 0 WHERE account_id = $a AND guid = 1");  // the oldest kit is used up; the kit 2 (1 use) is the next
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid = 3");
        }
        state.NoteLaunch(ME, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        Assert.Equal("0/0", Row(1));  // not taken (it is deleted at the next report)
        Assert.Equal("1/1", Row(2));
        Assert.Equal("0/0", Row(5));
        Assert.Equal("15/1", Row(9));
        Assert.Equal("3/3", Row(7));  // the free bottle at 0 is taken all the same, the launch refilled it
        using (var con = state.Store.Open(ME))
            con.Exec("DELETE FROM items WHERE account_id = $a AND guid IN (2, 9)");
        state.NoteLaunch(ME, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
        Assert.Equal(["0/0", "0/0", "0/0"], new[] { 1, 4, 5 }.Select(g => Row(g)));  // only used-up consumables are left: no slot for any
    }
}
