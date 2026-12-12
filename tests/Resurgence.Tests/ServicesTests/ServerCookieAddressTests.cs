using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

/// <summary>The website passes its visitor's address to the server (#1758): a request as this browser carries it as `X-Forwarded-For`, and the launcher, which has no such address, sends none.</summary>
public class ServerCookieAddressTests
{
    [Fact]
    public void ARequestCarriesTheVisitorsAddressWhenTheWebsiteKnowsItAndNoneWhenItDoesNot()
    {
        var web = new ServerCookie { Value = "session", ClientIp = "203.0.113.7" };
        using var request = web.Request(HttpMethod.Get, "/auth/me");
        Assert.Equal(["203.0.113.7"], request.Headers.GetValues("X-Forwarded-For"));

        using var launcher = new ServerCookie { Value = "session" }.Request(HttpMethod.Get, "/auth/me");
        Assert.False(launcher.Headers.Contains("X-Forwarded-For"));
    }

    sealed class Capture : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Seen = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add(request);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"x":1}""", System.Text.Encoding.UTF8, "application/json") });
        }
    }

    sealed record Page(int X);

    [Fact]
    public async Task ASharedCacheReadForASignedInVisitorCarriesHisAddressWithHisCookieAndAPublicOneNeither()
    {
        var capture = new Capture();
        using var http = new HttpClient(capture) { BaseAddress = new Uri("http://server.test") };
        var cache = new ServerCache<Page>();
        await cache.ReadAsync(http, "web.test", "/catalog/store", _ => true, NullLogger.Instance, cookie: "session", clientIp: "203.0.113.7");
        Assert.Equal(["203.0.113.7"], capture.Seen[0].Headers.GetValues("X-Forwarded-For"));
        Assert.True(capture.Seen[0].Headers.Contains("Cookie"));
        await new ServerCache<Page>().ReadAsync(http, "web.test", "/news", _ => true, NullLogger.Instance, clientIp: "203.0.113.7");
        Assert.False(capture.Seen[1].Headers.Contains("X-Forwarded-For"));  // no session, no account to keep an address for
    }
}
