using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>#1746: an empty ammunition box goes at the game's quantity-0 report while another box of it is kept; `admin empty-ammo` deletes the old ones. 801 is a consumable, 803 and 806 ammunition (10), 805 their weapon.</summary>
public class EmptyAmmoTests : StateTestBase
{
    static JsonObject Catalogue()
    {
        var app = APP;
        foreach (var (id, cat, units, fit) in new[] { (801, 4, """{"count": 3}""", "{}"), (803, 3, """{"count": 10}""", "{}"), (806, 3, """{"count": 10}""", "{}"), (805, 1, "null", """{"3": [{"id": 803}]}""") })
            app["items"]!.AsArray().Add(O($$"""
                {"id": {{id}}, "name": "Test Item {{id}}", "description": "", "define": "TEST_ITEM_{{id}}", "type": {{cat}}, "group": 13, "cat": {{cat}}, "client_type": {{cat}},
                 "image": "x", "variationname": null, "units": {{units}}, "fit": {{fit}}, "inventory": {"slots": [0, 1, 2, 8, 15], "capacity": 0, "weight": 1},
                 "price": 5, "silver_price": 100, "notbuyable": 0, "subcat": {"id": 0}, "hidden": 0}
                """));
        return app;
    }

    /// <summary>The account starts with the rows `guid item slot units`.</summary>
    State Make(params (long Guid, long Item, long Slot, long? Units)[] rows)
    {
        var connect = CONNECT;
        connect["inventory"]!["items"] = new JsonArray([.. rows.Select(r => (JsonNode)new JsonObject { ["item_id"] = r.Item, ["slot"] = r.Slot, ["guid"] = r.Guid.ToString(), ["metadata"] = new JsonObject(), ["units"] = r.Units })]);
        connect["inventory"]!["infos"] = JsonNode.Parse("""[{"item_id": 801, "units": 3}, {"item_id": 803, "units": 10}, {"item_id": 806, "units": 10}]""");
        return state = new State(Db, Py.DumpBytes(connect), BASE, ICON, Catalogue(), LOCALE, TEXTURES, offline: false, facts: Facts.Parse("""{"format": 1, "start": {"items": [], "free_items": [], "wallet": {"em": 1, "gm": 1}}}"""));
    }

    /// <summary>`guid:slot/units` of every row of the test's items.</summary>
    string All()
    {
        using var con = state.Store.Open(ME);
        return string.Join(" ", con.Rows("SELECT guid, slot, units FROM items WHERE account_id = $a AND item_id IN (801, 803, 806) ORDER BY guid").Select(r => $"{r[0]}:{r[1]}/{r[2]}"));
    }

    static JsonNode Use(long guid, int quantity) => O($$"""{"event": 6, "item": "{{guid}}", "parent_item": "", "quantity": {{quantity}}}""");

    static JsonNode Move(long from, long to, int quantity) => O($$"""{"event": 33, "item_from": "{{from}}", "quantity": {{quantity}}, "item_to": "{{to}}"}""");

    [Fact]
    public void ABoxShotEmptyIsSentAtZeroAtTheNextConnectAndGoesAtItsReport()
    {
        Make((1, 803, 0, 10), (2, 803, 8, 2));
        Hb(Use(2, 2));
        Assert.Equal("1:0/10 2:0/0", All());  // in the hunt the game still holds the record
        Assert.Equal("0", Items()["2"]!["units"]!.ToJsonString());  // what makes the game report it
        Hb(Use(2, 0));
        Assert.Equal("1:0/10", All());
    }

    [Fact]
    public void ABoxEmptiedByAMergeGoesAtItsReport()
    {
        Make((1, 803, 1, 4), (2, 803, 1, 5));
        Hb(Move(2, 1, 5));
        Assert.Equal("1:1/9 2:0/0", All());
        Assert.Equal("0", Items()["2"]!["units"]!.ToJsonString());
        Hb(Use(2, 0));
        Assert.Equal("1:1/9", All());
    }

