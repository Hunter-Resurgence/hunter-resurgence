using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Web;
using Resurgence.Web.Components;

var builder = WebApplication.CreateBuilder(args);
// the framework's request, routing, static-file and HTTP-client lines at Info filled the host journal in hours (docs/deploy.md#logs); the server logs each request once
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning).AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

// a redirect made while a page is rendered on the server is answered as one, not thrown as NavigationException: thrown after an await it also ended the renderer's
// task of the whole render, which nothing observes (#2236). The code after NavigateTo runs on then
// What a component draws after a redirect made before any await is still sent in the redirect's body: a page that redirects by itself must draw nothing private.
AppContext.SetSwitch("Microsoft.AspNetCore.Components.Endpoints.NavigationManager.DisableThrowNavigationException", true);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// LINK_SOURCE, LINK_DISCORD, SETUP_RELEASE: set by the deploy (docs/deploy.md); each wins over its key in settings.json (link_source, link_discord, setup_release)
var config = builder.Configuration;
var brand = Branding.Load(Path.Combine(builder.Environment.ContentRootPath, "settings.json"))
    .With("link_source", config["LINK_SOURCE"]).With("link_discord", config["LINK_DISCORD"]).With("setup_release", config["SETUP_RELEASE"]);
builder.Services.AddUiLocalization(brand).AddZoneCascade();
builder.Services.AddMockServices();
// with SERVER_URL the pages of mock data and the bank are hidden, and the store buys from the server (HostMode.Live, docs/website.md#sign-in)
var live = builder.Configuration["SERVER_URL"] is { Length: > 0 };
builder.Services.AddScoped(_ => new HostMode { Live = live });
builder.Services.AddScoped<ServerCookie>();
// the browser behind a circuit whose render failed is named once in the journal (docs/website.md#build-and-run)
var agents = new ClientAgents();
builder.Logging.AddProvider(agents);
builder.Services.AddSingleton(agents);
builder.Services.AddScoped<ClientAgents.Client>();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, ClientAgentHandler>();
// error tracking (docs/website.md#error-tracking): SENTRY_DSN and SENTRY_ENVIRONMENT, set by the deploy (docs/deploy.md#error-tracking); without SENTRY_DSN the SDK is never started.
// The settings are applied after the SDK's own defaults; a circuit's unhandled exception is reported by ClientAgents (no log entry is an event)
if (config["SENTRY_DSN"] is { Length: > 0 } sentryDsn)
{
    Resurgence.ErrorReports.CheckDsn("SENTRY_DSN", sentryDsn);  // https only, like the server's sentry_dsn
    builder.WebHost.UseSentry();
    builder.Services.PostConfigure<Sentry.AspNetCore.SentryAspNetCoreOptions>(o => Resurgence.ErrorReports.Configure(o, sentryDsn, config["SENTRY_ENVIRONMENT"]));
    agents.Report = e => Sentry.SentrySdk.CaptureException(e);
}
if (builder.Configuration["SERVER_URL"] is { Length: > 0 } serverUrl)
{
    // SERVER_URL (docs/website.md#sign-in): the session is the community server's, reached by its internal address; the player's cookie is sent by hand, so no client here follows a redirect.
    // No redirect: the framework would send the hand-set cookie on to whatever host it names. So SERVER_URL must answer by itself: a 3xx is a failed call, and every
    // visitor would read as signed out.
    builder.Services.AddSingleton<ReadPause>();  // a read the server refused (429) is not asked again for the time it names, by any tab of the same session (docs/website.md)
    builder.Services.AddHttpClient("server", c => { c.BaseAddress = new Uri(serverUrl); c.Timeout = TimeSpan.FromSeconds(5); })
        .AddHttpMessageHandler(sp => new ReadPauseHandler(sp.GetRequiredService<ReadPause>()))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    builder.Services.AddScoped<ISessionService>(sp => new ServerSessionService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerSessionService>>()));
    // the gallery zip: the server's answer can take much longer to start than the 5 s of the others
    builder.Services.AddHttpClient("server-gallery", c => { c.BaseAddress = new Uri(serverUrl); c.Timeout = ServerProfileService.ZipTimeout; })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    // the player's backup and data: one part of an upload (up to 90 MiB, streamed from the browser) takes longer than the sign-in's 5 s
    // the boards: the server may still be computing one (it does at its start), so they wait longer than the 5 s of the others
    builder.Services.AddHttpClient("server-boards", c => { c.BaseAddress = new Uri(serverUrl); c.Timeout = TimeSpan.FromSeconds(30); })
        .AddHttpMessageHandler(sp => new ReadPauseHandler(sp.GetRequiredService<ReadPause>()))  // the hunterscore board reads /hunters: the same pause as the profiles
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    builder.Services.AddHttpClient("server-upload", c => { c.BaseAddress = new Uri(serverUrl); c.Timeout = TimeSpan.FromMinutes(10); })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    builder.Services.AddScoped<IRestoreService>(sp => new ServerRestoreService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server-upload"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerRestoreService>>()));
}
else
{
    // one mock session per browser circuit, so signing in or out in one tab does not change the others
    builder.Services.AddScoped<ISessionService>(sp => new MockSessionService(() => sp.GetRequiredService<HostMode>().Mock));
}
// the development states (?mock=patch:..., ?mock=settings:first) are per browser circuit too
builder.Services.AddScoped<IPatchService>(sp => new MockPatchService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IGameSettingsService>(sp => new MockGameSettingsService(sp.GetRequiredService<ILogger<MockGameSettingsService>>(), sp.GetRequiredService<HostMode>().Mock));
// the Discord widget is Discord's own for the link_discord invite (docs/website.md); without the link the live site has none and the mock site keeps its sample
if (live || brand.Link("discord") is not null)
{
    builder.Services.AddHttpClient("discord", c => { c.Timeout = TimeSpan.FromSeconds(5); c.DefaultRequestHeaders.UserAgent.ParseAdd("hunter-resurgence"); });
    builder.Services.AddSingleton<ServerCache<DiscordInvite>>();
    builder.Services.AddSingleton<ServerCache<DiscordWidget>>();
    builder.Services.AddScoped<INewsService>(sp => new DiscordNewsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("discord"), brand.Link("discord"),
        sp.GetRequiredService<ServerCache<DiscordInvite>>(), sp.GetRequiredService<ServerCache<DiscordWidget>>(), sp.GetRequiredService<ILogger<DiscordNewsService>>()));
}
else builder.Services.AddScoped<INewsService>(sp => new MockNewsService());
builder.Services.AddScoped<IMissionsService>(sp => new MockMissionsService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IMissionItemsService>(sp => new MockMissionItemsService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IFriendsService>(sp => new MockFriendsService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IMessagesService>(sp => new MockMessagesService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IProfileService>(sp => new MockProfileService(sp.GetRequiredService<HostMode>().Mock, sp.GetRequiredService<IFriendsService>(), sp.GetRequiredService<MockWalletState>()));
// one wallet per circuit: what the store and the bank buy shows in the wallet and the status bar
// (Replace, because the singleton mocks of AddMockServices would otherwise be validated against the scoped state)
builder.Services.Replace(ServiceDescriptor.Scoped<MockWalletState, MockWalletState>());
builder.Services.Replace(ServiceDescriptor.Scoped<IWalletService>(sp => new MockWalletService(sp.GetRequiredService<MockWalletState>(), sp.GetRequiredService<HostMode>().Mock)));
builder.Services.Replace(ServiceDescriptor.Scoped<IStoreService>(sp => new MockStoreService(sp.GetRequiredService<MockWalletState>(), sp.GetRequiredService<HostMode>().Mock)));
builder.Services.Replace(ServiceDescriptor.Scoped<IBankService>(sp => new MockBankService(sp.GetRequiredService<MockWalletState>(), sp.GetRequiredService<HostMode>().Mock)));
builder.Services.Replace(ServiceDescriptor.Scoped<ILeaderboardsService>(sp => new MockLeaderboardsService(sp.GetRequiredService<HostMode>().Mock)));
// one launcher bridge per circuit: the "Game folder" window's state is the circuit's
builder.Services.Replace(ServiceDescriptor.Scoped<ILauncherBridge>(sp => new MockLauncherBridge(sp.GetRequiredService<ILogger<MockLauncherBridge>>(), sp.GetRequiredService<HostMode>().Mock)));
builder.Services.Replace(ServiceDescriptor.Scoped<StartQuestion, StartQuestion>()); // a question is its page's own
builder.Services.Replace(ServiceDescriptor.Scoped<StartRetry, StartRetry>());
builder.Services.Replace(ServiceDescriptor.Scoped<IServersService>(sp => new MockServersService(sp.GetRequiredService<ILogger<MockServersService>>(), sp.GetRequiredService<ILauncherBridge>(), sp.GetRequiredService<HostMode>().Mock, sp.GetRequiredService<StartQuestion>(), sp.GetRequiredService<StartRetry>())));
builder.Services.Replace(ServiceDescriptor.Scoped<IInventoryService>(sp => new MockInventoryService(sp.GetRequiredService<HostMode>().Mock)));
builder.Services.Replace(ServiceDescriptor.Scoped<ILegacyCleanupService>(sp => new MockLegacyCleanupService(sp.GetRequiredService<HostMode>().Mock)));
builder.Services.AddScoped<ICompetitionsService>(sp => new MockCompetitionsService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IAccountService>(sp => new MockAccountService());
builder.Services.AddScoped<ISeasonalEventsService>(sp => new MockSeasonalEventsService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IAddonsService, MockAddonsService>();
builder.Services.AddScoped<IDiscordInviteService, MockDiscordInviteService>();
builder.Services.AddScoped<IDonateService>(sp => new MockDonateService(sp.GetRequiredService<ISessionService>(), sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<IReferralService>(sp => new MockReferralService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.Replace(ServiceDescriptor.Scoped<IDailyLinksService>(sp => new MockDailyLinksService(sp.GetRequiredService<HostMode>().Mock, sp.GetRequiredService<MockWalletState>())));  // Replace: the singleton mock of AddMockServices would be validated against the scoped wallet
builder.Services.AddScoped<IRestoreOfferService, MockRestoreOfferService>();
builder.Services.AddScoped<ISignupService>(sp => new MockSignupService(sp.GetRequiredService<HostMode>().Mock));
builder.Services.AddScoped<ISignInService>(sp => new MockSignInService(sp.GetRequiredService<HostMode>().Mock));
if (builder.Configuration["SERVER_URL"] is { Length: > 0 })
{
    // the sign-in pages (/signin/...) read the server's login in progress (docs/website.md#sign-in)
    builder.Services.Replace(ServiceDescriptor.Scoped<ISignInService>(sp => new ServerSignInService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerSignInService>>())));
    // the hunterscore board and the profile header are the community server's; registered after the mocks they wrap
    builder.Services.AddScoped<ILeaderboardsService>(sp => new ServerLeaderboardsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server-boards"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerLeaderboardsService>>()));
    // the friends (the status bar's list, the profile tab and its buttons) are the account's on the server
    builder.Services.Replace(ServiceDescriptor.Scoped<IFriendsService>(sp => new ServerFriendsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerFriendsService>>())));
    // the messages (the restored conversations and the server's notices) are the account's too, read only
    builder.Services.Replace(ServiceDescriptor.Scoped<IMessagesService>(sp => new ServerMessagesService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerMessagesService>>())));
    builder.Services.AddScoped<IProfileService>(sp => new ServerProfileService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<IHttpClientFactory>().CreateClient("server-gallery"),
        sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ISessionService>(),
        new MockProfileService(sp.GetRequiredService<HostMode>().Mock, sp.GetRequiredService<IFriendsService>()), sp.GetRequiredService<ILogger<ServerProfileService>>(), sp.GetRequiredService<IFriendsService>()));
    // the balances (status bar) are the account's (docs/website.md#sign-in); the wallet is the server's, the bank is hidden (HostMode.Live)
    builder.Services.Replace(ServiceDescriptor.Scoped<IWalletService>(sp => new ServerWalletService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(),
        new MockWalletService(sp.GetRequiredService<MockWalletState>(), sp.GetRequiredService<HostMode>().Mock), sp.GetRequiredService<ILogger<ServerWalletService>>())));
    // the missions page is the account's too: the server's missions, their progress and the page's writes and the daily missions
    builder.Services.Replace(ServiceDescriptor.Scoped<IMissionsService>(sp => new ServerMissionsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(),
        sp.GetRequiredService<ILogger<ServerMissionsService>>())));
    // what the regular missions ask for and the ammunition each animal permits are the server's too
    builder.Services.AddSingleton<ServerCache<ServerMissionItems>>();
    builder.Services.AddSingleton<ServerCache<ServerPermittedAmmo>>();
    builder.Services.Replace(ServiceDescriptor.Scoped<IMissionItemsService>(sp => new ServerMissionItemsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(),
        sp.GetRequiredService<ServerCache<ServerMissionItems>>(), sp.GetRequiredService<ServerCache<ServerPermittedAmmo>>(), sp.GetRequiredService<ILogger<ServerMissionItemsService>>())));
    // the competitions (list, details, leaderboard) are the server's (docs/launcher.md#competitions)
    builder.Services.Replace(ServiceDescriptor.Scoped<ICompetitionsService>(sp => new ServerCompetitionsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerCompetitionsService>>())));
    // the one-time Discord invitation is remembered with the account
    builder.Services.Replace(ServiceDescriptor.Scoped<IDiscordInviteService>(sp => new ServerDiscordInviteService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerDiscordInviteService>>())));
    // the referral code, the recruits' progress and the entering of a code
    builder.Services.Replace(ServiceDescriptor.Scoped<IReferralService>(sp => new ServerReferralService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerReferralService>>())));
    builder.Services.Replace(ServiceDescriptor.Scoped<IDailyLinksService>(sp => new ServerDailyLinksService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerDailyLinksService>>())));
    // the main page's online line: the server's public counts
    builder.Services.Replace(ServiceDescriptor.Scoped<IOnlineService>(sp => new ServerOnlineService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerOnlineService>>())));
    builder.Services.Replace(ServiceDescriptor.Scoped<IMaintenanceService>(sp => new ServerMaintenanceService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerMaintenanceService>>())));
    // the feed's posts: the server's (the pictures are on the site's own domain, which the proxy routes to the server)
    builder.Services.Replace(ServiceDescriptor.Scoped<INewsFeedService>(sp => new ServerNewsFeedService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), "", sp.GetRequiredService<ILogger<ServerNewsFeedService>>())));
    builder.Services.Replace(ServiceDescriptor.Scoped<IRestoreOfferService>(sp => new ServerRestoreOfferService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerRestoreOfferService>>())));
    // the running event's banner on the feed and its window
    builder.Services.Replace(ServiceDescriptor.Scoped<ISeasonalEventsService>(sp => new ServerSeasonalEventsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerSeasonalEventsService>>())));
    builder.Services.Replace(ServiceDescriptor.Scoped<IAddonsService>(sp => new ServerAddonsService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerAddonsService>>())));
    // the Donate page's settings and the player's time played (docs/website.md#donate)
    builder.Services.Replace(ServiceDescriptor.Scoped<IDonateService>(sp => new ServerDonateService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerDonateService>>())));
    // the player's avatar and the choices of the settings and the sign-up page are the server's (docs/website.md#avatars); the name, the header picture, the bans and the units, time zone and date and time formats too; only the recruit page is the mock's, and the live site does not offer it
    builder.Services.Replace(ServiceDescriptor.Scoped<IAccountService>(sp => new ServerAccountService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(),
        new MockAccountService(), sp.GetRequiredService<ILogger<ServerAccountService>>())));
    builder.Services.Replace(ServiceDescriptor.Scoped<ISignupService>(sp => new ServerSignupService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(),
        new MockSignupService(sp.GetRequiredService<HostMode>().Mock), sp.GetRequiredService<ILogger<ServerSignupService>>())));
    // the inventory is the account's, read again on every open of its page
    builder.Services.Replace(ServiceDescriptor.Scoped<IInventoryService>(sp => new ServerInventoryService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerInventoryService>>())));
    builder.Services.Replace(ServiceDescriptor.Scoped<IGameManagementService>(sp => new ServerGameManagementService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ILogger<ServerGameManagementService>>())));
    // the store (items, prices, sales, bundles) is the server's catalogue, shared by every visitor and read again every 5 minutes; buying is the server's, with em$ or gm$
    builder.Services.AddSingleton<ServerCache<ServerStore>>();
    builder.Services.Replace(ServiceDescriptor.Scoped<IStoreService>(sp => new ServerStoreService(sp.GetRequiredService<IHttpClientFactory>().CreateClient("server"), sp.GetRequiredService<ServerCookie>(), sp.GetRequiredService<ServerCache<ServerStore>>(), sp.GetRequiredService<IInventoryService>(), sp.GetRequiredService<ILogger<ServerStoreService>>())));
}
builder.Services.AddScoped<ModalService>();
builder.Services.AddScoped<ILanguageSwitcher, WebLanguageSwitcher>();
// IMAGES_DIR: the operator's pictures, never committed (docs/images.md); unset or missing: the labelled boxes. /images.json lists them for the launcher;
// /images-missing.json lists the slots of the manifest (AssetSlots) that have none
var imageIndex = AssetImages.Index(builder.Configuration["IMAGES_DIR"]);
var images = new AssetImages(imageIndex);
builder.Services.AddSingleton(images);

