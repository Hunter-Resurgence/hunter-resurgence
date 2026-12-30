using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A tutorial's items have numbers that the account's have too, so no move of a tutorial's game may be written, through the server's own requests.</summary>
public class TutorialItemTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const string Api = "api.test", Gs = "gameserver.test";
    const long Player = 11;
    const string Hunt = "reserve=2&lodge=101&loadout=0";
    /// <summary>The two items of the account, `number:slot`, as they are and with the first one moved to the lodge.</summary>
    const string Untouched = "1:2 2:9", Moved = "1:0 2:9";
    const string MoveEvent = """{"events": [{"event": 8, "item": "1", "slot": 0}]}""";

    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        await Start();
        state.CreateAccount(Player, "player");
        using var con = state.Store.Open(Player);
        con.Exec("DELETE FROM items WHERE account_id = $a");
        con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, 1, 9001, 2, '{}'), ($a, 2, 9002, 9, '{}')");
    }

    /// <summary>The server on the test's data folder; started again, it has only what the folder holds.</summary>
    async Task Start()
    {
        var app = APP;
        foreach (var id in (long[])[9001, 9002])
            app["items"]!.AsArray().Add(O($$"""
                {"id": {{id}}, "name": "Test Item {{id}}", "description": "", "define": "TEST_ITEM_{{id}}", "type": 1, "group": 1, "cat": 1, "client_type": 1, "image": "x", "variationname": null,
                 "units": null, "fit": {}, "inventory": {"slots": [0, 2, 9], "capacity": 0, "weight": 1}, "price": 10, "silver_price": 10, "notbuyable": 0, "ownMultiple": true, "subcat": {"id": 0}, "hidden": 0}
                """));
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: FactsWithLists(CONNECT));
        Settings.TryNetwork("127.0.0.1", out var proxy);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp, [proxy]);
    }

    async Task Restart()
    {
        await server.DisposeAsync();
        await Start();
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>The two tokens of a launch URL: the game's session and its access token.</summary>
    sealed record Game(string Session, string Access);

    async Task<Game> Launch(string form)
    {
        var reply = await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(Player, TimeSpan.FromHours(1))}")],
            Encoding.UTF8.GetBytes(form));
        var url = (string?)JsonNode.Parse(reply.Body)!["url"] ?? throw new InvalidOperationException(Encoding.UTF8.GetString(reply.Body));
        return new(Regex.Match(url, "/([0-9a-f]{40})/lang/").Groups[1].Value, Regex.Match(url, "/access_token/([^/]+)/").Groups[1].Value);
    }

    /// <summary>A request of the game itself: its session and its access token.</summary>
    async Task<Reply> FromGame(Game game, string path, string body)
    {
        var reply = await server.SendAsync("POST", Gs, path, [("Content-Type", "application/json"), ("X-Hun-Session", game.Session), ("Authorization", "Bearer " + game.Access)], Encoding.UTF8.GetBytes(body));
        Assert.Equal(200, reply.Status);
        return reply;
    }

    /// <summary>A form of one of the game's pages, with the launch's access token in it and no other credential.</summary>
    async Task FromPage(Game game, string path, string form)
    {
        var reply = await server.SendAsync("POST", Api, path, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.UTF8.GetBytes($"{form}&oauth_access_token={Uri.EscapeDataString(game.Access)}"));
        Assert.Equal(200, reply.Status);
    }

    /// <summary>The inventory page's save: item 1 to the lodge.</summary>
    Task Save(Game game) => FromPage(game, Replay.MOVE_MULTIPLE2, "mapping=" + Uri.EscapeDataString("""[{"item_guid":"1","slot_id":0}]"""));

    async Task<int> ConnectMode(Game game) => (int?)JsonNode.Parse((await FromGame(game, Replay.CONNECT, "{}")).Body)!["expedition"]!["mode"] ?? 0;

    string Slots()
    {
        using var con = state.Store.Open(Player);
        return string.Join(' ', con.Rows("SELECT guid, slot FROM items WHERE account_id = $a AND guid IN (1, 2) ORDER BY guid").Select(r => $"{r[0]}:{r[1]}"));  // a connect adds the default clothing
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ATutorialsSaveChangesNothingAndTheNextHuntsIsApplied(bool restart, bool huntStarted)
    {
        var tutorial = await Launch("tutorial=1");
        await ConnectMode(tutorial);
        if (restart) await Restart();
        var hunt = huntStarted ? await Launch(Hunt) : null;

        await Save(tutorial);
        Assert.Equal(Untouched, Slots());

        hunt ??= await Launch(Hunt);
        await ConnectMode(hunt);
        await Save(hunt);
        Assert.Equal(Moved, Slots());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATutorialsGameThatConnectsAfterARestartOrAnotherStartIsStillATutorial(bool restart)
    {
        var tutorial = await Launch("tutorial=1");
        if (restart) await Restart();
        else await Launch(Hunt);

        Assert.Equal(1, await ConnectMode(tutorial));
        await Save(tutorial);
        Assert.Equal(Untouched, Slots());
    }

    [Fact]
    public async Task AHuntsSaveIsAppliedThoughATutorialWasStartedMeanwhile()
    {
        var hunt = await Launch(Hunt);
        await ConnectMode(hunt);
        await Launch("tutorial=1");

        await Save(hunt);

        Assert.Equal(Moved, Slots());
    }

    [Fact]
    public async Task TheGamesMoveEventIsWrittenForAHuntAndNeverForATutorial()
    {
        var hunt = await Launch(Hunt);
        await ConnectMode(hunt);
        var tutorial = await Launch("tutorial=1");
        await ConnectMode(tutorial);
        await Restart();

        await FromGame(tutorial, Replay.HEARTBEAT, MoveEvent);
        Assert.Equal(Untouched, Slots());

        await FromGame(hunt, Replay.HEARTBEAT, MoveEvent);
        Assert.Equal(Moved, Slots());
    }

    /// <summary>A start made with a running game's token keeps that game's launch, so the launch is what its latest start was.</summary>
    [Theory]
    [InlineData(Replay.START_SINGLE_PLAYER, "lodge_id=101&reserve=2")]
    [InlineData(Replay.LAUNCH_START, "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0")]
    [InlineData(Replay.LAUNCH_START_MP, "start=101&loctype=LODGE&reserve=2&time=540&loadout_id=0&name=Camp")]
    public async Task ALaunchIsWhatTheLatestStartMadeWithItsTokenWas(string huntStart, string form)
    {
        var game = await Launch(Hunt);
        await ConnectMode(game);

        await FromPage(game, Replay.START_TUTORIAL, "tutorial_id=1");
        await Save(game);
        Assert.Equal(Untouched, Slots());

        await FromPage(game, huntStart, form);
        await Save(game);
        Assert.Equal(Moved, Slots());
    }
}
