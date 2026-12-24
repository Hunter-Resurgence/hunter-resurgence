using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

public partial class MpHarvestTests
{
    [Fact]
    public async Task TheTrophyShotOfAShadowedHuntIsInNobodyElsesGalleryAndItsOwnersIsUnchanged()
    {
        const long Third = 999;  // any other viewer
        Steams();
        var seam = Service("enforce");
        Game(GUEST);
        Beat(HOST, Shot(470));
        Beat(HOST, Skinned(470, seed: 9));

        long Photo(long? kill, long? taker, double ts)
        {
            using var con = state.Store.Open(HOST);
            var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, kill_id, taker, ts) VALUES ($a, '', 2, ?, ?, ?)", kill, taker, ts);
            con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", $"{id}-2.jpg", id);
            return id;
        }
        long killed;
        using (var con = state.Store.Open(HOST))
            killed = (long)con.Scalar("SELECT MAX(kill_id) FROM harvests WHERE account_id = $a")!;
        var (mine, taken, plain) = (Photo(killed, null, 1), Photo(killed, GUEST, 2), Photo(null, null, 3));

        string Tab(long account, long viewer) => state.PublicGallery(account, 1, "https://web.test", viewer).ToJsonString();
        long[] Ids(long account, long viewer) => [.. state.PublicGallery(account, 1, "https://web.test", viewer)["rows"]!.AsArray().Select(r => (long)r!["id"]!)];
        var hostUser = Py.Str(state.Store.AccountJson(HOST)["user_id"]);
        JsonNode List(long caller) => JsonNode.Parse(state.GalleryListReply(caller, Encoding.UTF8.GetBytes($"user_id={hostUser}")))!;
        (string, string, string, string) Own() => (Tab(HOST, HOST), Tab(GUEST, GUEST), List(HOST).ToJsonString(), Tab(GUEST, HOST));

        var (own, others) = (Own(), Tab(HOST, Third));
        Assert.Equal([plain, taken, mine], Ids(HOST, Third));
        Assert.Equal([taken], Ids(GUEST, Third));

        var (host, hunt) = (Refs.Player(HostSteam), HuntOf(HOST));
        await seam.Deliver(service, Decided.Shadow(host, hunt, 1, Next()));
        Assert.Equal(own, Own());  // the picture's owner, and the taker in his own gallery, see what they saw
        foreach (var viewer in (long[])[Third, GUEST])
        {
            Assert.Equal([plain], Ids(HOST, viewer));
            Assert.Equal(1, (int)state.PublicGallery(HOST, 1, "https://web.test", viewer)["total"]!);
        }
        Assert.Equal(1, (int)List(GUEST)["total"]!);
        Assert.Equal(plain, (long)List(GUEST)["photos"]!.AsArray().Single()!["id"]!);
        Assert.Empty(Ids(GUEST, Third));  // nor in the gallery of the member whose game took the shot

        await seam.Deliver(service, Decided.Shadow(host, hunt, 0, Next()));
        Assert.Equal(others, Tab(HOST, Third));
    }
}