    [Theory]
    [InlineData(new long[] { 1, 2, 3 })]
    [InlineData(new long[] { 3, 2, 1 })]
    public void OfEmptyBoxesWithoutAFullOneExactlyTheOldestStays(long[] order)
    {
        Make((1, 803, 0, 0), (2, 803, 1, 0), (3, 803, 8, 0), (4, 806, 0, 0), (5, 806, 0, 3), (6, 806, 0, 0));
        Hb([.. order.Select(g => Use(g, 0)), Use(4, 0), Use(6, 0)]);  // one connect's reports, in one heartbeat
        Assert.Equal("1:0/0 5:0/3", All());  // 803 keeps its proof; 806 has a box with rounds, so every empty one goes
        Hb(Use(1, 0), Use(5, 0));
        Assert.Equal("1:0/0 5:0/3", All());
    }

    [Fact]
    public void TheLastBoxIsKeptWithUnlimitedAmmunitionOffAndIsFilledWithItOn()
    {
        Make((1, 803, 0, 1));
        Hb(Use(1, 1));
        Hb(Use(1, 0));
        Assert.Equal("1:0/0", All());
        state.UnlimitedAmmo = true;
        state.NoteLaunch(ME, "start=100&reserve=2"u8.ToArray());
        Assert.Equal("1:0/10", All());
    }

    [Fact]
    public void LateMessagesForAnEmptiedOrDeletedBoxLoseNoRounds()
    {
        Make((1, 803, 1, 4), (2, 803, 1, 5), (3, 803, 8, 1));
        Hb(Use(3, 1), Use(3, 1));  // sent twice: never below 0, which the game would read as unlimited
        Assert.Equal("1:1/4 2:1/5 3:0/0", All());
        Hb(Move(2, 3, 5), Move(2, 3, 5));  // back into the emptied box, sent twice
        Assert.Equal("1:1/4 2:0/0 3:0/5", All());
        Hb(Use(2, 0));
        Assert.Equal("1:1/4 3:0/5", All());
        Hb(Use(2, 1), Use(2, 0), Use(2, -3), Move(2, 1, 2), Move(1, 2, 4));  // the deleted box: nothing moves, no rounds leave another box
        Assert.Equal("1:1/4 3:0/5", All());
    }

