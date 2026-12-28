using System.Text.Json.Nodes;
using Resurgence.Restore;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The free start: the kit of a new account, the one-time top-up of an older one and the ammunition refill of every hunt. Item 90 is a weapon, 10 and 15 are the
/// free ammunition (a box of 10 each, three boxes at a hunt's start).</summary>
public class StartKitTests : StateTestBase
{
    const long A = 20, B = 21;
    const string FactsJson = """{"format": 1, "start": {"items": [90, 10, 15], "free_ammo": {"items": [10, 15], "boxes": 3}, "wallet": {"em": 1, "gm": 1}}}""";
    /// <summary>The water bottle (812, 3 uses) in the free items every hunt refills.</summary>
    const string BottleFacts = """{"format": 1, "start": {"items": [90], "free_items": [812], "wallet": {"em": 1, "gm": 1}}}""";

    static JsonObject Catalogue()
    {
        var app = APP;
        foreach (var (id, units) in new[] { (90, "null"), (91, "null"), (15, """{"count": 10}"""), (811, "null"), (812, """{"count": 3}""") })
            app["items"]!.AsArray().Add(O($$"""
                {"id": {{id}}, "name": "Test Item {{id}}", "description": "", "define": "TEST_ITEM_{{id}}", "type": 41, "group": 13, "cat": 4, "client_type": 4,
                 "image": "x", "variationname": null, "units": {{units}}, "fit": {}, "inventory": {"slots": [0, 1, 2, 8], "capacity": 0, "weight": 1},
                 "price": 5, "silver_price": 100, "notbuyable": 0, "subcat": {"id": 0}, "hidden": 0, "ownMultiple": true}
                """));
        return app;
    }

    /// <summary>The neutral connect a new account starts from: the weapon in slot 2, a box of each ammunition (10 in slot 8, 15 in the backpack).</summary>
    static byte[] Neutral()
    {
        var connect = CONNECT;
        connect["inventory"]!["items"] = JsonNode.Parse("""
            [{"item_id": 90, "slot": 2, "guid": "1", "metadata": {}, "units": null}, {"item_id": 10, "slot": 8, "guid": "2", "metadata": {}, "units": 10},
             {"item_id": 15, "slot": 0, "guid": "3", "metadata": {}, "units": 10}]
            """);
        return Py.DumpBytes(connect);
    }

    State Open(string facts = FactsJson) => new(Db, Neutral(), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse(facts));

    /// <summary>The account's items as `item/slot/units`, by guid.</summary>
    string Own(long account) => string.Join(" ", state.Inventory(account).Select(i => $"{i!["item_id"]}/{i["slot"]}/{i["units"]}"));

    /// <summary>The units of each stack of an item, by guid.</summary>
    string Stacks(long account, int item)
    {
        using var con = state.Store.Open(account);
        return string.Join(" ", con.Rows("SELECT units FROM items WHERE account_id = $a AND item_id = ? ORDER BY guid", item).Select(r => r[0]));
    }

    void Launch(long account) => state.NoteLaunch(account, "start=100&reserve=2"u8.ToArray());

    const string KitV4 = """{"format": 1, "start": {"version": 4, "items": [90, 10, 15], "wallet": {"em": 1, "gm": 1}}}""";
    /// <summary>The same kit one version on: it holds the loadout item (811), and every older account gets one more of it.</summary>
    const string KitV5 = """{"format": 1, "start": {"version": 5, "items": [90, 10, 15], "stored": [811], "one_more": {"5": [811]}, "wallet": {"em": 1, "gm": 1}}}""";

    State OpenV5()
    {
        var connect = (JsonObject)JsonNode.Parse(Neutral())!;
        connect["inventory"]!["items"]!.AsArray().Add(JsonNode.Parse("""{"item_id": 811, "slot": 0, "guid": "4", "metadata": {}, "units": null}"""));
        return new(Db, Py.DumpBytes(connect), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse(KitV5));
    }

    long Count(long account, int item) => Guids(account, item).Length;

