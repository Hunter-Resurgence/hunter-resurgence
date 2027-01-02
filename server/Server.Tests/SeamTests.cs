using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A stand-in for the anti-cheat service: it keeps every call and signs its replies as the real one does. All values are invented.</summary>
sealed class FakeService : HttpMessageHandler
{
    public readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    public readonly ConcurrentQueue<(Uri Url, JsonObject Body, string Text)> Calls = new();
    /// <summary>Overrides the default answer of a path when it gives one.</summary>
    public Func<string, JsonObject, CancellationToken, Task<(int Status, JsonNode? Body)?>>? Answer;
    public JsonNode? Extra, Admit;
    public string[] Prefixes = ["/auth/x/"];
    public byte[]? File;
    /// <summary>A path's reply as raw bytes, signed rightly with status 200.</summary>
    public Func<string, byte[]?>? Raw;

    public JsonObject[] Sent(string name) => [.. Calls.Where(c => c.Url.AbsolutePath == "/v1/" + name).Select(c => c.Body)];

    (int, JsonNode?) Default(string path, JsonObject body) => path switch
    {
        "/v1/start" => (200, new JsonObject { ["extra"] = Extra?.DeepClone(), ["admit"] = Admit?.DeepClone() }),
        "/v1/sync" => (200, new JsonObject
        {
            ["changes"] = new JsonArray(), ["cursor"] = null, ["more"] = false, ["prefixes"] = new JsonArray([.. Prefixes.Select(p => (JsonNode)p)]),
            ["file"] = File is null ? null : new JsonObject { ["body"] = Convert.ToBase64String(File) },
        }),
        "/v1/relay" => (200, new JsonObject { ["status"] = 200, ["body"] = Convert.ToBase64String("relayed"u8) }),
        _ => body["list"] is null ? (200, new JsonObject { ["list"] = 1, ["players"] = new JsonArray() }) : (204, null),
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        var body = JsonNode.Parse(bytes)!.AsObject();
        var raw = Raw?.Invoke(path);  // read before the call is seen: a test changes it once it sees the call
        Calls.Enqueue((request.RequestUri, body, Encoding.UTF8.GetString(bytes)));
        if (raw is not null) return Signed(Key, request, 200, raw);
        var (status, reply) = (Answer is null ? null : await Answer(path, body, ct)) ?? Default(path, body);
        return Signed(Key, request, status, reply is null ? [] : Encoding.UTF8.GetBytes(reply.ToJsonString()));
    }

    public static HttpResponseMessage Signed(byte[] key, HttpRequestMessage request, int status, byte[] body)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
        response.Headers.Add(SeamClient.SignatureHeader,
            SeamClient.Sign(key, $"{request.Headers.GetValues(SeamClient.SignatureHeader).First()}\n{status}\n{Convert.ToHexStringLower(SHA256.HashData(body))}"));
        return response;
    }
}

sealed class Lambda(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
}

