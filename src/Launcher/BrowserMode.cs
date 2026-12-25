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
/// on a loopback port, and the player uses them in the browser of the system. While the launcher runs, <c>browser-address.txt</c> of the data folder holds the address with a token that is good once (<see cref="Access"/>).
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
        var address = "";
        // moved into place, so that who waits for the file never reads half a line
        void Publish(string token)
        {
            File.WriteAllText(file + ".tmp", $"{address}/?k={token}\n");
            File.Move(file + ".tmp", file, true);
        }
        var access = new Access(token =>
        {
            try { Publish(token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Write(LogLevel.Warning, "Browser mode: the new address could not be written", e); }
        }, warning => log.Write(LogLevel.Warning, warning));
        var builder = NewBuilder();
        builder.WebHost.UseStaticWebAssets(); // a build's output has no wwwroot of its own, only the list of where the files are; a publish has the files next to the exe
        builder.Host.UseDefaultServiceProvider(o => (o.ValidateScopes, o.ValidateOnBuild) = (true, true)); // as LauncherServices.Build
        LauncherServices.Add(builder.Services, mock, server, browser: true);
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        UseRunProtection(builder.Services);
        // what stops a page is logged by ASP.NET Core, whose categories launcher.log leaves out
        builder.Logging.AddProvider(new Errors()).AddFilter<Errors>((category, level) => level >= LogLevel.Error && category?.StartsWith("Microsoft.AspNetCore") == true);

        var app = builder.Build();
        Map(app, access);

        // what MainWindow does at a start, without the window
        if (mock is null && server is not null) _ = LauncherServices.Keys.Get();
        var env = app.Services.GetRequiredService<LauncherEnv>();
        if (mock is null && env.ClientFolder is { } clientFolder) _ = GameLog.TidyLater(clientFolder, env.Log);
        _ = env.Gamma.RecoverAsync(TimeSpan.FromSeconds(1));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.IsTerminating) env.Gamma.Stop(); };

        app.StartAsync().GetAwaiter().GetResult();
        try
        {
            address = $"http://127.0.0.1:{new Uri(app.Urls.First()).Port}";
            var opening = access.Token; // nobody has it yet: it cannot be used up before it is written
            Publish(opening);
            log.Write(LogLevel.Information, $"Browser mode: the pages are at {address}");
            Open($"{address}/?k={opening}");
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

    /// <summary>Replaces ASP.NET Core's data protection (Blazor's circuit ids and antiforgery use it) by <see cref="RunProtector"/>: its key derivation is a Windows one (SP800-108) that Wine does not have. Call after <c>AddRazorComponents</c>.</summary>
    internal static void UseRunProtection(IServiceCollection services)
    {
        services.AddSingleton<IDataProtectionProvider>(new RunProtector(RandomNumberGenerator.GetBytes(32)));
        // ASP.NET Core's own loads, and makes, its key ring at every start
        foreach (var hosted in services.Where(s => s.ImplementationType?.Name == "DataProtectionHostedService").ToList()) services.Remove(hosted);
    }

    /// <summary>AES-256-CBC, then HMAC-SHA256 over the purposes, the IV and the ciphertext, with sub-keys of a key that lives as long as the run.</summary>
    internal sealed class RunProtector(byte[] key, string purposes = "") : IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => new RunProtector(key, $"{purposes}{purpose.Length}:{purpose}");

        public byte[] Protect(byte[] plaintext)
        {
            using var aes = NewAes();
            var iv = RandomNumberGenerator.GetBytes(16);
            byte[] body = [.. iv, .. aes.EncryptCbc(plaintext, iv)];
            return [.. body, .. Mac(body)];
        }

        public byte[] Unprotect(byte[] protectedData)
        {
            var data = protectedData.AsSpan();
            if (data.Length < 64 || !CryptographicOperations.FixedTimeEquals(Mac(data[..^32]), data[^32..])) throw new CryptographicException("Not protected by this run for this purpose");
            using var aes = NewAes();
            return aes.DecryptCbc(data[16..^32], data[..16]);
        }

        Aes NewAes()
        {
            var aes = Aes.Create();
            aes.Key = SubKey("encrypt");
            return aes;
        }

        byte[] SubKey(string label) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(label));
        byte[] Mac(ReadOnlySpan<byte> body) => HMACSHA256.HashData(SubKey("authenticate"), (byte[])[.. SHA256.HashData(Encoding.UTF8.GetBytes(purposes)), .. body]);
    }

    /// <summary>The pipeline: <see cref="Guard"/> first, so that nothing answers without it.</summary>
    internal static void Map(WebApplication app, Access access)
    {
        Protect(app, access);
        app.UseStaticFiles();
        app.UseAntiforgery();
        // the SDK adds Blazor's script to web projects only: the launcher carries it inside (csproj)
        app.MapGet("/_framework/blazor.web.js", () => Results.Stream(typeof(BrowserMode).Assembly.GetManifestResourceStream("blazor.web.js")!, "text/javascript"));
        app.MapRazorComponents<BrowserApp>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(typeof(Resurgence.Ui.Strings).Assembly);
    }

    /// <summary>Every request goes through <see cref="Guard"/>; it must come before whatever answers.</summary>
    internal static void Protect(IApplicationBuilder app, Access access) => app.Use((context, next) => Guard(context, access, next));

    /// <summary>The keys of one run. <see cref="Token"/> is the address's, good once: who brings it gets <see cref="Cookie"/>, which is in no address and no file, and a new token takes its place
    /// (<paramref name="renewed"/> publishes it, so the player can come back after he closed the browser). <paramref name="refused"/> takes the warning about any other token.</summary>
    internal sealed class Access(Action<string>? renewed = null, Action<string>? refused = null)
    {
        readonly Lock gate = new();
        public string Token { get; private set; } = NewToken();
        public string Cookie { get; } = NewToken();

        /// <summary>Whether <paramref name="given"/> is the token; it is used up then. Of two requests with it, one gets true.</summary>
        public bool Redeem(string? given)
        {
            lock (gate)
            {
                if (SameToken(given, Token))
                {
                    Token = NewToken();
                    renewed?.Invoke(Token); // inside the lock: the last token made is the last one written
                    return true;
                }
            }
            refused?.Invoke("Browser mode: an address that was already used or is wrong was refused");
            return false;
        }
    }

    /// <summary>A name another site resolves to 127.0.0.1 (DNS rebinding) is that site's <c>Host</c>, not this one.</summary>
    internal static bool OwnHost(string host, int port) => host == $"127.0.0.1:{port}";

    /// <summary>A browser names the page's origin on a websocket and on a POST: it must be the address asked for. Only where it is not <paramref name="required"/> (a GET or HEAD that is no websocket) may it be absent.</summary>
    internal static bool OwnOrigin(string? origin, string host, bool required) => origin is null ? !required : origin == "http://" + host;

    internal static bool SameToken(string? given, string token) => given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token));

    /// <summary>403 for another <c>Host</c> or <c>Origin</c>. <c>?k=</c> with the address's token (<see cref="Access.Redeem"/>) sets the cookie and redirects to <c>/splash</c>, where the window starts too, whatever the path and the other query values; with any other <c>k</c> 401, the cookie or not. Without <c>k</c> the cookie must hold the run's secret, or 401.</summary>
    static Task Guard(HttpContext context, Access access, RequestDelegate next)
    {
        var request = context.Request;
        var host = request.Headers.Host.ToString();
        var port = context.Connection.LocalPort;
        var originRequired = request.Headers.Upgrade.Count > 0 || !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method));
        if (!OwnHost(host, port) || !OwnOrigin(request.Headers.Origin, host, originRequired)) return Refuse(StatusCodes.Status403Forbidden);
        var cookie = $"hr-browser-{port}"; // cookies ignore the port: another launcher's must not replace this one
        if (request.Query.TryGetValue("k", out var k))
        {
            if (!access.Redeem(k)) return Refuse(StatusCodes.Status401Unauthorized);
            // no Secure: the pages are plain http on the loopback address only, and stricter browsers would drop the cookie
            context.Response.Cookies.Append(cookie, access.Cookie, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true });
            context.Response.Redirect("/splash");
            return Task.CompletedTask;
        }
        return SameToken(request.Cookies[cookie], access.Cookie) ? next(context) : Refuse(StatusCodes.Status401Unauthorized);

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
