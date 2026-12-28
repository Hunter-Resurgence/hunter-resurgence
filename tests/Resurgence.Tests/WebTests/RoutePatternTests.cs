using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Web;
using Resurgence.Web.Components;

namespace Resurgence.Tests.WebTests;

/// <summary>The journal line of a failed render names the page that is open now, by its route pattern: never the player in its address (#2399).</summary>
public class RoutePatternTests : UiContext
{
    [Theory]
    [InlineData("/", "/")]
    [InlineData("/feed", "/feed")]
    [InlineData("/profile/bob_x", "/profile/{Handle}")]
    [InlineData("/competitions/upcoming", "/competitions/upcoming/{Species:int?}")]
    [InlineData("/competitions/previous/2", "/competitions/previous/{PageNo:int?}")]
    [InlineData("/leaderboards/a/b", "/leaderboards/{*Path}")]
    [InlineData("/no/such/page", null)]
    public void ThePatternIsTheOneThatFitsTheAddress(string path, string? pattern)
    {
        Services.AddScoped<ServerCookie>();
        Services.AddScoped<ClientAgents.Client>();
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost" + path + "?x=1");
        Render<Routes>();
        Assert.Equal(pattern, Services.GetRequiredService<ClientAgents.Client>().Route);
    }

    [Fact]
    public void TheRoutePatternFollowsAnInAppNavigation()
    {
        Services.AddScoped<ServerCookie>();
        Services.AddScoped<ClientAgents.Client>();
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/help");
        var page = Render<Routes>();
        var client = Services.GetRequiredService<ClientAgents.Client>();
        page.WaitForAssertion(() => Assert.Equal("/help", client.Route));

        nav.NavigateTo("http://localhost/profile/bob_x/scores");
        page.WaitForAssertion(() => Assert.Equal("/profile/{Handle}/{Tab}", client.Route));
    }
}