    [Fact]
    public void TheCommandLeavesTheBoxesOfAnAccountInAHunt()
    {
        Make((1, 803, 0, 10), (2, 803, 8, 3));
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, start_ts) VALUES ($a, 1)");
        Hb(Use(2, 3));
        Assert.Equal("""{"rows":0,"accounts":0,"openHunts":1,"items":[],"applied":true}""", Assert.Single(state.DeleteEmptyAmmo(apply: true, undo: TextWriter.Null)));
        Hb(Use(2, -3));  // the running game puts the rounds back
        Assert.Equal("1:0/10 2:0/3", All());
    }

    [Fact]
    public void TheCommandWaitsForAHuntClosedForSilenceThatALateHeartbeatStillReopens()
    {
        Make((1, 803, 0, 10), (2, 803, 8, 3));
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, start_ts, last_seen) VALUES ($a, 1, 2)");
        Hb(Use(2, 3));
        var silent = state.Clock() + 400;
        state.Clock = () => silent;
        state.CloseStaleHunts();
        Assert.Contains("\"openHunts\":1", Assert.Single(state.DeleteEmptyAmmo(apply: true, undo: TextWriter.Null)));
        Hb(Use(2, -3));  // the late heartbeat
        Assert.Equal("1:0/10 2:0/3", All());

        Hb(Use(2, 3));
        state.Clock = () => silent + 1;
        state.Disconnect(ME, "{}"u8.ToArray());  // the game ends the hunt itself, after its last heartbeat: nothing reopens it
        state.Clock = () => silent + 8000;
        state.DeleteEmptyAmmo(apply: true, undo: TextWriter.Null);
        Assert.Equal("1:0/10", All());
    }

    [Fact]
    public void AReportDeletesNothingWhileAnotherRunOfTheAccountIsLive()
    {
        Make((1, 803, 0, 10), (2, 803, 8, 3));
        var now = state.Clock();
        state.Clock = () => now;
        Store.Credential Run(string launch) => Store.Credential.OfToken(state.Store.CreateToken(ME, launch: launch));
        var (a, b) = (Run("a"), Run("b"));
        void Beat(Store.Credential run, params JsonNode[] events) =>
            state.HeartbeatReply(ME, Encoding.UTF8.GetBytes(new JsonObject { ["events"] = new JsonArray(events) }.ToJsonString()), under: run);
        state.Guard.GameUse(ME, "a");  // as each authenticated request of a run does
        state.Guard.GameUse(ME, "b");
        Beat(b, Use(2, 3));
        Beat(b, Use(2, 0));
        Assert.Equal("1:0/10 2:0/0", All());
        Beat(a, Use(2, -3));  // A still holds the box
        Assert.Equal("1:0/10 2:0/3", All());

        Beat(a, Use(2, 3));
        now += State.HEARTBEAT_TIMEOUT;  // B is long quiet: a normal single run
        state.Guard.GameUse(ME, "a");
        Beat(a, Use(2, 0));
        Assert.Equal("1:0/10", All());
    }

    [Theory]  // any stored sign of a game run in the last hour keeps the account out of the command
    [InlineData("INSERT INTO expeditions (account_id, start_ts, last_seen, end_ts) VALUES ($a, 1, 2, ?)", true)]  // closed lately, by a disconnect
    [InlineData("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 6, '{}', ?)", true)]
    [InlineData("INSERT INTO expeditions (account_id, start_ts, last_seen, end_ts) VALUES ($a, 1, 2, ? - 7200)", false)]
    public void TheCommandSkipsAnAccountThatPlayedLately(string sign, bool skipped)
    {
        Make((1, 803, 0, 10), (2, 803, 8, 0));
        using (var con = state.Store.Open(ME))
            con.Exec(sign, state.Clock());
        state.DeleteEmptyAmmo(apply: true, undo: TextWriter.Null);
        Assert.Equal(skipped ? "1:0/10 2:8/0" : "1:0/10", All());
    }

    [Theory]  // a hunt closed for silence: the downtime or the suspended game it survives is 7 days, a chosen limit
    [InlineData(7 * 86400 - 60, "1:0/10 2:0/3")]
    [InlineData(7 * 86400 + 60, "1:0/10")]
    public void TheCommandLeavesAHuntCutByALongDowntimeThatItsGameCanStillReopen(int down, string after)
    {
        Make((1, 803, 0, 10), (2, 803, 8, 3));
        var start = state.Clock();
        var now = start;
        state.Clock = () => now;
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO expeditions (account_id, start_ts, last_seen) VALUES ($a, ?, ?)", start, start);
        Hb(Use(2, 3));
        now = start + down;  // the server was down; after its start the timer closes the hunt at its last heartbeat
        state.CloseStaleHunts();
        state.DeleteEmptyAmmo(apply: true, undo: TextWriter.Null);
        Hb(Use(2, -3));  // the game wakes
        Assert.Equal(after, All());
    }

    [Theory]  // ammunition stops at 0 whatever the other game runs of the account do
    [InlineData(false)]
    [InlineData(true)]
    public void AUseOfMoreThanABoxHoldsStopsAtZeroWhileAnotherRunMayHoldIt(bool secondRun)
    {
        Make((1, 803, 0, 10), (2, 803, 8, 3));
        if (secondRun)
            state.Guard.GameUse(ME, "b");
        else
            state.MarkReady();  // the server has just started: it cannot tell
        Hb(Use(2, 5));
        Assert.Equal("1:0/10 2:0/0", All());
        Hb(Use(2, 0));
        Assert.Equal("1:0/10 2:0/0", All());  // kept
    }

    [Theory]  // a restore and a claim put back only the boxes bought here: the box that stays as proof is one of them
    [InlineData(false)]
    [InlineData(true)]
    public void TheEmptyBoxThatStaysIsABoughtOne(bool command)
    {
        Make((1, 803, 0, 0), (2, 803, 0, 0), (3, 803, 0, 0), (4, 806, 0, 3), (5, 806, 0, 0), (6, 806, 0, 0));
        using (var con = state.Store.Open(ME))
            foreach (var (guid, item) in new[] { (2, 803), (3, 803), (5, 806) })
                con.Exec("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts) VALUES ($a, ?, ?, 'gm', 100, 5)", guid, item);
        if (command)
            state.DeleteEmptyAmmo(apply: true, undo: TextWriter.Null);
        else
            Hb(Use(1, 0), Use(2, 0), Use(3, 0), Use(5, 0), Use(6, 0));
        Assert.Equal("2:0/0 4:0/3 5:0/0", All());  // 806: only the unbought box has rounds, so the bought empty one stays beside it
        var zip = TestZip.Own().Replace("Inventory_dict.json", "{}").Write(tmp);
        Restorer.Import(state, zip, ME, tmp);
        using var after = state.Store.Open(ME);
        Assert.Equal(["803", "806"], after.Rows("SELECT item_id FROM items WHERE account_id = $a AND item_id IN (803, 806) ORDER BY item_id").Select(r => $"{r[0]}"));
    }

    [Fact]
    public void TheCommandDeletesOnlySpareEmptyBoxesAndItsUndoRecordGivesThemBack()
    {
        Make((1, 803, 0, 10), (2, 803, 1, 0), (3, 803, 8, 0), (4, 806, 0, 0), (5, 806, 0, 0), (6, 801, 0, 0), (7, 801, 0, 3), (8, 805, 2, null));
        using (var con = state.Store.Open(ME))
            con.Exec("INSERT INTO purchases (account_id, guid, item_id, currency, paid, ts) VALUES ($a, 1, 803, 'gm', 100, 5), ($a, 2, 803, 'gm', 100, 5)");
        var (before, payments) = (All(), "1 803 gm 100 5 0 2 803 gm 100 5 0");
        string Payments()
        {
            using var con = state.Store.Open(ME);
            return string.Join(" ", con.Rows("SELECT guid, item_id, currency, paid, ts, restored FROM purchases WHERE account_id = $a").Select(r => string.Join(" ", r)));
        }
        var total = """{"rows":3,"accounts":1,"openHunts":0,"items":[{"item":803,"name":"Test Item 803","rows":2},{"item":806,"name":"Test Item 806","rows":1}],"applied":false}""";
        var dry = state.DeleteEmptyAmmo(apply: false);
        Assert.Equal((4, total), (dry.Count, dry[^1]));
        Assert.Equal((before, payments), (All(), Payments()));

        var undo = new StringWriter();
        var applied = state.DeleteEmptyAmmo(apply: true, undo: undo);
        Assert.Equal("1:0/10 4:0/0 6:0/0 7:0/3", All());  // 4 is the proof of 806; the consumable is not this command's
        Assert.Equal("1 803 gm 100 5 0", Payments());
        var record = undo.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(applied.SkipLast(1), record);
        Assert.Single(state.DeleteEmptyAmmo(apply: true, undo: TextWriter.Null));  // a second run finds nothing

        Assert.Equal("""{"restored":3,"skipped":0,"applied":false}""", state.RestoreEmptyAmmo(record, apply: false));
        Assert.Equal("1:0/10 4:0/0 6:0/0 7:0/3", All());
        Assert.Equal("""{"restored":3,"skipped":0,"applied":true}""", state.RestoreEmptyAmmo(record, apply: true));
        Assert.Equal((before, payments), (All(), Payments()));
        Assert.Equal("""{"restored":0,"skipped":3,"applied":true}""", state.RestoreEmptyAmmo(record, apply: true));
    }
}