// behind the reverse proxy (deploy/): the client address and https come from FORWARDED_TRUSTED only; unset, nothing is forwarded
builder.Services.Configure<ForwardedHeadersOptions>(o => ForwardedProxy.Configure(o, builder.Configuration["FORWARDED_TRUSTED"]));

var app = builder.Build();
agents.Out = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<ClientAgents>();
_ = app.Services.GetService<Sentry.IHub>();  // with SENTRY_DSN the SDK starts here, before the first circuit can fail
// security headers on every response, first so static files, the 404 page and the Blazor endpoints all carry them (docs/website.md#security-headers)
app.Use((ctx, next) =>
{
    var h = ctx.Response.Headers;
    // one year, this host only: no includeSubDomains and no preload (the reason isn't recorded)
    h.StrictTransportSecurity = "max-age=31536000"; // browsers ignore it over http (dotnet run, the CI smoke test)
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    // not frameable (clickjacking); a wider policy would have to allow the inline import map and the offerwall iframe
    // pages with an antiforgery token also get X-Frame-Options: SAMEORIGIN from the antiforgery; browsers ignore that header where frame-ancestors is set
    h.ContentSecurityPolicy = "frame-ancestors 'none'";
    // only the public pages are for search engines (docs/website.md#search-engines)
    if (!Seo.Indexed(ctx.Request.Path)) h["X-Robots-Tag"] = "noindex";
    return next();
});
// before the cookie policy, the language cookie and the antiforgery, which read the scheme
app.UseForwardedHeaders();
// the antiforgery cookie too; the Appends below set Secure themselves for code scanning (browsers accept it on http://localhost)
app.UseCookiePolicy(new CookiePolicyOptions { Secure = CookieSecurePolicy.Always });
// ?lang=fr picks the language and remembers it in the culture cookie
app.Use((ctx, next) =>
{
    var lang = ctx.Request.Query["lang"].ToString();
    if (Languages.Find(lang) is { } l) ctx.Response.Cookies.Append(CookieRequestCultureProvider.DefaultCookieName, CookieRequestCultureProvider.MakeCookieValue(new(l.Code)), new CookieOptions { Secure = true });
    return next();
});
// the browser's sign-in cookie lives on as long as the player visits (the server's own limit is 30 days without use)
if (live) app.Use((ctx, next) => { if (SessionRenewal.Wants(ctx)) ctx.Response.OnStarting(() => { SessionRenewal.Renew(ctx); return Task.CompletedTask; }); return next(); });
app.UseRequestLocalization(o =>
{
    var codes = Languages.All.Select(l => l.Code).ToArray();
    o.SetDefaultCulture("en").AddSupportedCultures(codes).AddSupportedUICultures(codes);
    o.RequestCultureProviders.Insert(0, new QueryStringRequestCultureProvider { QueryStringKey = "lang", UIQueryStringKey = "lang" });
    // the browser's languages by preference, any region ("de-AT" is German, "pt" Brazilian Portuguese), replacing the exact-match default
    o.RequestCultureProviders.Remove(o.RequestCultureProviders.OfType<AcceptLanguageHeaderRequestCultureProvider>().Single());
    o.RequestCultureProviders.Add(new CustomRequestCultureProvider(ctx => Task.FromResult(ctx.Request.GetTypedHeaders().AcceptLanguage
        .OrderByDescending(a => a.Quality ?? 1).Select(a => Languages.Match(a.Value.Value)).FirstOrDefault(l => l is not null) is { } l ? new ProviderCultureResult(l.Code) : null)));
});
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
// development only, after the status code pages so the re-executed /not-found request (new scope) gets it too:
// ?mode=launcher|web picks the shell and ?mock=session:out the signed-out site; both are remembered in cookies
if (app.Environment.IsDevelopment())
    app.Use((ctx, next) =>
    {
        // a 404 is re-executed as /not-found without its query string: read the original one
        var original = ctx.Features.Get<IStatusCodeReExecuteFeature>()?.OriginalQueryString;
        var query = original is null ? null : QueryHelpers.ParseQuery(original);
        string Q(string key) => (query is null ? ctx.Request.Query[key] : query.GetValueOrDefault(key)).ToString();
        var m = Q("mode");
        if (m is "launcher" or "web") ctx.Response.Cookies.Append("mode", m, new CookieOptions { Secure = true });
        else m = ctx.Request.Cookies["mode"];
        var host = ctx.RequestServices.GetRequiredService<HostMode>();
        (host.Launcher, host.Dev) = (m == "launcher", true);
        var mock = Q("mock");
        if (mock.Length > 0) ctx.Response.Cookies.Append("mock", mock, new CookieOptions { Secure = true }); else mock = ctx.Request.Cookies["mock"] ?? "";
        host.Mock = mock == "none" ? null : mock;
        return next();
    });
