using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Spec #244 end to end, over HTTP: a player restores a made-up backup (upload, then the operator's approve), launches, connects,
/// hunts and harvests an animal, disconnects; the new kill then shows in the hunterscore, the statistics, the trophies and the hunt history,
/// on the game's replies and on the website's `/hunters/&lt;handle&gt;` reads, for the player's own user id and read by a second account.
/// In the game another player's trophies are the ones mounted in their lodges: the harvest is mounted and read by the second account.</summary>
public class EndToEndTests : StateTestBase, IAsyncLifetime
{
    const string Steam = "76561190000000000";  // the one TestZip.Own claims
    const long Restored = 1001;  // the user id and handle in that zip
    const string Handle = "sample";
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };
    static readonly (string, string)[] FormHeader = [("Content-Type", "application/x-www-form-urlencoded")];

    // species 1 and weapon item 5: one kill with each is worth 1 + 1
    static readonly Facts Ranks = Fixtures.FactsNotJudgingAmmo("""
        {"format": 1, "ranks": {"cap": 1000, "rows": [
          {"id": 1, "title": "One", "category": "animal", "species": 1},
          {"id": 3, "title": "Five", "category": "weapon", "items": [5]}]}}
        """);

    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: Ranks);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>An account the way the first sign-in makes it: its id, its cookie and a game token.</summary>
    (long Id, string Cookie, string Token) SignedIn(string handle, string steam)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, steam);
        return (id, state.Store.CreateWebSession(id, TimeSpan.FromDays(1)), state.Store.CreateToken(id, TimeSpan.FromHours(1)));
    }

    /// <summary>The website server's read of the restored player's area, with the viewer's cookie (the area is public).</summary>
    async Task<JsonNode> Hunters(string area, string cookie) =>
        JsonNode.Parse((await server.SendAsync("GET", "web.test", $"/hunters/{Handle}{area}", [("Cookie", "hr_session=" + cookie)])).Body)!;

    /// <summary>A form call on the game's web API, as the viewer.</summary>
    async Task<JsonNode> Api(string path, string token, string form) =>
        JsonNode.Parse((await server.SendAsync("POST", "api.test", path, FormHeader, Encoding.ASCII.GetBytes($"oauth_access_token={token}&{form}"))).Body)!;

    Task<Reply> Game(string path, string token, byte[] body) => server.SendAsync("POST", "gameserver.test", path, [("X-Hun-Session", token)], body);

    /// <summary>`/game/user/trophies`: the caller's own list.</summary>
    async Task<JsonArray> OwnTrophies(string token) =>
        JsonNode.Parse((await server.SendAsync("GET", "apiv2.test", "/game/user/trophies", [("Authorization", "Bearer " + token)])).Body)!.AsArray();

    [Fact]
    public async Task TestAKillOfARestoredPlayerShowsEverywhereForTheOwnerAndForAnotherPlayer()
    {
        var (player, cookie, token) = SignedIn("player", Steam);
        var (other, otherCookie, otherToken) = SignedIn("second", "76561190000000002");

        // restore: upload, then the operator approves; the account is the backup's now, its token and cookie stay
        var zip = TestZip.Own().Hunts().Reply("game_user_trophies.json", "/game/user/trophies",
            """[{"id": 50, "species": 1, "hidden": false, "timestamp": 1600000000, "weight": 41000}]""");
        var upload = await server.SendAsync("POST", "web.test", "/account/restore",
            [("Content-Type", "application/zip"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", "hr_session=" + cookie)], File.ReadAllBytes(zip.Write(tmp)));
        Assert.Equal((200, "review"), (upload.Status, (string)JsonNode.Parse(upload.Body)!["status"]!));
        using (var con = state.Store.Open(player))
            Assert.Equal("restored", new Uploads(state, tmp).Approve((long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!).Kind);
        Assert.Equal(Restored, state.Store.ResolveToken(token));
        Eq("0", (await Hunters("", otherCookie))["hunterscore"]);  // the backup's statistics hold no kill of the hunterscore's rows

        // play: launch, connect, harvest a deer with the rifle, disconnect
        var launch = await server.SendAsync("POST", "api.test", Replay.LAUNCH_START, FormHeader,
            Encoding.ASCII.GetBytes($"start=101&reserve=2&loctype=LODGE&oauth_access_token={token}"));
        Assert.Equal("state", launch.Source);
        Assert.Equal("state", (await Game(Replay.CONNECT, token, "{}"u8.ToArray())).Source);
        Assert.Equal("state", (await Game(Replay.HEARTBEAT, token, Events(AccountIsolationTests.Harvest(81, 72270)))).Source);
        Eq("""{"err": 0}""", JsonNode.Parse((await Game(Replay.DISCONNECT, token, """{"distance_travelled": 466}"""u8.ToArray())).Body));

        // read by the player and by a second account: another player's view of the same profile
        foreach (var (viewer, viewerToken) in new[] { (cookie, token), (otherCookie, otherToken) })
        {
            // the hunterscore: the species row and the weapon row
            Eq("2", (await Hunters("", viewer))["hunterscore"]);

            // the statistics: the backup's base and the new kill on top
            var total = (await Api(Replay.STATISTICS_TOTAL, viewerToken, $"user_id={Restored}"))["data"]!;
            Eq("""[2, 1, 1]""", T(total["animal"]!["5"]!["kills"], total["animal"]!["1"]!["kills"], total["weapon"]!["5"]!["10"]!["kills"]));
            var animals = (await Hunters("/statistics", viewer))["animals"]!.AsArray();
            Assert.Equal(1L, (long)animals.Single(a => (string)a!["name"]! == "Test Deer (Typical)")!["harvested"]!);

            // the hunt history: the hunt made here ahead of the three the backup saved
            var list = await Api(Replay.EXPEDITION_LIST, viewerToken, $"user_id={Restored}&offset=0&limit=10");
            Eq("""[4, 1, 9003]""", T(list["total"], list["expeditions"]![0]!["kills"], list["expeditions"]![1]!["id"]));
            var hunts = await Hunters("/hunts", viewer);
            Eq("""[4, 1, 9003]""", T(hunts["total"], hunts["rows"]![0]!["kills"], hunts["rows"]![1]!["id"]));

            // the trophies of the profile page: the zip's one Trophy/list row (a name-less one), not the kills
            var trophies = await Hunters("/trophies", viewer);
            Eq("""[1, "", "2020-09-13", null]""", T(trophies["total"], trophies["rows"]![0]!["name"], trophies["rows"]![0]!["date"], trophies["rows"]![0]!["image"]));
        }

        // the game's read of a player's hunterscore by handle, with another player's token
        var user = await server.SendAsync("POST", "api.test", Replay.PUBLIC_USER, [.. FormHeader, ("Authorization", "Bearer " + otherToken)], Encoding.ASCII.GetBytes($"hostname={Handle}"));
        Eq("2", JsonNode.Parse(user.Body)!["hunterscore"]);

        // the game's own trophy list is the caller's: the player's restored one, then the kill once it is taxidermized in the harvest window (the second account has none; Trophy/list rows are of their own kind: the restored ones)
        Eq("[50]", new JsonArray([.. (await OwnTrophies(token)).Select(t => t!["id"]!.DeepClone())]));
        Assert.Equal(200, (await server.SendAsync("POST", "game_web.test", "/v1/harvest/51/taxidermize", [("Content-Type", "application/json"), ("Authorization", "Bearer " + token)],
            """{"currency": "gold"}"""u8.ToArray())).Status);
        Eq("[51, 50]", new JsonArray([.. (await OwnTrophies(token)).Select(t => t!["id"]!.DeepClone())]));
        Assert.Empty(await OwnTrophies(otherToken));

        // another player's trophies in the game are the ones mounted in the player's lodges: the harvest goes in a slot of the restored lodge
        Assert.Equal(200, (await server.SendAsync("PUT", "apiv2.test", "/game/user/lodges/61", [("Content-Type", "text/plain"), ("Authorization", "Bearer " + token)],
            """{"animal_slots": [{"slot_id": 0, "trophy_id": 51, "pose_id": 1, "rotation": 0, "base_texture": "", "is_skull": false}]}"""u8.ToArray())).Status);
        state.Store.AddFriend(Restored, other);  // another player's lodges are read by his friends (a board alone is not enough, #1340)
        state.Store.AddFriend(other, Restored);
        var lodge = JsonNode.Parse((await server.SendAsync("GET", "apiv2.test", $"/game/user/{Restored}/lodges", [("Authorization", "Bearer " + otherToken)])).Body)![0]!;
        Eq("""[61, 51, 1]""", T(lodge["id"], lodge["animal_slots"]![0]!["trophy_details"]!["id"], lodge["animal_slots"]![0]!["trophy_details"]!["species"]));
    }
}
