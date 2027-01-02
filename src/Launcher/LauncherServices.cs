using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;

namespace Resurgence.Launcher;

/// <summary>The launcher's services. Blazor resolves them from one scope per page; scopes are validated so that a singleton never holds a page's service.</summary>
static class LauncherServices
{
    public static ServiceProvider Build(string? mock, Uri? server)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(LauncherLog.Default)); // what the launcher's own classes log goes to launcher.log
        services.AddWpfBlazorWebView();
        var brand = Branding.Load(Settings.FilePath);
        services.AddUiLocalization(brand).AddZoneCascade();
        // the operator's pictures from the website at server_url (docs/images.md): the list is fetched while the window starts; the first slot waits for it.
        // When that one fetch fails, the singleton is the empty list and RecoverImages fills it in later (#1118); the shell then draws the pictures again
        var images = Task.Run(async () =>
        {
            var found = await LoadImages(server);
            if (server is not null && found.Empty) _ = RecoverImages(found, server);
            return found;
        });
        services.AddSingleton(_ => images.Result);
        services.AddMockServices();
        services.AddSingleton<LauncherEnv>();
        services.AddSingleton<ILauncherBridge, LauncherBridge>();
        services.AddSingleton<ILocalShots>(new PicturesShots());  // the restore page's "find on this PC": the trophy shots in the Pictures folder
        services.AddSingleton(sp => new HostMode { Launcher = true, Zone = TimeZoneInfo.Local.Id, Mock = mock, Live = server is not null });
        // installed with Velopack: the launcher's own update drives the patch screens; started otherwise (a dev run, the tests) the panel always reports ready
        var updater = mock is null ? LauncherUpdater.Create() : null;
        if (updater is not null) { services.AddSingleton(updater); _ = updater.CheckAsync().ContinueWith(_ => updater.RetryAsync(), TaskScheduler.Default); }
        services.AddSingleton<IPatchService>(updater ?? (IPatchService)new MockPatchService(server is null ? mock : null));
        // the first start after the install looks for what an older setup left (docs/launcher.md#install-and-uninstall)
        services.AddSingleton<ICleanupService>(sp => new LauncherCleanup(() => sp.GetRequiredService<LauncherEnv>().Install, Environment.ProcessPath, Program.FirstRun));
        // the old connection setup still on this PC: Settings' item and the dialog after a direct session that lasted (docs/launcher.md#removing-the-old-connection-setup)
        services.AddSingleton<ILegacyCleanupService>(sp => sp.GetRequiredService<LauncherEnv>().Legacy);
        // Steam's Play button opens the launcher: the launch option, written with the player's OK (docs/launcher.md#start-it-from-steam)
        services.AddSingleton<ISteamOptionService>(sp => mock is null ? new LauncherSteamOption(sp.GetRequiredService<LauncherEnv>(), SteamOption.StableExe) : new MockSteamOptionService());
        services.AddSingleton<IGameSettingsService>(sp => mock == "settings:first" ? new MockGameSettingsService(sp.GetRequiredService<ILogger<MockGameSettingsService>>(), mock)
            : new GameSettingsService(sp.GetRequiredService<LauncherEnv>().Settings, sp.GetRequiredService<LauncherEnv>().Prefs, GameFiles.AppData, sp.GetRequiredService<LauncherEnv>().Save, SteamProbes.Real.PlannedMode, log: sp.GetRequiredService<LauncherEnv>().Log, vulkan: Vulkan.ProbeOnce));
        services.AddSingleton<IWalletService>(sp => new MockWalletService(sp.GetRequiredService<MockWalletState>(), mock));
        services.AddSingleton<IStoreService>(sp => new MockStoreService(sp.GetRequiredService<MockWalletState>(), mock));
        services.AddSingleton<IBankService>(sp => new MockBankService(sp.GetRequiredService<MockWalletState>(), mock));
        services.AddSingleton<ISignupService>(new MockSignupService(mock));
        services.AddSingleton<IAccountService>(new MockAccountService());
        services.AddSingleton<ISeasonalEventsService>(new MockSeasonalEventsService(mock));
        services.AddSingleton<IDiscordInviteService>(new MockDiscordInviteService());
        services.AddSingleton<IDonateService>(sp => new MockDonateService(sp.GetRequiredService<ISessionService>(), mock));
        services.AddSingleton<IReferralService>(new MockReferralService(mock));
        services.AddSingleton<IDailyLinksService>(sp => new MockDailyLinksService(mock, sp.GetRequiredService<MockWalletState>()));
        services.AddSingleton<IRestoreOfferService>(new MockRestoreOfferService());
        // the feed's Discord frame for link_discord, as on the website (docs/website.md); without the link there is none
        var discord = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        discord.DefaultRequestHeaders.UserAgent.ParseAdd("hunter-resurgence");
        services.AddSingleton<INewsService>(sp => new DiscordNewsService(discord, brand.Link("discord"), new(), new(), sp.GetRequiredService<ILogger<DiscordNewsService>>()));
        services.AddSingleton<IMissionsService>(new MockMissionsService(mock));
        services.AddSingleton<IMissionItemsService>(new MockMissionItemsService(mock));
        services.AddSingleton<IFriendsService>(new MockFriendsService(mock));
        services.AddSingleton<IMessagesService>(new MockMessagesService(mock));
        services.AddSingleton<IProfileService>(sp => new MockProfileService(mock, sp.GetRequiredService<IFriendsService>(), sp.GetRequiredService<MockWalletState>()));
        if (server is not null) AddServerServices(services, server);
        services.AddSingleton<RunningGame>(); // outlives a page loaded again during a hunt (#1171)
        services.AddScoped<ModalService>();
        services.AddScoped<ILanguageSwitcher, LauncherLanguageSwitcher>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    /// <summary>Opens the server's sign-in in the player's browser; throws when the shell cannot (the session service logs it and the page offers the address to copy).</summary>
    static void OpenBrowser(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    /// <summary>With server_url the pages are the community server's, as on the website (src/Web/Program.cs); one client and one cookie for the launcher (sign-in fills the cookie).</summary>
    static void AddServerServices(IServiceCollection services, Uri server)
    {
        services.AddSingleton<ServerCookie>();
        services.AddSingleton(ServerClient(server, TimeSpan.FromSeconds(5)));
        services.AddSingleton<ISessionService>(sp => new LauncherSessionService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(),
            Path.Combine(Path.GetDirectoryName(Prefs.DefaultPath)!, "session.dat"), OpenBrowser, sp.GetRequiredService<ILogger<LauncherSessionService>>(), device: Keys.Get));
        services.AddSingleton<ServerCache<ServerStore>>();
        // the boards get a client of their own: the server may still be computing one (it does at its start), so it waits longer than the 5 seconds of the others
        services.AddSingleton<ILeaderboardsService>(sp => new ServerLeaderboardsService(ServerClient(server, TimeSpan.FromSeconds(30)), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerLeaderboardsService>>()));
        services.AddSingleton<IFriendsService>(sp => new ServerFriendsService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerFriendsService>>()));
        services.AddSingleton<IMessagesService>(sp => new ServerMessagesService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerMessagesService>>()));
        // the gallery zip has a client of its own (GalleryClient)
        services.AddSingleton<IProfileService>(sp => new ServerProfileService(sp.GetRequiredService<HttpClient>(), GalleryClient(server),
            sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ISessionService>(),
            new MockProfileService(sp.GetRequiredService<HostMode>().Mock, sp.GetRequiredService<IFriendsService>()), sp.GetRequiredService<ILogger<ServerProfileService>>(), sp.GetRequiredService<IFriendsService>()));
        services.AddSingleton<IWalletService>(sp => new ServerWalletService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(),
            new MockWalletService(sp.GetRequiredService<MockWalletState>(), sp.GetRequiredService<HostMode>().Mock), sp.GetRequiredService<ILogger<ServerWalletService>>()));
        services.AddSingleton<IMissionsService>(sp => new ServerMissionsService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerMissionsService>>()));
        services.AddSingleton<ServerCache<ServerMissionItems>>();
        services.AddSingleton<ServerCache<ServerPermittedAmmo>>();
        services.AddSingleton<IMissionItemsService>(sp => new ServerMissionItemsService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ServerCache<ServerMissionItems>>(),
            sp.GetRequiredService<ServerCache<ServerPermittedAmmo>>(), sp.GetRequiredService<ILogger<ServerMissionItemsService>>()));
        services.AddSingleton<ISeasonalEventsService>(sp => new ServerSeasonalEventsService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerSeasonalEventsService>>()));
        services.AddSingleton<IAddonsService>(sp => new ServerAddonsService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerAddonsService>>()));
        // the competitions are the server's: automatic entry, no sign-up (docs/launcher.md#competitions)
        services.AddSingleton<ICompetitionsService>(sp => new ServerCompetitionsService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerCompetitionsService>>()));
        services.AddSingleton<IDiscordInviteService>(sp => new ServerDiscordInviteService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerDiscordInviteService>>()));
        services.AddSingleton<IDonateService>(sp => new ServerDonateService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerDonateService>>()));
        services.AddSingleton<IReferralService>(sp => new ServerReferralService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerReferralService>>()));
        services.AddSingleton<IDailyLinksService>(sp => new ServerDailyLinksService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerDailyLinksService>>()));
        // the main page's online line: the server's public counts
        services.AddSingleton<IOnlineService>(sp => new ServerOnlineService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerOnlineService>>()));
        services.AddSingleton<IMaintenanceService>(sp => new ServerMaintenanceService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerMaintenanceService>>()));
        // the feed's posts are the server's, which the launcher shows without a release; their pictures are on the server's address
        services.AddSingleton<INewsFeedService>(sp => new ServerNewsFeedService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), server.GetLeftPart(UriPartial.Authority), sp.GetRequiredService<ILogger<ServerNewsFeedService>>()));
        services.AddSingleton<IRestoreOfferService>(sp => new ServerRestoreOfferService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerRestoreOfferService>>()));
        // the account settings (avatar, name, header picture, bans, units, time zone, formats; sign-up) are the server's; only the recruit page is the mock's, which the live pages do not offer
        services.AddSingleton<IAccountService>(sp => new ServerAccountService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(),
            new MockAccountService(), sp.GetRequiredService<ILogger<ServerAccountService>>()));
        services.AddSingleton<ISignupService>(sp => new ServerSignupService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(),
            new MockSignupService(sp.GetRequiredService<HostMode>().Mock), sp.GetRequiredService<ILogger<ServerSignupService>>()));
        services.AddSingleton<IInventoryService>(sp => new ServerInventoryService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerInventoryService>>()));
        services.AddSingleton<IGameManagementService>(sp => new ServerGameManagementService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerGameManagementService>>()));
        // the store is the biggest reply (about 775 KB, 110 KB compressed): it gets a client of its own that waits as long as the boards
        services.AddSingleton<IStoreService>(sp => new ServerStoreService(StoreClient(server), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ServerCache<ServerStore>>(), sp.GetRequiredService<IInventoryService>(), sp.GetRequiredService<ILogger<ServerStoreService>>()));
        // the launch map: the server's reserves and starts, the player's loadouts; a start opens the hunt there and gives the game its launch URL
        services.AddSingleton<ServerCache<ServerLaunchCatalogue>>();
        services.AddSingleton<IServersService>(sp => new ServerServersService(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ServerCookie>(),
            sp.GetRequiredService<ServerCache<ServerLaunchCatalogue>>(), sp.GetRequiredService<ILauncherBridge>(), sp.GetRequiredService<IGameSettingsService>(), sp.GetRequiredService<IAddonsService>(), sp.GetRequiredService<ILogger<ServerServersService>>(), sp.GetRequiredService<StartQuestion>(), sp.GetRequiredService<StartRetry>()));
        // a player's backup upload takes longer than the 5 s of the other calls
        services.AddSingleton<IRestoreService>(sp => new ServerRestoreService(ServerClient(server, TimeSpan.FromMinutes(10)),
            sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerRestoreService>>()));
    }

    /// <summary>The gallery zip's client: the server's answer can take much longer to start than the 5 s of the other calls (<see cref="ServerProfileService.ZipTimeout"/>).</summary>
    internal static HttpClient GalleryClient(Uri server) => ServerClient(server, ServerProfileService.ZipTimeout);

    /// <summary>The store's client: it waits as long as the boards' (see <see cref="ServerClient"/>).</summary>
    internal static HttpClient StoreClient(Uri server) => ServerClient(server, TimeSpan.FromSeconds(30));

    /// <summary>The client of the content packages, whose requests carry the sign-in (<see cref="ContentPackages"/>).</summary>
    internal static HttpClient ContentClient(Uri server) => ServerClient(server, TimeSpan.FromSeconds(30));

    /// <summary>The launcher's pause of the profile and hunt reads after a 429 (<see cref="ReadPauseHandler"/>): one for every client of the process, so every page waits together.</summary>
    static readonly ReadPause Pause = new();

    static readonly ILogger KeyLog = LauncherLog.Default.CreateLogger("Resurgence.Launcher.DeviceKey");

    /// <summary>The Windows user's device key (<see cref="DeviceKey"/>): the window starts it at the launcher's start, in the background. A sandbox profile (<see cref="LauncherProfile.Root"/>, the tests') has none: its requests go unbound.</summary>
    internal static readonly DeviceKeySource Keys = new(() => LauncherProfile.Current.Root is null ? DeviceKey.Open(KeyLog, LauncherProfile.Current.DeviceKeyName, misses: Path.Combine(LauncherProfile.Current.DataDir, "device-key-misses.txt")) : null,
        broken => LauncherProfile.Current.Root is null ? DeviceKey.Renew(KeyLog, broken, LauncherProfile.Current.DeviceKeyName) : null);

    /// <summary>The proof of the device key: one for every client of the process, as the read pause.</summary>
    static readonly DeviceProof Proof = new(Keys, KeyLog);

    /// <summary>A client for the community server. It names the launcher: the site's bot protection (Cloudflare) challenges a request without a User-Agent,
    /// and the launcher cannot answer a challenge, so on a flagged home connection sign-in and every page failed. Every request with the session cookie carries the device key's proof (<see cref="DeviceProofHandler"/>).
    /// It follows no redirect: the cookie is a header set by hand, which would go to whatever host the answer names, so a 3xx is a failed call. A client that sends the session without that User-Agent makes the server end the player's session (its session guard).</summary>
    internal static HttpClient ServerClient(Uri? server, TimeSpan timeout)
    {
        var http = new HttpClient(new ReadPauseHandler(Pause) { InnerHandler = new DeviceProofHandler(Proof) { InnerHandler = new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All } } }) { BaseAddress = server, Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"HunterResurgence-Launcher/{LauncherEnv.AppVersion}");
        return http;
    }

    /// <summary>The pictures the website at <paramref name="server"/> lists at /images.json; none (the labelled boxes) without server_url, on an error, or after <paramref name="timeout"/> (5 s; only a test passes another).
    /// With server_url the origin is the server's whatever the list says, so the hunt page's organ pictures (not in the list) are right too.</summary>
    internal static async Task<AssetImages> LoadImages(Uri? server, TimeSpan? timeout = null) =>
        new(server is not null && await FetchImages(server, timeout ?? TimeSpan.FromSeconds(5)) is { } index ? index : new Dictionary<string, string>(),
            server?.GetLeftPart(UriPartial.Authority) ?? "");

    /// <summary>The list at /images.json, or null on any failure.</summary>
    static async Task<Dictionary<string, string>?> FetchImages(Uri server, TimeSpan timeout)
    {
        try
        {
            using var http = ServerClient(null, timeout);
            return await http.GetFromJsonAsync<Dictionary<string, string>>(new Uri(server, "/images.json")) ?? [];
        }
        // IOException: the connection broke after the headers; InvalidOperationException: an unknown charset
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The waits before, and the time-outs of, the attempts that follow a failed first fetch: 8 attempts over about half an hour, then the launcher leaves the boxes until it restarts.</summary>
    internal static readonly (TimeSpan Wait, TimeSpan Timeout)[] ImagesRetries =
        [(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)), (TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15)), (TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20)),
         (TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)), (TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30)), (TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30)),
         (TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30)), (TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30))];

    /// <summary>Fetches the list again after each wait of <paramref name="schedule"/> until one gives a picture, which it puts in <paramref name="images"/> (<see cref="AssetImages.Replace"/>). Never throws; ends after the last attempt.</summary>
    internal static async Task RecoverImages(AssetImages images, Uri server, IReadOnlyList<(TimeSpan Wait, TimeSpan Timeout)>? schedule = null)
    {
        foreach (var (wait, timeout) in schedule ?? ImagesRetries)
        {
            await Task.Delay(wait);
            if (await FetchImages(server, timeout) is { Count: > 0 } index)
            {
                images.Replace(index);
                return;
            }
        }
    }
}
