using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The boards of a server that enforces attestation (docs/server.md#attested-hunts): a shadowed hunt's harvests, minigame scores and campaign animals are seen by their owner only.</summary>
[Trait("Category", "Integration")]
public class AttestationBoardTests : StateTestBase
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly long Second = Store.SecondSeasonStart;
    static readonly byte[] Secret = [.. Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 3))];
    const long Deer = 1, A = 30, B = 31;
    const string Empty = """{"events": []}""";

    readonly Dictionary<long, (string Token, string Launch, byte[] Seed)> runs = [];
    Loopback? server;
    int hogs;

    protected override async ValueTask StopServersAsync()
    {
        if (server is not null) await server.DisposeAsync();
    }

    /// <summary>A State over the test's database (null: attestation off) and its server, with the event <paramref name="seasonal"/> of the facts <paramref name="facts"/> (null: the shipped ones).</summary>
    async Task Start(AttestationMode? mode, Facts? facts = null, SeasonalEvent? seasonal = null)
    {
        if (server is not null) await server.DisposeAsync();
        var attestation = mode is { } m ? new Attestation(m, 1, "invented payload"u8.ToArray(), new Dictionary<int, byte[]> { [1] = Secret }) : null;
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false, facts: facts, seasonal: seasonal, attestation: attestation);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    async Task Hunters(AttestationMode mode, Facts? facts = null, SeasonalEvent? seasonal = null)
    {
        await Start(mode, facts, seasonal);
        state.CreateAccount(A, "alpha");
        state.CreateAccount(B, "bravo");
    }

    /// <summary>Opens a hunt of the account in its game run (one launch with a seed, made on its first hunt); its hunt id.</summary>
    long Hunt(long account)
    {
        if (!runs.ContainsKey(account))
        {
            var launch = $"run{account}";
            var seed = Enumerable.Range(0, 16).Select(i => (byte)(account + i * 11)).ToArray();
            state.Store.AddLaunchSeed(account, launch, seed, 1);
            runs[account] = (state.Store.CreateToken(account, launch: launch), launch, seed);
        }
        state.NoteLaunch(account, "start=100&reserve=2"u8.ToArray());
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT MAX(id) FROM expeditions WHERE account_id = $a")!;
    }

    /// <summary>A heartbeat of the account's game, tagged with <paramref name="number"/> and <paramref name="verdict"/> (no number: no tag).</summary>
    async Task Beat(long account, uint? number = null, uint verdict = 0, string body = Empty)
    {
        var (token, launch, seed) = runs[account];
        var bytes = Encoding.ASCII.GetBytes(body);
        List<(string, string)> headers = [("X-Hun-Session", token)];
        if (number is { } n)
            headers.Add((Attestation.Header, AttestTags.Mint(Secret, seed, launch, n, bytes, verdict)));
        Assert.Equal(200, (await server!.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, headers, bytes)).Status);
    }

    static string Iso(long ts) => DateTimeOffset.FromUnixTimeSeconds(ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>A deer harvest of this server, made in the hunt <paramref name="hunt"/> (null: none).</summary>
    void Harvest(long id, long kill, long? hunt, string score, long ts)
    {
        var e3 = $$"""{"event": 3, "individual": {{kill}}, "extended_species": {{Deer}}}""";
        var made = hunt is { } h ? $$""", "expedition_id": {{h}}""" : "";
        using var con = state.Store.Open(id);
        con.Exec("INSERT INTO events (account_id, event, body) VALUES ($a, 3, ?)", e3);
        con.Exec("INSERT INTO kills (account_id, kill_id, individual, species, harvest) VALUES ($a, ?, ?, ?, ?)", kill, kill, Deer, e3);
        con.Exec("INSERT INTO harvests (account_id, kill_id, body, hidden) VALUES ($a, ?, ?, 0)", kill, $$"""{"score": {{score}}, "species": {{Deer}}, "timestamp": "{{Iso(ts)}}"{{made}}}""");
        Aggregates.OnHarvest(con, kill);  // as State.StoreHarvest does, in the same connection
    }

    /// <summary><paramref name="n"/> possessed hogs of the campaign (<see cref="EventCampaignTests.CampaignFacts"/>: species 5, coat 45) harvested at <paramref name="ts"/> in the hunt <paramref name="hunt"/> (null: none).</summary>
    void Hogs(long id, long? hunt, int n, long ts)
    {
        var made = hunt is { } h ? $$""", "expedition_id": {{h}}""" : "";
        using var con = state.Store.Open(id);
        for (var i = 0; i < n; i++)
        {
            con.Exec("INSERT INTO harvests (account_id, kill_id, body) VALUES ($a, ?, ?)", ++hogs, $$"""{"species": 5, "texture_id": 45, "timestamp": "{{Iso(ts)}}", "score": 1{{made}}}""");
            Aggregates.OnHarvest(con, hogs);
        }
    }

    async Task<JsonNode> Json(string path, long viewer) =>
        JsonNode.Parse((await server!.SendAsync("GET", "web.test", path, [("Cookie", "hr_session=" + state.Store.CreateWebSession(viewer, TimeSpan.FromHours(1)))])).Body)!;

    /// <summary>A call of the game's board pages with a token of <paramref name="viewer"/>.</summary>
    async Task<JsonNode> Page(string path, string body, long viewer) =>
        JsonNode.Parse((await server!.SendAsync("POST", "api.test", path, [("Content-Type", "application/x-www-form-urlencoded")],
                                                Encoding.ASCII.GetBytes($"{body}&oauth_access_token={state.Store.CreateToken(viewer)}"))).Body)!;

    static string Num(JsonNode? n) => n!.GetValue<double>().ToString(CultureInfo.InvariantCulture);

    static string Line(JsonNode? r) => $"{r!["handle"]}:{Num(r["value"])}";

    /// <summary>The records of a `Page_content/leaderboard_details` board, "handle:score" in rank order.</summary>
    static string Records(JsonNode board) => string.Join(" ", board["records"]!.AsArray().Select(r => $"{r!["user"]!["handle"]}:{Num(r["score"])}"));

    /// <summary>The event panel's campaign board as <paramref name="viewer"/> sees it, "handle:count" in rank order.</summary>
    string CampaignBoard(long viewer) =>
        string.Join(" ", state.EventPanel(viewer)!["campaign"]!["leaderboard"]!["rows"]!.AsArray().Select(r => $"{r!["handle"]}:{(long)r["count"]!}"));

    /// <summary>The deer score board of the current season as <paramref name="viewer"/> sees it, "handle:value" in rank order.</summary>
    async Task<string> Board(long viewer) => string.Join(" ", (await Json($"/leaderboards/score/{Deer}", viewer))["rows"]!.AsArray().Select(Line));

    async Task<string> Overview(long viewer) =>
        string.Join(" ", (await Json("/leaderboards/score", viewer))["boards"]!.AsArray().Single(b => (long)b!["species"]! == Deer)!["top"]!.AsArray().Select(Line));

    async Task<string> LaneBandit(long viewer) => string.Join(" ", (await Json("/leaderboards/lanebandit", viewer))["rows"]!.AsArray().Select(Line));

    static string Score(long game, long score) => $$"""{"events": [{"event": 17, "game_id": {{game}}, "score": {{score}}}]}""";

    [Fact]
    public async Task TestAnUnattestedHuntsHarvestIsOffTheBoardsOfOthersAndOnItsOwners()
    {
        await Hunters(AttestationMode.Enforce);
        var attested = Hunt(A);
        await Beat(A);  // the first heartbeat of a hunt needs no tag
        await Beat(A, 1);
        Harvest(A, 1, attested, "50", Second + 10);
        var unattested = Hunt(A);
        await Beat(A);
        await Beat(A);  // a later heartbeat without a tag
        Harvest(A, 2, unattested, "90", Second + 20);
        Harvest(B, 1, null, "70", Second + 15);

        Assert.Equal("bravo:70 alpha:50", await Board(B));
        Assert.Equal("bravo:70 alpha:50", await Overview(B));
        Assert.Equal("alpha:90 bravo:70", await Board(A));
        Assert.Equal("alpha:90 bravo:70", await Overview(A));
        var me = await Json($"/leaderboards/score/{Deer}/me", A);
        Assert.Equal((1L, 90.0, 2L), ((long)me["rank"]!, me["value"]!.GetValue<double>(), (long)me["kill"]!));
        var theirs = await Json($"/leaderboards/score/{Deer}/me", B);
        Assert.Equal((1L, 70.0), ((long)theirs["rank"]!, theirs["value"]!.GetValue<double>()));
    }

    [Fact]
    public async Task TestAHuntThatBecomesUnattestedTakesItsHarvestOffTheBoardsOfOthersForGood()
    {
        await Hunters(AttestationMode.Enforce);
        var hunt = Hunt(A);
        await Beat(A);
        await Beat(A, 1);
        Harvest(A, 1, hunt, "90", Second + 20);
        Harvest(B, 1, null, "70", Second + 15);
        Assert.Equal("alpha:90 bravo:70", await Board(B));

        await Beat(A, 1);  // the same tag again: a replayed number
        Assert.Equal("bravo:70", await Board(B));
        Assert.Equal("alpha:90 bravo:70", await Board(A));
        await Beat(A, 2);  // a valid tag after it does not bring the hunt back
        Assert.Equal("bravo:70", await Board(B));
    }

    [Fact]
    public async Task TestAFlaggedHuntIsOffTheBoardsOfOthersWhileItsCountsAloneAreNot()
    {
        await Hunters(AttestationMode.Enforce);
        var hunt = Hunt(A);
        await Beat(A);
        await Beat(A, 1, 0x0003_0000);  // the high 16 bits are counts: no flag
        Harvest(A, 1, hunt, "90", Second + 20);
        Harvest(B, 1, null, "70", Second + 15);
        Assert.Equal("alpha:90 bravo:70", await Board(B));

        await Beat(A, 2, 0x0000_0004);
        Assert.Equal("bravo:70", await Board(B));
        await Beat(A, 3, 0);  // a flag stays with the hunt
        Assert.Equal("bravo:70", await Board(B));
        Assert.Equal("alpha:90 bravo:70", await Board(A));
    }

    [Fact]
    public async Task TestUnderReportAnUnattestedHuntStaysOnTheBoards()
    {
        await Hunters(AttestationMode.Report);
        var hunt = Hunt(A);
        await Beat(A);
        await Beat(A);
        Harvest(A, 1, hunt, "90", Second + 20);
        Harvest(B, 1, null, "70", Second + 15);

        Assert.Equal("alpha:90 bravo:70", await Board(B));
        var judged = Assert.Single(state.Attestations(A))!;
        Assert.Equal((hunt, "report", 0L), ((long)judged["hunt"]!, (string)judged["mode"]!, (long)judged["attested"]!));
    }

    [Fact]
    public async Task TestALaneBanditScoreOfAnUnattestedHuntIsOffTheBoardOfOthers()
    {
        await Hunters(AttestationMode.Enforce);
        Hunt(A);
        await Beat(A, 1, body: Score(1, 200));  // a first heartbeat with a score needs a tag
        Hunt(A);
        await Beat(A, 1, body: Score(1, 500));
        await Beat(A);  // untagged after the first: the hunt with the 500 is unattested
        Hunt(B);
        await Beat(B, 1, body: Score(1, 300));

        Assert.Equal("bravo:300 alpha:200", await LaneBandit(B));
        Assert.Equal("alpha:500 bravo:300", await LaneBandit(A));
    }

    [Fact]
    public async Task TestTheGamesBoardPagesShowAShadowedHarvestToItsOwnerOnly()
    {
        await Hunters(AttestationMode.Enforce);
        var attested = Hunt(A);
        await Beat(A);
        await Beat(A, 1);
        Harvest(A, 1, attested, "50", Second + 10);
        var shadowed = Hunt(A);
        await Beat(A);
        await Beat(A);
        Harvest(A, 2, shadowed, "90", Second + 20);
        Harvest(B, 1, null, "70", Second + 15);

        Assert.Equal("bravo:70 alpha:50", Records(await Page(Replay.LEADERBOARD_DETAILS, $"type=1&species={Deer}", B)));
        Assert.Equal("alpha:90 bravo:70", Records(await Page(Replay.LEADERBOARD_DETAILS, $"type=1&species={Deer}", A)));
        var theirs = (await Page(Replay.CURRENT_PERSONAL, $"user_id={A}", B)).AsArray().Single()!["score"]!;
        Assert.Equal((2L, 50.0, 1L), ((long)theirs["rank"]!, theirs["score"]!.GetValue<double>(), (long)theirs["animal_id"]!));
        var mine = (await Page(Replay.CURRENT_PERSONAL, $"user_id={A}", A)).AsArray().Single()!["score"]!;
        Assert.Equal((1L, 90.0, 2L), ((long)mine["rank"]!, mine["score"]!.GetValue<double>(), (long)mine["animal_id"]!));

        Assert.NotNull(state.Store.StartSeason(Second + 1000));  // the season of the harvests ends
        Assert.Equal("bravo:70", Line((await Json("/leaderboards/halloffame?season=2", B))["rows"]!.AsArray().Single()!["score"]));
        Assert.Equal("alpha:90", Line((await Json("/leaderboards/halloffame?season=2", A))["rows"]!.AsArray().Single()!["score"]));
        var hall = (await Page(Replay.HALL_OF_FAME, "season_no=2", B)).AsArray().Single()!["score"]!;
        Assert.Equal(("bravo", "70"), ((string)hall["user"]!["handle"]!, (string)hall["score"]!));
        hall = (await Page(Replay.HALL_OF_FAME, "season_no=2", A)).AsArray().Single()!["score"]!;
        Assert.Equal(("alpha", "90"), ((string)hall["user"]!["handle"]!, (string)hall["score"]!));
    }

    [Fact]
    public async Task TestTheCampaignBoardLeavesAShadowedHuntsAnimalsOutForOthersButNotTheCommunityTotal()
    {
        var from = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 86400);  // the event runs now: the panel is shown while it does
        await Hunters(AttestationMode.Enforce, EventCampaignTests.CampaignFacts, new("season", "SEASON", [], from, from.AddDays(10)));
        var at = from.ToUnixTimeSeconds() + 3600;
        var attested = Hunt(A);
        await Beat(A);
        await Beat(A, 1);
        Hogs(A, attested, 3, at);
        var shadowed = Hunt(A);
        await Beat(A);
        Hogs(A, shadowed, 4, at);
        await Beat(A);  // untagged after the first: the hunt and the 4 hogs it brought are shadowed
        Hogs(B, null, 5, at);

        Assert.Equal("bravo:5 alpha:3", CampaignBoard(B));
        Assert.Equal("alpha:7 bravo:5", CampaignBoard(A));
        var mine = state.EventPanel(A)!["campaign"]!;
        Assert.Equal((7L, 1L), (Py.L(mine["own"]), Py.L(mine["leaderboard"]!["rank"])));
        var theirs = state.EventPanel(B)!["campaign"]!;
        Assert.Equal((5L, 1L), (Py.L(theirs["own"]), Py.L(theirs["leaderboard"]!["rank"])));
        Assert.Equal((12L, 12L), (Py.L(mine["community"]), Py.L(theirs["community"])));
    }

    [Fact]
    public async Task TestARestartWithoutAttestationPutsTheShadowedHarvestsBackOnTheBoards()
    {
        await Hunters(AttestationMode.Enforce);
        var hunt = Hunt(A);
        await Beat(A);
        await Beat(A);
        Harvest(A, 1, hunt, "90", Second + 20);
        Harvest(B, 1, null, "70", Second + 15);
        Assert.Equal("bravo:70", await Board(B));

        await Start(null);
        Assert.Equal("alpha:90 bravo:70", await Board(B));
        await Start(AttestationMode.Enforce);
        Assert.Equal("bravo:70", await Board(B));
    }
}
