using System.Net;
using System.Net.Http.Headers;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The clients' side of the read limit (#1761, <see cref="ReadPauseHandler"/>): after the server's 429 a session's reads wait the time it names, without a call, so a player's tabs never trip the server's rule A.</summary>
public sealed class ReadPauseTests
{
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class Server(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer());
        }
    }

    static HttpRequestMessage Get(string path, string session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "http://server.test" + path);
        request.Headers.Add("Cookie", ServerSessionApi.Cookie + "=" + session);
        return request;
    }

    static HttpResponseMessage Refused(int? seconds) => new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = seconds is { } s ? new RetryConditionHeaderValue(TimeSpan.FromSeconds(s)) : null } };

    [Fact]
    public async Task A429PausesTheSessionsReadsWithoutACallForTheTimeItNames()
    {
        var clock = new Clock();
        var answer = Refused(400);  // the day's cap: until midnight
        var server = new Server(() => answer);
        var pause = new ReadPause(clock);  // one per process: the website's singleton, the launcher's static
        using var http = new HttpClient(new ReadPauseHandler(pause) { InnerHandler = server });
        using var otherTab = new HttpClient(new ReadPauseHandler(pause) { InnerHandler = server });  // another circuit of the website, another page of the launcher
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(Get("/hunters/Fox", "a"))).StatusCode);
        answer = new HttpResponseMessage(HttpStatusCode.OK);
        clock.Now += TimeSpan.FromSeconds(100);
        var paused = await http.SendAsync(Get("/hunters/Fox/skills", "a"));
        Assert.Equal((HttpStatusCode.TooManyRequests, 1), (paused.StatusCode, server.Calls));  // answered at once: the server is not asked
        Assert.Equal(TimeSpan.FromSeconds(300), paused.Headers.RetryAfter!.Delta);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await otherTab.SendAsync(Get("/hunters/Fox", "a"))).StatusCode);
        Assert.Equal(1, server.Calls);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Get("/hunters/Fox", "b"))).StatusCode);  // another session reads on
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Get("/auth/me", "a"))).StatusCode);  // not a read
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Get("/hunters/_organs/x.png", "a"))).StatusCode);  // a picture, not a read
        clock.Now += TimeSpan.FromSeconds(300);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Get("/hunters/Fox", "a"))).StatusCode);
        Assert.Equal(5, server.Calls);
    }

    [Fact]
    public async Task BoardAndProfileReadsWaitOutOnePauseUnderOneCookie()
    {
        var clock = new Clock();
        var answer = Refused(60);
        var server = new Server(() => answer);
        var pause = new ReadPause(clock);
        // the website's `server-boards` and `server` clients (one pause, Program.cs), the launcher's ServerClient: each has the handler
        using var boardsClient = new HttpClient(new ReadPauseHandler(pause) { InnerHandler = server }) { BaseAddress = new Uri("http://server.test") };
        using var profiles = new HttpClient(new ReadPauseHandler(pause) { InnerHandler = server });
        var boards = new ServerLeaderboardsService(boardsClient, new ServerCookie { Value = "a" }, Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerLeaderboardsService>.Instance);
        Assert.True((await Assert.ThrowsAsync<BoardUnavailableException>(() => boards.RowsAsync("hunterscore", 0, 2, 0))).Paused);  // GET /hunters?page=2, refused by the server
        answer = new HttpResponseMessage(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await profiles.SendAsync(Get("/hunters/Fox", "a"))).StatusCode);  // the profile waits too
        Assert.True((await Assert.ThrowsAsync<BoardUnavailableException>(() => boards.RowsAsync("hunterscore", 0, 2, 0))).Paused);  // and so does the board's own retry
        Assert.Equal(1, server.Calls);
        clock.Now += TimeSpan.FromSeconds(60);
        answer = Refused(60);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await profiles.SendAsync(Get("/hunters/Fox", "a"))).StatusCode);  // a profile refused now pauses the board
        Assert.True((await Assert.ThrowsAsync<BoardUnavailableException>(() => boards.RowsAsync("hunterscore", 0, 1, 0))).Paused);
        Assert.Equal(2, server.Calls);
    }

    [Fact]
    public async Task A429WithoutRetryAfterPausesNothing()
    {
        var server = new Server(() => Refused(null));
        using var http = new HttpClient(new ReadPauseHandler(new ReadPause(new Clock())) { InnerHandler = server });
        await http.SendAsync(Get("/hunters/Fox", "a"));
        await http.SendAsync(Get("/hunters/Fox", "a"));
        Assert.Equal(2, server.Calls);
    }
}
