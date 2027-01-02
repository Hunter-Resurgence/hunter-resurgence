using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Microsoft.Extensions.DependencyInjection;

public static class MockServices
{
    /// <summary>Every service of the interface layer, backed by fixed fictional data. A host replaces single registrations with real ones later.</summary>
    public static IServiceCollection AddMockServices(this IServiceCollection s) => s
        .AddSingleton<ISessionService, MockSessionService>()
        .AddSingleton<ISignupService, MockSignupService>()
        .AddSingleton<ISignInService, MockSignInService>()
        .AddSingleton<MockWalletState>()
        .AddSingleton<IWalletService, MockWalletService>()
        .AddSingleton<IStoreService, MockStoreService>()
        .AddSingleton<IBankService, MockBankService>()
        .AddSingleton<IMissionsService, MockMissionsService>()
        .AddSingleton<IMissionItemsService, MockMissionItemsService>()
        .AddSingleton<ICompetitionsService, MockCompetitionsService>()
        .AddSingleton<ILeaderboardsService, MockLeaderboardsService>()
        .AddSingleton<IProfileService>(sp => new MockProfileService(null, sp.GetRequiredService<IFriendsService>(), sp.GetRequiredService<MockWalletState>()))
        .AddSingleton<IFriendsService, MockFriendsService>()
        .AddSingleton<IMessagesService, MockMessagesService>()
        .AddSingleton<IInventoryService, MockInventoryService>()
        .AddSingleton<IGameManagementService, MockGameManagementService>()
        .AddSingleton<IAccountService, MockAccountService>()
        .AddSingleton<ISeasonalEventsService, MockSeasonalEventsService>()
        .AddSingleton<IAddonsService, MockAddonsService>()
        .AddSingleton<IDiscordInviteService, MockDiscordInviteService>()
        .AddSingleton<IDonateService>(sp => new MockDonateService(sp.GetRequiredService<ISessionService>()))
        .AddSingleton<IReferralService, MockReferralService>()
        .AddSingleton<IDailyLinksService, MockDailyLinksService>()
        .AddSingleton<IOnlineService, MockOnlineService>()
        .AddSingleton<IMaintenanceService, MockMaintenanceService>()
        .AddSingleton<IRestoreOfferService, MockRestoreOfferService>()
        .AddSingleton<INewsService, MockNewsService>()
        .AddSingleton<INewsFeedService, MockNewsFeedService>()
        .AddSingleton<IHelpService, MockHelpService>()
        .AddSingleton<StartQuestion>()
        .AddSingleton<StartRetry>()
        .AddSingleton<IServersService, MockServersService>()
        .AddSingleton<IPatchService, MockPatchService>()
        .AddSingleton<IGameSettingsService, MockGameSettingsService>()
        .AddSingleton<IRestoreService, MockRestoreService>()
        .AddSingleton<ILauncherBridge, MockLauncherBridge>()
        .AddSingleton<ICleanupService, MockCleanupService>()
        .AddSingleton<ILegacyCleanupService, MockLegacyCleanupService>()
        .AddSingleton<ISteamOptionService, MockSteamOptionService>();
}
