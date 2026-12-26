using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The website's own routes (a community server, signed in with a cookie) on what a page sends wrong: a request that does not come from a page, a number that is none, an oversized report, no session.</summary>
[Trait("Category", "Integration")]
public class WebRoutesEdgeTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };
    Loopback server = null!;
    long player;
    string cookie = "";

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        player = state.Store.NextServerId();
        state.CreateAccount(player, "player", "76561190000000000");
        cookie = state.Store.CreateWebSession(player, TimeSpan.FromDays(1));
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    static (string, string) Form => ("Content-Type", "application/x-www-form-urlencoded");

    Task<Reply> Send(string method, string path, string? body = null, string? session = null, string? type = null) =>
        server.SendAsync(method, "web.test", path, [("X-Requested-With", "XMLHttpRequest"), type is null ? Form : ("Content-Type", type), .. session is null ? [] : new[] { ("Cookie", "hr_session=" + session) }],
                         body is null ? null : Encoding.UTF8.GetBytes(body));

    static JsonNode Json(Reply r) => JsonNode.Parse(r.Body)!;

    [Fact]
    public async Task TheViewsOverTimeAreForSignedInPlayersAndReadAsTheContract()
    {
        foreach (var path in new[] { "/stats/hunting/daily", "/stats/hunting/now", "/stats/hunting/more" })
        {
            var signedOut = await Send("GET", path);
            Assert.Equal((401, "signed_out"), (signedOut.Status, (string)Json(signedOut)["status"]!));
        }
        async Task<T> Read<T>(string path)
        {
            var reply = await Send("GET", path, session: cookie);
            Assert.Equal(200, reply.Status);
            return System.Text.Json.JsonSerializer.Deserialize<T>(reply.Body, System.Text.Json.JsonSerializerOptions.Web)!;
        }
        var daily = await Read<Resurgence.Services.HuntingDaily>("/stats/hunting/daily?from=2000-01-01&species=1&reserve=0");
        Assert.Equal(daily.Since, daily.From);
        Assert.All(daily.Days, d => Assert.True(d.Hidden));
        Assert.Equal(daily.To.DayNumber - daily.From.DayNumber + 1, daily.Days.Count);
        var week = await Read<Resurgence.Services.HuntingNow>("/stats/hunting/now");
        Assert.Equal((0, "", true, 30), (week.Server.Id, week.Server.Name, week.Server.Hidden, week.Server.Line.Count));
        var more = await Read<Resurgence.Services.HuntingMore>("/stats/hunting/more");
        Assert.Equal((168, 168, 30), (more.HoursByWeekHour.Count, more.HiddenWeekHours.Count, more.Hunters.Count));
        var wrong = await Send("GET", "/stats/hunting/daily?from=today", session: cookie);
        Assert.Equal((400, "bad_request"), (wrong.Status, (string)Json(wrong)["status"]!));
    }

    [Fact]
    public async Task TheHuntingStatisticsAreForSignedInPlayersAndNeverCached()
    {
        var signedOut = await Send("GET", "/stats/hunting");
        Assert.Equal((401, "signed_out"), (signedOut.Status, (string)Json(signedOut)["status"]!));
        Assert.Contains(("Cache-Control", "no-store"), signedOut.Headers);
        var signedIn = await Send("GET", "/stats/hunting", session: cookie);
        Assert.Equal(200, signedIn.Status);
        Assert.NotNull(Json(signedIn)["reserves"]);
        Assert.Contains(("Cache-Control", "no-store"), signedIn.Headers);
    }

    [Fact]
    public async Task TheBundlePricesAreForSignedInPlayers()
    {
        var no = await Send("GET", "/account/bundles");
        Assert.Equal((401, "signed_out"), (no.Status, (string)Json(no)["status"]!));
        var offers = await Send("GET", "/account/bundles", session: cookie);
        Assert.Equal(200, offers.Status);
        Assert.NotNull(Json(offers)["bundles"]);
    }

    [Fact]
    public async Task ABuyWithoutANumberIsRefusedAndNothingIsCharged()
    {
        var before = state.Wallet(player)["em"]!.DeepClone();
        var refused = await Send("POST", "/account/buy", "id=abc&count=1&wallet=GOLD", cookie);
        Assert.Equal((400, "invalid"), (refused.Status, (string)Json(refused)["status"]!));
        var negative = await Send("POST", "/account/buy", "id=5&count=-1", cookie);
        Assert.Equal((400, "invalid"), (negative.Status, (string)Json(negative)["status"]!));
        Eq(before, state.Wallet(player)["em"]);
    }

    [Fact]
    public async Task ATaxidermyOfAKillThatIsNoNumberIsUnknownAndOneWithWrongWordsIsInvalid()
    {
        var unknown = await Send("POST", "/account/harvests/abc/taxidermize", """{"product":"taxidermy","currency":"ems"}""", cookie, "application/json");
        Assert.Equal((404, "unknown"), (unknown.Status, (string)Json(unknown)["error"]!));
        var invalid = await Send("POST", "/account/harvests/1/taxidermize", """{"product":"mount","currency":"ems"}""", cookie, "application/json");
        Assert.Equal((400, "invalid"), (invalid.Status, (string)Json(invalid)["error"]!));
    }

    [Fact]
    public async Task AChunkedReportOverTheLimitIsRefusedAsTooLargeAndKeptNowhere()
    {
        var big = new byte[(int)ProblemReports.MaxBytes + 4096];
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://web.test/account/report") { Content = new StreamContent(new MemoryStream(big)) };
        request.Headers.TransferEncodingChunked = true;  // no length to check up front
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("X-Report-Trigger", "manual");
        request.Headers.Add("Cookie", "hr_session=" + cookie);
        using var response = await server.Http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("too_large", (string)JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["status"]!);
        Assert.Empty(Directory.EnumerateFiles(tmp, "*.zip", SearchOption.AllDirectories));
    }
}