public class SeamClientTests
{
    static readonly byte[] Secret = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];  // invented

    static Task<SeamSent> Post(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> service, int cap = 100, int waitMs = 5000, string address = "https://service.test") =>
        new SeamClient(new HttpClient(new Lambda(service)), new Uri(address), [Secret], () => 1700000000).PostAsync("/v1/sync", "{}"u8.ToArray(), cap, TimeSpan.FromMilliseconds(waitMs));

    [Fact]
    public void TheSignatureIsTheHexHmacOfTheText() =>
        // computed apart, from the invented secret 0..31
        Assert.Equal(Convert.ToHexStringLower(Convert.FromBase64String("SvoLpNKiAQcbF84yDM5Ck7IbfP+A4oGge3NTXdju+iA=")), SeamClient.Sign(Secret, "POST\n/v1/sync\n1700000000\n00112233445566778899aabbccddeeff\nbody-hash"));

    [Fact]
    public async Task ARequestCarriesItsTimeANonceAndTheSignatureOfBothAndTheBody()
    {
        HttpRequestMessage? sent = null;
        var reply = await Post((request, _) =>
        {
            sent = request;
            return Task.FromResult(FakeService.Signed(Secret, request, 200, "{}"u8.ToArray()));
        });
        Assert.Null(reply.Failure);
        Assert.Equal((HttpMethod.Post, "https://service.test/v1/sync"), (sent!.Method, sent.RequestUri!.ToString()));
        var (time, nonce) = (sent.Headers.GetValues("X-Seam-Time").Single(), sent.Headers.GetValues("X-Seam-Nonce").Single());
        Assert.Equal("1700000000", time);
        Assert.Matches(@"\A[0-9a-f]{32}\z", nonce);
        Assert.Equal(SeamClient.Sign(Secret, $"POST\n/v1/sync\n{time}\n{nonce}\n{Convert.ToHexStringLower(SHA256.HashData("{}"u8))}"), sent.Headers.GetValues("X-Seam-Signature").Single());
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task ARedirectOrAnErrorStatusIsAFailedCall(int status)
    {
        var reply = await Post((request, _) => Task.FromResult(FakeService.Signed(Secret, request, status, [])));
        Assert.Equal((null, $"status {status}", false), (reply.Body, reply.Failure, reply.Unreached));
    }

    [Fact]
    public async Task ATimeoutAndATransportErrorAreFailedCalls()
    {
        var slow = await Post(async (request, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new();
        }, waitMs: 50);
        Assert.Equal(("timeout", true), (slow.Failure, slow.Unreached));
        var refused = await Post((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError));
        Assert.Equal(("transport error", true), (refused.Failure, refused.Unreached));
        var broken = await Post((_, _) => throw new HttpRequestException(HttpRequestError.ResponseEnded));
        Assert.Equal(("transport error", false), (broken.Failure, broken.Unreached));
    }

    [Fact]
    public async Task AReplyWithoutTheRightSignatureIsAFailedCall()
    {
        var other = await Post((request, _) => Task.FromResult(FakeService.Signed(RandomNumberGenerator.GetBytes(32), request, 200, "{}"u8.ToArray())));
        Assert.Equal((null, "wrong signature"), (other.Body, other.Failure));
        var none = await Post((_, _) => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent("{}"u8.ToArray()) }));
        Assert.Equal((null, "wrong signature"), (none.Body, none.Failure));
    }

    [Fact]
    public async Task AReplyAboveTheCapIsAFailedCall()
    {
        Assert.Equal("too large", (await Post((request, _) => Task.FromResult(FakeService.Signed(Secret, request, 200, new byte[101])))).Failure);
        Assert.Null((await Post((request, _) => Task.FromResult(FakeService.Signed(Secret, request, 200, new byte[100])))).Failure);
        // a reply without a length is counted as it is read
        Assert.Equal("too large", (await Post((request, _) =>
        {
            var response = FakeService.Signed(Secret, request, 200, []);
            response.Content = new StreamContent(new NoLength(new byte[101]));
            return Task.FromResult(response);
        })).Failure);
    }

    sealed class NoLength(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task TheRealClientFollowsNoRedirect()
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        await using var app = builder.Build();
        var followed = 0;
        app.MapPost("/v1/sync", () => Results.Redirect("/elsewhere", preserveMethod: true));
        app.Map("/elsewhere", () => { followed++; return Results.Ok(); });
        await app.StartAsync(TestContext.Current.CancellationToken);
        var client = new SeamClient(SeamClient.DefaultHttp(), new Uri(app.Urls.First()), [Secret], () => 0);
        var reply = await client.PostAsync("/v1/sync", "{}"u8.ToArray(), 100, TimeSpan.FromSeconds(10));
        Assert.Equal(("status 307", 0), (reply.Failure, followed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARotationFileSignsWithItsFirstLineAndTakesAReplySignedWithEither(bool swapped)
    {
        var file = Path.GetTempFileName();
        try
        {
            var keys = new[] { RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(48) };
            if (swapped) Array.Reverse(keys);
            File.WriteAllText(file, $"{Convert.ToBase64String(keys[0])}\r\n{Convert.ToBase64String(keys[1])}\r\n");
            foreach (var (answering, failure) in new[] { (keys[0], (string?)null), (keys[1], null), (Secret, "wrong signature") })
            {
                var service = new Lambda(async (request, ct) =>
                {
                    var body = await request.Content!.ReadAsByteArrayAsync(ct);
                    var text = $"POST\n/v1/sync\n{request.Headers.GetValues("X-Seam-Time").Single()}\n{request.Headers.GetValues("X-Seam-Nonce").Single()}\n{Convert.ToHexStringLower(SHA256.HashData(body))}";
                    Assert.Equal(SeamClient.Sign(keys[0], text), request.Headers.GetValues("X-Seam-Signature").Single());
                    return FakeService.Signed(answering, request, 200, "{}"u8.ToArray());
                });
                var client = new SeamClient(new HttpClient(service), new Uri("https://service.test"), SeamSettings.Secrets(file), () => 0);
                Assert.Equal(failure, (await client.PostAsync("/v1/sync", "{}"u8.ToArray(), 100, TimeSpan.FromSeconds(10))).Failure);
            }
        }
        finally { File.Delete(file); }
    }
}

public class SeamRefsTests
{
    [Fact]
    public void TheKeyedValuesAreTheSameForTheSameServerKey()
    {
        // computed apart, from the invented server key 0..31: a changed label or derivation would make every value the service has stored unknown
        var refs = new SeamRefs([.. Enumerable.Range(0, 32).Select(i => (byte)i)]);
        Assert.Equal("0751b216", refs.Fingerprint);
        Assert.Equal("bd7a4d5c6c3cd65da2bf7635ba455f4e", refs.Player("76561190000002001"));
        Assert.Equal("354291d25e259c7536fdc2cac99bc841", refs.Run("invented-launch"));
        Assert.Equal("faf223b8763fd5705f0a99ac2fd65933", refs.Hunt(5, 1700000000.5));
        Assert.Equal("33dbee7c", refs.Life(1700000000));
    }
}

[Collection("ProcessState")]  // the entry point swaps the console, the exit hook and Scoring's config
public class SeamCommandTests : IDisposable
{
    const string Steam = "76561190000002001";  // invented

    readonly ProgramHost host = new();

    public void Dispose() => host.Dispose();

    [Fact]
    public void ThePlayerRefCommandAnswersAndMakesNoKey()
    {
        var state = host.Open();
        state.CreateAccount(1001, "player_one", Steam);
        var key = Path.Combine(host.Data, "state.db.jwtkey");
        File.Delete(key);
        var (code, _, err) = host.Run(["admin", "player-ref", "--handle", "player_one"]);
        Assert.Equal(1, code);
        Assert.Contains("jwtkey", err);
        Assert.False(File.Exists(key));

        File.WriteAllBytes(key, [.. Enumerable.Range(0, 32).Select(i => (byte)i)]);
        const string want = """{"ref":"bd7a4d5c6c3cd65da2bf7635ba455f4e","account":1001,"handle":"player_one"}""";
        foreach (var (option, value) in new[] { ("--handle", "player_one"), ("--account", "1001"), ("--hash", "bd7a4d5c6c3cd65da2bf7635ba455f4e") })
        {
            var (ok, text, error) = host.Run(["admin", "player-ref", option, value]);
            Assert.True(ok == 0, error);
            Assert.Contains(want, text);
        }
        foreach (var words in new[] { new[] { "--handle", "nobody" }, ["--account", "x"], ["--hunt", "999"], ["--handle"], ["--handle", "a", "--account", "1"] })
            Assert.Equal(1, host.Run(["admin", "player-ref", .. words]).Code);
    }
}

public class SeamQueueTests
{
    static void Add(SeamQueue queue, string player, int number, bool events = true, int perPlayer = 600, int size = 1) =>
        queue.Add(player, "life", "run", "hunt", !events, 1000, at => [.. Enumerable.Repeat((byte)number, size)], perPlayer);

    static int[] Numbers(SeamBatch batch) => [.. batch.Entries.Select(e => (int)e.Json[0])];

    [Fact]
    public void APlayersQueueDropsTheOldestWithoutEventsFirstThenTheOldestAndCountsEveryDrop()
    {
        var queue = new SeamQueue();
        Add(queue, "a", 1, perPlayer: 3);
        Add(queue, "a", 2, events: false, perPlayer: 3);
        Add(queue, "a", 3, events: false, perPlayer: 3);
        Add(queue, "a", 4, perPlayer: 3);
        Add(queue, "a", 5, perPlayer: 3);
        Add(queue, "a", 6, perPlayer: 3);
        var batch = queue.Take(100);
        Assert.Equal([4, 5, 6], Numbers(batch));
        var (of, beats, withEvents) = Assert.Single(batch.Lost);
        Assert.Equal((("run", "a", "hunt"), 3L, 1L), ((of.Run, of.Player, of.Hunt), beats, withEvents));
    }

    [Fact]
    public void TheNotedTimesOfPlayersThatNeedNoneAreDropped()
    {
        var queue = new SeamQueue();
        for (var i = 0; i < SeamLimits.Notes; i++)
            Add(queue, "p" + i, 1);
        Assert.Equal(SeamLimits.Notes, queue.Stamps);
        queue.Add("late", "life", "run", "hunt", false, 1001, _ => [1], 600);  // every earlier time is past: the clock alone keeps those players' times apart
        Assert.Equal(1, queue.Stamps);
    }

    [Fact]
    public void AllEntriesTogetherStayUnderTheByteCapByCuttingTheLongestQueue()
    {
        var queue = new SeamQueue();
        var size = (int)(SeamLimits.QueueBytes / 4);
        Add(queue, "a", 1, size: size);
        Add(queue, "a", 2, size: size);
        Add(queue, "a", 3, size: size);
        Add(queue, "b", 4, size: size);
        Add(queue, "c", 5, size: size);
        Assert.Equal(4, queue.Count);
        Assert.Equal("a", Assert.Single(queue.Take(0).Lost).Of.Player);
    }

    [Fact]
    public void ACallTakesThePlayersInTurnUpToItsBoundsAndSaysWhetherMoreWait()
    {
        var queue = new SeamQueue();
        foreach (var n in new[] { 1, 2, 3 }) Add(queue, "a", n);
        Add(queue, "b", 4);
        Add(queue, "c", 5);
        Add(queue, "c", 6);
        var first = queue.Take(4);
        Assert.Equal([1, 4, 5, 2], Numbers(first));
        Assert.True(first.More);
        var second = queue.Take(4);
        Assert.Equal([6, 3], Numbers(second));
        Assert.False(second.More);

        foreach (var n in new[] { 1, 2, 3 }) Add(queue, "a", n, size: SeamLimits.BatchBytes / 2);
        Assert.Equal([1, 2], Numbers(queue.Take(500)));
    }

    [Fact]
    public void ARestoredBatchGoesBackInFrontAndNoTwoEntriesOfAPlayerShareATime()
    {
        var queue = new SeamQueue();
        var times = new List<long>();
        for (var n = 1; n <= 3; n++)
        {
            var number = n;
            queue.Add("a", "life", null, null, false, 5000, at => { times.Add(at); return [(byte)number]; }, 600);
        }
        Assert.Equal([5000, 5001, 5002], times);
        var batch = queue.Take(2);
        Add(queue, "a", 4);
        queue.Sent("run-1");
        queue.Restore(batch, 600);
        var again = queue.Take(100);
        Assert.Equal([1, 2, 3, 4], Numbers(again));
        Assert.Equal(["run-1"], again.Sent);
    }
}

/// <summary>The server with the anti-cheat service on, against the fake one.</summary>
public class SeamTests : StateTestBase
{
    const long Player = 1001;
    const string Steam = "76561190000002001";  // invented

    static readonly JsonObject Hosts = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    readonly FakeService service = new();
    readonly ConcurrentQueue<string> log = new();
    double now = 1_800_000_000;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    State NewState()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        state.Clock = () => now;
        if (state.Store.AccountBySteam(Steam) is null) state.CreateAccount(Player, "player_one", Steam);
        return state;
    }

    JsonObject Cfg(string? mode = "observe", string? address = "https://service.test")
    {
        var cfg = Hosts.DeepClone().AsObject();
        var secret = Path.Combine(tmp, "secret");
        File.WriteAllText(secret, Convert.ToBase64String(service.Key));
        if (mode is not null) cfg[SeamSettings.Mode] = mode;
        if (address is not null) cfg[SeamSettings.Service] = address;
        cfg[SeamSettings.SecretFile] = secret;
        return cfg;
    }

    Task<Loopback> Start(JsonObject cfg, bool defaultClient = false) =>
        Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, trustedProxies: [IPNetwork.Parse("127.0.0.0/8")],
            seamHttp: defaultClient ? null : new HttpClient(service), seamLog: log.Enqueue);

    /// <summary>A started server whose prefixes have arrived.</summary>
    async Task<(Loopback Server, Seam Seam)> Observe()
    {
        NewState();
        var server = await Start(Cfg());
        var seam = server.Services.GetRequiredService<Seam>();
        await seam.SyncAsync();
        return (server, seam);
    }

    string Cookie() => $"{SignIn.SessionCookie}={state.Store.CreateWebSession(Player, TimeSpan.FromDays(3650))}";

    static Task<Reply> Launch(Loopback server, string cookie, string form = "") => server.SendAsync("POST", "web.test", "/auth/launch",
        [("X-Requested-With", "XMLHttpRequest"), ("Cookie", cookie), ("Content-Type", "application/x-www-form-urlencoded"), ("User-Agent", "HunterResurgence-Launcher/0.99.0")],
        Encoding.UTF8.GetBytes(form));

    Task<Reply> Beat(Loopback server, string body = """{"events": []}""", params (string, string)[] more) => server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT,
        [("X-Hun-Session", state.Store.CreateToken(Player, Lifetimes.Session, launch: "launcha")), .. more], Encoding.UTF8.GetBytes(body));

    static Task<Reply> Get(Loopback server, string path, string from = "198.51.100.1", string method = "GET", params (string, string)[] more) =>
        server.SendAsync(method, "web.test", path, [("X-Forwarded-For", from), .. more]);

    static string Header(Reply reply, string name) => reply.Headers.FirstOrDefault(h => h.Name == name).Value;

    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) await Task.Delay(10, Ct);
        Assert.True(done());
    }

    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static JsonObject Extra(byte[] file) => new()
    {
        ["seed"] = new string('a', 32), ["launchId"] = "invented-launch", ["payload"] = new JsonObject { ["version"] = 3, ["sha256"] = Sha(file) },
    };

    [Fact]
    public async Task OffOpensNoConnectionAndEveryReplyIsAsWithoutTheSettings()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        async Task<List<string>> Replies(JsonObject cfg)
        {
            NewState();
            await using var server = await Start(cfg, defaultClient: true);
            var replies = new List<string>();
            void Keep(Reply r) => replies.Add($"{r.Status} {r.Source} {string.Join(',', r.Headers.Select(h => h.Name))} "
                + (JsonNode.Parse(r.Body.Length > 0 && r.Body[0] == '{' ? r.Body : "{}"u8.ToArray()) is JsonObject o && o.ContainsKey("url") ? "url" : Convert.ToBase64String(r.Body)));
            Keep(await Launch(server, Cookie()));
            Keep(await Beat(server));
            Keep(await Get(server, "/auth/x/unknown"));
            Keep(await Get(server, "/auth/x/unknown", method: "POST"));
            Keep(await Get(server, "/auth/payload/" + new string('a', 64)));
            now += 3600;
            await server.Services.GetRequiredService<Seam>().HourlyAsync();
            return replies;
        }
        var without = await Replies(Cfg(mode: null, address: null));
        var off = await Replies(Cfg("off", address));
        Assert.Equal(without, off);
        Assert.False(listener.Pending());
        listener.Stop();
    }

    [Theory]
    [InlineData("off", "https://service.test", "off", "off", "set")]
    [InlineData("observe", null, "observe", "off", "unset")]
    [InlineData("enforce", null, "enforce", "off", "unset")]
    [InlineData("observe", "https://service.test", "observe", "observe", "set")]
    public async Task TheStatusLineIsWrittenAtTheStartAndOnceAnHourAndWithoutAnAddressNothingIsCalled(string mode, string? address, string configured, string effective, string set)
    {
        NewState();
        await using var server = await Start(Cfg(mode, address));
        var seam = server.Services.GetRequiredService<Seam>();
        var first = $"seam: configured {configured}, effective {effective}, address {set}, client {(effective == "off" ? "none" : "yes")}, calls 0, failed 0, busy 0";
        Assert.Equal(first, log.First());
        if (effective == "off")
        {
            await Launch(server, Cookie());
            await seam.HourlyAsync();
            Assert.Equal([first, first], log);
            Assert.Empty(service.Calls);
        }
        else
        {
            await Until(() => service.Sent("sync").Length > 0);
            await seam.HourlyAsync();
            Assert.Matches($@"\Aseam: configured observe, effective observe, address set, client yes, calls \d+, failed 0, busy 0\z", log.Last());
        }
    }

    [Fact]
    public async Task TheCallsGoToTheirV1PathsWhateverThePlayersRequestSays()
    {
        var (server, seam) = await Observe();
        await using var _ = server;
        await Launch(server, Cookie());
        await Get(server, "/auth/x/%2e%2e/v1/forget?to=https://elsewhere.test");
        await seam.HourlyAsync();
        Assert.Equal(["/v1/forget", "/v1/relay", "/v1/start", "/v1/sync"], service.Calls.Select(c => c.Url.AbsolutePath).Distinct().Order());
        Assert.All(service.Calls, c => Assert.Equal(("service.test", ""), (c.Url.Host, c.Url.Query)));
    }

    [Fact]
    public async Task ALaunchTellsTheServiceAndItsExtraFieldsJoinTheReply()
    {
        byte[] file = [1, 2, 3];  // invented
        service.File = file;
        var (server, _) = await Observe();
        await using var __ = server;
        var today = JsonNode.Parse((await Launch(server, Cookie())).Body)!.AsObject();
        Assert.Equal(["url"], today.Select(p => p.Key));

        service.Extra = Extra(file);
        var reply = await Launch(server, Cookie(), "reserve=1&lodge=11");
        var body = JsonNode.Parse(reply.Body)!.AsObject();
        Assert.Equal(["url", "seed", "launchId", "payload"], body.Select(p => p.Key));
        Assert.True(JsonNode.DeepEquals(service.Extra["payload"], body["payload"]));

        var start = service.Sent("start")[^1];
        Assert.Equal(["run", "player", "life", "key", "boot", "at", "kind", "launcher", "mode", "have"], start.Select(p => p.Key));
        var refs = new SeamRefs(state.Store.JwtKey);
        var launch = state.Store.LaunchOf(((string)body["url"]!).Split('/')[3]);
        Assert.Equal((refs.Run(launch!), refs.Player(Steam), refs.Fingerprint, "hunt", "0.99.0", "observe", (long)(now * 1000)),
            ((string)start["run"]!, (string)start["player"]!, (string)start["key"]!, (string)start["kind"]!, (string)start["launcher"]!, (string)start["mode"]!, (long)start["at"]!));
        Assert.Matches(@"\A[0-9a-f]{8}\z", (string)start["life"]!);
        Assert.Equal(Sha(file), (string?)start["have"]![0]);
        Assert.Equal("none", (string?)service.Sent("start")[0]["kind"]);
    }

    [Fact]
    public async Task ExtraFieldsThatAreNotWholeAndRightAreDroppedAsOne()
    {
        byte[] file = [1, 2, 3];
        service.File = file;
        var (server, seam) = await Observe();
        await using var _ = server;
        var cookie = Cookie();
        var bad = new List<JsonNode>();
        void Bad(Action<JsonObject> change)
        {
            var extra = Extra(file);
            change(extra);
            bad.Add(extra);
        }
        Bad(e => e.Remove("seed"));
        Bad(e => e["seed"] = new string('a', 31));
        Bad(e => e["seed"] = new string('g', 32));
        Bad(e => e["launchId"] = "");
        Bad(e => e["launchId"] = new string('a', 64));
        Bad(e => e["launchId"] = "tab\there");
        Bad(e => e["other"] = 1);
        Bad(e => e["payload"]!["version"] = -1);
        Bad(e => e["payload"]!["version"] = 2147483648);
        Bad(e => e["payload"]!["version"] = "3");
        Bad(e => e["payload"]!["sha256"] = Sha(file).ToUpperInvariant());
        Bad(e => e["payload"]!["sha256"] = Sha([9]));  // a file the server does not hold
        Bad(e => e["payload"]!["url"] = "x");
        bad.Add("text");
        foreach (var extra in bad)
        {
            service.Extra = extra;
            var reply = await Launch(server, cookie);
            Assert.Equal((200, "url"), (reply.Status, string.Join(',', JsonNode.Parse(reply.Body)!.AsObject().Select(p => p.Key))));
        }
        await seam.SyncAsync();
        Assert.Empty(service.Sent("sync").SelectMany(s => s["sent"]!.AsArray()));
        service.Extra = Extra(file);
        await Launch(server, cookie);
        await seam.SyncAsync();
        Assert.Single(service.Sent("sync").SelectMany(s => s["sent"]!.AsArray()));
    }

    [Fact]
    public async Task ASlowStartDelaysTheLaunchByAtMostTwoSecondsAndThreeFailuresPauseIt()
    {
        var (server, _) = await Observe();
        await using var __ = server;
        var cookie = Cookie();
        var held = TimeSpan.Zero;  // how long the launch left its call with the service
        service.Answer = async (path, _, ct) =>
        {
            if (path != "/v1/start") return null;
            var call = Stopwatch.StartNew();
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            finally { held = call.Elapsed; }
            return null;
        };
        var watch = Stopwatch.StartNew();
        var reply = await Launch(server, cookie);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(10));
        Assert.InRange(held, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4));
        Assert.Equal((200, "url"), (reply.Status, string.Join(',', JsonNode.Parse(reply.Body)!.AsObject().Select(p => p.Key))));

        service.Answer = (path, _, _) => Task.FromResult<(int, JsonNode?)?>(path == "/v1/start" ? (500, null) : null);
        await Launch(server, cookie);
        await Launch(server, cookie);
        Assert.Equal(3, service.Sent("start").Length);
        Assert.Equal(200, (await Launch(server, cookie)).Status);
        Assert.Equal(3, service.Sent("start").Length);  // paused
        now += 10;
        service.Answer = null;
        await Launch(server, cookie);
        Assert.Equal(4, service.Sent("start").Length);
    }

    /// <summary>Replies that are signed rightly and cannot be read: no text in a name or a string (a lone surrogate, bytes that are no UTF-8), no JSON, no object, a name twice.</summary>
    public static TheoryData<string> Malformed => new()
    {
        """{"\ud800":1}""", """{"extra":{"\ud800":1}}""", """{"extra":{"seed":"\ud800"},"admit":[{"path":"\ud800","seconds":1}]}""",
        """{"list":1,"players":[{"player":"\ud800","life":"a"}]}""", "{\"a\":\"\u00ff\"}", "not json", "[]", """{"a":1,"a":2}""",
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task AMalformedReplyOfAnyCallIsAFailedCall(string reply)
    {
        var (server, seam) = await Observe();
        await using var _ = server;
        var cookie = Cookie();
        // one byte per character: the high one is then no UTF-8
        service.Raw = _ => Encoding.Latin1.GetBytes(reply);
        for (var i = 0; i < 4; i++)
        {
            var launched = await Launch(server, cookie);
            Assert.Equal((200, "url"), (launched.Status, string.Join(',', JsonNode.Parse(launched.Body)!.AsObject().Select(p => p.Key))));
        }
        Assert.Equal(3, service.Sent("start").Length);  // paused after three

        var relayed = await Get(server, "/auth/x/unknown");
        Assert.Equal((503, "5"), (relayed.Status, Header(relayed, "Retry-After")));

        var before = service.Sent("sync").Length;
        await Beat(server);
        await Until(() => service.Sent("sync").Skip(before).Any(s => s["beats"]!.AsArray().Count == 1));
        service.Raw = null;
        await seam.SyncAsync();
        Assert.Single(service.Sent("sync")[^1]["beats"]!.AsArray());  // kept, and sent again

        service.Raw = _ => Encoding.Latin1.GetBytes(reply);
        await seam.HourlyAsync();
    }

    [Fact]
    public async Task TwoStartsOfAPlayerRunOneAfterTheOtherAndAHangUpCancelsNeither()
    {
        var (server, _) = await Observe();
        await using var __ = server;
        var cookie = Cookie();
        var release = new TaskCompletionSource();
        int running = 0, most = 0, finished = 0;
        service.Answer = async (path, _, ct) =>
        {
            if (path != "/v1/start") return null;
            most = Math.Max(most, Interlocked.Increment(ref running));
            await release.Task.WaitAsync(ct);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref finished);
            return null;
        };
        using var hangUp = new CancellationTokenSource();
        var request = new HttpRequestMessage(HttpMethod.Post, "http://web.test/auth/launch");
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("User-Agent", "HunterResurgence-Launcher/0.99.0");
        var first = server.Http.SendAsync(request, hangUp.Token);
        await Until(() => service.Sent("start").Length == 1);
        var second = Launch(server, cookie);
        await Task.Delay(100, Ct);
        await hangUp.CancelAsync();
        await Task.Delay(100, Ct);
        Assert.Single(service.Sent("start"));
        release.SetResult();
        Assert.Equal(200, (await second).Status);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Until(() => finished == 2);
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task AHeldFileIsServedToASignedInPlayerAndSurvivesARestartUnlessItChanged()
    {
        byte[] file = [4, 5, 6];
        service.File = file;
        var (server, _) = await Observe();
        var cookie = Cookie();
        var path = "/auth/payload/" + Sha(file);
        await using (server)
        {
            var reply = await Get(server, path, more: ("Cookie", cookie));
            Assert.Equal(200, reply.Status);
            Assert.Equal(file, reply.Body);
            Assert.Equal(("application/octet-stream", "nosniff", "no-store", "sandbox", "attachment"),
                (Header(reply, "Content-Type"), Header(reply, "X-Content-Type-Options"), Header(reply, "Cache-Control"), Header(reply, "Content-Security-Policy"), Header(reply, "Content-Disposition")));
            Assert.Equal(401, (await Get(server, path)).Status);
            Assert.Equal(404, (await Get(server, "/auth/payload/" + Sha([1]), more: ("Cookie", cookie))).Status);
        }
        service.File = null;
        await using (var again = await Start(Cfg()))
            Assert.Equal(file, (await Get(again, path, more: ("Cookie", cookie))).Body);
        File.WriteAllBytes(Path.Combine(tmp, "seam", Sha(file) + ".bin"), [7]);
        await using (var changed = await Start(Cfg()))
            Assert.Equal(404, (await Get(changed, path, more: ("Cookie", cookie))).Status);
    }

    [Fact]
    public async Task TheLastFourFilesAreKeptAndOneALaunchNamedStaysTenMinutes()
    {
        var (server, seam) = await Observe();
        await using var _ = server;
        var cookie = Cookie();
        async Task Send(byte n)
        {
            service.File = [n];
            now += 1;
            await seam.SyncAsync();
        }
        async Task<string> Held()
        {
            var held = new List<int>();
            for (byte n = 1; n <= 7; n++)
                if ((await Get(server, "/auth/payload/" + Sha([n]), more: ("Cookie", cookie))).Status == 200)
                    held.Add(n);
            return string.Join(' ', held);
        }
        foreach (byte n in new byte[] { 1, 2, 3, 4, 5 }) await Send(n);
        Assert.Equal("2 3 4 5", await Held());
        service.File = null;
        service.Extra = Extra([2]);
        await Launch(server, cookie);
        await Send(6);
        Assert.Equal("2 4 5 6", await Held());
        foreach (byte n in new byte[] { 4, 5, 6 })
        {
            service.Extra = Extra([n]);
            await Launch(server, cookie);
        }
        await Send(7);  // every place is named: refused
        Assert.Equal("2 4 5 6", await Held());
        now += 600;
        await Send(7);
        Assert.Equal("4 5 6 7", await Held());
    }

    [Fact]
    public async Task OnlyUnknownGetsAndPostsUnderANamedPrefixAreRelayed()
    {
        NewState();
        var cookie = Cookie();
        var paths = new[] { "/auth/jwt/refresh", "/auth/me", "/auth/launch", "/auth/species_content", "/auth/y/unknown", "/auth/x" };
        async Task<List<string>> Today(Loopback server)
        {
            var replies = new List<string>();
            foreach (var path in paths)
                foreach (var method in new[] { "GET", "POST" })
                {
                    var r = await Get(server, path, method: method);
                    replies.Add($"{method} {path} {r.Status} {r.Source} {Convert.ToBase64String(r.Body)}");
                }
            var put = await Get(server, "/auth/x/unknown", method: "PUT");
            replies.Add($"PUT {put.Status} {put.Source}");
            return replies;
        }
        List<string> off;
        await using (var server = await Start(Cfg("off")))
            off = await Today(server);
        await using (var server = await Start(Cfg()))
        {
            await server.Services.GetRequiredService<Seam>().SyncAsync();
            Assert.Equal(off, await Today(server));
            Assert.Empty(service.Sent("relay"));
            foreach (var method in new[] { "GET", "POST" })
            {
                var reply = await Get(server, "/auth/x/some/thing?q=1", method: method, more: ("Cookie", cookie));
                Assert.Equal((200, "relayed"), (reply.Status, Encoding.UTF8.GetString(reply.Body)));
                Assert.Equal(("application/octet-stream", "sandbox", "attachment", "no-store"),
                    (Header(reply, "Content-Type"), Header(reply, "Content-Security-Policy"), Header(reply, "Content-Disposition"), Header(reply, "Cache-Control")));
            }
            var sent = service.Sent("relay")[^1];
            Assert.Equal(["method", "path", "headers", "body", "player", "from"], sent.Select(p => p.Key));
            Assert.Equal(("POST", "/auth/x/some/thing", new SeamRefs(state.Store.JwtKey).Player(Steam)), ((string)sent["method"]!, (string)sent["path"]!, (string)sent["player"]!));
        }
    }

    [Fact]
    public async Task BeforeAnyPrefixUnknownPathsAnswer503AndAFailedCallIsNeverA4xx()
    {
        service.Answer = (path, _, _) => Task.FromResult<(int, JsonNode?)?>((500, null));
        NewState();
        await using var server = await Start(Cfg());
        var seam = server.Services.GetRequiredService<Seam>();
        var early = await Get(server, "/auth/y/unknown");
        Assert.Equal((503, "5"), (early.Status, Header(early, "Retry-After")));
        Assert.Equal(401, (await Get(server, "/auth/me")).Status);

        service.Answer = null;
        await seam.SyncAsync();
        foreach (var answer in new (int, JsonNode?)[] { (500, null), (404, null), (302, null), (200, new JsonObject { ["status"] = 302 }), (200, new JsonObject { ["status"] = 100 }), (200, "text") })
        {
            service.Answer = (path, _, _) => Task.FromResult<(int, JsonNode?)?>(path == "/v1/relay" ? answer : null);
            var reply = await Get(server, "/auth/x/unknown", from: $"198.51.100.{Random.Shared.Next(2, 250)}");
            Assert.Equal((503, "5"), (reply.Status, Header(reply, "Retry-After")));
        }
        service.Answer = (path, _, _) => Task.FromResult<(int, JsonNode?)?>(path == "/v1/relay" ? (200, new JsonObject { ["status"] = 418, ["retryAfter"] = 7, ["body"] = "" }) : null);
        var refused = await Get(server, "/auth/x/unknown", from: "203.0.113.9");
        Assert.Equal((418, "7"), (refused.Status, Header(refused, "Retry-After")));
        var calls = service.Sent("relay").Length;
        Assert.Equal(413, (await server.SendAsync("POST", "web.test", "/auth/x/unknown", body: new byte[SeamLimits.RelayBody + 1])).Status);
        await state.Ips.BanAsync("203.0.113.66", "");
        Assert.Equal(403, (await Get(server, "/auth/x/unknown", from: "203.0.113.66")).Status);
        Assert.Equal(calls, service.Sent("relay").Length);
    }

    [Fact]
    public async Task CookiesTokensAndTheSessionHeaderAreNeverSent()
    {
        var (server, seam) = await Observe();
        await using var _ = server;
        var cookie = Cookie();
        var token = state.Store.CreateToken(Player, Lifetimes.Session, launch: "launcha");
        (string, string)[] secrets = [("Cookie", cookie), ("Authorization", "Bearer " + token), ("X-Hun-Session", token), ("X-Hun-Kept", "yes")];
        await Get(server, "/auth/x/unknown?oauth_access_token=" + token, more: secrets);
        await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, secrets, """{"events": []}"""u8.ToArray());
        await Launch(server, cookie);
        await Until(() => service.Sent("sync").Any(s => s["beats"]!.AsArray().Count > 0));
        await seam.SyncAsync();
        var all = string.Concat(service.Calls.Select(c => c.Text));
        foreach (var secret in new[] { token, cookie.Split('=')[1], "X-Hun-Session", "Cookie", "Authorization", Steam, "player_one" })
            Assert.DoesNotContain(secret, all);
        Assert.Equal("""{"X-Hun-Kept":"yes"}""", service.Sent("relay")[0]["headers"]!.ToJsonString());
        Assert.Equal("""{"X-Hun-Kept":"yes"}""", service.Sent("sync").SelectMany(s => s["beats"]!.AsArray()).First()!["headers"]!.ToJsonString());
    }

    [Fact]
    public async Task TheSharedPathsHaveEightSlotsAndEachAddressTwoAtOnceAndThirtyAMinute()
    {
        var (server, seam) = await Observe();
        await using var _ = server;
        var release = new TaskCompletionSource();
        var held = 0;
        service.Answer = async (path, body, ct) =>
        {
            if (path == "/v1/relay" && (string?)body["path"] == "/auth/x/held")
            {
                Interlocked.Increment(ref held);
                await release.Task.WaitAsync(ct);
            }
            return null;
        };
        var waiting = new List<Task<Reply>>();
        for (var address = 1; address <= 4; address++)
            for (var i = 0; i < 2; i++)
                waiting.Add(Get(server, "/auth/x/held", $"198.51.100.{address}"));
        await Until(() => held == 8);
        var third = await Get(server, "/auth/x/other", "198.51.100.1");
        Assert.Equal((429, "60"), (third.Status, Header(third, "Retry-After")));
        var ninth = await Get(server, "/auth/x/other", "198.51.100.9");
        Assert.Equal((503, "5"), (ninth.Status, Header(ninth, "Retry-After")));
        release.SetResult();
        Assert.All(await Task.WhenAll(waiting), r => Assert.Equal(200, r.Status));

        for (var i = 0; i < 30; i++)
            Assert.Equal(200, (await Get(server, "/auth/x/other", "203.0.113.1")).Status);
        Assert.Equal(429, (await Get(server, "/auth/x/other", "203.0.113.1")).Status);
        now += 60;
        Assert.Equal(200, (await Get(server, "/auth/x/other", "203.0.113.1")).Status);
        await seam.SyncAsync();
        Assert.Equal(3, service.Sent("sync").Sum(s => (long)s["busy"]!));
        Assert.Empty(service.Sent("sync").SelectMany(s => s["missed"]!.AsArray()));
    }

    [Fact]
    public async Task AdmittedPathsHaveTheirOwnSlotsOneCallEachAtATimeEightInAllAndReportWhatFailedOrWasSlow()
    {
        service.Admit = new JsonArray(
            new JsonObject { ["path"] = "/auth/x/first", ["seconds"] = 600 }, new JsonObject { ["path"] = "/auth/x/slow", ["seconds"] = 600 },
            new JsonObject { ["path"] = "/auth/x/broken", ["seconds"] = 600 }, new JsonObject { ["path"] = "/other", ["seconds"] = 600 });
        var (server, seam) = await Observe();
        await using var _ = server;
        await Launch(server, Cookie());
        var release = new TaskCompletionSource();
        int held = 0, inFirst = 0;
        service.Answer = async (path, body, ct) =>
        {
            if (path != "/v1/relay") return null;
            switch ((string?)body["path"])
            {
                case "/auth/x/held": Interlocked.Increment(ref held); await release.Task.WaitAsync(ct); break;
                case "/auth/x/first": Interlocked.Increment(ref inFirst); await release.Task.WaitAsync(ct); break;
                case "/auth/x/slow": now += 3; break;
                case "/auth/x/broken": return (500, null);
            }
            return null;
        };
        // every shared slot is taken; the admitted paths still get through, one call at a time each
        var shared = Enumerable.Range(1, 8).Select(i => Get(server, "/auth/x/held", $"198.51.100.{i}")).ToList();
        await Until(() => held == 8);
        var first = new[] { Get(server, "/auth/x/first"), Get(server, "/auth/x/first") };
        await Until(() => inFirst == 1);
        await Task.Delay(200, Ct);
        Assert.Equal(1, inFirst);
        release.SetResult();
        Assert.All(await Task.WhenAll([.. first, .. shared]), r => Assert.Equal(200, r.Status));
        await seam.SyncAsync();
        Assert.Empty(service.Sent("sync").SelectMany(s => s["missed"]!.AsArray()));

        for (var i = 3; i <= 8; i++)
            Assert.Equal(200, (await Get(server, "/auth/x/first")).Status);
        Assert.Equal(429, (await Get(server, "/auth/x/first")).Status);
        Assert.Equal(200, (await Get(server, "/auth/x/slow")).Status);
        Assert.Equal(503, (await Get(server, "/auth/x/broken")).Status);
        await seam.SyncAsync();
        Assert.Equal(["/auth/x/slow", "/auth/x/broken"], service.Sent("sync").SelectMany(s => s["missed"]!.AsArray()).Select(m => (string)m!));
        Assert.Equal(0, service.Sent("sync").Sum(s => (long)s["busy"]!));

        now += 600;  // its time is over: a path like any other
        Assert.Equal(200, (await Get(server, "/auth/x/first", "203.0.113.5")).Status);
    }

    /// <summary>A request written by hand to the test server, whose reply the caller reads or not.</summary>
    static async Task<TcpClient> Raw(Loopback server, string head, int address, int times = 1, params string[] headers)
    {
        var port = new Uri(server.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()).Port;
        var client = new TcpClient { ReceiveBufferSize = 1024 };
        await client.ConnectAsync(IPAddress.Loopback, port, Ct);
        var request = $"{head} HTTP/1.1\r\nHost: web.test\r\nX-Forwarded-For: 198.51.100.{address}\r\n" + string.Concat(headers.Select(h => h + "\r\n")) + "\r\n";
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(request, times))), Ct);
        return client;
    }

    static async Task<string> StatusLine(TcpClient client)
    {
        var first = new byte[12];
        await client.GetStream().ReadExactlyAsync(first, Ct);
        return Encoding.ASCII.GetString(first);
    }

    /// <summary>Waits until the pipelined requests of readers that take nothing go no further: each has then a reply it cannot write. The loopback takes some megabytes first.</summary>
    async Task Stalled()
    {
        for (var calls = 0; calls == 0 || calls != service.Sent("relay").Length;)
        {
            calls = service.Sent("relay").Length;
            await Task.Delay(1500, Ct);
        }
    }

    [Fact]
    public async Task APlayersAdmittedCallsRunOneAtATimeAndNoMoreRequestsWaitThanAPathTakesCalls()
    {
        service.Admit = new JsonArray(new JsonObject { ["path"] = "/auth/x/first", ["seconds"] = 600 }, new JsonObject { ["path"] = "/auth/x/second", ["seconds"] = 600 });
        var (server, _) = await Observe();
        await using var __ = server;
        await Launch(server, Cookie());
        var release = new TaskCompletionSource();
        service.Answer = async (path, _, ct) =>
        {
            if (path == "/v1/relay") await release.Task.WaitAsync(ct);
            return null;
        };
        var first = Get(server, "/auth/x/first");
        await Until(() => service.Sent("relay").Length == 1);
        var second = Get(server, "/auth/x/second");
        await Task.Delay(200, Ct);
        Assert.Single(service.Sent("relay"));  // the other admitted path of the same launch waits

        // one call of the path runs, so seven more wait and the eighth of these, whichever arrives last, is refused at once
        var waiting = Enumerable.Range(0, 8).Select(_ => Get(server, "/auth/x/first")).ToList();
        var refused = await Task.WhenAny(waiting);
        var ninth = await refused;
        Assert.Equal((429, "5"), (ninth.Status, Header(ninth, "Retry-After")));
        waiting.Remove(refused);
        release.SetResult();
        Assert.All(await Task.WhenAll([first, second, .. waiting]), r => Assert.Equal(200, r.Status));
        Assert.Equal(9, service.Sent("relay").Length);
    }

    [Fact]
    public async Task APlayersRepliesAreWrittenOneAtATimeAndNoneWaitsPastTheCutOff()
    {
        var (server, seam) = await Observe();
        await using var _ = server;
        seam.WriteWait = TimeSpan.FromSeconds(8);
        var cookie = Cookie();
        service.Answer = (path, body, _) => Task.FromResult<(int, JsonNode?)?>(path == "/v1/relay" && (string?)body["path"] == "/auth/x/large"
            ? (200, new JsonObject { ["status"] = 200, ["body"] = Convert.ToBase64String(new byte[4 << 20]) }) : null);
        Task<Reply> Own(int from) => Get(server, "/auth/x/other", $"203.0.113.{from}", more: ("Cookie", cookie));

        using (await Raw(server, "GET /auth/x/large", 1, 8, "Cookie: " + cookie))
        {
            await Stalled();
            var watch = Stopwatch.StartNew();
            Assert.Equal(200, (await Get(server, "/auth/x/other", "203.0.113.1")).Status);  // another's reply does not wait
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), watch.Elapsed.ToString());
            Assert.Equal(200, (await Own(2)).Status);
            Assert.True(watch.Elapsed > TimeSpan.FromSeconds(3), watch.Elapsed.ToString());  // behind the unread one, until that was cut off
        }

        seam.WriteWait = TimeSpan.FromSeconds(20);
        using var reader = await Raw(server, "GET /auth/x/large", 2, 8, "Cookie: " + cookie);
        await Stalled();
        seam.WriteWait = TimeSpan.FromSeconds(1);
        var waited = Stopwatch.StartNew();
        await Assert.ThrowsAsync<HttpRequestException>(() => Own(3));  // the wait for the turn counts: cut off, not kept until the reply ahead is
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(5), waited.Elapsed.ToString());
    }

    [Fact]
    public async Task ABodyThatDoesNotArriveInTimeAnswers408()
    {
        var (server, seam) = await Observe();
        await using var _ = server;
        seam.BodyWait = TimeSpan.FromMilliseconds(300);
        using var sender = await Raw(server, "POST /auth/x/unsent", 1, 1, "Content-Length: 10");
        Assert.Equal("HTTP/1.1 408", await StatusLine(sender));
        Assert.Empty(service.Sent("relay"));
    }

    [Fact]
    public async Task TooManyOrTooLongSessionHeadersSendNone()
    {
        var (server, _) = await Observe();
        await using var __ = server;
        async Task<int> Sent(params (string, string)[] headers)
        {
            await Get(server, "/auth/x/unknown", more: headers);
            return service.Sent("relay")[^1]["headers"]!.AsObject().Count;
        }
        (string, string)[] Named(int count) => [.. Enumerable.Range(1, count).Select(i => ($"X-Hun-{i}", "v"))];
        Assert.Equal(8, await Sent(Named(8)));
        Assert.Equal(0, await Sent(Named(9)));
        Assert.Equal(1, await Sent(("X-Hun-Long", new string('v', 4096 - "X-Hun-Long".Length))));
        Assert.Equal(0, await Sent(("X-Hun-Long", new string('v', 4097 - "X-Hun-Long".Length))));
    }

    [Fact]
    public async Task AHeartbeatRefusedByTheWriteLimitIsNotQueued()
    {
        NewState();
        state.WriteLimits = State.WriteLimitsOf(JsonNode.Parse("""{"heartbeat": {"minute": 1, "day": 0}}"""));
        service.Answer = (_, _, _) => Task.FromResult<(int, JsonNode?)?>((500, null));
        await using var server = await Start(Cfg());
        Assert.Equal(200, (await Beat(server)).Status);
        Assert.Equal(429, (await Beat(server)).Status);
        Assert.Equal(1, server.Services.GetRequiredService<Seam>().Queued);
    }

    [Fact]
    public async Task ARunOfRepliesThatCannotBeUsedIsLoggedOnce()
    {
        NewState();
        var seam = new Seam(state, Cfg(), new HttpClient(service), log: log.Enqueue);
        service.Answer = (_, _, _) => Task.FromResult<(int, JsonNode?)?>((200, new JsonObject { ["changes"] = new JsonArray([.. Enumerable.Range(0, 51).Select(i => (JsonNode)i)]) }));
        for (var i = 0; i < 5; i++) await seam.SyncAsync();
        Assert.Single(log, "seam: sync failed: too many changes");
        foreach (var reply in new[] { """{"prefixes": 5}""", """{"file": "x"}""", """{"file": {"body": "!"}}""", """{"changes": {}}""" })
        {
            service.Answer = (_, _, _) => Task.FromResult<(int, JsonNode?)?>((200, JsonNode.Parse(reply)));
            Assert.False(await seam.SyncAsync());
            Assert.Null(seam.Prefixes);
        }
        Assert.Single(log);
    }

    [Fact]
    public async Task ASlowSenderAndASlowReaderHoldNoSlot()
    {
        var (server, _) = await Observe();
        await using var __ = server;
        service.Answer = (path, body, _) => Task.FromResult<(int, JsonNode?)?>(path == "/v1/relay" && (string?)body["path"] == "/auth/x/large"
            ? (200, new JsonObject { ["status"] = 200, ["body"] = Convert.ToBase64String(new byte[4 << 20]) }) : null);
        var stalled = new List<TcpClient>();
        for (var address = 1; address <= 8; address++)
        {
            stalled.Add(await Raw(server, "POST /auth/x/unsent", address, 1, "Content-Length: 10"));
            stalled.Add(await Raw(server, "GET /auth/x/large", address, 8));
        }
        await Stalled();
        for (var address = 1; address <= 8; address++)
            Assert.Equal(200, (await Get(server, "/auth/x/other", $"203.0.113.{address}")).Status);
        foreach (var client in stalled) client.Dispose();
    }

    [Fact]
    public async Task AHeartbeatIsQueuedAfterItsCommitAndItsReplyIsTheSameWhateverTheServiceDoes()
    {
        NewState();
        string today;
        await using (var off = await Start(Cfg("off")))
            today = Encoding.UTF8.GetString((await Beat(off)).Body);
        int holding = 0, ended = 0;
        service.Answer = async (_, _, ct) =>
        {
            Interlocked.Increment(ref holding);
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Interlocked.Increment(ref ended); }
            return null;
        };
        await using var server = await Start(Cfg());
        await Until(() => Volatile.Read(ref holding) == 1);  // the first `sync`
        var reply = await Beat(server, more: [("X-Hun-Kept", "yes"), ("X-Hun-Other", "too")]);
        Assert.Equal(0, Volatile.Read(ref ended));  // the reply came while the service still held that call
        Assert.Equal(today, Encoding.UTF8.GetString(reply.Body));

        var seam = new Seam(state, Cfg(), new HttpClient(service));
        state.Seam = seam;
        var from = new Req("POST", "gameserver.test", Replay.HEARTBEAT, "", _ => null, "{}"u8.ToArray(), false);
        Task<byte[]> beat;
        using (var writer = state.Store.Open())
        {
            writer.Begin();
            beat = Task.Run(() => state.HeartbeatReply(Player, "{}"u8.ToArray(), from), Ct);
            await Task.Delay(200, Ct);
            Assert.Equal((false, 0), (beat.IsCompleted, seam.Queued));
            writer.Rollback();
        }
        await beat;
        Assert.Equal(1, seam.Queued);
    }

    [Fact]
    public async Task ASyncCarriesTheFactsOfTheHeartbeats()
    {
        NewState();
        var seam = new Seam(state, Cfg(), new HttpClient(service));
        state.Seam = seam;
        state.NoteLaunch(Player, "lodge_id=100&reserve=2"u8.ToArray());
        var under = Store.Credential.OfToken(state.Store.CreateToken(Player, Lifetimes.Session, launch: "launcha"));
        var body = """{"events": [{"event": 4}, {"event": 4}, {"event": 21}, {"event": "x"}, 5]}"""u8.ToArray();
        var from = new Req("POST", "gameserver.test", Replay.HEARTBEAT, "", k => k == "X-Hun-Build" ? "7" : null, body, false) { Headers = [new("X-Hun-Build", "7"), new("Accept", "*/*")] };
        state.HeartbeatReply(Player, body, from, under);
        var many = Encoding.UTF8.GetBytes($$"""{"events": [{{string.Join(',', Enumerable.Range(100, 70).Select(n => $$"""{"event": {{n}}}"""))}}]}""");
        state.HeartbeatReply(Player, many, from, under);
        await seam.SyncAsync();
        var sync = service.Sent("sync").Single();
        Assert.Equal(["boot", "now", "key", "mode", "cursor", "have", "beats", "lost", "sent", "missed", "busy"], sync.Select(p => p.Key));
        Assert.Null(sync["cursor"]);
        var refs = new SeamRefs(state.Store.JwtKey);
        var beat = sync["beats"]![0]!.AsObject();
        Assert.Equal(["run", "player", "life", "hunt", "mode", "at", "headers", "digest", "events"], beat.Select(p => p.Key));
        using (var con = state.Store.Open(Player))
        {
            var hunt = con.Rows("SELECT id, start_ts FROM expeditions WHERE account_id = $a").Single();
            Assert.Equal((refs.Run("launcha"), refs.Player(Steam), refs.Hunt(Convert.ToInt64(hunt[0]), Convert.ToDouble(hunt[1])), Sha(body)),
                ((string)beat["run"]!, (string)beat["player"]!, (string)beat["hunt"]!, (string)beat["digest"]!));
        }
        Assert.Equal("""{"X-Hun-Build":"7"}""", beat["headers"]!.ToJsonString());
        Assert.Equal("[4,21,null]", beat["events"]!.ToJsonString());
        var cut = sync["beats"]![1]!["events"]!.AsArray();
        Assert.Equal((65, 163, null), (cut.Count, (int?)cut[63], (int?)cut[64]));
        Assert.True((long)sync["beats"]![1]!["at"]! > (long)beat["at"]!);
    }

    [Fact]
    public async Task AnEntryCarriesThePartOfItsStartOnlyOnceTheStartSaidIt()
    {
        NewState();
        var seam = new Seam(state, Cfg(), new HttpClient(service));
        state.Seam = seam;
        var from = new Req("POST", "gameserver.test", Replay.HEARTBEAT, "", _ => null, [], false);
        var said = state.Store.CreateToken(Player, Lifetimes.Session, launch: "launcha");
        var silent = state.Store.CreateToken(Player, Lifetimes.Session, launch: "launchb");
        void Beat(string token) => state.HeartbeatReply(Player, "{}"u8.ToArray(), from, Store.Credential.OfToken(token));
        Beat(said);
        state.SetSpeciesContent(Player, said, ok: false, part: "2");
        Beat(said);
        Beat(silent);
        await seam.SyncAsync();
        var beats = service.Sent("sync").Single()["beats"]!.AsArray();
        Assert.Equal([false, true, false], beats.Select(b => b!.AsObject().ContainsKey("part")));
        Assert.Equal("2", (string?)beats[1]!["part"]);
    }

    [Fact]
    public async Task EveryEntryCarriesTheLifeOfTheAccountItWasRecordedForAsStartSendsIt()
    {
        NewState();
        state.WriteLimits["heartbeat"]!["minute"] = 1;  // a player holds two entries, the third drops one
        var seam = new Seam(state, Cfg(), new HttpClient(service));
        state.Seam = seam;
        var from = new Req("POST", "gameserver.test", Replay.HEARTBEAT, "", _ => null, [], false);
        void Beats(long account, int count)
        {
            for (var i = 0; i < count; i++) state.HeartbeatReply(account, "{}"u8.ToArray(), from);
        }
        async Task<string> Started(long account)
        {
            await seam.StartAsync(account, null, "hunt", null);
            return (string)service.Sent("start")[^1]["life"]!;
        }
        using (var con = state.Store.Open(Player))
            con.Exec("UPDATE accounts SET created_ts = 1700000000 WHERE id = ?", Player);  // apart from the accounts made below

        var first = await Started(Player);
        Beats(Player, 1);
        state.Store.DeleteAccount(Player);
        state.CreateAccount(1002, "player_two", Steam);
        var second = await Started(1002);
        Assert.NotEqual(first, second);
        Beats(1002, 1);
        await seam.SyncAsync();  // the first entry's account is gone by now
        Assert.Equal([first, second], service.Sent("sync")[^1]["beats"]!.AsArray().Select(b => (string)b!["life"]!));

        using (var con = state.Store.Open(1002))
            con.Exec("UPDATE accounts SET created_ts = 1700000001 WHERE id = 1002");
        second = await Started(1002);
        Beats(1002, 1);
        state.Store.DeleteAccount(1002);
        state.CreateAccount(1003, "player_three", Steam);
        var third = await Started(1003);
        Beats(1003, 3);  // drops the deleted account's one entry, then one of its own
        await seam.SyncAsync();
        var lost = service.Sent("sync")[^1]["lost"]!.AsArray();
        Assert.Equal(["run", "player", "life", "hunt", "beats", "withEvents"], lost[0]!.AsObject().Select(p => p.Key));
        Assert.Equal([(second, 1L), (third, 1L)], lost.Select(l => ((string)l!["life"]!, (long)l["beats"]!)));
    }

    [Fact]
    public async Task AFailedSyncKeepsWhatItHeldAndSendsItAgain()
    {
        NewState();
        var seam = new Seam(state, Cfg(), new HttpClient(service), log: log.Enqueue);
        state.Seam = seam;
        var from = new Req("POST", "gameserver.test", Replay.HEARTBEAT, "", _ => null, [], false);
        state.HeartbeatReply(Player, "{}"u8.ToArray(), from);
        service.Answer = (_, _, _) => Task.FromResult<(int, JsonNode?)?>((500, null));
        Assert.False(await seam.SyncAsync());
        Assert.False(await seam.SyncAsync());
        Assert.Single(log, "seam: sync failed: status 500");
        service.Answer = (_, _, _) => Task.FromResult<(int, JsonNode?)?>((200, new JsonObject { ["changes"] = new JsonArray([.. Enumerable.Range(0, 51).Select(i => (JsonNode)i)]), ["prefixes"] = new JsonArray("/auth/z/") }));
        await seam.SyncAsync();
        Assert.Null(seam.Prefixes);  // nothing of a reply with too many changes is used
        service.Answer = null;
        await seam.SyncAsync();
        Assert.All(service.Sent("sync"), s => Assert.Single(s["beats"]!.AsArray()));
        Assert.Equal(0, seam.Queued);
        Assert.Equal(["/auth/x/"], seam.Prefixes);
    }

    [Fact]
    public async Task AfterThreeWronglyAnsweredCallsFewerEntriesAreSentAndOneThatFailsAloneLeaves()
    {
        NewState();
        var seam = new Seam(state, Cfg(), new HttpClient(service));
        state.Seam = seam;
        var from = new Req("POST", "gameserver.test", Replay.HEARTBEAT, "", _ => null, [], false);
        for (var i = 0; i < 8; i++) state.HeartbeatReply(Player, """{"events": [{"event": 4}]}"""u8.ToArray(), from);
        // calls that no connection was made for, or that ran out of time, change nothing
        service.Answer = (_, _, _) => throw new HttpRequestException(HttpRequestError.ConnectionError);
        for (var i = 0; i < 10; i++) await seam.SyncAsync();
        Assert.All(service.Sent("sync"), s => Assert.Equal(8, s["beats"]!.AsArray().Count));
        service.Calls.Clear();
        service.Answer = (_, _, _) => Task.FromResult<(int, JsonNode?)?>((500, null));
        for (var i = 0; i < 10; i++) await seam.SyncAsync();
        Assert.Equal([8, 8, 8, 4, 4, 4, 2, 2, 2, 1], service.Sent("sync").Select(s => s["beats"]!.AsArray().Count));
        service.Answer = null;
        service.Calls.Clear();
        await seam.SyncAsync();
        var sync = service.Sent("sync").Single();
        Assert.Equal(1, (int)sync["lost"]![0]!["beats"]!);
        await seam.SyncAsync();
        Assert.Equal(6, service.Sent("sync")[^1]["beats"]!.AsArray().Count);
    }

    [Fact]
    public async Task TheLastSyncAtAStopHasItsWholeTimeAfterTheCallInFlight()
    {
        NewState();
        var calls = 0;
        service.Answer = async (path, _, ct) =>
        {
            // the first is never answered, so it lasts its whole time; the last takes a second
            await Task.Delay(Interlocked.Increment(ref calls) == 1 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(1), ct);
            return null;
        };
        var seam = new Seam(state, Cfg(), new HttpClient(service));
        state.Seam = seam;
        await ((IHostedService)seam).StartAsync(Ct);
        await Until(() => Volatile.Read(ref calls) == 1);
        state.HeartbeatReply(Player, "{}"u8.ToArray(), new Req("POST", "gameserver.test", Replay.HEARTBEAT, "", _ => null, [], false));
        await ((IHostedService)seam).StopAsync(Ct);
        Assert.Single(service.Sent("sync")[^1]["beats"]!.AsArray());
        Assert.Equal(0, seam.Queued);  // delivered, not only tried
    }

    [Fact]
    public async Task AWebsiteSessionUsedOffTheWebsiteIsRefusedOnTheServicesRoutesAsOnAnyDataRoute()
    {
        NewState();
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg(), state, tmp), tmp, trustedProxies: [IPNetwork.Parse("127.0.0.0/8")],
            websitePeers: [IPNetwork.Parse("192.0.2.1/32")], seamHttp: new HttpClient(service), seamLog: log.Enqueue);
        await server.Services.GetRequiredService<Seam>().SyncAsync();
        async Task<(int Status, bool Kept)> Use(string path, string method = "GET")
        {
            var session = state.Store.CreateWebSession(Player, TimeSpan.FromDays(1), kind: "web");
            using var request = new HttpRequestMessage(new HttpMethod(method), "http://web.test" + path);  // the guard's 401 is no game reply, which Loopback.SendAsync asks for
            request.Headers.Add("Cookie", $"{SignIn.SessionCookie}={session}");
            using var reply = await server.Http.SendAsync(request, Ct);
            return ((int)reply.StatusCode, state.Store.FindWebSession(session) is not null);
        }
        foreach (var path in new[] { "/auth/me", "/auth/payload/" + new string('a', 64), "/auth/x/unknown" })
            Assert.Equal((401, false), await Use(path));
        Assert.Equal((401, false), await Use("/auth/x/unknown", "POST"));
        Assert.Empty(service.Sent("relay"));
        Assert.True((await Use("/auth/y/unknown")).Kept);  // under no prefix: as without the relay
    }

    [Fact]
    public async Task ALaunchersSessionIsServedOnTheServicesRoutesFromAnyAddress()
    {
        NewState();
        service.File = "a file"u8.ToArray();
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg(), state, tmp), tmp, trustedProxies: [IPNetwork.Parse("127.0.0.0/8")],
            websitePeers: [IPNetwork.Parse("192.0.2.1/32")], seamHttp: new HttpClient(service), seamLog: log.Enqueue);
        await server.Services.GetRequiredService<Seam>().SyncAsync();
        var session = state.Store.CreateWebSession(Player, TimeSpan.FromDays(1), kind: "app", launcher: true);
        (string, string)[] launcher = [("Cookie", $"{SignIn.SessionCookie}={session}"), ("User-Agent", "HunterResurgence-Launcher/0.99.0")];
        var file = await Get(server, "/auth/payload/" + Sha(service.File), more: launcher);
        Assert.Equal((200, "a file"), (file.Status, Encoding.UTF8.GetString(file.Body)));
        Assert.Equal(200, (await Get(server, "/auth/x/unknown", method: "POST", more: launcher)).Status);
        Assert.Equal(new SeamRefs(state.Store.JwtKey).Player(Steam), (string)Assert.Single(service.Sent("relay"))["player"]!);
        Assert.NotNull(state.Store.FindWebSession(session));
    }

    [Fact]
    public async Task APrefixOverAnExistingRouteLeavesTheRouteToTheServer()
    {
        NewState();
        service.Prefixes = ["/auth/launch/", "/auth/jwt/"];
        async Task<List<string>> Today(Loopback server)
        {
            var replies = new List<string>();
            foreach (var path in new[] { "/auth/launch/", "/auth/jwt/refresh" })
                foreach (var method in new[] { "GET", "POST" })
                {
                    var r = await Get(server, path, method: method);
                    replies.Add($"{method} {path} {r.Status} {r.Source} {Convert.ToBase64String(r.Body)}");
                }
            return replies;
        }
        List<string> off;
        await using (var server = await Start(Cfg("off")))
            off = await Today(server);
        await using (var server = await Start(Cfg()))
        {
            await server.Services.GetRequiredService<Seam>().SyncAsync();
            Assert.Equal(off, await Today(server));
            Assert.Empty(service.Sent("relay"));
            Assert.Equal(200, (await Get(server, "/auth/jwt/unknown")).Status);
            Assert.Equal("/auth/jwt/unknown", (string)Assert.Single(service.Sent("relay"))["path"]!);
        }
    }

    [Fact]
    public async Task ForgetNamesThePairsNoAccountHasAnyMore()
    {
        NewState();
        var seam = new Seam(state, Cfg(), new HttpClient(service));
        state.CreateAccount(2001, "renumbered", "76561190000002002");
        state.CreateAccount(2002, "deleted_one", "76561190000002003");
        var refs = new SeamRefs(state.Store.JwtKey);
        JsonObject Pair(long account, string steam)
        {
            using var con = state.Store.Open();
            return new() { ["player"] = refs.Player(steam), ["life"] = refs.Life((long)con.Scalar("SELECT created_ts FROM accounts WHERE id = ?", account)!) };
        }
        var (kept, renumbered, deleted) = (Pair(Player, Steam), Pair(2001, "76561190000002002"), Pair(2002, "76561190000002003"));
        var earlier = new JsonObject { ["player"] = refs.Player(Steam), ["life"] = refs.Life(1) };  // the same player's account before this one
        using (var con = state.Store.Open())
        {
            con.Exec("PRAGMA foreign_keys = OFF");
            con.Exec("UPDATE accounts SET id = 3001 WHERE id = 2001");
            con.Exec("DELETE FROM accounts WHERE id = 2002");
        }
        service.Answer = (_, body, _) => Task.FromResult<(int, JsonNode?)?>(body["list"] is null
            ? (200, new JsonObject { ["list"] = 9, ["players"] = new JsonArray(kept, renumbered, deleted, earlier) }) : null);
        await seam.ForgetAsync();
        var calls = service.Sent("forget");
        Assert.Equal(["key"], calls[0].Select(p => p.Key));
        Assert.Equal((refs.Fingerprint, 9L), ((string)calls[1]["key"]!, (long)calls[1]["list"]!));
        Assert.Equal([deleted.ToJsonString(), earlier.ToJsonString()], calls[1]["gone"]!.AsArray().Select(g => g!.ToJsonString()));
    }

    [Theory]
    [InlineData("observe")]
    [InlineData("off")]
    public async Task ThePlayerRefAnswersOnTheAdminHostsInEveryMode(string mode)
    {
        NewState();
        state.NoteLaunch(Player, "lodge_id=100&reserve=2"u8.ToArray());
        await using var server = await Start(Cfg(mode));
        var refs = new SeamRefs(state.Store.JwtKey);
        long hunt;
        double start;
        using (var con = state.Store.Open(Player))
        {
            var row = con.Rows("SELECT id, start_ts FROM expeditions WHERE account_id = $a").Single();
            (hunt, start) = (Convert.ToInt64(row[0]), Convert.ToDouble(row[1]));
        }
        var want = $$"""{"ref":"{{refs.Player(Steam)}}","account":{{Player}},"handle":"player_one"}""";
        foreach (var query in new[] { $"hash={refs.Player(Steam)}", $"account={Player}", "handle=player_one" })
            Assert.Equal(want, await server.Http.GetStringAsync("http://localhost/admin/player-ref?" + query, Ct));
        Assert.Equal(want[..^1] + $",\"hunt\":\"{refs.Hunt(hunt, start)}\"}}", await server.Http.GetStringAsync($"http://localhost/admin/player-ref?hunt={hunt}", Ct));
        foreach (var (query, status) in new[] { ("hash=none", 404), ("account=999999", 404), ("hunt=999999", 404), ("", 400), ($"account={Player}&handle=player_one", 400) })
            Assert.Equal(status, (int)(await server.Http.GetAsync("http://localhost/admin/player-ref?" + query, Ct)).StatusCode);
        Assert.NotEqual(want, await (await server.Http.GetAsync($"http://web.test/admin/player-ref?account={Player}", Ct)).Content.ReadAsStringAsync(Ct));
    }
}
