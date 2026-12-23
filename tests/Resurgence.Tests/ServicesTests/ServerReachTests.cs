using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

/// <summary>No answer to <c>GET /auth/me</c> is not signed out (#1839).</summary>
public class ServerReachTests
{
    /// <summary>A server that answers what <see cref="Next"/> says now.</summary>
    internal sealed class Server : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Next { get; set; } = Fox;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(Next());

        public static HttpResponseMessage Fox() => Say(HttpStatusCode.OK, """{"handle":"Fox","hunterscore":7}""");
        public static HttpResponseMessage Say(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    internal static (ServerSessionService Service, ServerCookie Cookie) Launcher(Server server)
    {
        var cookie = new ServerCookie { Value = "abc" };
        return (new ServerSessionService(new HttpClient(server) { BaseAddress = new Uri("http://server.test") }, cookie, NullLogger.Instance) { KeepsLast = true }, cookie);
    }

    /// <summary>The next read, past the memo of an answered one.</summary>
    static Task<Session?> Read(ServerSessionService service, ServerCookie cookie)
    {
        cookie.ForgetSession();
        return service.CurrentAsync();
    }

    public static TheoryData<string, ServerReach> Failures => new()
    {
        { "timeout", ServerReach.Down }, { "refused", ServerReach.Down }, { "502", ServerReach.Down }, { "bad json", ServerReach.Down },
        { "tls", ServerReach.Cut }, { "reply broke off", ServerReach.Cut }, { "reset", ServerReach.Cut },
    };

    static Func<HttpResponseMessage> Failing(string how) => how switch
    {
        "timeout" => () => throw new TaskCanceledException("timeout"),
        "refused" => () => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused)),
        "502" => () => Server.Say(HttpStatusCode.BadGateway, "<html>"),
        "bad json" => () => Server.Say(HttpStatusCode.OK, "<html>"),
        "tls" => () => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established"),
        "reply broke off" => () => throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended"),
        _ => () => throw new HttpRequestException("reset", new IOException("reset", new SocketException((int)SocketError.ConnectionReset))),
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AfterASignedInReadNoAnswerKeepsTheSessionUntilAGoodOne(string how, ServerReach reach)
    {
        var server = new Server();
        var (service, cookie) = Launcher(server);
        var changes = 0;
        service.ReachChanged += () => changes++;
        Assert.Equal("Fox", (await service.CurrentAsync())?.Handle);

        server.Next = Failing(how);
        Assert.Equal("Fox", (await Read(service, cookie))?.Handle);
        Assert.Equal((reach, 1), (service.Reach, changes));
        Assert.Equal(StartOutcome.Unreachable, await service.StartAsync());

        server.Next = Server.Fox;
        Assert.Equal("Fox", (await service.CurrentAsync())?.Handle);  // at once: a read without an answer is not remembered
        Assert.Equal((ServerReach.Answers, 2), (service.Reach, changes));
        Assert.Equal("abc", cookie.Value);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}")]
    [InlineData(HttpStatusCode.Forbidden, "{}")]
    [InlineData(HttpStatusCode.OK, """{"handle":""}""")]
    public async Task AnAnswerThatNamesNoPlayerSignsOut(HttpStatusCode status, string body)
    {
        var server = new Server();
        var (service, cookie) = Launcher(server);
        await service.CurrentAsync();
        server.Next = Failing("refused");
        await Read(service, cookie);

        server.Next = () => Server.Say(status, body);
        Assert.Null(await service.CurrentAsync());
        Assert.Equal(ServerReach.Answers, service.Reach);
        Assert.Equal(StartOutcome.LoggedOut, await service.StartAsync());
        server.Next = Failing("refused");
        Assert.Null(await Read(service, cookie));  // the last session is forgotten
    }

    [Fact]
    public async Task AColdStartWithNoAnswerIsUnreachableNotSignedOut()
    {
        var server = new Server { Next = Failing("refused") };
        var (service, cookie) = Launcher(server);

        Assert.Equal(StartOutcome.Unreachable, await service.StartAsync());
        Assert.Equal("abc", cookie.Value);
    }

    [Fact]
    public async Task ANewCookieNeverShowsTheLastOnesPlayer()
    {
        var server = new Server();
        var (service, cookie) = Launcher(server);
        await service.CurrentAsync();

        (cookie.Value, server.Next) = ("other", Failing("refused"));
        Assert.Null(await service.CurrentAsync());
    }

    [Fact]
    public async Task WithoutASessionThereIsNothingToReach()
    {
        var server = new Server { Next = Failing("refused") };
        var (service, cookie) = Launcher(server);
        await service.CurrentAsync();

        cookie.Value = null;
        Assert.Equal(StartOutcome.LoggedOut, await service.StartAsync());
        Assert.Equal(ServerReach.Answers, service.Reach);
    }

    [Fact]
    public async Task TheWebsiteStillShowsSignedOut()
    {
        var server = new Server();
        var cookie = new ServerCookie { Value = "abc" };
        var service = new ServerSessionService(new HttpClient(server) { BaseAddress = new Uri("http://server.test") }, cookie, NullLogger.Instance);
        await service.CurrentAsync();

        server.Next = Failing("refused");
        cookie.ForgetSession();
        Assert.Null(await service.CurrentAsync());
        Assert.Equal(ServerReach.Answers, service.Reach);
    }
}
