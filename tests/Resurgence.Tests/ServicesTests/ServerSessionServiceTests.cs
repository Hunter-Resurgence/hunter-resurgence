using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public class ServerSessionServiceTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    sealed class Down : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("no route");
    }

    static ServerSessionService Make(HttpMessageHandler handler, string? cookie = "abc") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = cookie, Host = "site.test" }, NullLogger<ServerSessionService>.Instance);

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task MeBecomesTheSessionAndCarriesTheCookieAndHost()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"userId": 2000000001, "handle": "Fox", "hunterscore": 1234, "rank": 2}"""));
        var session = await Make(fake).CurrentAsync();
        Assert.Equal(new Session("Fox", 1234, UserId: 2000000001), session);
        var request = Assert.Single(fake.Seen);
        Assert.Equal("/auth/me", request.RequestUri!.AbsolutePath);
        Assert.Equal("hr_session=abc", Assert.Single(request.Headers.GetValues("Cookie")));
        Assert.Equal("site.test", request.Headers.Host);
    }

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task ReadsWithinAFewSecondsShareOneRequestAndLaterOnesAskAgain()
    {
        var (clock, fake) = (new Clock(), new Fake(_ => Json(HttpStatusCode.OK, """{"userId": 1, "handle": "Fox", "hunterscore": 5}""")));
        var service = new ServerSessionService(new HttpClient(fake) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = "abc", Clock = clock }, NullLogger<ServerSessionService>.Instance);
        var together = await Task.WhenAll(service.CurrentAsync(), service.CurrentAsync(), service.CurrentAsync());
        Assert.All(together, s => Assert.Equal("Fox", s!.Handle));
        clock.Now += ServerCookie.SessionMemo - TimeSpan.FromMilliseconds(1);
        await service.CurrentAsync();
        Assert.Single(fake.Seen);
        clock.Now += TimeSpan.FromMilliseconds(1);
        await service.CurrentAsync();
        Assert.Equal(2, fake.Seen.Count);
    }

    [Fact]
    public async Task AChangeOfTheAccountOrASignOutAsksTheServerAgainAndAFailureIsNotKept()
    {
        var (cookie, answers) = (new ServerCookie { Value = "abc" }, new Queue<HttpResponseMessage>([Json(HttpStatusCode.InternalServerError, "{}"), Json(HttpStatusCode.OK, """{"userId": 1, "handle": "Fox"}"""), Json(HttpStatusCode.OK, """{"userId": 1, "handle": "Fox", "imperial": true}""")]));
        var fake = new Fake(_ => answers.Dequeue());
        var service = new ServerSessionService(new HttpClient(fake) { BaseAddress = new Uri("http://server.test:8080") }, cookie, NullLogger<ServerSessionService>.Instance);
        Assert.Null(await service.CurrentAsync());  // not kept
        Assert.False((await service.CurrentAsync())!.Imperial);
        cookie.ForgetSession();  // what a choice of units does
        Assert.True((await service.CurrentAsync())!.Imperial);
        Assert.Equal(3, fake.Seen.Count);
    }

    [Fact]
    public async Task SignedOutAnswerIsNoSession() =>
        Assert.Null(await Make(new Fake(_ => Json(HttpStatusCode.Unauthorized, """{"error":"signed out"}"""))).CurrentAsync());

    [Fact]
    public async Task NetworkFailureIsNoSession() => Assert.Null(await Make(new Down()).CurrentAsync());

    [Fact]
    public async Task NoCookieAsksNothing()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"userId": 1, "handle": "Fox"}"""));
        Assert.Null(await Make(fake, cookie: null).CurrentAsync());
        Assert.Empty(fake.Seen);
    }

    [Fact]
    public async Task SignOutPostsTheCookieThenThereIsNoSession()
    {
        var fake = new Fake(r => r.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.NoContent) : Json(HttpStatusCode.OK, """{"userId": 2000000001, "handle": "Fox"}"""));
        var service = Make(fake);
        var changed = 0;
        service.Changed += () => changed++;
        await service.SignOutAsync();
        var post = Assert.Single(fake.Seen);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("/auth/signout", post.RequestUri!.AbsolutePath);
        Assert.Equal("hr_session=abc", Assert.Single(post.Headers.GetValues("Cookie")));
        Assert.Equal("XMLHttpRequest", Assert.Single(post.Headers.GetValues("X-Requested-With")));
        Assert.Equal(1, changed);
        Assert.Null(await service.CurrentAsync());
        Assert.Single(fake.Seen); // no second request: the cookie is dropped
    }

    [Fact]
    public async Task SignOutWhileTheServerIsDownStillSignsOutHere()
    {
        var service = Make(new Down());
        await service.SignOutAsync();
        Assert.Null(await service.CurrentAsync());
    }

    [Fact]
    public void SignInIsALinkBackToThePage() =>
        Assert.Equal("/auth/steam/login?next=%2Ffeed%3Fa%3D1", Make(new Down()).SignInUrl("/feed?a=1"));

    // PL22
    [Theory]
    [InlineData(HttpStatusCode.OK, """{"userId":1,"handle":""}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.InternalServerError, """{"userId":1,"handle":"Fox"}""")]
    public async Task NoHandleGarbageOrAServerErrorIsNoSession(HttpStatusCode code, string body) => Assert.Null(await Make(new Fake(_ => Json(code, body))).CurrentAsync());

    [Fact]
    public async Task StartIsLoggedInOnlyWithASession()
    {
        Assert.Equal(StartOutcome.LoggedIn, await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"userId":1,"handle":"Fox"}"""))).StartAsync());
        Assert.Equal(StartOutcome.LoggedOut, await Make(new Down()).StartAsync());
    }

    // #1060: a 401 drops only the very session the request carried, and says so only when it did
    [Fact]
    public void ARefusalDropsOnlyTheSessionItWasFor()
    {
        var (cookie, why) = (new ServerCookie { Value = new string('a', 3) }, new List<string>());
        cookie.Dropped += why.Add;
        cookie.Refused(new HttpResponseMessage(HttpStatusCode.Unauthorized), new string('a', 3)); // the same text, another sign-in's instance
        cookie.Refused(new HttpResponseMessage(HttpStatusCode.InternalServerError), cookie.Value);
        Assert.Equal("aaa", cookie.Value);
        Assert.Empty(why);
        cookie.Refused(new HttpResponseMessage(HttpStatusCode.Unauthorized), cookie.Value);
        Assert.Null(cookie.Value);
        Assert.Equal(["the server refused it (401)"], why);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // another account signed in while the deletion was in flight: its session stays
    public async Task DeletingTheAccountDropsTheSessionItSentAndSaysSo(bool signedInMeanwhile)
    {
        var cookie = new ServerCookie { Value = "abc" };
        var why = new List<string>();
        cookie.Dropped += why.Add;
        var restore = new ServerRestoreService(new HttpClient(new Fake(_ =>
        {
            if (signedInMeanwhile) cookie.Value = "def";
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        { BaseAddress = new Uri("http://server.test:8080") }, cookie, NullLogger<ServerRestoreService>.Instance);
        Assert.True(await restore.DeleteAsync());
        Assert.Equal(signedInMeanwhile ? "def" : null, cookie.Value);
        Assert.Equal(signedInMeanwhile ? [] : ["the account was deleted"], why);
    }
}
