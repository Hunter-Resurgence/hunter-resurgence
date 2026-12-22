using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The toasts of a `POST /auth/launch` speak that launch's language (#1436): a `Start at` objective the launch itself meets, on every branch that opens a hunt.</summary>
[Trait("Category", "Integration")]
public class LaunchLanguageTests : MissionTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long HOST = 9;
    const string Travel = """
        {"missions": [{"id": 1, "title": "Travel", "dependencies": [], "rewards": [{"text": "10 gm$"}], "objectives": [
          {"id": 0, "title": "Start at Test Lodge."}, {"id": 1, "title": "Then arrive at the Test Pond"}]}]}
        """;
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = New("launch-language.db", Travel);
        state.CreateAccount(HOST, "host");
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    Task<Reply> Launch(long who, string form) => server.SendAsync("POST", "web.test", "/auth/launch",
        [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(who, TimeSpan.FromHours(1))}")],
        Encoding.UTF8.GetBytes(form));

    /// <summary>Another player hosts a game and his first heartbeat reports its port; returns its network id.</summary>
    async Task<long> HostAGame()
    {
        var hosted = await Launch(HOST, "mp=host&reserve=2&lodge=101&loadout=0&public_game=1");
        var session = Regex.Match((string)JsonNode.Parse(hosted.Body)!["url"]!, "/([0-9a-f]{40})/lang/").Groups[1].Value;
        var token = ("Authorization", "Bearer " + state.Store.CreateToken(HOST));
        await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, [token, ("X-Hun-Session", session)],
            """{"events": [{"event": 29, "port": 32303, "guid": "9007199254740993", "color": "c73378"}]}"""u8.ToArray());
        var list = await server.SendAsync("GET", "api.test", "/v1/Network/list", [token]);
        return (long)JsonNode.Parse(list.Body)![0]!["id"]!;
    }

    [Theory]
    [InlineData("single")]
    [InlineData("host")]
    [InlineData("join")]
    public async Task TheStartToastSpeaksTheLaunchThatStartedTheHunt(string mode)
    {
        var form = mode switch
        {
            "host" => "mp=host&reserve=2&lodge=101&loadout=0",
            "join" => $"mp=join&network_id={await HostAGame()}&lodge=101&loadout=0",
            _ => "reserve=2&lodge=101&loadout=0",
        };
        Assert.Equal(200, (await Launch(ME, "lang=ru_RU")).Status);  // the launch before
        ActivateAll();
        Assert.Equal(200, (await Launch(ME, form + "&lang=cs_CZ")).Status);
        var toast = Assert.Single(Hb(ME).Where(u => (long)u!["update"]! == 3 && ((string)u["text"]!).Contains("Start at Test Lodge")))!;
        Assert.Equal(MissionTexts.ObjectiveDone("cs", "Travel", "Start at Test Lodge."), (string)toast["text"]!);  // Czech, not the Russian of the launch before
    }

    void Sql(string script)
    {
        using var con = state.Store.Open();
        con.Script(script);
    }

    long Hunts()
    {
        using var con = state.Store.Open(ME);
        return (long)con.Scalar("SELECT COUNT(*) FROM expeditions WHERE account_id = $a")!;
    }

    async Task<string> Form(string mode) => mode switch
    {
        "bare" => "",
        "tutorial" => "tutorial=1",
        "host" => "mp=host&reserve=2&lodge=101&loadout=0",
        "join" => $"mp=join&network_id={await HostAGame()}&lodge=101&loadout=0",
        _ => "reserve=2&lodge=101&loadout=0",
    };

    // #2173: the game reads its own spelling of three codes; the server keeps ours, whichever spelling the launcher sends
    [Theory]
    [InlineData("sv_SE", "se_SV", "sv_SE")]
    [InlineData("se_SV", "se_SV", "sv_SE")]
    [InlineData("nb_NO", "no_NO", "nb_NO")]
    [InlineData("no_NO", "no_NO", "nb_NO")]
    [InlineData("sl_SI", "si_SI", "sl_SI")]
    [InlineData("si_SI", "si_SI", "sl_SI")]
    [InlineData("cs_CZ", "cs_CZ", "cs_CZ")]
    public async Task TheLaunchUrlCarriesTheGamesSpellingAndTheAccountKeepsOurs(string sent, string inUrl, string stored)
    {
        var reply = await Launch(ME, "lang=" + sent);
        Assert.Contains($"/lang/{inUrl}/", (string)JsonNode.Parse(reply.Body)!["url"]!);
        Assert.Equal(stored, state.Store.LaunchLanguageOf(ME));
    }

    // a newer launch stores its language while this one is under way: this one must not write its own over it afterwards
    [Theory]
    [InlineData("single")]
    [InlineData("join")]
    public async Task ALaunchNotesItsLanguageOnce(string mode)
    {
        var form = await Form(mode);
        Sql($"CREATE TRIGGER newer AFTER INSERT ON expeditions WHEN NEW.account_id = {ME} BEGIN UPDATE accounts SET launch_language = 'de_DE' WHERE id = {ME}; END");
        Assert.Equal(200, (await Launch(ME, form + "&lang=cs_CZ")).Status);
        Assert.Equal("de_DE", state.Store.LaunchLanguageOf(ME));
    }

    [Theory]
    [InlineData("bare")]
    [InlineData("tutorial")]
    [InlineData("single")]
    [InlineData("host")]
    [InlineData("join")]
    public async Task ALaunchThatLosesToSignOutEverywhereStoresNoLanguageAndOpensNoHunt(string mode)
    {
        var form = await Form(mode);
        Assert.Equal(200, (await Launch(ME, "lang=ru_RU")).Status);
        // Sign out everywhere commits right after the launch's first token was written
        Sql($"CREATE TRIGGER sign_out AFTER INSERT ON tokens WHEN NEW.account_id = {ME} BEGIN DELETE FROM web_sessions WHERE account_id = {ME}; END");
        Assert.Equal(401, (await Launch(ME, form + "&lang=cs_CZ")).Status);
        Assert.Equal("ru_RU", state.Store.LaunchLanguageOf(ME));
        Assert.Equal("ru_RU", state.LaunchLanguageOf(ME));
        Assert.Equal(0, Hunts());
    }

    [Fact]
    public async Task AJoinWhoseLanguageCannotBeStoredStillJoins()
    {
        var form = await Form("join");
        Sql($"CREATE TRIGGER no_language BEFORE UPDATE OF launch_language ON accounts WHEN OLD.id = {ME} BEGIN SELECT RAISE(ABORT, 'no'); END");
        Assert.Equal(200, (await Launch(ME, form + "&lang=cs_CZ")).Status);
        Assert.Equal(1, Hunts());
        Assert.Equal("cs_CZ", state.LaunchLanguageOf(ME));  // this process still speaks it
    }

    [Fact]
    public async Task ARefusedLaunchKeepsTheLanguage()
    {
        Assert.Equal(200, (await Launch(ME, "lang=ru_RU")).Status);
        Assert.Equal(400, (await Launch(ME, "mp=join&network_id=5&lodge=101&loadout=0&lang=cs_CZ")).Status);
        Assert.Equal(400, (await Launch(ME, "reserve=2&lang=cs_CZ")).Status);
        Assert.Equal("ru_RU", state.LaunchLanguageOf(ME));
    }
}
