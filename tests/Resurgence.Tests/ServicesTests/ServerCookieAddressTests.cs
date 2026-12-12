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
}
