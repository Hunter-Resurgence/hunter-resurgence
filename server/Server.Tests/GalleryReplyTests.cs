using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A profile page's gallery reply says neither when a picture was taken nor where on the map, to anyone. The players and pictures are invented.</summary>
public class GalleryReplyTests : StateTestBase, IAsyncLifetime
{
    const long Owner = 8, Other = 9;
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.CreateAccount(Owner, "second");
        state.CreateAccount(Other, "third");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override async ValueTask StopServersAsync() => await server.DisposeAsync();

    [Theory]
    [InlineData(Owner)]
    [InlineData(Other)]
    public async Task ARowHasNoTimeNoPositionAndNoSwitchAndAnImportedOneKeepsItsFileDate(long viewer)
    {
        long photo, imported;
        using (var con = state.Store.Open(Owner))
        {
            photo = con.Insert("INSERT INTO photos (account_id, hash, photo_type, kill_id, ts) VALUES ($a, 1, 2, 701, 1796133780.0)");
            con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", state.PhotoName(Owner, photo, "2"), photo);
            con.Exec("""INSERT INTO events (account_id, event, body, ts) VALUES ($a, 4, '{"event":4,"hash":1}', 1796133780.0)""");  // the upload's request: what says when it was taken
            imported = con.Insert("""INSERT INTO photos (account_id, photo_type, saved, ts) VALUES ($a, 2, '{"imported":true,"animal":"Test Deer","reserve":"Test Reserve","date":"2026-11-29 21:11"}', 1795986660.0)""");
            con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", state.PhotoName(Owner, imported, "2"), imported);
            con.Exec("""INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, 701, 1, 1, '{"player_x":1200,"player_y":3,"player_z":-450}')""");
        }
        var cookie = ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(viewer, TimeSpan.FromHours(1))}");

        var reply = await server.SendAsync("GET", "web.test", "/hunters/second/gallery", [cookie]);

        var rows = JsonNode.Parse(reply.Body)!["rows"]!.AsArray();
        JsonObject Row(long id) => rows.Single(r => (long)r!["id"]! == id)!.AsObject();
        foreach (var id in new[] { photo, imported })
            foreach (var key in new[] { "taken", "x", "y", "detailsShared" })
                Assert.False(Row(id).ContainsKey(key), key);
        Assert.False(Row(photo).ContainsKey("date"));
        Assert.Equal(("Test Reserve", "2026-11-29 21:11"), ((string?)Row(imported)["reserve"], (string?)Row(imported)["date"]));
        Assert.DoesNotContain("1796133780", Encoding.UTF8.GetString(reply.Body));
    }
}