    /// <summary>The account's loadouts as `name entries`, oldest first.</summary>
    string[] LoadoutRows(long account)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT name, entries FROM loadouts WHERE account_id = $a ORDER BY id").Select(r => $"{r[0]} {r[1]}")];
    }

    void Sql(long account, string sql)
    {
        using var con = state.Store.Open(account);
        con.Exec(sql);
    }

    [Fact]
    public void ANewAccountAndAResetStartWithOneLoadoutItemAndOneEmptyLoadout()
    {
        state = OpenV5();
        state.CreateAccount(A, "alpha");
        Assert.Equal(1, Count(A, 811));
        Assert.Equal(["alpha's Loadout #1 []"], LoadoutRows(A));
        state = OpenV5();
        Assert.Equal(1, Count(A, 811));  // a start gives a new account nothing more
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            state.ResetToStart(con, A, "anew", keepWallet: false);
            con.Commit();
        }
        Assert.Equal(1, Count(A, 811));
        Assert.Equal(["anew's Loadout #1 []"], LoadoutRows(A));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void AnAccountFromBeforeGetsExactlyOneMoreLoadoutOnceAndNothingElse(int owned)
    {
        state = Open(KitV4);
        state.CreateAccount(A, "alpha");
        if (owned > 0)
            Assert.True(state.GrantItems(A, 811, owned));
        Sql(A, "UPDATE loadouts SET name = 'mine', entries = '[1]' WHERE account_id = $a");
        Sql(A, "DELETE FROM items WHERE account_id = $a AND item_id = 90");  // a start item used up
        var before = LoadoutRows(A);

        state = OpenV5();
        Assert.Equal(owned + 1, Count(A, 811));
        Assert.Equal([.. before, $"alpha's Loadout #{owned + 1} []"], LoadoutRows(A));
        Assert.Equal(0, Count(A, 90));

        state = OpenV5();
        Assert.Equal(owned + 1, Count(A, 811));
        state = Open(KitV4);  // the previous server, then this one again
        state = OpenV5();
        Assert.Equal(owned + 1, Count(A, 811));
    }

    [Fact]
    public void AnAccountFromBeforeVersion4GetsWhatItLacksAndOneLoadout()
    {
        state = Open(KitV4);
        state.CreateAccount(A, "alpha");
        Sql(A, "DELETE FROM items WHERE account_id = $a AND item_id = 90");
        Sql(A, "UPDATE accounts SET start_kit = 3 WHERE id = $a");
        state = OpenV5();
        Assert.Equal(1, Count(A, 90));
        Assert.Equal(1, Count(A, 811));
        Assert.Single(LoadoutRows(A));
    }

    [Fact]
    public void ABannedAccountGetsItsLoadoutAtTheFirstStartAfterTheBanIsLifted()
    {
        state = Open(KitV4);
        state.CreateAccount(A, "alpha");
        Sql(A, "UPDATE accounts SET banned = 1 WHERE id = $a");
        state = OpenV5();
        Assert.Equal(0, Count(A, 811));
        Sql(A, "UPDATE accounts SET banned = 0 WHERE id = $a");
        state = OpenV5();
        Assert.Equal(1, Count(A, 811));
        Assert.Single(LoadoutRows(A));
    }

    /// <summary>The backups hold no loadout item, as one made before the gift does; a claim is a public save applied as an archive's (`archive:` in place of the file's hash).</summary>
    [Theory]
    [InlineData("public")]
    [InlineData("own")]
    [InlineData("claim")]
    public void TheLoadoutGivenToAnOlderAccountStaysThroughRestores(string kind)
    {
        state = Open(KitV4);
        state.CreateAccount(A, "alpha");
        state = OpenV5();
        foreach (var name in new[] { "first.zip", "second.zip" })
        {
            var zip = (kind == "own" ? TestZip.Own() : TestZip.Public()).Write(tmp, name);
            if (kind == "claim")
                Restorer.Apply(state, null, "archive:1", Importer.Read(zip, state.Catalogue), A, A, "alpha", exists: true, backupDatabase: false, tmp, null);
            else
                Restorer.Import(state, zip, A, tmp);
            Assert.Equal(1, Count(A, 811));
            Assert.Single(LoadoutRows(A));
        }
    }

    // #2673: the gift of the start, or a new account's kit copy, is in a backup made here and is not added a second time
    [Theory]
    [InlineData(true)]  // an account from before: the gift beside the loadout it had
    [InlineData(false)]  // a new account
    public void ABackupMadeHereWithTheStartLoadoutDoublesNothing(bool older)
    {
        state = older ? Open(KitV4) : OpenV5();
        state.CreateAccount(A, "alpha");
        if (older)
        {
            Assert.True(state.GrantItems(A, 811));
            state = OpenV5();
        }
        var copies = Count(A, 811);
        var loadouts = LoadoutRows(A);
        Sql(A, "INSERT INTO expeditions (account_id, start_ts, end_ts) VALUES ($a, 1800000000, 1800000600)");
        var zip = TestZip.Here(state, A).Write(tmp, "here.zip");

        Restorer.Import(state, zip, A, tmp);
        Restorer.Import(state, zip, A, tmp);
        Restorer.Import(state, TestZip.Here(state, A).Write(tmp, "again.zip"), A, tmp);

        Assert.Equal(copies, Count(A, 811));
        Assert.Equal(loadouts, LoadoutRows(A));
    }

    [Fact]
    public void ARestoreKeepsTheLoadoutsOfAnOldBundleBesideTheGivenOne()
    {
        state = Open(KitV4);
        state.CreateAccount(A, "alpha");
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            foreach (var guid in new[] { 900L, 901, 902 })
                PlayerRows.AddItem(con, guid, 811, 0, null, []);  // bought before each copy of a bundle had a `purchases` row
            State.AddCurrency(con, "em", -1, "In-game payment.", [811, 811, 811, 90]);
            con.Commit();
        }
        state = OpenV5();
        Restorer.Import(state, TestZip.Public().Write(tmp), A, tmp);
        Assert.Equal(4, Count(A, 811));
    }

    [Fact]
    public void ARestoreBeforeTheStartReachedAnAccountGivesItsLoadoutOnce()
    {
        state = Open(KitV4);
        state.CreateAccount(A, "alpha");
        Sql(A, "UPDATE accounts SET banned = 1 WHERE id = $a");
        state = OpenV5();
        Restorer.Import(state, TestZip.Public().Write(tmp), A, tmp);
        Sql(A, "UPDATE accounts SET banned = 0 WHERE id = $a");
        state = OpenV5();
        Assert.Equal(1, Count(A, 811));
        Assert.Single(LoadoutRows(A));
    }

    [Fact]
    public void ARestoreOfANewAccountLeavesOneLoadoutPerLoadoutItem()
    {
        state = OpenV5();
        state.CreateAccount(A, "alpha");
        Restorer.Import(state, TestZip.Public().Write(tmp, "old.zip"), A, tmp);
        var made = Restorer.Import(state, TestZip.Own().Write(tmp, "new.zip"), null, tmp).Account;  // a restore that makes the account
        state = OpenV5();  // and no start adds one to it
        foreach (var account in new[] { A, made })
        {
            Assert.Equal(1, Count(account, 811));
            Assert.Single(LoadoutRows(account));
        }
    }

    [Fact]
    public void ANewAccountStartsWithTheKit()
    {
        state = Open();
        state.CreateAccount(A, "alpha");
        Assert.Equal("90/2/ 10/8/10 15/0/10", Own(A));
    }

    [Fact]
    public void AnOlderAccountGetsTheMissingItemsOnceAndNothingIsDoubled()
    {
        state = Open();
        state.CreateAccount(A, "alpha");
        state.CreateAccount(B, "bravo");
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            con.Exec("DELETE FROM items WHERE account_id = $a AND item_id = 90");  // alpha has the ammunition, not the weapon
            con.Commit();
        }
        using (var con = state.Store.Open(B))
        {
            con.Begin();
            con.Exec("DELETE FROM items WHERE account_id = $a");
            con.Commit();
        }
        using (var con = state.Store.Open())
        {
            con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", B);
            con.Exec("ALTER TABLE accounts DROP COLUMN start_kit");
            con.Exec("PRAGMA user_version = 21");  // before the start kit
        }
        state = Open();
        Assert.Equal("10/8/10 15/0/10 90/2/", Own(A));  // the weapon in its slot, the ammunition it owns not doubled
        Assert.Equal("", Own(B));  // banned: skipped
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            con.Exec("DELETE FROM items WHERE account_id = $a AND item_id = 90");
            con.Commit();
        }
        state = Open();
        Assert.Equal("10/8/10 15/0/10", Own(A));  // once: a later start does not give it again
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 0 WHERE id = ?", B);
        state = Open();
        Assert.Equal("90/2/ 10/8/10 15/0/10", Own(B));
    }

    // a kit with a higher `start.version` gives the items added since to every account once; a new account starts at the current version
    [Fact]
    public void ARaisedKitVersionGivesTheNewItemsOnceToEveryAccount()
    {
        state = Open();
        state.CreateAccount(A, "alpha");
        var connect = (JsonObject)JsonNode.Parse(Neutral())!;
        connect["inventory"]!["items"]!.AsArray().Add(JsonNode.Parse("""{"item_id": 91, "slot": 0, "guid": "4", "metadata": {}, "units": null}"""));
        var v2 = Facts.Parse(FactsJson.Replace("\"start\": {", "\"start\": {\"version\": 2, "));
        State Open2() => new(Db, Py.DumpBytes(connect), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false, facts: v2);
        state = Open2();
        Assert.Equal("90/2/ 10/8/10 15/0/10 91/0/", Own(A));
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            con.Exec("DELETE FROM items WHERE account_id = $a AND item_id = 91");
            con.Commit();
        }
        state = Open2();
        Assert.Equal("90/2/ 10/8/10 15/0/10", Own(A));  // once
        state.CreateAccount(B, "bravo");
        using var all = state.Store.Open();
        Assert.Equal(2L, all.Scalar("SELECT start_kit FROM accounts WHERE id = ?", B));
    }

    // after a restore that keeps what was got here, the kit item a later version adds is not one got here: a backup's copy replaces it
    [Fact]
    public void AKitItemALaterVersionAddsAfterARestoreIsReplacedByTheNextBackupsCopy()
    {
        state = Open();
        state.CreateAccount(A, "alpha");
        Restorer.Import(state, TestZip.Public().Write(tmp), A, tmp);
        var connect = (JsonObject)JsonNode.Parse(Neutral())!;
        connect["inventory"]!["items"]!.AsArray().Add(JsonNode.Parse("""{"item_id": 91, "slot": 0, "guid": "4", "metadata": {}, "units": null}"""));
        state = new(Db, Py.DumpBytes(connect), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse(FactsJson.Replace("\"start\": {", "\"start\": {\"version\": 2, ")));

        Restorer.Import(state, TestZip.Public().Replace("Inventory_dict.json", """{"91":[{"id":9201,"slot":0,"units":0,"metadata":{},"location":null}]}""").Write(tmp, "second.zip"), A, tmp);

        Assert.Single(state.Inventory(A), i => (long)i!["item_id"]! == 91);
    }

    [Fact]
    public void AHuntFillsTheFreeAmmunitionToThreeBoxesAndNeverLowersAStock()
    {
        state = Open();
        state.CreateAccount(A, "alpha");
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            con.Exec("UPDATE items SET units = 3 WHERE account_id = $a AND item_id = 10");  // used: 3 of 10 left
            PlayerRows.AddItem(con, 50, 10, 0, 5, new JsonObject());
            con.Commit();
        }
        state.GrantItems(A, 15, 19);  // bought: 20 stacks of 10 in all
        Assert.Equal("3 5", Stacks(A, 10));
        Launch(A);
        Assert.Equal("10 10 10", Stacks(A, 10));  // the used stacks filled, then a new full one
        Assert.Equal(string.Join(" ", Enumerable.Repeat(10, 20)), Stacks(A, 15));  // 200 stay 200
        Launch(A);
        Assert.Equal("10 10 10", Stacks(A, 10));  // a second hunt adds nothing
        var connect = Reply(state.ConnectReply(A))["inventory"]!["items"]!.AsArray();
        Assert.Equal(30L, connect.Where(i => (long)i!["item_id"]! == 10).Sum(i => (long)i!["units"]!));  // the refill is in the connect
    }

    [Fact]
    public void UnderUnlimitedAmmunitionAHuntFillsTheFreeAmmunitionToOneBox()
    {
        state = new(Db, Neutral(), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse(FactsJson)) { UnlimitedAmmo = true };
        state.CreateAccount(A, "alpha");
        using (var con = state.Store.Open(A))
            con.Exec("UPDATE items SET units = 3 WHERE account_id = $a AND item_id = 15");
        Launch(A);
        Assert.Equal("10", Stacks(A, 15));  // the used stack filled, no second or third box: the lodge's one stack is the unlimited one
    }

    [Fact]
    public void AnEmptyStackAndAMissingOneAreFilledToo()
    {
        state = Open();
        state.CreateAccount(A, "alpha");
        using (var con = state.Store.Open(A))
        {
            con.Begin();
            con.Exec("UPDATE items SET units = 0, slot = 0 WHERE account_id = $a AND item_id = 10");  // used up: the stack goes to the backpack
            con.Exec("DELETE FROM items WHERE account_id = $a AND item_id = 15");
            con.Commit();
        }
        Launch(A);
        Assert.Equal("10 10 10", Stacks(A, 10));
        Assert.Equal("10 10 10", Stacks(A, 15));
    }

    /// <summary>Uses `count` units of the account's copy `guid` the way the game reports it: heartbeat event 6, one unit each.</summary>
    void Use(long account, long guid, int count) =>
        state.HeartbeatReply(account, Events([.. Enumerable.Repeat(O($$"""{"event": 6, "item": "{{guid}}", "quantity": 1}"""), count)]));

    long[] Guids(long account, int item)
    {
        using var con = state.Store.Open(account);
        return [.. con.Rows("SELECT guid FROM items WHERE account_id = $a AND item_id = ? ORDER BY guid", item).Select(r => Convert.ToInt64(r[0]))];
    }

    [Fact]
    public void EveryHuntStartsWithTheFreeWaterBottleFullWhateverWasUsedBefore()
    {
        state = Open(BottleFacts);
        state.CreateAccount(A, "alpha");
        Launch(A);
        Assert.Equal("3", Stacks(A, 812));
        Use(A, Guids(A, 812)[0], 3);
        Assert.Equal("0", Stacks(A, 812));  // drunk empty during the hunt
        Launch(A);
        Assert.Equal("3", Stacks(A, 812));  // the next hunt has the 3 again
        Use(A, Guids(A, 812)[0], 1);
        Launch(A);
        Assert.Equal("3", Stacks(A, 812));
        using (var con = state.Store.Open(A))
            con.Exec("DELETE FROM items WHERE account_id = $a AND item_id = 812");
        Launch(A);
        Assert.Equal("3", Stacks(A, 812));  // no bottle at all: one is added
        var connect = Reply(state.ConnectReply(A))["inventory"]!["items"]!.AsArray();
        Assert.Equal(3L, connect.Where(i => (long)i!["item_id"]! == 812).Sum(i => (long)i!["units"]!));  // the refill is in the connect
    }

    [Fact]
    public void ABoughtWaterBottleIsKeptOnTopOfTheFreeOne()
    {
        state = Open(BottleFacts);
        state.CreateAccount(A, "alpha");
        Launch(A);  // the free bottle
        Assert.True(state.GrantItems(A, 812));  // bought: a second bottle
        Launch(A);
        Assert.Equal("3 3", Stacks(A, 812));
        var (free, bought) = (Guids(A, 812)[0], Guids(A, 812)[1]);
        Use(A, free, 3);
        Use(A, bought, 2);
        Launch(A);
        Assert.Equal("3 1", Stacks(A, 812));  // the free one full again, the bought one as it was left
        Use(A, free, 3);
        Launch(A);
        Assert.Equal("3 1", Stacks(A, 812));
    }
}
