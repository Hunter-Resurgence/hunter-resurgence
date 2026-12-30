using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A weapon goes only into the lodge and the slots of its own list; every other item goes where it is put.</summary>
public class WeaponSlotTests : StateTestBase
{
    const long OWNER = 8;
    const long Rifle = 900, Handgun = 901, CrossbowPistol = 902, NoList = 903, Gear = 904, Unknown = 999;
    static readonly long[] TwoSlots = [0, 1, 2, 3, 32, 45], ThreeSlots = [0, 1, 2, 3, 4, 32, 45];
    static readonly (long Item, long[] Slots)[] Weapons = [(Rifle, TwoSlots), (Handgun, ThreeSlots), (CrossbowPistol, ThreeSlots)];

    public WeaponSlotTests()
    {
        var app = APP;
        var items = app["items"]!.AsArray();
        foreach (var (id, slots) in Weapons)
            items.Add(O($$$"""{"id": {{{id}}}, "name": "Test Weapon {{{id}}}", "cat": 1, "ownMultiple": false, "inventory": {"slots": [{{{string.Join(", ", slots)}}}]}}"""));
        items.Add(O($$"""{"id": {{NoList}}, "name": "Test Weapon Without A List", "cat": 1}"""));
        items.Add(O($$$"""{"id": {{{Gear}}}, "name": "Test Gear", "cat": 4, "inventory": {"slots": [0, 1, 11]}}"""));
        foreach (var item in items)  // a restore builds the definition of every item it counts: these two it must have
            (item!["inventory"], item["fit"]) = (item["inventory"]?.DeepClone() ?? new JsonObject(), item["fit"]?.DeepClone() ?? new JsonObject());
        state = new(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(OWNER, "owner");
        using var con = state.Store.Open(OWNER);
        foreach (var item in new[] { Rifle, Handgun, CrossbowPistol, NoList, Gear, Unknown })
            PlayerRows.AddItem(con, item + 1000, item, 0, null, new JsonObject());  // one copy of each, its guid 1000 above its number
        con.Exec("INSERT INTO loadouts (account_id, name, color, entries) VALUES ($a, 'Mine', 0, '[]')");
    }

    static string Entry(long slot, long item) => $$"""{"slot_id": {{slot}}, "item_id": {{item}}}""";

    long LoadoutId()
    {
        using var con = state.Store.Open(OWNER);
        return Convert.ToInt64(con.Scalar("SELECT id FROM loadouts WHERE account_id = $a"));
    }

    /// <summary>The slot of the test's copy of each item.</summary>
    long[] SlotsOf(params long[] items)
    {
        using var con = state.Store.Open(OWNER);
        return [.. items.Select(i => Convert.ToInt64(con.Scalar("SELECT slot FROM items WHERE account_id = $a AND guid = ?", i + 1000)))];
    }

    /// <summary>A save of these entries: the stored ones, as (slot, item).</summary>
    (long, long)[] Save(params string[] entries)
    {
        var (status, body) = state.SaveLoadout(OWNER, LoadoutId(), Encoding.UTF8.GetBytes($$"""{"name": "My hunt", "color": 3, "items": [{{string.Join(", ", entries)}}]}"""));
        Assert.Equal(200, status);
        return [.. Reply(body)["items"]!.AsArray().Select(e => ((long)e!["slot_id"]!, (long)e["item_id"]!))];
    }

    /// <summary>A launch with a loadout stored with these entries, as one stored before the rule.</summary>
    void Launch(params string[] entries)
    {
        var id = LoadoutId();
        using (var con = state.Store.Open(OWNER))
            con.Exec("UPDATE loadouts SET entries = ? WHERE account_id = $a AND id = ?", $"[{string.Join(", ", entries)}]", id);
        state.NoteLaunch(OWNER, Encoding.ASCII.GetBytes($"start=100&reserve=2&loadout_id={id}"));
    }

    void InventorySave(params (long Item, long Slot)[] moves) => state.MoveMultiple2Reply(OWNER, Encoding.ASCII.GetBytes("mapping=" + Uri.EscapeDataString(
        $"[{string.Join(", ", moves.Select(m => $$"""{"item_guid": {{m.Item + 1000}}, "slot_id": {{m.Slot}}}"""))}]")));

    [Fact]
    public void ASavedLoadoutLeavesOutAWeaponInASlotItDoesNotFit()
    {
        var own = Weapons.SelectMany(w => w.Slots.Where(s => s > 0).Select(s => (Slot: s, w.Item))).ToArray();
        var others = new[] { (Slot: 4L, Item: NoList), (Slot: 18L, Item: NoList), (Slot: 2L, Item: Gear), (Slot: 4L, Item: Unknown) };
        var kept = own.Concat(others).ToArray();
        string[] refused = [Entry(4, Rifle), Entry(8, Handgun), Entry(11, CrossbowPistol)];
        (long, long)[] stored = [];
        var line = ConsoleLines(() => stored = Save([.. refused, .. kept.Select(e => Entry(e.Slot, e.Item))])).Single();
        Assert.Equal(kept, stored);
        Assert.EndsWith(" skipped 3 (slot 4: slot, slot 8: slot, slot 11: slot)", line);
    }

    [Fact]
    public void ALaunchSkipsAStoredWeaponInASlotItDoesNotFit()
    {
        // the refused entry takes no copy: the later one for the same weapon still gets it
        Launch(Entry(4, Rifle), Entry(2, Rifle), Entry(11, Handgun), Entry(5, Gear), Entry(6, Unknown), Entry(7, NoList));
        Assert.Equal([2L, 0, 5, 6, 7], SlotsOf(Rifle, Handgun, Gear, Unknown, NoList));
        foreach (var (item, slots) in Weapons)
            foreach (var slot in slots.Where(s => s > 0))
            {
                Launch(Entry(slot, item));
                Assert.Equal([slot], SlotsOf(item));
            }
    }

    [Fact]
    public void AnInventorySavePutsAWeaponInASlotItDoesNotFitInTheLodge()
    {
        foreach (var (item, slots) in Weapons)
            foreach (var slot in slots)
            {
                InventorySave((item, slot));
                Assert.Equal([slot], SlotsOf(item));
            }
        InventorySave((Rifle, 2), (Handgun, 4), (CrossbowPistol, 0));
        // a swap: the rifle does not fit the handgun's slot, and the handgun takes the rifle's
        InventorySave((Rifle, 4), (Handgun, 2));
        Assert.Equal([0L, 2], SlotsOf(Rifle, Handgun));
        InventorySave((Gear, 4), (Unknown, 8), (NoList, 11));
        Assert.Equal([4L, 8, 11], SlotsOf(Gear, Unknown, NoList));
    }

    [Fact]
    public void ARequestSaysOneLineForTheWeaponsItPutInTheLodge()
    {
        static string Line(long count, long slot, long item) => $"weapons parked in the lodge: account {OWNER} count {count} first slot {slot} item {item}";
        foreach (var send in new Action<(long, long)[]>[] { InventorySave, Move })
        {
            Assert.Equal([Line(1, 8, Rifle)], Parked(() => send([(Rifle, 8), (Rifle, 8), (Rifle, 11)])));
            Assert.Equal([Line(2, 11, Handgun)], Parked(() => send([(Handgun, 11), (Gear, 11), (Rifle, 4), (Handgun, 11)])));
            Assert.Empty(Parked(() => send([(Rifle, 2)])));
        }
    }

    string[] Parked(Action act) => [.. ConsoleLines(act, mayBeEmpty: true).Where(l => l.Contains("parked in the lodge"))];

    /// <summary>The rifle and the gear as placed in the world.</summary>
    void Place(params long[] items)
    {
        using var con = state.Store.Open(OWNER);
        foreach (var item in items)
            con.Exec("UPDATE items SET slot = 23, metadata = ? WHERE account_id = $a AND guid = ?", $$$"""{"{{{State.POSITION}}}": {"x": 1}, "{{{State.DIRECTION}}}": {"x": 0}, "{{{State.RESERVE}}}": 2, "kept": 1}""", item + 1000);
    }

    string Metadata(long item)
    {
        using var con = state.Store.Open(OWNER);
        return (string)con.Scalar("SELECT metadata FROM items WHERE account_id = $a AND guid = ?", item + 1000)!;
    }

    [Fact]
    public void AWeaponPutInTheLodgeIsNotPlacedThereAnyMore()
    {
        foreach (var send in new Action<(long, long)[]>[] { InventorySave, Move })
        {
            Place(Rifle, Gear);
            var placed = Metadata(Gear);
            send([(Rifle, 23), (Gear, 23)]);
            Assert.Equal([0L, 23], SlotsOf(Rifle, Gear));
            Assert.Equal("{\"kept\":1}", Metadata(Rifle).Replace(" ", ""));
            Assert.Equal(placed.Replace(" ", ""), Metadata(Gear).Replace(" ", ""));
        }
    }

    [Fact]
    public void ARestoredWeaponThatComesBackInTheLodgeIsNotPlaced()
    {
        static string Copy(long item, long guid) => $$$"""
            "{{{item}}}": [{"id": {{{guid}}}, "slot": 23, "units": null, "metadata": {}, "location": {"pos": {"x": 1, "y": 2, "z": 3}, "dir": {"x": 0, "y": 0, "z": 1}, "reserve": 2}}]
            """;
        var zip = TestZip.Own().Replace("Inventory_dict.json", $"{{{Copy(CrossbowPistol, 60)}, {Copy(Gear, 40)}}}");
        var result = Restorer.Import(state, zip.Write(tmp), null, tmp);
        using var con = state.Store.Open(result.Account);
        string Row(long guid) => (string)con.Scalar("SELECT slot || ' ' || (json_extract(metadata, '$.' || ?) IS NOT NULL) || (json_extract(metadata, '$.' || ?) IS NOT NULL) || (json_extract(metadata, '$.' || ?) IS NOT NULL) FROM items WHERE account_id = $a AND guid = ?",
            State.POSITION, State.DIRECTION, State.RESERVE, guid)!;
        Assert.Equal("0 000", Row(60));
        Assert.Equal("23 111", Row(40));
    }

    [Fact]
    public void ARestoreOfMoreCopiesThanOneMayOwnKeepsTheOneInASlotItFits()
    {
        var zip = TestZip.Own().Replace("Inventory_dict.json", $$"""
            {"{{Rifle}}": [{"id": 10, "slot": 4, "units": null, "metadata": {}, "location": null},
                     {"id": 11, "slot": 2, "units": null, "metadata": {}, "location": null}]}
            """);
        var result = Restorer.Import(state, zip.Write(tmp), null, tmp);
        using var con = state.Store.Open(result.Account);
        Assert.Equal(["11:2"], con.Rows("SELECT guid, slot FROM items WHERE account_id = $a AND item_id = ?", Rifle).Select(r => $"{r[0]}:{r[1]}"));
    }

    /// <summary>The game's moves of one heartbeat.</summary>
    void Move(params (long Item, long Slot)[] moves) =>
        state.HeartbeatReply(OWNER, Events([.. moves.Select(m => JsonNode.Parse($$"""{"event": 8, "item": {{m.Item + 1000}}, "slot": {{m.Slot}}}""")!)]));

    [Fact]
    public void AMoveFromTheGamePutsAWeaponInASlotItDoesNotFitInTheLodge()
    {
        foreach (var (item, slots) in Weapons)
            foreach (var slot in slots)
            {
                Move((item, slot));
                Assert.Equal([slot], SlotsOf(item));
            }
        // two moves that swap, in either order: the refused weapon is not left in the slot the other one takes
        foreach (var rifleFirst in new[] { true, false })
        {
            Move((Rifle, 2), (Handgun, 4));
            (long, long)[] swap = [(Rifle, 4), (Handgun, 2)];
            Move(rifleFirst ? swap : [.. swap.Reverse()]);
            Assert.Equal([0L, 2], SlotsOf(Rifle, Handgun));
        }
        Move((Gear, 4), (Unknown, 8), (NoList, 11));
        Assert.Equal([4L, 8, 11], SlotsOf(Gear, Unknown, NoList));
    }

    [Fact]
    public void ARestorePutsAWeaponInASlotItDoesNotFitInTheLodge()
    {
        static string Copy(long item, long guid, long slot) => $$"""
            "{{item}}": [{"id": {{guid}}, "slot": {{slot}}, "units": null, "metadata": {}, "location": null}]
            """;
        // a weapon whose slot fits keeps it, whatever the numbers; the others come back in the lodge
        var zip = TestZip.Own().Replace("Inventory_dict.json",
            $"{{{Copy(Rifle, 30, 4)}, {Copy(Handgun, 20, 4)}, {Copy(Gear, 40, 2)}, {Copy(Unknown, 50, 8)}, {Copy(CrossbowPistol, 60, 11)}}}");
        const string expected = "20:4 30:0 40:2 50:8 60:0";
        foreach (var run in new[] { "first.zip", "again.zip" })
        {
            var result = Restorer.Import(state, zip.Write(tmp, run), null, tmp);
            using var con = state.Store.Open(result.Account);
            Assert.Equal(expected, string.Join(" ", con.Rows("SELECT guid, slot FROM items WHERE account_id = $a AND guid IN (20, 30, 40, 50, 60) ORDER BY guid").Select(r => $"{r[0]}:{r[1]}")));
            Assert.Contains("put in the lodge: 2", result.Report);
        }
    }
}
