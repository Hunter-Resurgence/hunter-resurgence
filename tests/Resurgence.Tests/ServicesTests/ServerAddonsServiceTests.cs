using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

public sealed class ServerAddonsServiceTests
{
    sealed class Fake(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, string? Cookie, bool Own)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct),
                      request.Headers.TryGetValues("Cookie", out var c) ? c.Single() : null, request.Headers.Contains("X-Requested-With")));
            return new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    static ServerAddonsService Make(HttpMessageHandler handler, string? cookie = "abc") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") }, new ServerCookie { Value = cookie, Host = "site.test" },
            NullLogger<ServerAddonsService>.Instance);

    [Fact]
    public async Task TheOfferedAddonsAreReadWithTheirSwitches()
    {
        var fake = new Fake(HttpStatusCode.OK, """{"addons":[{"id":"wolverine","on":true},{"id":"mandarin_duck","on":false}]}""");
        Assert.Equal([new Addon("wolverine", true), new Addon("mandarin_duck", false)], await Make(fake).GetAsync());
        var seen = Assert.Single(fake.Seen);
        Assert.Equal((HttpMethod.Get, "/account/addons", "hr_session=abc"), (seen.Method, seen.Path, seen.Cookie));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"addons":[]}""")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.Unauthorized, """{"status":"signed_out"}""")]
    public async Task NoAddonsAnOlderServerOrNoAnswerIsNull(HttpStatusCode code, string body) => Assert.Null(await Make(new Fake(code, body)).GetAsync());

    [Fact]
    public async Task SignedOutAsksNothing()
    {
        var fake = new Fake(HttpStatusCode.OK, "{}");
        var service = Make(fake, cookie: null);
        Assert.Null(await service.GetAsync());
        Assert.False(await service.SetAsync("wolverine", false));
        Assert.Empty(fake.Seen);
    }

    [Theory]
    [InlineData(false, "id=mandarin_duck&on=0")]
    [InlineData(true, "id=mandarin_duck&on=1")]
    public async Task ASwitchIsPostedAsTheFormOfOurOwnPage(bool on, string form)
    {
        var fake = new Fake(HttpStatusCode.OK, "{}");
        Assert.True(await Make(fake).SetAsync("mandarin_duck", on));
        Assert.Equal((HttpMethod.Post, "/account/addons", form, "hr_session=abc", true), Assert.Single(fake.Seen));
    }

    [Fact]
    public async Task ARefusedSwitchIsNotStored() => Assert.False(await Make(new Fake(HttpStatusCode.BadRequest, "{}")).SetAsync("wolverine", false));
}
