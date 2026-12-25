using Microsoft.Extensions.DependencyInjection;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's service provider builds with scope validation, each page's language switcher reloads through that page's NavigationManager, and each page has its own dialog slot.</summary>
public class LauncherServicesTests
{
    // Set is never called: it changes the culture of the process
    [Fact]
    public void TheLanguageSwitcherReloadsThroughItsOwnPagesNavigationManager()
    {
        using var services = Resurgence.Launcher.LauncherServices.Build(null, null);
        using var page = services.CreateScope();
        var switcher = Assert.IsType<Resurgence.Launcher.LauncherLanguageSwitcher>(page.ServiceProvider.GetRequiredService<Resurgence.Ui.ILanguageSwitcher>());
        Assert.Same(page.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>(), switcher.Nav);
    }

    // a reload is a new page scope: a dialog open before it must not be open after it
    [Fact]
    public void EachPageStartsWithItsOwnDialogSlot()
    {
        using var services = Resurgence.Launcher.LauncherServices.Build(null, null);
        using var before = services.CreateScope();
        using var after = services.CreateScope();
        Assert.NotSame(before.ServiceProvider.GetRequiredService<Resurgence.Ui.Modals.ModalService>(), after.ServiceProvider.GetRequiredService<Resurgence.Ui.Modals.ModalService>());
        // #1171: but the running game is the launcher's: a new page sees the one the old page started
        Assert.Same(before.ServiceProvider.GetRequiredService<Resurgence.Ui.Modals.RunningGame>(), after.ServiceProvider.GetRequiredService<Resurgence.Ui.Modals.RunningGame>());
        before.ServiceProvider.GetRequiredService<Resurgence.Ui.Modals.ModalService>().GameStarted(new TaskCompletionSource<Resurgence.Services.GameExit?>().Task);
        Assert.True(after.ServiceProvider.GetRequiredService<Resurgence.Ui.Modals.ModalService>().GameRunning);
    }

    // server_url: the website's services with one cookie and live mode; without it the mocks
    [Fact]
    public void ServerUrlSelectsTheWebsitesServicesAndNoServerUrlTheMocks()
    {
        using var mock = Resurgence.Launcher.LauncherServices.Build(null, null);
        using var live = Resurgence.Launcher.LauncherServices.Build(null, new Uri("https://server.example"));
        Assert.IsType<Resurgence.Services.Mocks.MockStoreService>(mock.GetRequiredService<Resurgence.Services.IStoreService>());
        Assert.False(mock.GetRequiredService<Resurgence.Ui.HostMode>().Live);
        Assert.IsType<Resurgence.Services.ServerStoreService>(live.GetRequiredService<Resurgence.Services.IStoreService>());
        Assert.IsType<Resurgence.Services.ServerProfileService>(live.GetRequiredService<Resurgence.Services.IProfileService>());
        Assert.IsType<Resurgence.Services.ServerFriendsService>(live.GetRequiredService<Resurgence.Services.IFriendsService>());
        Assert.IsType<Resurgence.Services.ServerMessagesService>(live.GetRequiredService<Resurgence.Services.IMessagesService>());
        Assert.IsType<Resurgence.Services.ServerReferralService>(live.GetRequiredService<Resurgence.Services.IReferralService>());
        Assert.IsType<Resurgence.Services.ServerDailyLinksService>(live.GetRequiredService<Resurgence.Services.IDailyLinksService>());
        Assert.IsType<Resurgence.Services.ServerWalletService>(live.GetRequiredService<Resurgence.Services.IWalletService>());
        Assert.IsType<Resurgence.Services.ServerMissionsService>(live.GetRequiredService<Resurgence.Services.IMissionsService>());
        Assert.IsType<Resurgence.Services.ServerMissionItemsService>(live.GetRequiredService<Resurgence.Services.IMissionItemsService>());
        Assert.IsType<Resurgence.Services.ServerLeaderboardsService>(live.GetRequiredService<Resurgence.Services.ILeaderboardsService>());
        Assert.IsType<Resurgence.Services.ServerRestoreService>(live.GetRequiredService<Resurgence.Services.IRestoreService>());
        Assert.IsType<Resurgence.Services.ServerSeasonalEventsService>(live.GetRequiredService<Resurgence.Services.ISeasonalEventsService>());
        Assert.IsType<Resurgence.Services.ServerDonateService>(live.GetRequiredService<Resurgence.Services.IDonateService>());
        Assert.IsType<Resurgence.Services.ServerCompetitionsService>(live.GetRequiredService<Resurgence.Services.ICompetitionsService>());
        Assert.IsType<Resurgence.Services.Mocks.MockCompetitionsService>(mock.GetRequiredService<Resurgence.Services.ICompetitionsService>());
        Assert.IsType<Resurgence.Services.Mocks.MockDonateService>(mock.GetRequiredService<Resurgence.Services.IDonateService>());
        Assert.IsType<Resurgence.Services.Mocks.MockSeasonalEventsService>(mock.GetRequiredService<Resurgence.Services.ISeasonalEventsService>());
        Assert.IsType<Resurgence.Services.ServerAddonsService>(live.GetRequiredService<Resurgence.Services.IAddonsService>());
        Assert.IsType<Resurgence.Services.Mocks.MockAddonsService>(mock.GetRequiredService<Resurgence.Services.IAddonsService>());
        Assert.IsType<Resurgence.Services.ServerAccountService>(live.GetRequiredService<Resurgence.Services.IAccountService>());
        Assert.IsType<Resurgence.Services.ServerSignupService>(live.GetRequiredService<Resurgence.Services.ISignupService>());
        Assert.IsType<Resurgence.Services.Mocks.MockAccountService>(mock.GetRequiredService<Resurgence.Services.IAccountService>());
        Assert.True(live.GetRequiredService<Resurgence.Ui.HostMode>().Live);
        Assert.Equal(Resurgence.Services.PatchState.Ready, live.GetRequiredService<Resurgence.Services.IPatchService>().StatusAsync().Result.State);
        Assert.Same(live.GetRequiredService<Resurgence.Services.ServerCookie>(), live.GetRequiredService<Resurgence.Services.ServerCookie>());
        Assert.IsType<Resurgence.Launcher.LauncherSessionService>(live.GetRequiredService<Resurgence.Services.ISessionService>()); // the profile service reads this one
    }

    // the session cookie is set by hand, so a followed redirect would carry it (with the key's proof) to whatever host the answer names
    [Fact]
    public async Task ARedirectToAnotherHostGetsNoCookie()
    {
        using var server = new ServicesTests.Redirecting();
        using var client = Resurgence.Launcher.LauncherServices.ServerClient(server.Root, TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Add("Cookie", $"{Resurgence.Services.ServerSessionApi.Cookie}=abc");

        using var answer = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Empty(server.Elsewhere);
        Assert.Equal(System.Net.HttpStatusCode.Found, answer.StatusCode);
        lock (server.Asked) Assert.Contains(server.Asked, c => c is not null && c.Contains("=abc") && c.Contains(Resurgence.Launcher.DeviceProof.Cookie + "="));
    }

    [Theory]
    [InlineData("/competitions", false)]  // the server's
    [InlineData("/community-league", true)]
    [InlineData("/bank", true)]
    [InlineData("/settings", false)]  // the live settings page is the server's avatar
    [InlineData("/feed", false)]
    public void LiveLauncherHidesTheMockOnlyPages(string path, bool hidden) => Assert.Equal(hidden, Resurgence.Ui.LauncherGuard.MockOnly(path));
}
