using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Launcher;

namespace Resurgence.Tests.LauncherApp;

/// <summary>Browser mode's protection (#2216), on its own listener with a page behind it: only who has the address with its one-time token, then its cookie, is answered, and no other site's page.</summary>
public sealed class BrowserModeTests : IAsyncLifetime
{
    readonly List<string> renewed = [], warnings = [];
    readonly BrowserMode.Access access;
    readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    WebApplication app = null!;
    string own = "";
    int port;

    public BrowserModeTests() => access = new(renewed.Add, warnings.Add);

    public async ValueTask InitializeAsync()
    {
        app = BrowserMode.NewBuilder().Build();
        BrowserMode.Protect(app, access);
        app.Run(c => c.Response.WriteAsync("page"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        own = app.Urls.Single();
        port = new Uri(own).Port;
    }

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        await app.DisposeAsync();
    }

    async Task<HttpResponseMessage> Send(string path, string? cookie = null, string? host = null, string? origin = null, bool websocket = false, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, own + path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (host is not null) request.Headers.Host = host;
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (websocket)
        {
            request.Headers.Connection.Add("Upgrade");
            request.Headers.Upgrade.ParseAdd("websocket");
        }
        return await http.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>The cookie the address with the token gives, as the browser sends it back.</summary>
    async Task<string> SignedIn() => (await Send($"/?k={access.Token}")).Headers.GetValues("Set-Cookie").Single().Split(';')[0];

    static BrowserMode.RunProtector NewRun() => new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void WhatARunProtectsItReadsBack()
    {
        var protector = NewRun().CreateProtector("circuit");
        byte[] secret = [1, 2, 3];

        var sealed1 = protector.Protect(secret);

        Assert.Equal(secret, protector.Unprotect(sealed1));
        Assert.NotEqual(sealed1, protector.Protect(secret)); // its own IV each time
        Assert.Empty(protector.Unprotect(protector.Protect([])));
    }

    [Fact]
    public void AChangedOrCutValueIsRefused()
    {
        var protector = NewRun().CreateProtector("circuit");
        var good = protector.Protect([1, 2, 3]);

        for (var i = 0; i < good.Length; i++)
        {
            var bad = good.ToArray();
            bad[i] ^= 1;
            Assert.Throws<CryptographicException>(() => protector.Unprotect(bad));
        }
        Assert.Throws<CryptographicException>(() => protector.Unprotect(good[..^1]));
        Assert.Throws<CryptographicException>(() => protector.Unprotect([]));
    }

    [Fact]
    public void AnotherPurposeAndAnotherRunCannotReadIt()
    {
        var run = NewRun();
        var good = run.CreateProtector("a").CreateProtector("bc").Protect([1]);

        Assert.Throws<CryptographicException>(() => run.CreateProtector("a").Unprotect(good));
        Assert.Throws<CryptographicException>(() => run.CreateProtector("ab").CreateProtector("c").Unprotect(good));
        Assert.Throws<CryptographicException>(() => NewRun().CreateProtector("a").CreateProtector("bc").Unprotect(good));
    }

    // Wine has not the key derivation of ASP.NET Core's data protection: antiforgery and Blazor must get the run's, and no key ring is loaded at start
    [Fact]
    public async Task ThePagesUseTheRunsDataProtection()
    {
        var builder = BrowserMode.NewBuilder();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        // by its internal name: should ASP.NET Core rename it, nothing would be removed
        Assert.Contains(builder.Services, s => s.ImplementationType?.Name == "DataProtectionHostedService");
        BrowserMode.UseRunProtection(builder.Services);
        Assert.DoesNotContain(builder.Services, s => s.ImplementationType?.Name == "DataProtectionHostedService");

        await using var web = builder.Build();
        web.UseAntiforgery();

        Assert.IsType<BrowserMode.RunProtector>(web.Services.GetRequiredService<IDataProtectionProvider>());
    }

    [Fact]
    public void ItListensOnLoopbackOnly() => Assert.StartsWith("http://127.0.0.1:", own);

    [Fact]
    public void EachRunHasItsOwnLongKeys()
    {
        var other = new BrowserMode.Access();

        Assert.Equal(64, access.Token.Length);
        Assert.Equal(64, access.Cookie.Length);
        Assert.NotEqual(access.Token, access.Cookie);
        Assert.NotEqual(access.Token, other.Token);
        Assert.NotEqual(access.Cookie, other.Cookie);
    }

    [Fact]
    public async Task AnAddressIsGoodOnceAndTheNextOneIsPublished()
    {
        var used = access.Token;
        var cookie = await SignedIn();

        Assert.Equal([access.Token], renewed);
        Assert.NotEqual(used, access.Token);
        Assert.DoesNotContain(used, cookie);
        Assert.Empty(warnings);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send($"/?k={used}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/", cookie: $"hr-browser-{port}={used}")).StatusCode);
        var warning = Assert.Single(warnings);
        Assert.DoesNotContain(used, warning);
        // the new one lets the player in again, with the same cookie
        Assert.Equal(cookie, await SignedIn());
    }