// the operator's pictures at /images/ (docs/images.md); any other file type falls through to the 404 page
if (builder.Configuration["IMAGES_DIR"] is { Length: > 0 } imagesDir && Directory.Exists(imagesDir))
{
    var pictureTypes = new FileExtensionContentTypeProvider();
    foreach (var ext in pictureTypes.Mappings.Keys.Except(AssetImages.Extensions, StringComparer.OrdinalIgnoreCase).ToList())
        pictureTypes.Mappings.Remove(ext);
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(Path.GetFullPath(imagesDir)),
        RequestPath = "/images",
        ContentTypeProvider = pictureTypes,
        OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable", // the ?v= of AssetImages changes with the file
    });
}
app.UseAntiforgery();
app.MapStaticAssets();
// the launcher's list of the pictures (docs/images.md): {"<file>":"<version>"}; {} without IMAGES_DIR
app.MapGet("/images.json", () => imageIndex);
// every slot of the manifest without a file, by area, and the slots a page drew without one that the manifest does not know (docs/images.md#missing-pictures); the data patterns
// are expanded from the site's own services, asked with the browser's host and its session (the store is for signed-in players: fetched signed out, the report has no store slots).
// Public, so the manifest part is kept for an hour (MissingList) and Cloudflare may keep a reply for 5 minutes
var missingList = new MissingList(images);
app.MapGet("/images-missing.json", async (HttpRequest r, ServerCookie cookie, HostMode mode, IStoreService store, ILeaderboardsService boards, IHelpService help, ICompetitionsService competitions,
    IBankService bank, IAccountService account, IServersService servers) =>
{
    (cookie.Host, cookie.Value, cookie.ClientIp) = (r.Host.Value, r.Cookies[ServerSessionApi.Cookie], r.HttpContext.Connection.RemoteIpAddress?.ToString());
    var report = await missingList.GetAsync(new(mode, store, boards, help, competitions, bank, account, servers));
    r.HttpContext.Response.Headers.CacheControl = "public, max-age=300";
    return report;
});
// the public pages for search engines (docs/website.md#search-engines)
app.MapGet("/sitemap.xml", (HttpRequest r) => Results.Content(Seo.Sitemap($"{r.Scheme}://{r.Host}"), "application/xml"));
// no CSP of Blazor's own (frame-ancestors 'self'): the security headers middleware above sends the only one
app.MapRazorComponents<App>().AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null).AddAdditionalAssemblies(typeof(Resurgence.Ui.Strings).Assembly);

app.Run();
