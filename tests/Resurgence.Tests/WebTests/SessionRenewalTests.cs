using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Web;

namespace Resurgence.Tests.WebTests;

/// <summary>The website sets the sign-in cookie again on a page (#1761, <see cref="SessionRenewal"/>) only for the value the server named an account for while the page was made.</summary>
public sealed class SessionRenewalTests
{
    static readonly string Value = new('a', 64);

    static HttpContext Page(ServerCookie cookie, int status = 200)
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(cookie).BuildServiceProvider() };
        ctx.Request.Method = "GET";
        ctx.Request.Headers.Accept = "text/html";
        ctx.Request.Headers.Cookie = ServerSessionApi.Cookie + "=" + Value;
        ctx.Response.StatusCode = status;
        return ctx;
    }

    sealed class Me(HttpStatusCode code) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent("""{"userId": 1, "handle": "Fox"}""", System.Text.Encoding.UTF8, "application/json") });
    }

    static async Task<ServerCookie> Read(HttpStatusCode answer)
    {
        var cookie = new ServerCookie { Value = Value };
        await new ServerSessionService(new HttpClient(new Me(answer)) { BaseAddress = new Uri("http://server.test") }, cookie, NullLogger<ServerSessionService>.Instance).CurrentAsync();
        return cookie;
    }

    [Fact]
    public async Task OnlyACookieTheServerConfirmedIsSetAgain()
    {
        var confirmed = await Read(HttpStatusCode.OK);
        var page = Page(confirmed);
        SessionRenewal.Renew(page);
        Assert.StartsWith(ServerSessionApi.Cookie + "=" + Value, Assert.Single(page.Response.Headers.SetCookie)!);
        foreach (var unconfirmed in new[] { Page(await Read(HttpStatusCode.Unauthorized)), Page(new ServerCookie { Value = Value }), Page(confirmed, status: 401) })
        {
            SessionRenewal.Renew(unconfirmed);  // revoked or expired, never asked (a page without the session), or an error page
            Assert.Equal(0, unconfirmed.Response.Headers.SetCookie.Count);
        }
        confirmed.Refused(new HttpResponseMessage(HttpStatusCode.Unauthorized), confirmed.Value);  // refused later in the same page
        var dropped = Page(confirmed);
        SessionRenewal.Renew(dropped);
        Assert.Equal(0, dropped.Response.Headers.SetCookie.Count);
    }
}
