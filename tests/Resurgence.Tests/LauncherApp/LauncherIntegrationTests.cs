using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Launcher;
using Resurgence.Services;

namespace Resurgence.Tests.LauncherApp;

/// <summary>The launcher's own classes against a small server on 127.0.0.1 (a port Kestrel chose): the kept session and signing out, the direct connection's switch read from the server's <c>/stats/game</c>, the bridge built from the launcher's environment.</summary>
[Trait("Category", "Integration")]
public sealed class LauncherIntegrationTests : IAsyncLifetime
{
    const string Cookie = "hr_session=kept-session";
    WebApplication app = null!;
    string root = "";
    readonly TempDir tmp = new("launcherint-");
    readonly List<string> seen = [];
    string statsGame = """{"build":123,"direct_host":"play.example.test"}""";

    public async ValueTask InitializeAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        app = b.Build();
        app.Run(async c =>
        {
            lock (seen) seen.Add($"{c.Request.Method} {c.Request.Path}");
            (int Status, string Body) reply = (c.Request.Method, c.Request.Path.Value) switch
            {
                ("GET", "/auth/me") => c.Request.Headers.Cookie == Cookie ? (200, """{"userId":7,"handle":"Tester","hunterscore":12}""") : (401, "{}"),
                ("POST", "/auth/signout") => (204, ""),
                ("GET", "/stats/game") => (200, statsGame),
                _ => (404, "{}"),
            };
            (c.Response.StatusCode, c.Response.ContentType) = (reply.Status, "application/json");
            await c.Response.WriteAsync(reply.Body);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        root = app.Urls.Single();
    }

    public async ValueTask DisposeAsync() { await app.DisposeAsync(); tmp.Dispose(); }

    string SessionFile => Path.Combine(tmp.Path, "session.dat");

    (LauncherSessionService Service, ServerCookie Cookie) Session(GooseCallTests.Lines? log = null)
    {
        var cookie = new ServerCookie();
        return (new(new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(root) }, cookie, SessionFile, _ => { }, log ?? (Microsoft.Extensions.Logging.ILogger)NullLogger.Instance), cookie);
    }

    static void KeepSession(string path) => File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes("kept-session"), null, DataProtectionScope.CurrentUser));

    [Fact]
    public async Task AKeptSessionStartsSignedInAndSigningOutDeletesItAndTellsTheServer()
    {
        KeepSession(SessionFile);
        var (service, cookie) = Session();
        var changed = 0;
        service.Changed += () => changed++;

        Assert.Equal(StartOutcome.LoggedIn, await service.StartAsync());
        Assert.Equal(new Uri(new Uri(root), "/discord/link").AbsoluteUri, service.DiscordLinkUrl);

        await service.SignOutAsync();

        Assert.False(File.Exists(SessionFile));
        Assert.Null(cookie.Value);
        Assert.Equal(1, changed);
        Assert.Contains("POST /auth/signout", seen);
        Assert.Equal(StartOutcome.LoggedOut, await service.StartAsync());
    }

    [Fact]
    public async Task ASessionFileThatCannotBeDeletedIsLoggedAndSigningOutGoesOn()
    {
        KeepSession(SessionFile);
        var log = new GooseCallTests.Lines();
        var (service, cookie) = Session(log);
        using var hold = new FileStream(SessionFile, FileMode.Open, FileAccess.Read, FileShare.None);

        await service.SignOutAsync();

        Assert.Contains(log.Seen, l => l.StartsWith("The saved session could not be deleted ("));
        Assert.Null(cookie.Value);
        Assert.Contains("POST /auth/signout", seen); // the server is still told
    }

    [Fact]
    public async Task ASessionTheServerRefusesIsSignedOutAndTheKitStaysOnTheWebsiteSide()
    {
        File.WriteAllBytes(SessionFile, ProtectedData.Protect(Encoding.UTF8.GetBytes("expired"), null, DataProtectionScope.CurrentUser));
        var (service, cookie) = Session();
        Assert.Null(await service.CurrentAsync());
        Assert.Null(cookie.Value); // the 401 dropped it from the run
        Assert.True(File.Exists(SessionFile)); // the file keeps it until the next sign-in or sign-out

        Assert.Equal("Signup.P1.Taken", (await service.SetHandleAsync("x")).Error);
        Assert.True(await service.LicenseAcceptedAsync());
        var asked = seen.Count;
        await service.AcceptLicenseAsync();
        Assert.Equal(asked, seen.Count); // nothing is asked of the server for it
    }

    LauncherEnv Env(out string exe)
    {
        var game = Path.Combine(tmp.Path, "game");
        Directory.CreateDirectory(game);
        exe = Path.Combine(game, "client.exe");
        File.WriteAllText(exe, "not the known exe");
        var env = new LauncherEnv(Path.Combine(tmp.Path, "launcher.json"), new LauncherLog(Path.Combine(tmp.Path, "launcher.log")))
        {
            Settings = new Settings("4711", "client.exe", ServerUrl: new Uri(root), GameWebHost: "game.example.test"),
        };
        Assert.True(env.ChooseGameFolder(() => game).Ok);
        return env;
    }

    [Fact]
    public async Task TheDirectConnectionReadsTheServersSwitchKeepsTheNameItAnnouncedAndRefusesAnExeItDoesNotKnow()
    {
        var env = Env(out var exe);
        Assert.Same(env.Direct, env.Direct);

        Assert.Null((await env.Direct.PlanAsync(exe, false)).Host); // the switch is read now; this exe is not the known one
        Assert.Contains("GET /stats/game", seen);
        Assert.Equal("play.example.test", env.Direct.Announced);
        Assert.Equal("play.example.test", Prefs.Load(env.PrefsPath).DirectHost); // kept for a server that does not answer next time
        Assert.Equal(("not the known exe", "Launch.UnknownGame"), env.Direct.Refusal(exe));
        Assert.Equal(("none", "not the known exe", "play.example.test"), (env.Direct.Describe(exe).Mode, env.Direct.Describe(exe).Why, env.Direct.Describe(exe).Host));
        Assert.Equal(Path.GetDirectoryName(exe), env.ClientFolder);

        statsGame = """{"build":123}"""; // the switch is turned off
        Assert.Null((await env.Direct.PlanAsync(exe, false)).Host);
        Assert.Null(env.Direct.Announced);
    }

    [Fact]
    public void TheBridgeReadsTheServersSwitchAtTheStartAndRefusesAnExeItDoesNotKnow()
    {
        var env = Env(out var exe);
        var started = new List<ProcessStartInfo>();
        var bridge = new LauncherBridge(() => env.Install, new Resurgence.Services.Mocks.MockLauncherBridge(NullLogger<Resurgence.Services.Mocks.MockLauncherBridge>.Instance), _ => false, i => { started.Add(i); return LauncherFakes.Alive(); },
            LauncherFakes.Signed, "123", poll: TimeSpan.FromMilliseconds(1), direct: env.Direct, startDirect: (_, _, _, _) => throw new InvalidOperationException("an exe that is not the known one never starts directly"));

        Assert.Equal(Resurgence.Services.Result.Fail("Launch.UnknownGame"), bridge.StartGame("srv://x"));

        Assert.Contains("GET /stats/game", seen); // the start asked the server
        Assert.Empty(started);
        Assert.Equal("play.example.test", Prefs.Load(env.PrefsPath).DirectHost);
    }
}
