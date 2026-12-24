using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

[Collection("ProcessState")]  // ConsoleOf swaps the process-wide Console.Out, which every server's log lines go to
public class RequestLogTests : IDisposable
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    readonly string tmp = Directory.CreateTempSubdirectory("reqlog").FullName;
    public void Dispose() => Fixtures.DeleteDir(tmp);

    static readonly (string, string) Form = ("Content-Type", "application/x-www-form-urlencoded");

    [Fact]
    public async Task TestAMissIsLoggedByKeysOnlyAndSwaggerOriginsAreNot()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, null, Path.Combine(tmp, "mirror")), tmp);
        await server.SendAsync("POST", "api.test", "/v1/Nope/nope?b=2&a=1", [Form], "z=secret&y=1"u8.ToArray());
        await server.SendAsync("POST", "api.test", "/v1/Nope/nope", [Form, ("Origin", "http://localhost")], "z=secret&y=1"u8.ToArray());
        var text = File.ReadAllText(Path.Combine(tmp, "misses.jsonl"));
        var line = JsonNode.Parse(Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)))!;
        Fixtures.Eq("""["a", "b"]""", line["query_keys"]);
        Fixtures.Eq("""["y", "z"]""", line["body_keys"]);
        Fixtures.Eq("12", line["bytes"]);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public async Task TestTelemetryBodiesAreCutAt64Kilobytes()
    {
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, null, Path.Combine(tmp, "mirror")), tmp);
        await server.SendAsync("POST", "telemetry.test", "/collect", [], new byte[100 * 1024].Select(_ => (byte)'a').ToArray());
        var line = JsonNode.Parse(File.ReadAllLines(Path.Combine(tmp, "telemetry.jsonl")).Single())!;
        Assert.Equal(65536, ((string)line["body"]!).Length);
    }

    static string ConsoleOf(Reply reply, string path, string? direct = null, string method = "GET", string host = "signup.test")
    {
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            new RequestLog(console: true, null, webHost: "web.test").Write(new Req(method, host, path, "", _ => null, [], false, DirectHost: direct), reply);
            return output.ToString();
        }
        finally
        {
            Console.SetOut(old);
        }
    }

    static Reply R(int status, string body) => new(status, [], Encoding.ASCII.GetBytes(body), "state");

    [Fact]
    public void TestThePendingSignInPollIsNotPrintedButTheOthersAre()
    {
        Assert.Equal("", ConsoleOf(R(200, """{"status":"pending"}"""), "/auth/link/abc"));
        Assert.Single(ConsoleOf(R(200, """{"status":"ok"}"""), "/auth/link/abc").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Single(ConsoleOf(R(404, """{"status":"expired"}"""), "/auth/link/abc").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData("/auth/me")]
    [InlineData("/account/friends")]
    [InlineData("/account/messages")]
    [InlineData("/account/events")]
    [InlineData("/account/donate")]
    [InlineData("/stats/online")]
    public void TestASuccessfulPollOfTheWebHostIsNotPrintedButAFailureAnotherMethodOrAnotherHostIs(string path)
    {
        string Printed(int status, string method = "GET", string host = "web.test") => ConsoleOf(R(status, "{}"), path, method: method, host: host);
        Assert.Equal("", Printed(200));
        Assert.Equal("", Printed(304));
        Assert.Equal("", Printed(200, "HEAD"));
        foreach (var status in new[] { 401, 404, 429, 500, 503 })
            Assert.Contains($" {status} GET web.test{path}", Printed(status));
        Assert.Contains($" 200 POST web.test{path}", Printed(200, "POST"));
        Assert.Contains($" 200 GET game_web.test{path}", Printed(200, host: "game_web.test"));
        foreach (var longer in new[] { path + "/12", path + "/" })
            Assert.Contains($" 200 GET web.test{longer}", ConsoleOf(R(200, "{}"), longer, host: "web.test"));
    }

    [Fact]
    public void TestTheInGamePagesLineEndsWithTheGamesCbAndTheTimeTaken()
    {
        static Req Page(string path, string query) => new("GET", "web.test", path, query, _ => null, [], true);
        Assert.Equal(" cb 35686359, 12 ms", RequestLog.PageTail(Page("/client", "cb=35686359"), TimeSpan.FromMilliseconds(12.4)));
        Assert.Equal(" cb none, 3 ms", RequestLog.PageTail(Page("/client", ""), TimeSpan.FromMilliseconds(3)));
        Assert.Equal(" cb none", RequestLog.PageTail(Page("/client", ""), null));
        Assert.Equal(" cb other, 3 ms", RequestLog.PageTail(Page("/client", "cb=1%0Aerror  500 GET forged"), TimeSpan.FromMilliseconds(3)));
        Assert.Equal(" cb other", RequestLog.PageTail(Page("/client", "cb=123456789012345678901"), null));
        Assert.Equal("", RequestLog.PageTail(Page("/client.js", "cb=1"), TimeSpan.FromMilliseconds(5)));
        Assert.Single(ConsoleOf(R(200, "<html>"), "/client").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void TestMoreThan120PagesInAMinuteFromOneAddressGiveOneLineForThatMinute()
    {
        static Req Page(string? ip, string query = "cb=1") => new("GET", "web.test", "/client", query, _ => null, [], true, ip);
        var bursts = new PageBursts();
        var t = new DateTime(2026, 12, 3, 10, 36, 0, DateTimeKind.Utc);
        List<string> Run(int pages, DateTime at, string? ip = "203.0.113.7") =>
            [.. Enumerable.Range(0, pages).SelectMany(i => bursts.Count(Page(ip), at.AddMilliseconds(i * 50)) ?? [])];

        Assert.Empty(Run(120, t));
        Assert.Empty(Run(5, t, "203.0.113.8"));
        Assert.Empty(Run(121, t, null));  // no address: not counted
        Assert.Empty(bursts.Count(Page("203.0.113.7", ""), t.AddSeconds(59)) ?? []);  // no cb: the first page of a start, not counted
        bursts.Seen("203.0.113.7", 4711, t.AddMinutes(1));
        Assert.Empty(Run(121, t.AddMinutes(1)));  // the minute before gave no line
        bursts.Seen("203.0.113.7", 99, t.AddMinutes(1).AddSeconds(59));  // a later heartbeat does not rename the pages before it
        var line = Assert.Single(Run(121, t.AddMinutes(2)));
        Assert.Equal($"warning: in-game page opened 121 times in the minute 2026-12-03 10:37 UTC by account 4711 (address {PageBursts.Hash("203.0.113.7")})", line);
        Assert.DoesNotContain("203.0.113", line);
        Assert.Single(Run(1, t.AddMinutes(3)));  // still running the next minute: one more line
        Assert.Empty(Run(121, t.AddHours(2)));
        Assert.Equal($"warning: in-game page opened 121 times in the minute 2026-12-03 12:36 UTC by address {PageBursts.Hash("203.0.113.7")}",
                     Assert.Single(Run(1, t.AddHours(2).AddMinutes(1))));  // the account seen more than an hour before is not named
    }

    class FailingBody : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => throw new IOException("cut");
    }

    /// <summary>What a connect's console line says once <see cref="Reply.ExecuteAsync"/> has written the reply (to <paramref name="body"/>, a stream that may fail); no line before it, none for another path.</summary>
    static async Task<string> SentConsoleOf(Reply reply, string path = Replay.CONNECT, string? direct = null, Stream? body = null, bool gone = false)
    {
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);
        try
        {
            var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(new RequestLog(console: true, null)).BuildServiceProvider() };
            ctx.Request.Method = "POST";
            ctx.Request.Host = new("signup.test");
            ctx.Request.Path = path;
            ctx.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = path;
            ctx.Response.Body = body ?? new MemoryStream();
            if (direct is not null)
                ctx.Items[DirectHost.Key] = new DirectHost("signup.test", direct);
            if (gone)
                ctx.RequestAborted = new CancellationToken(true);
            try { await reply.ExecuteAsync(ctx); }
            catch (IOException) { }
            return output.ToString();
        }
        finally
        {
            Console.SetOut(old);
        }
    }

    const string ReplyText = """{"account": {"account_id": 4711, "handle": "someone"}, "err": 0}""";  // a connect reply opens with the account's own data

    [Fact]
    public async Task TestAConnectIsOneLineAfterItsReplyWasWrittenWithWhatWasSentAndNoContent()
    {
        var text = await SentConsoleOf(new(200, Replay.Json(), Encoding.ASCII.GetBytes(ReplyText), "state"));
        var line = Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)).TrimEnd();
        Assert.Matches($@"\Astate  200 POST signup\.test{Regex.Escape(Replay.CONNECT)} {ReplyText.Length} bytes, type application/json, encoding none, transfer content-length {ReplyText.Length}, \d+ ms, first byte \{{, json, err 0\z", line);
        Assert.DoesNotContain("4711", line);
        Assert.DoesNotContain("account", line);
        Assert.Equal("state  200 POST signup.test/v1/heartbeat", (await SentConsoleOf(new(200, [], "{}"u8.ToArray(), "state"), "/v1/heartbeat")).TrimEnd());
    }

    [Fact]
    public async Task TestAConnectLineNamesTheDirectHostRightAfterTheTimeThenTheCutAndTheShape()
    {
        var ok = new Reply(200, Replay.Json(), "{}"u8.ToArray(), "state");
        Assert.Matches(@" \d+ ms via play\.site\.test, first byte \{, json\s*\z", await SentConsoleOf(ok, direct: "play.site.test"));
        Assert.Contains("encoding gzip,", await SentConsoleOf(ok with { Headers = [.. ok.Headers, ("Content-Encoding", "gzip")] }));
        Assert.Matches(@" \d+ ms via play\.site\.test, write failed: IOException, first byte \{, json\s*\z", await SentConsoleOf(ok, direct: "play.site.test", body: new FailingBody()));
        // Kestrel does not throw for a client that closed the connection: it drops the bytes, the abort token is the only trace
        Assert.Matches(@" \d+ ms via play\.site\.test, client gone, first byte \{, json\s*\z", await SentConsoleOf(ok, direct: "play.site.test", gone: true));
    }

    [Fact]
    public void TestTheShapeOfABodyIsItsFirstByteAndWhetherItParsesNeverItsContent()
    {
        Assert.Equal("empty", RequestLog.Shape([]));
        Assert.Equal("first byte {, json, err 0", RequestLog.Shape(Encoding.ASCII.GetBytes(ReplyText)));
        Assert.Equal("first byte {, json, err 3", RequestLog.Shape("""{"err": 3}"""u8.ToArray()));
        Assert.Equal("first byte {, json", RequestLog.Shape("""{"err": "x"}"""u8.ToArray()));
        Assert.Equal("first byte {, not json", RequestLog.Shape("""{"account": {"acc"""u8.ToArray()));  // a cut body
        Assert.Equal(@"first byte \x1f, not json", RequestLog.Shape([0x1f, 0x8b, 8]));  // a gzip body
        Assert.Equal(@"first byte \n, not json", RequestLog.Shape([10]));
    }

    [Fact]
    public void TestARequestToTheDirectHostNamesIt()
    {
        Assert.Equal("state  200 GET signup.test/v1/heartbeat via play.site.test", ConsoleOf(R(200, "{}"), "/v1/heartbeat", "play.site.test").TrimEnd());
    }
}
