using System.Globalization;
using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

/// <summary>Settings, Signed-in devices (#1761): the account's sessions with a Sign out each and Sign out everywhere, asked first; the browser the website passes to the server (<see cref="BrowserHeaders"/>, <see cref="ServerCookie.Request(HttpMethod, string)"/>).</summary>
public sealed class SignedInDevicesTests : UiContext
{
    sealed class Fake(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, HttpRequestMessage Request)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, body, request));
            return answer(request, body);
        }
    }

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    public SignedInDevicesTests() => CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

    static ServerAccountService Account(Fake fake, ServerCookie? cookie = null) =>
        new(new HttpClient(fake) { BaseAddress = new Uri("http://server.test") }, cookie ?? new ServerCookie { Value = "abc" }, new MockAccountService(), NullLogger<ServerAccountService>.Instance);

    const string List = """
        {"devices":[
          {"id":"0a1b2c3d4e5f6071","kind":"web","label":"Firefox 133 \u00b7 Windows","lang":"en","first":1700000000,"last":1700100000,"current":true},
          {"id":"1b2c3d4e5f607182","kind":"app","label":"0.61.0","lang":null,"first":1690000000,"last":1700050000,"current":false,"launcher":true},
          {"id":"2c3d4e5f60718293","kind":"","label":null,"lang":null,"first":1680000000,"last":1680000000,"current":false}]}
        """;

    void Confirm(IRenderedComponent<Settings> page, string button, bool yes)
    {
        var modal = Services.GetRequiredService<ModalService>();
        page.Find(button).Click();
        page.WaitForAssertion(() => Assert.True(modal.Parameters?["Answer"] is TaskCompletionSource<bool> { Task.IsCompleted: false }));
        ((TaskCompletionSource<bool>)modal.Parameters!["Answer"]!).SetResult(yes);
    }

    [Fact]
    public async Task TheServicesListIsTheServersWithTheTimesAndWhichOneIsThePage()
    {
        var fake = new Fake((_, _) => Json(HttpStatusCode.OK, List));
        var devices = (await Account(fake).DevicesAsync())!;
        Assert.Equal(["0a1b2c3d4e5f6071", "1b2c3d4e5f607182", "2c3d4e5f60718293"], devices.Select(d => d.Id));
        Assert.Equal([false, true, false], devices.Select(d => d.Launcher));
        Assert.Equal(("web", "Firefox 133 \u00b7 Windows", "en", true), (devices[0].Kind, devices[0].Label, devices[0].Lang, devices[0].Current));
        Assert.Equal(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc), devices[0].First);
        Assert.Equal(("", null), (devices[2].Kind, devices[2].Label));  // a sign-in of before the list
        var (method, path, _, request) = Assert.Single(fake.Seen);
        Assert.Equal((HttpMethod.Get, "/account/devices", "hr_session=abc"), (method, path, request.Headers.GetValues("Cookie").Single()));
        Assert.Empty((await Account(new Fake((_, _) => Json(HttpStatusCode.OK, List)), new ServerCookie()).DevicesAsync())!);  // no session: the server is not asked
        Assert.Null(await Account(new Fake((_, _) => throw new HttpRequestException("down"))).DevicesAsync());  // not "no sign-in": unknown
    }

    [Fact]
    public async Task ASignInMadeWhileTheListWasAskedForStaysWhenTheOldOneIsRefused()
    {
        var cookie = new ServerCookie { Value = "old" };
        var fake = new Fake((_, _) => { cookie.Value = "new"; return Json(HttpStatusCode.Unauthorized, "{}"); });
        Assert.Null(await Account(fake, cookie).DevicesAsync());
        Assert.Equal("new", cookie.Value);
    }

    void LiveWith(Func<HttpRequestMessage, string, HttpResponseMessage> answer)
    {
        Services.AddSingleton<IAccountService>(Account(new Fake(answer)));
        Services.GetRequiredService<HostMode>().Live = true;
    }

    [Fact]
    public void AListTheServerDidNotGiveSaysSoAndCanBeAskedAgain()
    {
        var down = true;
        LiveWith((_, _) => down ? throw new HttpRequestException("down") : Json(HttpStatusCode.OK, List));
        var page = Render<Settings>(p => p.Add(s => s.Tab, "devices"));
        page.WaitForAssertion(() => Assert.Equal("The list of sign-ins could not be loaded.", page.Find("#devices-unavailable").TextContent.Trim()));
        Assert.Empty(page.FindAll("p.empty"));
        down = false;
        page.Find("#devices-retry").Click();
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("ul.devices li").Count));
        Assert.Empty(page.FindAll("#devices-unavailable"));
    }

    [Theory]
    [InlineData("ul.devices li:nth-child(2) button")]
    [InlineData("#signout-all")]
    public void ASignOutTheServerRefusedSaysSoAndChangesNothing(string button)
    {
        LiveWith((r, _) => r.Method == HttpMethod.Get ? Json(HttpStatusCode.OK, List) : Json(HttpStatusCode.InternalServerError, "{}"));
        var signedOut = false;
        Services.GetRequiredService<ISessionService>().Changed += () => signedOut = true;
        var page = Render<Settings>(p => p.Add(s => s.Tab, "devices"));
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("ul.devices li").Count));
        Confirm(page, button, yes: true);
        page.WaitForAssertion(() => Assert.Equal("That did not work, nothing was signed out. Try again.", page.Find("#devices-error").TextContent.Trim()));
        Assert.Equal(3, page.FindAll("ul.devices li").Count);
        Assert.False(signedOut);
    }

    [Fact]
    public void AnAppSignInThatIsNotTheLaunchersIsNotCalledTheLauncher()
    {
        LiveWith((_, _) => Json(HttpStatusCode.OK, """{"devices":[{"id":"1b2c3d4e5f607182","kind":"app","label":"1.2","first":1700000000,"last":1700000000,"current":false}]}"""));
        var page = Render<Settings>(p => p.Add(s => s.Tab, "devices"));
        page.WaitForAssertion(() => Assert.Equal("Other app \u00b7 1.2", page.Find("ul.devices li .name").TextContent.Trim()));
    }

    [Fact]
    public async Task ARevokeIsAFormPostOfTheIdAndSignOutEverywhereAPostOfOurOwnPage()
    {
        var fake = new Fake((_, _) => Json(HttpStatusCode.OK, """{"status":"ok"}"""));
        var service = Account(fake);
        Assert.True((await service.RevokeDeviceAsync("1b2c3d4e5f607182")).Ok);
        Assert.True((await service.SignOutEverywhereAsync()).Ok);
        Assert.Equal([(HttpMethod.Post, "/account/devices/revoke", "id=1b2c3d4e5f607182"), (HttpMethod.Post, "/account/devices/signout-all", "")], fake.Seen.Select(s => (s.Method, s.Path, s.Body)));
        Assert.All(fake.Seen, s => Assert.True(s.Request.Headers.Contains("X-Requested-With")));
        Assert.False((await Account(new Fake((_, _) => Json(HttpStatusCode.NotFound, """{"status":"invalid"}"""))).RevokeDeviceAsync("x")).Ok);
        Assert.False((await Account(new Fake((_, _) => Json(HttpStatusCode.Unauthorized, "{}"))).SignOutEverywhereAsync()).Ok);
    }

    [Fact]
    public void ThePageNamesEachSignInAndMarksTheOneItRunsOn()
    {
        var page = Render<Settings>(p => p.Add(s => s.Tab, "devices"));
        Assert.Equal(["Signed-in devices"], page.FindAll("nav.menu li.on a").Select(a => a.TextContent.Trim()));
        var names = page.FindAll("ul.devices li .name").Select(n => n.TextContent.Trim()).ToList();
        Assert.Equal(["Website \u00b7 Firefox 133 \u00b7 Windows \u00b7 en (this sign-in)", "Launcher \u00b7 0.61.0", "Earlier sign-in"], names);
        Assert.Equal("Signed in 2026-12-01, 18:20 UTC, last used 2026-12-12, 21:05 UTC", page.Find("ul.devices li .when").TextContent.Trim());
        Assert.Equal(["Sign out", "Sign out", "Sign out"], page.FindAll("ul.devices li button").Select(b => b.TextContent.Trim()));
        Assert.Equal("Sign out everywhere", page.Find("#signout-all").TextContent.Trim());
    }

    [Fact]
    public void SigningOutOneDeviceAsksFirstAndLeavesTheOthers()
    {
        var page = Render<Settings>(p => p.Add(s => s.Tab, "devices"));
        Confirm(page, "ul.devices li:nth-child(2) button", yes: false);
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("ul.devices li").Count));  // no: nothing changes
        Confirm(page, "ul.devices li:nth-child(2) button", yes: true);
        page.WaitForAssertion(() => Assert.Equal(["Website \u00b7 Firefox 133 \u00b7 Windows \u00b7 en (this sign-in)", "Earlier sign-in"], page.FindAll("ul.devices li .name").Select(n => n.TextContent.Trim())));
    }

    [Fact]
    public void SignOutEverywhereAsksFirstThenEndsEverySessionAndSignsThePageOut()
    {
        var signedOut = false;
        Services.GetRequiredService<ISessionService>().Changed += () => signedOut = true;
        var page = Render<Settings>(p => p.Add(s => s.Tab, "devices"));
        Confirm(page, "#signout-all", yes: false);
        Assert.False(signedOut);
        Confirm(page, "#signout-all", yes: true);
        page.WaitForAssertion(() => Assert.True(signedOut));
        Assert.Empty(Services.GetRequiredService<IAccountService>().DevicesAsync().GetAwaiter().GetResult()!);
    }

    [Fact]
    public void ThePageGoesToTheServerForTheListAndShowsEmptyWhenThereIsNone()
    {
        var fake = new Fake((_, _) => Json(HttpStatusCode.OK, """{"devices":[]}"""));
        Services.AddSingleton<IAccountService>(Account(fake));
        Services.GetRequiredService<HostMode>().Live = true;
        var page = Render<Settings>(p => p.Add(s => s.Tab, "devices"));
        page.WaitForAssertion(() => Assert.Equal("No sign-in found.", page.Find("p.empty").TextContent.Trim()));
    }

    // ---- what the website tells the server about the browser

    [Fact]
    public void ThePageRequestsHeadersBecomeTheBrowserTheServerGets()
    {
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0) Firefox/133.0\r\nX-Injected: 1",
            ["Sec-CH-UA-Platform"] = "\"Windows\"", ["Sec-CH-UA-Mobile"] = "?0", ["Accept-Language"] = "fr-CH, fr;q=0.9, en;q=0.8",
            ["Sec-Fetch-Mode"] = "navigate", ["Sec-Fetch-Dest"] = "document", ["Sec-Fetch-Site"] = "none",
        };
        var browser = BrowserHeaders.Of(h => headers.GetValueOrDefault(h));
        Assert.Equal(new BrowserHeaders("Mozilla/5.0 (Windows NT 10.0) Firefox/133.0X-Injected: 1", "\"Windows\"", "?0", "fr-CH", true), browser);  // control characters never reach a header
        headers.Remove("Sec-Fetch-Dest");
        Assert.False(BrowserHeaders.Of(h => headers.GetValueOrDefault(h)).Fetch);  // a script that sends two of the three is not a browser's page load
        Assert.Equal(new BrowserHeaders(null, null, null, null, false), BrowserHeaders.Of(_ => null));
        Assert.Null(BrowserHeaders.Of(h => h == "User-Agent" ? "\u00e9" : null).Agent);  // non-ASCII text is dropped, not put on the wire
    }

    [Fact]
    public void EveryCallOfTheWebsiteCarriesTheBrowserAndTheLauncherCarriesNone()
    {
        var site = new ServerCookie { Value = "abc", Browser = new("Mozilla/5.0 Firefox/133.0", "\"Windows\"", "?0", "en-US", Fetch: true) };
        using var request = site.Request(HttpMethod.Get, "/hunters/x");
        Assert.Equal(["Mozilla/5.0 Firefox/133.0"], request.Headers.GetValues("X-Web-Agent"));
        Assert.Equal(("\"Windows\"", "?0", "en-US", "1"), (request.Headers.GetValues("X-Web-CH-Platform").Single(), request.Headers.GetValues("X-Web-CH-Mobile").Single(), request.Headers.GetValues("X-Web-Lang").Single(), request.Headers.GetValues("X-Web-Fetch").Single()));
        site.Browser = new(null, null, null, null, Fetch: false);
        using var scripted = site.Request(HttpMethod.Get, "/hunters/x");
        Assert.Equal(["0"], scripted.Headers.GetValues("X-Web-Fetch"));
        Assert.False(scripted.Headers.Contains("X-Web-Agent"));
        using var launcher = new ServerCookie { Value = "abc" }.Request(HttpMethod.Get, "/hunters/x");
        Assert.DoesNotContain(launcher.Headers, h => h.Key.StartsWith("X-Web-", StringComparison.Ordinal));
    }
}