    [Fact]
    public async Task OfTwoRequestsWithOneTokenOneIsLetIn()
    {
        var path = $"/?k={access.Token}";

        var answers = await Task.WhenAll(Send(path), Send(path));

        Assert.Equal([HttpStatusCode.Redirect, HttpStatusCode.Unauthorized], answers.Select(a => a.StatusCode).Order());
    }

    // the launcher's own pipeline: no file, script or circuit is served before the guard
    [Fact]
    public async Task TheLaunchersPipelineAnswersNothingWithoutTheCookie()
    {
        var builder = BrowserMode.NewBuilder();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        BrowserMode.UseRunProtection(builder.Services);
        await using var web = builder.Build();
        var keys = new BrowserMode.Access();
        BrowserMode.Map(web, keys);
        await web.StartAsync(TestContext.Current.CancellationToken);
        var at = web.Urls.Single();

        async Task<HttpStatusCode> Status(HttpMethod method, string path, string? cookie = null)
        {
            using var request = new HttpRequestMessage(method, at + path);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (method == HttpMethod.Post) request.Headers.Add("Origin", at);
            using var answer = await http.SendAsync(request, TestContext.Current.CancellationToken);
            return answer.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Status(HttpMethod.Get, "/_framework/blazor.web.js"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(HttpMethod.Get, "/favicon.ico"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1"));
        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Get, "/_framework/blazor.web.js", $"hr-browser-{new Uri(at).Port}={keys.Cookie}"));
    }

    [Fact]
    public async Task WithoutTheTokenNothingIsAnswered()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/?k=" + BrowserMode.NewToken())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/", cookie: $"hr-browser-{port}={BrowserMode.NewToken()}")).StatusCode);
        // a wrong token in the address is refused with the right cookie too
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/?k=wrong", cookie: await SignedIn())).StatusCode);
    }

    [Fact]
    public async Task OnlyAReadMayComeWithoutAnOrigin()
    {
        var cookie = await SignedIn();

        Assert.Equal(HttpStatusCode.OK, (await Send("/", cookie, method: HttpMethod.Head)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/", cookie, method: HttpMethod.Post)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/", cookie, method: HttpMethod.Delete)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("/", cookie, origin: own, method: HttpMethod.Post)).StatusCode);
    }

    [Fact]
    public async Task TheAddressGivesTheCookieAndDropsTheTokenAndTheCookieIsThenEnough()
    {
        var first = await Send($"/?k={access.Token}");
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/splash", first.Headers.Location!.OriginalString);
        var set = first.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("httponly", set, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", set, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/splash", (await Send($"/store?tab=1&k={access.Token}")).Headers.Location!.OriginalString);

        var page = await Send("/store", cookie: set.Split(';')[0]);
        Assert.Equal("page", await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnotherHostNameIsRefusedEvenWithTheCookie()
    {
        var cookie = await SignedIn();

        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/", cookie, host: $"evil.example:{port}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send($"/?k={access.Token}", host: $"evil.example:{port}")).StatusCode);
        // the listener is IPv4 and the launcher never publishes the name
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/", cookie, host: $"localhost:{port}")).StatusCode);
    }

    [Fact]
    public async Task AWebsocketOrNegotiationOfAnotherOriginIsRefused()
    {
        var cookie = await SignedIn();

        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/_blazor", cookie, origin: "http://evil.example", websocket: true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/_blazor", cookie, websocket: true)).StatusCode);
        // another port of this PC is another origin, though the browser sends it the same cookies
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/_blazor/negotiate", cookie, origin: "http://127.0.0.1:1", method: HttpMethod.Post)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("/_blazor", cookie, origin: own, websocket: true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("/_blazor/negotiate", cookie, origin: own, method: HttpMethod.Post)).StatusCode);
    }
}
