using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Duck callers stored on the lanyard's slots (35 to 39) reach the game in the backpack; the stored rows stay (#1752).</summary>
public class LanyardSlotTests : StateTestBase
{
    [Fact]
    public void OnlyTheConnectReplyListsLanyardCallersInTheBackpack()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES);
        // (item, stored slot, slot the game gets): the five callers on the lanyard; callers in the backpack and a small-item slot; other items on 35 to 39
        (long Item, long Stored, long Sent)[] items =
        [
            (779, 35, 1), (234, 36, 1), (549, 37, 1), (235, 38, 1), (569, 39, 1),
            (779, 1, 1), (234, 11, 11), (549, 0, 0), (19, 35, 35), (19, 39, 39),
        ];
        using (var con = state.Store.Open(ME))
            for (var i = 0; i < items.Length; i++)
                con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, ?, ?, ?, '{}')", 900 + i, items[i].Item, items[i].Stored);
        static IEnumerable<(long, long)> Slots(JsonArray rows, string guid) =>
            rows.Select(r => (Guid: long.Parse(r![guid]!.ToString()), Slot: (long)r["slot"]!)).Where(r => r.Guid >= 900).OrderBy(r => r.Guid);
        var stored = items.Select((x, i) => (900L + i, x.Stored)).ToArray();

        Assert.Equal(items.Select((x, i) => (900L + i, x.Sent)), Slots(Reply(state.ConnectReply(ME))["inventory"]!["items"]!.AsArray(), "guid"));

        Assert.Equal(stored, Slots(state.Inventory(ME), "guid"));
        Assert.Equal(stored, Slots(state.WebInventory(ME)["items"]!.AsArray(), "guid"));
    }
}
