using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary>
/// <c>--browser</c> (#2216, a research prototype for Proton and Wine, where WebView2 fails): no window and no WebView2. The launcher's own <see cref="Routes"/> and services are served with Blazor Server
/// on a loopback port, and the player uses them in the browser of the system. The address, with this run's token, is in <c>browser-address.txt</c> of the data folder while the launcher runs.
/// </summary>
static class BrowserMode
{
    public const string Argument = "--browser";

    /// <summary>The run, until the process is told to end.</summary>
    public static int Run(string[] args)
    {
        var log = LauncherLog.Default;
        // one launcher, window or browser mode
        using var one = new Mutex(true, LauncherProfile.Current.Instance, out var first);
        if (!first)
        {
            log.Write(LogLevel.Warning, "Browser mode: a launcher already runs");
            return 0;
        }
        var file = Path.Combine(LauncherProfile.Current.DataDir, "browser-address.txt");
        Directory.CreateDirectory(LauncherProfile.Current.DataDir);
        File.Delete(file); // a process that was killed left its address behind
        log.Write(LogLevel.Information, $"Launcher {LauncherEnv.AppVersion} started in browser mode");
        // the saved language, as in App's constructor
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture =
            CultureInfo.GetCultureInfo(App.Pick(Prefs.Load(Prefs.DefaultPath).Language, CultureInfo.CurrentUICulture.Name));

        var mock = args.FirstOrDefault(a => a.StartsWith("--mock="))?[7..];
        var server = Settings.Load().ServerUrl;
        var token = NewToken();
        var builder = NewBuilder();
        builder.WebHost.UseStaticWebAssets(); // a build's output has no wwwroot of its own, only the list of where the files are; a publish has the files next to the exe
        builder.Host.UseDefaultServiceProvider(o => (o.ValidateScopes, o.ValidateOnBuild) = (true, true)); // as LauncherServices.Build
        LauncherServices.Add(builder.Services, mock, server, browser: true);
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider(); // nothing to keep between runs
        // what stops a page is logged by ASP.NET Core, whose categories launcher.log leaves out
        builder.Logging.AddProvider(new Errors()).AddFilter<Errors>((category, level) => level >= LogLevel.Error && category?.StartsWith("Microsoft.AspNetCore") == true);

        var app = builder.Build();
        Protect(app, token);
        app.UseStaticFiles();
        app.UseAntiforgery();
        // the SDK adds Blazor's script to web projects only: the launcher carries it inside (csproj)
        app.MapGet("/_framework/blazor.web.js", () => Results.Stream(typeof(BrowserMode).Assembly.GetManifestResourceStream("blazor.web.js")!, "text/javascript"));
        app.MapRazorComponents<BrowserApp>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(typeof(Resurgence.Ui.Strings).Assembly);

        // what MainWindow does at a start, without the window
        if (mock is null && server is not null) _ = LauncherServices.Keys.Get();
        var env = app.Services.GetRequiredService<LauncherEnv>();
        if (mock is null && env.ClientFolder is { } clientFolder) _ = GameLog.TidyLater(clientFolder, env.Log);
        _ = env.Gamma.RecoverAsync(TimeSpan.FromSeconds(1));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.IsTerminating) env.Gamma.Stop(); };

        app.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address = $"http://127.0.0.1:{new Uri(app.Urls.First()).Port}";
            // moved into place, so that who waits for the file never reads half a line
            File.WriteAllText(file + ".tmp", $"{address}/?k={token}\n");
            File.Move(file + ".tmp", file, true);
            log.Write(LogLevel.Information, $"Browser mode: the pages are at {address}");
            Open($"{address}/?k={token}");
            app.WaitForShutdown(); // Ctrl+C or a request to end
        }
        finally
        {
            File.Delete(file);
            env.Gamma.Stop();
            log.Write(LogLevel.Information, "Launcher closed, exit code 0");
        }
        return 0;
    }

    /// <summary>A web app that listens on a free port of 127.0.0.1 and nowhere else.</summary>
    internal static WebApplicationBuilder NewBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(BrowserMode).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = "wwwroot",
            EnvironmentName = Environments.Production,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        return builder;
    }

    internal static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Every request goes through <see cref="Guard"/>; it must come before whatever answers.</summary>
    internal static void Protect(IApplicationBuilder app, string token) => app.Use((context, next) => Guard(context, token, next));

    /// <summary>A name another site resolves to 127.0.0.1 (DNS rebinding) is that site's <c>Host</c>, not one of these.</summary>
    internal static bool OwnHost(string host, int port) => host == $"127.0.0.1:{port}" || host == $"localhost:{port}";

    /// <summary>A browser names the page's origin on a websocket and on a POST: it must be the address asked for. A websocket (<paramref name="upgrade"/>) must name it.</summary>
    internal static bool OwnOrigin(string? origin, string host, bool upgrade) => origin is null ? !upgrade : origin == "http://" + host;

    internal static bool SameToken(string? given, string token) => given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token));

    /// <summary>403 for another <c>Host</c> or <c>Origin</c>. <c>?k=</c> with the token sets the cookie and redirects to the address without it (the root to the splash, where the window starts too); else the cookie must hold the token, or 401.</summary>
    static Task Guard(HttpContext context, string token, RequestDelegate next)
    {
        var request = context.Request;
        var host = request.Headers.Host.ToString();
        var port = context.Connection.LocalPort;
        if (!OwnHost(host, port) || !OwnOrigin(request.Headers.Origin, host, request.Headers.Upgrade.Count > 0)) return Refuse(StatusCodes.Status403Forbidden);
        var cookie = $"hr-browser-{port}"; // cookies ignore the port: another launcher's must not replace this one
        if (request.Query.TryGetValue("k", out var k))
        {
            if (!SameToken(k, token)) return Refuse(StatusCodes.Status401Unauthorized);
            context.Response.Cookies.Append(cookie, token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict });
            var path = request.Path == "/" ? "/splash" : request.Path.ToUriComponent();
            context.Response.Redirect($"http://{host}{path}{QueryString.Create(request.Query.Where(q => !q.Key.Equals("k", StringComparison.OrdinalIgnoreCase)))}");
            return Task.CompletedTask;
        }
        return SameToken(request.Cookies[cookie], token) ? next(context) : Refuse(StatusCodes.Status401Unauthorized);

        Task Refuse(int status)
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }
    }

    /// <summary>Asks the system to open the address; without a browser to hand it to, the file still says it.</summary>
    static void Open(string address)
    {
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose(); }
        // only the kind of failure: the message names what was started, which holds the token
        catch (Exception e) when (e is not OutOfMemoryException) { LauncherLog.Default.Write(LogLevel.Warning, $"Browser mode: the address could not be opened ({e.GetType().Name})"); }
    }

    /// <summary>Writes what its filter lets through to launcher.log.</summary>
    sealed class Errors : ILoggerProvider
    {
        public ILogger CreateLogger(string category) => LauncherLog.Default.CreateLogger("Resurgence.Launcher.BrowserMode");
        public void Dispose() { }
    }
}
