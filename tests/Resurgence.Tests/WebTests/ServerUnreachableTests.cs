using System.Net;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Tests.ServicesTests;
using Resurgence.Ui.Layouts;
using Resurgence.Ui.Pages.Signup;

namespace Resurgence.Tests.WebTests;

/// <summary>The launcher while the server does not answer (#1839): a notice with a retry, never the sign-in.</summary>
public sealed class ServerUnreachableTests : UiContext
{
    static readonly TimeSpan Slow = TimeSpan.FromSeconds(5);
    readonly ServerReachTests.Server server = new();

    static HttpResponseMessage Refused() => throw new HttpRequestException("refused");

    ISessionService Sessions()
    {
        var sessions = ServerReachTests.Launcher(server).Service;
        Services.AddSingleton<ISessionService>(sessions);
        return sessions;
    }

    string Path() => "/" + Services.GetRequiredService<NavigationManager>().ToBaseRelativePath(Services.GetRequiredService<NavigationManager>().Uri);

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"handle":"Fox"}""", "/feed")]
    [InlineData(HttpStatusCode.Unauthorized, "{}", "/signup/page0")]
    public void AColdStartWithNoAnswerStaysUntilOneComes(HttpStatusCode status, string body, string then)
    {
        Sessions();
        server.Next = Refused;
        Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/signup/start");
        var cut = Render<Start>();

        cut.WaitForElement("#server-unreachable", Slow);
        Assert.Contains("The server is not reachable", cut.Markup);
        Assert.Equal("/signup/start", Path());

        server.Next = () => ServerReachTests.Server.Say(status, body);
        cut.Find("#server-unreachable button").Click();

        cut.WaitForAssertion(() => Assert.Equal(then, Path()), Slow);
    }

    [Fact]
    public void ACutNetworkGetsTheNetworkAdvice()
    {
        Sessions();
        server.Next = () => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "ssl");
        var cut = Render<Start>();

        cut.WaitForAssertion(() => Assert.Contains("Cloudflare WARP", cut.Markup), Slow);
    }

    [Fact]
    public void ASignedInPageShowsTheNoticeInPlaceOfTheSignInAndRecovers()
    {
        Sessions();
        server.Next = Refused;
        Services.GetRequiredService<BunitNavigationManager>().NavigateTo("/store");
        var cut = Render<ShellLayout>(p => p.Add(l => l.Body, "<p id=page>1</p>"));

        cut.WaitForElement("#server-unreachable", Slow);
        Assert.DoesNotContain("Sign in to see this page", cut.Markup);
        Assert.Empty(cut.FindAll("#page"));

        server.Next = ServerReachTests.Server.Fox;
        cut.Find("#server-unreachable button").Click();

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("#page")), Slow);
        Assert.Empty(cut.FindAll("#server-unreachable"));
        Assert.Contains("Fox", cut.Markup);
    }
}
