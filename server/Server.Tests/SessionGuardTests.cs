using System.Net;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The rules against a copied cookie session (#1761, docs/server/sign-in.md#session-guard): a website session shown outside the website, a session that keeps reading after refusals, a changed browser, a launcher's
/// session without the launcher, the alerts, the breaker and the read caps. Nothing here ends a game token.</summary>
public class SessionGuardTests : StateTestBase, IAsyncLifetime
{
    const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36";
    const string Chrome145 = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36";
    const string Firefox = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0";
    const string Edge = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36 Edg/144.0.0.0";
    const string Safari = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.2 Safari/605.1.15";
    const string FirefoxLinux = "Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0";
    const string IPad = "Mozilla/5.0 (iPad; CPU OS 18_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.2 Mobile/15E148 Safari/604.1";
    const string FirefoxIos = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) FxiOS/133.0 Mobile/15E148 Safari/605.1.15";
    const string ChromeIos = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/131.0.6778.73 Mobile/15E148 Safari/604.1";
    const string EdgeIos = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) EdgiOS/131.0.2903.92 Version/18.0 Mobile/15E148 Safari/605.1.15";
    const string ChromeTablet = "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36";
    const string ChromeTabletDesktop = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36";
    const string FirefoxAndroid = "Mozilla/5.0 (Android 14; Mobile; rv:133.0) Gecko/133.0 Firefox/133.0";
    const string Launcher = "HunterResurgence-Launcher/0.68.0", OldLauncher = "HunterResurgence-Launcher/0.67.0";  // the first launcher with the device key, and the one before it
    static readonly IPAddress Site = IPAddress.Parse("172.30.10.3"), Outside = IPAddress.Parse("203.0.113.5"), Caddy = IPAddress.Parse("172.30.10.2");
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    double now = 1_900_000_000;
    readonly List<string> alerts = [], logs = [];
    Loopback? server;
    int made;

    SessionGuard Guard => state.Guard;

    public ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        Settings.TryNetwork("172.30.10.3", out var site);
        (Guard.WebsitePeers, Guard.Post, Guard.Log) = ([site], alerts.Add, logs.Add);
        return default;
    }

    protected override async ValueTask StopServersAsync()
    {
        if (server is not null) await server.DisposeAsync();
    }

    long Account(string? handle = null)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle ?? $"hunter{++made}", null);
        return id;
    }

    string Session(long account, string? kind = "web", bool launcher = false) => state.Store.CreateWebSession(account, TimeSpan.FromDays(30), kind, launcher ? "0.61.0" : null, launcher);

    static WebClient Web(string agent = Chrome, bool? fetch = true, string? platform = null, string? mobile = null, string? lang = "en-US") => new(agent, platform, mobile, lang, fetch);

    SessionGuard.Outcome Before(string cookie, string path = "/hunters/someone", IPAddress? peer = null, string agent = Chrome, WebClient? web = null, string method = "GET", bool data = true, bool navigation = false, string? bound = null) =>
        Guard.Before(new(cookie, method, path, peer ?? Outside, agent, web, "198.51.100.9", "FR", "64496", data, navigation, bound));

    /// <summary>A launcher's session bound to the device key <paramref name="jkt"/> at its sign-in.</summary>
    string Bound(long account, string jkt = "jkt-of-the-pc") => state.Store.CreateWebSession(account, TimeSpan.FromDays(30), "app", "0.70.0", true, jkt, "tpm");

    /// <summary>The proof the server gave the session's launcher <paramref name="ago"/> seconds ago (900 or more: run out).</summary>
    string Proof(string cookie, string jkt = "jkt-of-the-pc", double ago = 0) => DeviceKeys.ProofOf(state.Store, Store.Hash(cookie), jkt, (long)(now - ago));

    bool Alive(string cookie) => state.Store.ResolveWebSession(cookie) is not null;

    // ---- 1: a website session outside the website

    [Fact]
    public void AWebSessionOnADataRouteFromOutsideIsRevokedWithTheAlertAndOnlyThatSession()
    {
        var account = Account();
        var (copied, launcher, other) = (Session(account), Session(account, "app", launcher: true), Session(account));
        Assert.Equal(SessionGuard.Outcome.Rejected, Before(copied));  // revoked, and the guard answers the 401 itself
        Assert.False(Alive(copied));
        Assert.True(Alive(launcher));  // the account's other sessions stay
        Assert.True(Alive(other));
        var alert = Assert.Single(alerts);
        Assert.Contains("\U0001F36A", alert);
        Assert.Contains("Website session used outside the website \u2014 session revoked", alert);
        Assert.Contains($"account: {account}", alert);
        Assert.Contains($"review diagnostics {account}", alert);
        Assert.Contains("198.51.100.9 FR AS64496", alert);
    }

    [Theory]
    [InlineData("/hunters")]
    [InlineData("/hunters/someone/hunts/1")]
    [InlineData("/Hunters/someone")]
    [InlineData("/leaderboards/halloffame")]
    [InlineData("/account/restore")]
    [InlineData("/account/devices")]
    [InlineData("/catalog/store")]
    [InlineData("/stats/hunting")]
    [InlineData("/stats/hunting/daily")]
    [InlineData("/auth/me")]
    [InlineData("/auth/launch")]
    [InlineData("/auth/lodge_join")]
    [InlineData("/auth/species_content")]
    [InlineData("/auth/me/")]  // routing takes the final slash
    [InlineData("/stats/hunting/")]
    public void EachDataRouteIsOneThatABrowserNeverAsks(string path)
    {
        Assert.True(SessionGuard.IsDataRoute(path));
        Assert.Equal(SessionGuard.Outcome.Rejected, Before(Session(Account()), path));
    }

    [Theory]
    [InlineData(RuleMode.Revoke, "session refused")]
    [InlineData(RuleMode.Refuse, "session refused")]
    [InlineData(RuleMode.Alert, "alert only")]
    [InlineData(RuleMode.Off, null)]
    public void ANavigationOrARequestForNoDataEndpointFromOutsideKeepsTheSessionAndStillAlerts(RuleMode mode, string? verb)
    {
        // a link followed to a data path (SameSite=Lax sends the cookie on a top-level GET), a stale link and a GET of a POST-only route: never a revoke, the 401 unless the rule only alerts,
        // and the alert all the same (a script can send the navigation headers too), at most one an hour for the account
        Guard.Modes = new(WebCookie: mode);
        var cookie = Session(Account());
        var answer = mode is RuleMode.Revoke or RuleMode.Refuse ? SessionGuard.Outcome.Refused : SessionGuard.Outcome.Pass;
        Assert.Equal(answer, Before(cookie, "/account/devices", navigation: true));
        Assert.Equal(answer, Before(cookie, "/account/no-such-page", data: false));
        Assert.Equal(answer, Before(cookie, "/auth/launch", data: false));
        Assert.True(Alive(cookie));
        if (verb is null)
        {
            Assert.Empty(alerts);
            return;
        }
        Assert.Contains($"Website session used outside the website \u2014 {verb}, a navigation", Assert.Single(alerts));
        Assert.Equal(3, logs.Count(l => l.Contains($"{verb}, a navigation") || l.Contains($"{verb}, no data endpoint")));
        if (mode != RuleMode.Revoke) return;
        Assert.Equal(SessionGuard.Outcome.Rejected, Before(cookie, "/account/devices"));  // the same session asked by a script: revoked
        Assert.False(Alive(cookie));
    }

    [Fact]
    public void NavigationsNeverTripTheRuleAndATrippedRuleAnswersThemUntilItsReset()
    {
        var navigating = Enumerable.Range(0, 7).Select(_ => Session(Account())).ToList();
        foreach (var cookie in navigating) Assert.Equal(SessionGuard.Outcome.Refused, Before(cookie, "/account/devices", navigation: true));
        Assert.Empty(Guard.Tripped());  // seven accounts, no trip: a navigation is no trigger
        for (var i = 0; i < 6; i++) Before(Session(Account()));  // six copied cookies asked by scripts trip it
        Assert.Equal(["website session"], Guard.Tripped());
        now += 4000;  // past the accounts' alert hour
        alerts.Clear();
        Assert.Equal(SessionGuard.Outcome.Pass, Before(navigating[0], "/account/devices", navigation: true));  // tripped: answered (a wrong website_peers must not sign the website's players out), and alerted
        Assert.Equal(SessionGuard.Outcome.Pass, Before(navigating[1], "/account/no-such-page", data: false));
        Assert.Contains("alert only, a navigation", alerts[0]);
        Assert.Contains("alert only, no data endpoint", alerts[1]);
        Guard.Reset();
        Assert.Equal(SessionGuard.Outcome.Refused, Before(navigating[2], "/account/devices", navigation: true));
        Assert.True(navigating.All(Alive));
    }

    [Theory]
    [InlineData("/auth/steam/login")]
    [InlineData("/auth/steam/return")]
    [InlineData("/auth/app/start")]
    [InlineData("/auth/handle")]
    [InlineData("/auth/handle/find")]
    [InlineData("/auth/confirm")]
    [InlineData("/auth/pending")]
    [InlineData("/auth/signout")]
    [InlineData("/discord/link")]
    [InlineData("/discord/callback")]
    [InlineData("/photos/12/display-abc.jpg")]
    [InlineData("/hunters/_organs/1/male.png")]
    [InlineData("/news/feed")]
    [InlineData("/user/someone/score/")]
    [InlineData("/stats/online")]
    [InlineData("/")]
    [InlineData("/hunterships")]
    public void TheBrowsersOwnRoutesNeverAlert(string path)
    {
        Assert.False(SessionGuard.IsDataRoute(path));
        var cookie = Session(Account());
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, path));
        Assert.True(Alive(cookie));
        Assert.Empty(alerts);
    }

    [Fact]
    public void TheWebsitesOwnServerIsNeverRevokedAndNeitherIsASessionWithoutAKindOrWithoutWebsitePeers()
    {
        var web = Session(Account());
        Assert.Equal(SessionGuard.Outcome.Pass, Before(web, peer: Site, web: Web()));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(Session(Account(), kind: null)));  // made before the kinds: answered as always
        Assert.Equal(SessionGuard.Outcome.Pass, Before(Session(Account(), "app")));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(Session(Account(), "link")));
        Guard.WebsitePeers = [];  // unset: the rule is off
        Assert.Equal(SessionGuard.Outcome.Pass, Before(web));
        Assert.True(Alive(web));
        Assert.Empty(alerts);
    }

    [Fact]
    public void AProxyIsOutsideEvenThoughItIsTrustedAndTheSitesAddressInTheForwardedHeaderIsNoPeer()
    {
        var cookie = Session(Account());
        Assert.Equal(SessionGuard.Outcome.Rejected, Before(cookie, peer: Caddy));
        var again = Session(Account());
        Assert.Equal(SessionGuard.Outcome.Rejected, Before(again, peer: IPAddress.Parse("::ffff:172.30.10.2")));
        Assert.True(Guard.IsWebsite(IPAddress.Parse("::ffff:172.30.10.3")));  // an IPv4-mapped peer is its IPv4 address
    }

    [Theory]
    [InlineData(RuleMode.Revoke, SessionGuard.Outcome.Rejected, false, "session revoked")]
    [InlineData(RuleMode.Refuse, SessionGuard.Outcome.Refused, true, "session refused")]
    [InlineData(RuleMode.Alert, SessionGuard.Outcome.Pass, true, "alert only")]
    [InlineData(RuleMode.Off, SessionGuard.Outcome.Pass, true, null)]
    public void WebCookieOutsideSaysWhatTheRuleDoes(RuleMode mode, SessionGuard.Outcome outcome, bool stays, string? said)
    {
        Guard.Modes = new(WebCookie: mode);
        var cookie = Session(Account());
        Assert.Equal(outcome, Before(cookie));
        Assert.Equal(stays, Alive(cookie));
        if (said is null) Assert.Empty(alerts);
        else Assert.Contains(said, Assert.Single(alerts));
    }

    [Fact]
    public void ThePathAScriptChoosesNeverReachesTheChannelAsAMention()
    {
        Before(Session(Account()), "/hunters/@everyone`<@123>\nrun: `x`");
        var alert = Assert.Single(alerts);
        Assert.Contains("route: `GET /hunters/everyone123run x`", alert);
        Assert.DoesNotContain("@", alert);
    }

    [Fact]
    public void ASecondHitOnTheOwnersNewSessionSaysHeSharedAgain()
    {
        var account = Account();
        Before(Session(account));
        now += 4000;  // past the hour's alert limit
        Before(Session(account));
        Assert.DoesNotContain("sessions revoked of this account", alerts[0]);
        Assert.Contains("sessions revoked of this account: 2", alerts[1]);
    }

    [Fact]
    public void TheSixthAccountInAnHourTripsTheBreakerWithOneAlertAndNoMoreRevokes()
    {
        var sessions = Enumerable.Range(0, 8).Select(_ => Session(Account())).ToList();
        for (var i = 0; i < 5; i++) Assert.Equal(SessionGuard.Outcome.Rejected, Before(sessions[i]));
        Assert.Equal(5, alerts.Count);
        Assert.Equal(SessionGuard.Outcome.Pass, Before(sessions[5]));  // the 6th: answered, only alerted
        Assert.True(Alive(sessions[5]));
        Assert.Contains(alerts, a => a.Contains("**rule tripped: check website_peers**"));
        Assert.Single(alerts, a => a.Contains("**rule tripped"));
        var before = alerts.Count;
        Assert.Equal(SessionGuard.Outcome.Pass, Before(sessions[6]));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(sessions[7]));
        Assert.Equal(2, alerts.Count - before);  // each only an alert, no second "rule tripped"
        Assert.DoesNotContain(alerts.Skip(before), a => a.Contains("**rule tripped"));
        Assert.True(Alive(sessions[6]));
        Assert.Equal(["website session"], Guard.Tripped());
        Guard.Reset();
        Assert.Equal(SessionGuard.Outcome.Rejected, Before(sessions[7]));
    }

    [Fact]
    public void TheTripAlertPassesTheHourlyCapAndTheSixthAccountsOwnAlertDoesNot()
    {
        // the 20 alerts of the hour are spent: the trip, which says a rule is wrong, is the one alert past the cap; the sixth account's own alert counts in the cap like any other
        for (var i = 0; i < SessionGuard.AlertsPerHour; i++) Guard.Raise(Account(), "\U0001F6A8", "filler");
        for (var i = 0; i < 6; i++) Before(Session(Account()));
        Assert.Equal(SessionGuard.AlertsPerHour + 1, alerts.Count);
        Assert.Contains("**rule tripped: check website_peers**", alerts[^1]);
        // with room in the cap the sixth account says both: the trip, then its own alert (only alerted)
        now += 3600;
        Guard.Reset();
        alerts.Clear();
        for (var i = 0; i < 6; i++) Before(Session(Account()));
        Assert.Equal(7, alerts.Count);
        Assert.Contains("**rule tripped: check website_peers**", alerts[5]);
        Assert.Contains("rule tripped, only alerted", alerts[6]);
    }

    [Fact]
    public void TheBreakerCountsDifferentAccountsWithinTheHourOnly()
    {
        var one = Account();
        for (var i = 0; i < 10; i++) Before(Session(one));  // one account over and over is one account
        Assert.Empty(Guard.Tripped());
        for (var i = 0; i < 4; i++) Before(Session(Account()));  // five accounts in the hour
        Assert.Empty(Guard.Tripped());
        now += 3601;  // they fall out of the hour
        for (var i = 0; i < 5; i++) Before(Session(Account()));
        Assert.Empty(Guard.Tripped());
        Before(Session(Account()));  // a sixth within one hour
        Assert.Single(Guard.Tripped());
    }

    [Fact]
    public void AnAlertIsOnePerAccountAnHour()
    {
        var account = Account();
        Before(Session(account));
        Before(Session(account));
        Assert.Single(alerts);
        now += 3599;
        Before(Session(account));
        Assert.Single(alerts);
        now += 1;
        Before(Session(account));
        Assert.Equal(2, alerts.Count);
    }

    [Fact]
    public void TwentyAlertsAnHourInAllAndThenTheNextHourStartsAgain()
    {
        Guard.Modes = new(WebCookie: RuleMode.Alert);
        for (var i = 0; i < 30; i++) Before(Session(Account()));
        Assert.Equal(SessionGuard.AlertsPerHour, alerts.Count);
        now += 3600;
        Before(Session(Account()));
        Assert.Equal(SessionGuard.AlertsPerHour + 1, alerts.Count);
    }

    // ---- a header from outside changes nothing, and the website's headers count only from the website

    [Fact]
    public void WhatTheWebsiteSaysAboutTheBrowserIsBelievedFromItsAddressOnly()
    {
        var cookie = Session(Account());
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Outside, web: Web(Firefox)));  // from outside: ignored, nothing is recorded
        Assert.Empty(alerts);
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Site, web: Web(Chrome)));  // the first from the website is the browser
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Outside, web: Web(Firefox, fetch: false)));  // a lie from outside: no change, no 🤖
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Caddy, web: Web(Firefox, fetch: false)));  // a proxy is no website either
        Assert.Empty(alerts);
        Assert.True(Alive(cookie));
        Assert.Equal("Chrome|Windows|d", state.Store.FindWebSession(cookie)!.Browser);
    }

    // ---- 1b: a page fetched without a browser

    [Theory]
    [InlineData(Chrome)]
    [InlineData(Firefox)]
    [InlineData(Edge)]
    [InlineData(Safari)]
    public void ABrowsersPageLoadRaisesNoRobotAlert(string agent)
    {
        var cookie = Session(Account());
        for (var i = 0; i < 3; i++) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Site, web: Web(agent, fetch: true)));
        Assert.Empty(alerts);
    }

    [Fact]
    public void ASignedInPageWithoutTheFetchHeadersRaisesTheRobotAlertOncePerSessionAnHour()
    {
        var account = Account();
        var cookie = Session(account);
        Before(cookie, "/", Site, web: Web(fetch: false));
        Before(cookie, "/", Site, web: Web(fetch: false));
        var alert = Assert.Single(alerts);
        Assert.Contains("\U0001F916 **Signed-in page fetched without a browser**", alert);
        Assert.True(Alive(cookie));  // alert only
        now += 3601;
        Before(cookie, "/", Site, web: Web(fetch: false));
        Assert.Equal(2, alerts.Count);
        alerts.Clear();
        Before(cookie, "/", Site, web: new WebClient(Chrome, null, null, null, null));  // an older website that does not say: nothing
        Assert.Empty(alerts);
    }

    // ---- C: the browser changes

    [Fact]
    public void ABrowserUpdateIsNoChangeAndTheLanguageNeverTriggers()
    {
        var cookie = Session(Account());
        Before(cookie, "/", Site, web: Web(Chrome, lang: "en-US"));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Site, web: Web(Chrome145, lang: "fr-FR")));
        Assert.Empty(alerts);
        Assert.True(Alive(cookie));
        Assert.Equal("Chrome 145 \u00b7 Windows", state.Store.FindWebSession(cookie)!.Label);  // the list shows the version it has now
        Assert.Equal("fr-FR", state.Store.DevicesOf(state.Store.FindWebSession(cookie)!.Account).Single().Lang);
        Before(cookie, "/", Site, web: Web(Chrome145, lang: "de-DE"));  // only the language changed
        Assert.Equal("de-DE", state.Store.FindWebSession(cookie)!.Lang);
        Assert.Empty(alerts);
    }

    [Theory]
    [InlineData(FirefoxIos)]
    [InlineData(ChromeIos)]
    [InlineData(EdgeIos)]
    public void RequestDesktopSiteInAnIosBrowserOnlyAlertsAndBackAgainToo(string mobileAgent)
    {
        // these browsers send Safari's macOS User-Agent in desktop mode: the family changes with the flag
        var cookie = Session(Account());
        Before(cookie, "/", Site, web: Web(mobileAgent));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Site, web: Web(Safari)));
        Assert.True(Alive(cookie));
        Assert.Contains("phone or desktop mode, alert only", Assert.Single(alerts));
        var other = Session(Account());
        Before(other, "/", Site, web: Web(Safari));  // an iPad's default
        Assert.Equal(SessionGuard.Outcome.Pass, Before(other, "/", Site, web: Web(mobileAgent)));
        Assert.True(Alive(other));
        Assert.Equal(("Firefox", "iOS", true), (BrowserId.Parse(Web(FirefoxIos)).Family, BrowserId.Parse(Web(FirefoxIos)).Os, BrowserId.Parse(Web(FirefoxIos)).Mobile));
        Assert.Equal("Chrome", BrowserId.Parse(Web(ChromeIos)).Family);
        Assert.Equal("Edge", BrowserId.Parse(Web(EdgeIos)).Family);
    }

    [Fact]
    public void ADesktopBrowserOfAnotherFamilyStillEndsTheSessionWhileTheFlagIsUnchangedOnAPhone()
    {
        var cookie = Session(Account());
        Before(cookie, "/", Site, web: Web(ChromeIos));
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(cookie, "/", Site, web: Web(FirefoxIos)));  // two phone browsers
    }

    [Theory]
    [InlineData(ChromeTablet, ChromeTabletDesktop)]
    [InlineData(ChromeTabletDesktop, ChromeTablet)]
    public void ChromeOnAnAndroidTabletMovingToDesktopModeAndBackOnlyAlerts(string first, string second)
    {
        // both agents come with the mobile hint 0: the OS moves between Android and Linux and nothing else
        var cookie = Session(Account());
        Before(cookie, "/", Site, web: Web(first, mobile: "?0"));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Site, web: Web(second, mobile: "?0")));
        Assert.True(Alive(cookie));
        Assert.Contains("phone or desktop mode, alert only", Assert.Single(alerts));
        var other = Session(Account());
        Before(other, "/", Site, web: Web(FirefoxAndroid, mobile: "?0"));
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(other, "/", Site, web: Web(second, mobile: "?0")));  // another family is still another browser
    }

    [Fact]
    public void EveryFiringRuleLeavesALogLineEvenWhenItsAlertIsThrottled()
    {
        var account = Account();
        var first = Session(account);
        Before(first, "/", Site, web: Web(fetch: false));  // 🤖 takes the account's alert for the hour
        Assert.Single(alerts);
        var copied = Session(account);
        Before(copied);  // 🍪: revoked, alert throttled
        Assert.Single(alerts);
        Assert.False(Alive(copied));
        var line = Assert.Single(logs, l => l.Contains("website session"));
        Assert.Contains($"account {account}", line);
        Assert.Contains($"session {Store.Hash(copied)[..8]}", line);
        Assert.Contains("session revoked", line);
        Assert.Contains("GET /hunters/someone", line);
        Assert.DoesNotContain(copied, line);  // never the cookie
        Assert.Contains(logs, l => l.Contains("1b (page without Sec-Fetch headers)") && l.Contains("alert only"));
    }

    [Fact]
    public void ATrippedBreakerIsLogged()
    {
        for (var i = 0; i < 6; i++) Before(Session(Account()));
        Assert.Single(logs, l => l.Contains("tripped by more than 5 accounts"));
    }

    [Theory]
    [InlineData(Firefox)]  // another family
    [InlineData(Edge)]
    [InlineData(Safari)]
    [InlineData("curl/8.5.0")]
    public void AnotherBrowserFamilyEndsTheSession(string second)
    {
        var account = Account();
        var cookie = Session(account);
        var other = Session(account);
        Before(cookie, "/", Site, web: Web(Chrome));
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(cookie, "/", Site, web: Web(second)));
        Assert.False(Alive(cookie));
        Assert.True(Alive(other));
        var alert = Assert.Single(alerts);
        Assert.Contains("\U0001F9ED **One session, two browsers", alert);
        Assert.Contains("Chrome 144 \u00b7 Windows \u2192 ", alert);
    }

    [Fact]
    public void AnotherOperatingSystemOfTheSameBrowserEndsTheSession()
    {
        var cookie = Session(Account());
        Before(cookie, "/", Site, web: Web(Firefox));
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(cookie, "/", Site, web: Web(FirefoxLinux)));
        Assert.False(Alive(cookie));
    }

    [Fact]
    public void AMobileFlipAloneOnlyAlertsOnceADay()
    {
        var cookie = Session(Account());
        Before(cookie, "/", Site, web: Web(Safari));  // iPad in desktop mode
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/", Site, web: Web(IPad)));  // request mobile site: the OS and the flag change together
        Assert.True(Alive(cookie));
        var alert = Assert.Single(alerts);
        Assert.Contains("phone or desktop mode, alert only", alert);
        Before(cookie, "/", Site, web: Web(IPad));
        now += 4000;
        Before(cookie, "/", Site, web: Web(IPad));
        Assert.Single(alerts);  // the day's one
        now += 86400;
        Before(cookie, "/", Site, web: Web(IPad));
        Assert.Equal(2, alerts.Count);
        Assert.True(Alive(cookie));
    }

    [Fact]
    public void TheMobileHintTellsAPhoneWhenThereIsOne()
    {
        Assert.True(BrowserId.Parse(Web(Chrome, mobile: "?1")).Mobile);
        Assert.False(BrowserId.Parse(Web(Chrome, mobile: "?0")).Mobile);
        Assert.False(BrowserId.Parse(Web(Chrome)).Mobile);
        Assert.True(BrowserId.Parse(Web(IPad)).Mobile);
        Assert.Equal("Windows", BrowserId.Parse(Web("Mozilla/5.0 (compatible)", platform: "\"Windows\"")).Os);
        Assert.Equal(("Chrome", "144", "Windows"), (BrowserId.Parse(Web(Chrome)).Family, BrowserId.Parse(Web(Chrome)).Version, BrowserId.Parse(Web(Chrome)).Os));
        Assert.Equal("Edge", BrowserId.Parse(Web(Edge)).Family);
        Assert.Equal(("Safari", "18", "macOS"), (BrowserId.Parse(Web(Safari)).Family, BrowserId.Parse(Web(Safari)).Version, BrowserId.Parse(Web(Safari)).Os));
        Assert.Equal("en-US", BrowserId.Parse(Web(lang: "en-US")).Lang);
        Assert.Null(BrowserId.Parse(Web(lang: "<script>")).Lang);
    }

    // ---- A: a session that ignores refusals

    string Refuse(string cookie, int times)
    {
        for (var i = 0; i < times; i++) Guard.Refused(cookie, "GET", "/hunters/someone", "198.51.100.9", "FR", "64496");
        return cookie;
    }

    [Fact]
    public void Thirty429sInTenMinutesEndTheSessionAndTwentyNineDoNot()
    {
        var (a, b) = (Session(Account()), Session(Account()));
        Refuse(a, 29);
        Assert.True(Alive(a));
        Assert.Empty(alerts);
        Refuse(b, 30);
        Assert.False(Alive(b));
        var alert = Assert.Single(alerts);
        Assert.Contains("\U0001F9EA **Session keeps reading after refusals \u2014 session revoked**", alert);
        Assert.Contains("A: 30 refused reads in 10 minutes", alert);
        Refuse(a, 1);  // the 30th
        Assert.False(Alive(a));
    }

    [Fact]
    public void RefusalsSlowerThanTheWindowNeverAddUp()
    {
        var cookie = Session(Account());
        for (var i = 0; i < 100; i++)
        {
            Refuse(cookie, 1);
            now += 21;  // 29 fit in ten minutes at most
        }
        Assert.True(Alive(cookie));
        Assert.Empty(alerts);
    }

    [Fact]
    public void TheSweepKeepsTheLiveRefusalsOfASessionWhoseOldestIsOver()
    {
        var cookie = Session(Account());
        Refuse(cookie, 1);
        now += SessionGuard.RefusalSeconds - 1;
        Refuse(cookie, 28);
        Assert.True(Alive(cookie));
        now += 1;  // the first is over and the sweep runs: the 28 stay
        Refuse(cookie, 1);
        Assert.True(Alive(cookie));
        Refuse(cookie, 1);  // the 30th in ten minutes
        Assert.False(Alive(cookie));
    }

    [Fact]
    public void ARefusalByTheDaysCapIsNoRefusedReadForRuleAAndSaysToWaitTillMidnight()
    {
        state.ReadRefusePerDay = 3;
        now = 1_900_000_000 - 1_900_000_000 % 86400 + 86_000;  // 400 s before midnight UTC
        var box = new System.Runtime.CompilerServices.StrongBox<bool>();
        State.ReadRefusal.Value = box;
        for (var i = 0; i < 3; i++) Assert.True(state.ReadAllowed(7));
        Assert.False(state.ReadAllowed(7));
        Assert.False(box.Value);  // waiting a minute does not help: the clients are not held to it
        Assert.Equal(400, state.ReadRetryAfter(7));
        Assert.Equal(60, state.ReadRetryAfter(8));
        state.ReadRefusePerDay = 0;
        for (var i = 0; i < State.ReadsPerMinute; i++) state.ReadAllowed(9);
        Assert.False(state.ReadAllowed(9));
        Assert.True(box.Value);  // the minute's cap is the one rule A counts
        State.ReadRefusal.Value = null;
    }

    [Fact]
    public void ParallelReadsNeverPassTheDaysCapTogether()
    {
        state.ReadRefusePerDay = 100;
        var allowed = 0;
        Parallel.For(0, 110, _ => { if (state.ReadAllowed(7)) Interlocked.Increment(ref allowed); });
        Assert.Equal(100, allowed);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("link")]
    [InlineData("web")]
    public void RuleAHoldsEveryKindOfSession(string kind)
    {
        var cookie = Refuse(Session(Account(), kind), 30);
        Assert.False(Alive(cookie));
    }

    [Fact]
    public void ASessionMadeBeforeTheKindsIsAnsweredAsAlwaysByRuleA()
    {
        var cookie = Refuse(Session(Account(), kind: null), 100);
        Assert.True(Alive(cookie));
        Assert.Empty(alerts);
    }

    // ---- D: a launcher session without the launcher

    [Fact]
    public void ALauncherCreatedSessionWithoutTheLaunchersUserAgentIsRevokedAndTheLauncherItselfNever()
    {
        var account = Account();
        var cookie = Session(account, "app", launcher: true);
        for (var i = 0; i < 5; i++) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: "HunterResurgence-Launcher/12.3.456"));
        Assert.Empty(alerts);
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(cookie, "/account/inventory", agent: "curl/8.5.0"));
        Assert.False(Alive(cookie));
        Assert.Contains("Launcher session used without the launcher \u2014 session revoked", Assert.Single(alerts));
        Assert.Contains("D: no launcher User-Agent", alerts[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Mozilla/5.0 Chrome/144")]
    [InlineData("HunterResurgence-Launcher")]
    [InlineData("HunterResurgence-Launcher/x")]
    [InlineData("hunter-resurgence-backup/1.0")]
    public void AnyOtherUserAgentIsNotTheLauncher(string agent)
    {
        var cookie = Session(Account(), "app", launcher: true);
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(cookie, "/", agent: agent));
    }

    [Fact]
    public void TheBackupToolsAndAnOldLaunchersSessionsAreNeverHeldToTheLaunchersUserAgent()
    {
        var backup = Session(Account(), "app", launcher: false);  // made by the backup tool or a launcher before the User-Agent
        for (var i = 0; i < 3; i++) Assert.Equal(SessionGuard.Outcome.Pass, Before(backup, "/account/restore", agent: ServerApp.BackupToolAgent));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(backup, "/account/restore", agent: ""));
        Assert.True(Alive(backup));
        Assert.Empty(alerts);
    }

    // ---- each rule: its setting and its breaker, and no game token

    public static TheoryData<Rule> Rules => new() { Rule.WebCookie, Rule.Refusals, Rule.BrowserChange, Rule.LauncherAgent, Rule.KeyBoth };

    string Trigger(Rule rule, long account) => rule switch
    {
        Rule.WebCookie => Fired(Session(account), c => Before(c)),
        Rule.Refusals => Refuse(Session(account), 30),
        Rule.BrowserChange => Fired(Session(account), c => { Before(c, "/", Site, web: Web(Chrome)); Before(c, "/", Site, web: Web(Firefox)); }),
        Rule.KeyBoth => Fired(Bound(account), c => { Before(c, "/account/inventory", agent: Launcher, bound: Proof(c)); Before(c, "/account/inventory", agent: Launcher); }),
        _ => Fired(Session(account, "app", launcher: true), c => Before(c, "/", agent: "curl/8")),
    };

    static string Fired(string cookie, Action<string> act)
    {
        act(cookie);
        return cookie;
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void EachRuleTripsItsBreakerOnTheSixthAccountAndOnlyAlertsAfterwards(Rule rule)
    {
        var cookies = Enumerable.Range(0, 7).Select(_ => Trigger(rule, Account())).ToList();
        Assert.Equal(5, cookies.Take(5).Count(c => !Alive(c)));  // five revoked
        Assert.All(cookies.Skip(5), c => Assert.True(Alive(c)));  // the sixth and the seventh alert only
        Assert.Single(alerts, a => a.Contains("**rule tripped:"));
        Assert.Single(Guard.Tripped());
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void EachRulesSettingMeansRevokeAlertOrOff(Rule rule)
    {
        SessionRules With(RuleMode m) => rule switch
        {
            Rule.WebCookie => new(WebCookie: m),
            Rule.Refusals => new(Refusals: m),
            Rule.BrowserChange => new(BrowserChange: m),
            Rule.KeyBoth => new(KeyBoth: m),
            _ => new(LauncherAgent: m),
        };
        Guard.Modes = With(RuleMode.Alert);
        Assert.True(Alive(Trigger(rule, Account())));
        Assert.Single(alerts, a => a.Contains("alert only"));
        alerts.Clear();
        Guard.Modes = With(RuleMode.Off);
        Assert.True(Alive(Trigger(rule, Account())));
        Assert.Empty(alerts);
        Guard.Modes = With(RuleMode.Revoke);
        Assert.False(Alive(Trigger(rule, Account())));
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void NoRuleEverEndsAGameToken(Rule rule)
    {
        var account = Account();
        var token = state.Store.CreateToken(account, TimeSpan.FromDays(7));
        var refresh = state.Store.CreateToken(account, Lifetimes.Refresh, Lifetimes.RefreshPrefix);
        Trigger(rule, account);
        Assert.Equal(account, state.Store.ResolveToken(token));
        Assert.Equal(account, state.Store.ResolveToken(refresh));
    }

    [Fact]
    public void TheSettingsParseToTheRulesAndWrongOnesAreRefused()
    {
        var rules = SessionRules.Of(Settings.ParseSessionRules(new JsonObject { ["web_cookie_outside"] = "refuse", ["session_rule_a"] = "alert", ["session_rule_d"] = "off" }));
        Assert.Equal(new SessionRules(RuleMode.Refuse, RuleMode.Alert, RuleMode.Revoke, RuleMode.Off), rules);
        Assert.Equal(new SessionRules(), SessionRules.Of(Settings.ParseSessionRules(new JsonObject())));  // revoke, all four
        Assert.Throws<InvalidDataException>(() => Settings.ParseSessionRules(new JsonObject { ["session_rule_a"] = "refuse" }));  // only the website rule can refuse
        Assert.Throws<InvalidDataException>(() => Settings.ParseSessionRules(new JsonObject { ["web_cookie_outside"] = "yes" }));
        Assert.Throws<InvalidDataException>(() => Settings.ParseSessionRules(new JsonObject { ["session_rule_c"] = 1 }));
        Assert.Equal(rules, SessionRules.Of(rules.ToJson()));
        var keyed = SessionRules.Of(Settings.ParseSessionRules(new JsonObject { ["session_rule_e"] = "alert", ["session_bind"] = "off" }));
        Assert.Equal(new SessionRules(KeyBoth: RuleMode.Alert, Bind: false), keyed);
        Assert.Equal(keyed, SessionRules.Of(keyed.ToJson()));
        Assert.Throws<InvalidDataException>(() => Settings.ParseSessionRules(new JsonObject { ["session_rule_e"] = "refuse" }));
        Assert.Throws<InvalidDataException>(() => Settings.ParseSessionRules(new JsonObject { ["session_bind"] = "revoke" }));
    }

    // ---- E and the device key: a bound session with its proof and without

    [Fact]
    public void PendingARunOutProofOrAnotherKeysAreNeitherSideOfEAndOnlyAlertOnceADayAfterFiveMinutesWithoutALiveOne()
    {
        var cookie = Bound(Account());
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: "pending"));  // a new launcher run before its first proof
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: Proof(cookie)));
        now += 600;
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: Proof(cookie, ago: 1000)));  // after the PC's sleep, before the new proof
        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: Proof(cookie)));
        Assert.Empty(alerts);

        for (var minute = 0; minute < 24 * 60; minute++, now += 60)  // a launcher whose key the server refused, all day: no proof of this key
            Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: Proof(cookie, "another-key")));
        Assert.True(Alive(cookie));
        var key = Assert.Single(alerts);  // one 🔑 a day for the session, after its first 5 minutes without a live proof
        Assert.Contains("\U0001F511", key);
        Assert.Contains("Session used without its key", key);
        Assert.Contains("not live", key);

        Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: Proof(cookie)));
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(cookie, "/account/inventory", agent: Launcher));  // no `hr_bound` at all, a copied cookie's: E
        Assert.False(Alive(cookie));
    }

    [Fact]
    public void ACopierSendingPendingNextToTheLauncherAlertsOnceAndTheLaunchersOwnRunsRestartsSleepAndOutagesNever()
    {
        var cookie = Bound(Account());
        string? held = null;  // the launcher's last proof (null: `pending`)
        var fetched = 0.0;
        SessionGuard.Outcome Use() => Before(cookie, "/account/inventory", agent: Launcher, bound: held ?? "pending");
        void Run(double minutes, bool fetches = true)  // a request every 30 s, a new proof every 10 minutes
        {
            for (var t = 0; t < minutes * 2; t++, now += 30)
            {
                if (fetches && (held is null || now - fetched >= 600)) (held, fetched) = (Proof(cookie), now);
                Assert.Equal(SessionGuard.Outcome.Pass, Use());
            }
        }

        Assert.Equal(SessionGuard.Outcome.Pass, Use());  // the first run: `pending` before its first proof
        Run(25);
        held = null;  // a restart: `pending` right after the last run's live proof
        Assert.Equal(SessionGuard.Outcome.Pass, Use());
        Run(10);
        Run(7, fetches: false);  // the network goes down when the next proof is due: the last one runs out at 15 minutes and goes on
        Run(5);
        now += 8 * 3600;  // a night's sleep: the old proof first, then a new one
        Assert.Equal(SessionGuard.Outcome.Pass, Use());
        Run(5);
        held = null;  // another restart, well after the first
        Assert.Equal(SessionGuard.Outcome.Pass, Use());
        Run(5);
        Assert.Empty(alerts);
        Assert.True(Alive(cookie));

        var live = Proof(cookie);  // the launcher's proof of the last 10 minutes: the copier's `pending` comes between its requests, which carry this one again
        for (var i = 0; i < 10; i++, now += 30)  // a copy that sends `pending` next to the running launcher
        {
            Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: live));
            Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: "pending"));
        }
        var back = Assert.Single(alerts);
        Assert.Contains("\U0001F511", back);
        Assert.Contains("Session sends a proof that is not live after a live one", back);
        Assert.True(Alive(cookie));  // alert only
    }

    [Fact]
    public void TwoLauncherRestartsWithinTenMinutesRaiseNoAlertBecauseEachIsFollowedByANewerProof()
    {
        var cookie = Bound(Account());
        var proof = Proof(cookie);
        for (var i = 0; i < 4; i++, now += 30) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/account/inventory", agent: Launcher, bound: proof));
        for (var restart = 0; restart < 2; restart++)  // an update's restart, then the player's own 6 minutes later: `pending`, then the new process's proof
        {
            Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: "pending"));
            now += 1;
            proof = Proof(cookie);
            for (var i = 0; i < 12; i++, now += 30) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: proof));
        }
        Assert.Empty(alerts);
        Assert.True(Alive(cookie));
    }

    [Fact]
    public void LauncherStartsMinutesApartRaiseNoAlertEvenWhenARequestWithoutTheNewProofReachesTheServerAfterIt()
    {
        var cookie = Bound(Account());
        var proof = Proof(cookie);
        for (var i = 0; i < 4; i++, now += 30) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: proof));
        foreach (var minutes in new[] { 4.0, 5, 6 })  // an update's restart, the player's own 4 minutes later, another 5 and 6 minutes after
        {
            Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: "pending"));  // the new process's first request, before its first proof
            now += 1;
            proof = Proof(cookie);
            Guard.Proved(Store.Hash(cookie));  // the key signed it
            Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: proof));
            Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: "pending"));  // a request sent before the proof that reached the server after it
            for (var i = 0; i < minutes * 2; i++, now += 30) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: proof));
        }
        Assert.Empty(alerts);
        Assert.True(Alive(cookie));
    }

    [Fact]
    public void ALauncherThatEndsWithinSecondsOfItsStartLeavesNoLackOfProofForTheNextStartToAlertOn()
    {
        var cookie = Bound(Account());
        var proof = Proof(cookie);
        for (var i = 0; i < 4; i++, now += 30) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: proof));
        for (var start = 0; start < 3; start++, now += 400)  // a start, closed before its first poll: only `pending` requests, then the proof
        {
            for (var i = 0; i < 6; i++) Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: "pending"));
            now += 1;
            Guard.Proved(Store.Hash(cookie));
        }
        Assert.Empty(alerts);
    }

    [Fact]
    public void ACopyNamingAnOlderLauncherAndSendingNoProofStillAlertsAloneAndNextToTheLauncher()
    {
        var cookie = Bound(Account());
        var proof = Proof(cookie);
        for (var i = 0; i < 10; i++, now += 30) Before(cookie, "/auth/me", agent: Launcher, bound: proof);
        for (var i = 0; i < 20; i++, now += 30) Before(cookie, "/auth/me", agent: OldLauncher);  // the launcher closed, the copy goes on: 10 minutes without a key
        Assert.Contains("Session used without its key", Assert.Single(alerts));
        Assert.Contains("0.67.0", alerts[0]);  // the alert names the launcher version of the request

        alerts.Clear();
        now += 86400;
        cookie = Bound(Account());
        proof = Proof(cookie);
        for (var i = 0; i < 18; i++, now += 30)  // the launcher polls with its live proof, the copy sends no cookie between
        {
            Before(cookie, "/auth/me", agent: Launcher, bound: proof);
            Before(cookie, "/auth/me", agent: OldLauncher);
        }
        Assert.Contains("not live after a live one", Assert.Single(alerts));
        Assert.Contains("0.67.0", alerts[0]);
    }

    [Fact]
    public void APendingIgnoredInsideTheWindowLeavesTheNextStepBackOutsideItCounted()
    {
        foreach (var straggler in new[] { false, true })
        {
            alerts.Clear();
            now += 86400;
            var cookie = Bound(Account());
            Guard.Proved(Store.Hash(cookie));
            var live = Proof(cookie);
            now += 1;
            Before(cookie, "/auth/me", agent: Launcher, bound: live);
            now += 1;
            if (straggler) Before(cookie, "/auth/me", agent: Launcher, bound: "pending");  // inside the minute: ignored, and it must change nothing for the next request
            now += 63;  // the window is over
            Before(cookie, "/auth/me", agent: Launcher, bound: Proof(cookie, ago: 1000));  // a step back
            now += 30;
            Before(cookie, "/auth/me", agent: Launcher, bound: live);
            now += 95;
            Before(cookie, "/auth/me", agent: Launcher, bound: Proof(cookie, ago: 1000));  // and a second one, 125 s after the first
            Assert.Contains("not live after a live one", Assert.Single(alerts));  // with and without the straggler
        }
    }

    [Fact]
    public void ACopiedCookieWithAnOldProofOrPendingStillAlertsWhateverLauncherItNames()
    {
        foreach (var agent in new[] { Launcher, OldLauncher })
        {
            alerts.Clear();
            var cookie = Bound(Account());
            Guard.Proved(Store.Hash(cookie));  // the launcher's start, long before the copy
            now += 120;
            var live = Proof(cookie);
            for (var i = 0; i < 10; i++, now += 30)  // the copy sends an old proof (or `pending`) between the launcher's requests, which carry the live one
            {
                Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: Launcher, bound: live));
                Assert.Equal(SessionGuard.Outcome.Pass, Before(cookie, "/auth/me", agent: agent, bound: i % 2 == 0 ? Proof(cookie, ago: 1000) : "pending"));
            }
            Assert.Contains("Session sends a proof that is not live after a live one", Assert.Single(alerts));
            Assert.Contains(agent == Launcher ? "0.68.0" : "0.67.0", alerts[0]);
            Assert.True(Alive(cookie));  // alert only
        }
    }

    [Fact]
    public void ASessionMadeBeforeTheKindsIsMarkedAWebsitesOnlyWhenTheWebsiteServesIt()
    {
        var launchers = Session(Account(), kind: null);
        Assert.Equal(SessionGuard.Outcome.Pass, Before(launchers, "/auth/me", agent: Launcher));  // from outside the website: a launcher's, as the old launchers' requests all are
        Assert.Null(state.Store.FindWebSession(launchers)!.Browser);
        Assert.Equal(SessionGuard.Outcome.Pass, Before(launchers, "/auth/me", peer: Outside, agent: Chrome, web: Web()));  // a script's header from outside is not believed
        Assert.Null(state.Store.FindWebSession(launchers)!.Browser);

        var sites = Session(Account(), kind: null);
        Assert.Equal(SessionGuard.Outcome.Pass, Before(sites, "/auth/me", peer: Site, agent: "HunterResurgence-Web", web: Web(Chrome)));
        Assert.Equal(("Chrome|Windows|d", null), (state.Store.FindWebSession(sites)!.Browser, state.Store.FindWebSession(sites)!.Kind));  // recorded, and still no rule looks at it
        Assert.Equal(SessionGuard.Outcome.Pass, Before(sites, "/auth/me", peer: Site, agent: "HunterResurgence-Web", web: Web(Firefox)));
        Assert.Equal("Chrome|Windows|d", state.Store.FindWebSession(sites)!.Browser);  // the first sight stays
        Assert.Empty(alerts);
    }

    [Fact]
    public void AnOlderLauncherOnABoundSessionBeforeOrAfterTheNewOneIsNeitherSideOfE()
    {
        var older = Bound(Account());  // the new launcher bound it, then the player starts the older one on the same session.dat
        Assert.Equal(SessionGuard.Outcome.Pass, Before(older, "/account/inventory", agent: Launcher, bound: Proof(older)));
        now += 60;
        for (var i = 0; i < 3; i++, now += 30) Assert.Equal(SessionGuard.Outcome.Pass, Before(older, "/account/inventory", agent: OldLauncher));
        Assert.True(Alive(older));

        var updated = Bound(Account());  // an older launcher ran on a session bound before (a downgrade back), then updates: its first live proof
        for (var i = 0; i < 3; i++, now += 30) Assert.Equal(SessionGuard.Outcome.Pass, Before(updated, "/account/inventory", agent: OldLauncher));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(updated, "/account/inventory", agent: Launcher, bound: Proof(updated)));
        Assert.True(Alive(updated));
        Assert.DoesNotContain(alerts, a => a.Contains("\U0001F9EA"));

        Assert.Equal(SessionGuard.Outcome.Revoked, Before(updated, "/account/inventory", agent: Launcher));  // the key's own launcher without the cookie: E
    }

    [Fact]
    public void ABindAndItsDeviceRowAreOneWriteThatThePurgeAnAdoptionOrADeletionNeverSplits()
    {
        // the hourly purge runs between the session's lookup and its bind: the bind writes the binding and its row together, so the next purge keeps both
        var account = Account();
        var fresh = Session(account, "app", launcher: true);
        var s = state.Store.FindWebSession(fresh)!;
        state.Store.PurgeDevices((long)now);
        Assert.True(state.Store.UseKey(s.Hash, account, null, "jkt-new", "tpm", rekey: false, (long)now));
        state.Store.PurgeDevices((long)now);
        Assert.Equal("jkt-new", state.Store.FindWebSession(fresh)!.KeyJkt);
        Assert.Contains("jkt-new", state.Store.DeviceKeysOf(account).Select(d => d.Jkt));

        // the purge unbinds a session between its lookup and a refresh: no proof, nothing written back
        var old = Bound(account, "jkt-old");
        var o = state.Store.FindWebSession(old)!;
        using (var con = state.Store.Open()) con.Exec("UPDATE devices SET last_ts = 0 WHERE key_jkt = 'jkt-old'");
        state.Store.PurgeDevices((long)now);
        Assert.False(state.Store.UseKey(o.Hash, account, "jkt-old", "jkt-old", "tpm", rekey: false, (long)now));
        Assert.Null(state.Store.FindWebSession(old)!.KeyJkt);
        Assert.DoesNotContain("jkt-old", state.Store.DeviceKeysOf(account).Select(d => d.Jkt));

        // the account is restored to another id, or deleted, between the session's lookup and its bind: nothing is bound or written under the old id
        var (from, to) = (Account(), state.Store.NextServerId());
        var moved = Session(from, "app", launcher: true);
        var m = state.Store.FindWebSession(moved)!;
        using (var con = state.Store.Open(from))
        {
            con.Begin();
            Restorer.Adopt(con, from, to);
            con.Commit();
        }
        Assert.False(state.Store.UseKey(m.Hash, from, null, "jkt-moved", "tpm", rekey: false, (long)now));
        Assert.Equal((null, true, true), (state.Store.FindWebSession(moved)!.KeyJkt, state.Store.DeviceKeysOf(from).Count == 0, state.Store.DeviceKeysOf(to).Count == 0));
        var deleted = Account();
        var gone = state.Store.FindWebSession(Session(deleted, "app", launcher: true))!;
        state.Store.DeleteAccount(deleted);
        Assert.False(state.Store.UseKey(gone.Hash, deleted, null, "jkt-gone", "tpm", rekey: false, (long)now));
        Assert.Empty(state.Store.DeviceKeysOf(deleted));
    }

    [Fact]
    public void EIsAProofAndNoneWithinFiveMinutesInEitherOrder()
    {
        var late = Bound(Account());
        Before(late, "/account/inventory", agent: Launcher, bound: Proof(late));
        now += SessionGuard.KeyBothSeconds;
        Assert.Equal(SessionGuard.Outcome.Pass, Before(late, "/account/inventory", agent: Launcher));  // 5 minutes later: not E
        Assert.True(Alive(late));

        var first = Bound(Account());
        Before(first, "/account/inventory", agent: Launcher);
        Assert.Equal(SessionGuard.Outcome.Revoked, Before(first, "/account/inventory", agent: Launcher, bound: Proof(first)));  // the request goes on signed out
        Assert.False(Alive(first));
        Assert.Contains(alerts, a => a.Contains("\U0001F9EA") && a.Contains("Session used with and without its key \u2014 session revoked"));
    }

    [Fact]
    public void AnUnboundSessionAndTheDeviceRoutesAreNeverHeldToAKey()
    {
        var old = Session(Account(), "app", launcher: true);  // an older launcher's session, or one on a PC without a key
        for (var i = 0; i < 3; i++) Assert.Equal(SessionGuard.Outcome.Pass, Before(old, "/account/inventory", agent: Launcher));
        var bound = Bound(Account());
        Before(bound, "/account/inventory", agent: Launcher, bound: Proof(bound));
        Assert.Equal(SessionGuard.Outcome.Pass, Before(bound, "/auth/device/refresh", agent: Launcher, method: "POST"));  // the launcher asking for its next proof
        Guard.Modes = new(Bind: false);
        Assert.Equal(SessionGuard.Outcome.Pass, Before(bound, "/account/inventory", agent: Launcher));  // binding off: no proof asked
        Assert.True(Alive(old));
        Assert.True(Alive(bound));
        Assert.Empty(alerts);
    }

    // ---- 🎮: two runs of the game at once

    void Uses(long account, string launch, double from, double to, double every = 30)
    {
        for (var t = from; t <= to; t += every)
        {
            now = t;
            Guard.GameUse(account, launch);
        }
    }

    [Fact]
    public void TwoLaunchesInUseAtOnceAlertOnceAnHourAndRevokeNothing()
    {
        var account = Account();
        var start = now;
        for (var t = start; t <= start + 180; t += 30)
        {
            now = t;
            Guard.GameUse(account, "launch-one");
            Guard.GameUse(account, "launch-two");
        }
        var alert = Assert.Single(alerts);
        Assert.Contains("\U0001F3AE", alert);
        Assert.Contains("Two game runs at once", alert);
        Assert.Contains("`launch-one`, `launch-two`", alert);
        Guard.GameUse(account, null);  // a token without a launch: never counted
        Assert.Single(alerts);
    }

    [Fact]
    public void AGameQuitThenStartedAgainIsNoSecondRun()
    {
        var account = Account();
        var start = now;
        Uses(account, "launch-one", start, start + 600);
        Uses(account, "launch-two", start + 620, start + 1200);  // the new run starts 20 seconds after the last request of the old one
        Uses(account, "launch-three", start + 1210, start + 1300, every: 5);  // a quick restart: its first request 10 seconds after the last
        Guard.GameUse(Account(), "launch-two");  // another account's run: its own
        Assert.Empty(alerts);
    }

    // ---- through the real pipeline

    async Task<(HttpStatusCode Status, string[] Cookies)> Call(string cookie, string path, string? peerHeader = null, string? agent = null, WebClient? web = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://web.test" + path);
        request.Headers.Add("Cookie", "hr_session=" + cookie);
        if (agent is not null) request.Headers.TryAddWithoutValidation("User-Agent", agent);
        if (peerHeader is not null) request.Headers.Add("X-Forwarded-For", peerHeader);
        if (web is not null)
        {
            request.Headers.Add(WebClient.AgentHeader, web.Agent);
            request.Headers.Add(WebClient.FetchHeader, web.Fetch == true ? "1" : "0");
        }
        using var response = await server!.Http.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, response.Headers.TryGetValues("Set-Cookie", out var set) ? [.. set] : []);
    }

    async Task Start(IReadOnlyList<IPNetwork> websitePeers)
    {
        var game = new Replay.Game(Cfg, state, tmp);
        server = await Loopback.StartAsync(game, tmp, websitePeers: websitePeers);
        Guard.Post = alerts.Add;
    }

    [Fact]
    public async Task ThroughTheServerACopiedWebCookieFromOutsideGets401AndTheCookieClearedAndTheWebsiteItself200()
    {
        Settings.TryNetwork("10.9.9.9", out var elsewhere);  // the test client connects from loopback: outside
        await Start([elsewhere]);
        var cookie = Session(Account());
        var (status, cleared) = await Call(cookie, "/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains(cleared, c => c.StartsWith("hr_session=; Path=/; Max-Age=0"));
        Assert.False(Alive(cookie));
        Assert.Contains("\U0001F36A", Assert.Single(alerts));

        var again = Session(Account());
        var (browserRoute, _) = await Call(again, "/auth/pending");  // the browser's own route: not a data route
        Assert.NotEqual(HttpStatusCode.Unauthorized, browserRoute);
        Assert.True(Alive(again));
    }

    [Fact]
    public async Task ThroughTheServerAWebsitePeerIsAnsweredAndItsForwardedHeadersAreKept()
    {
        Settings.TryNetwork("127.0.0.1", out var loopback);  // here the test client is the website
        await Start([loopback]);
        var cookie = Session(Account());
        Assert.Equal(HttpStatusCode.OK, (await Call(cookie, "/auth/me", agent: "HunterResurgence-Web", web: Web(Chrome))).Status);
        Assert.Equal("Chrome|Windows|d", state.Store.FindWebSession(cookie)!.Browser);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(cookie, "/auth/me", web: Web(Firefox))).Status);  // another browser under the cookie: signed out
        Assert.False(Alive(cookie));
    }

    [Fact]
    public async Task ThroughTheServerALauncherSessionWithoutTheLauncherIsSignedOutAndTheLauncherIsNot()
    {
        await Start([]);
        var cookie = Session(Account(), "app", launcher: true);
        Assert.Equal(HttpStatusCode.OK, (await Call(cookie, "/auth/me", agent: Launcher)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(cookie, "/auth/me", agent: "curl/8.5.0")).Status);
        Assert.False(Alive(cookie));
    }

    [Fact]
    public async Task ThroughTheServerRefusedFriendSearchesAndNameChecksNeverEndASession()
    {
        await Start([]);
        var account = Account();
        var cookie = Session(account, "app");
        for (var i = 0; i < State.SearchesPerHour; i++) Assert.True(state.SearchAllowed(account));
        for (var i = 0; i < State.RenamesPerHour; i++) Assert.True(state.RenameAllowed(account));
        for (var i = 0; i < 40; i++)  // the status bar keeps sending after a refusal
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Call(cookie, "/account/friends/search?text=abc", agent: Launcher)).Status);
        for (var i = 0; i < 40; i++)
        {
            using var check = new HttpRequestMessage(HttpMethod.Post, "http://web.test/account/rename") { Content = new StringContent("handle=abcdef&check=1", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded") };
            check.Headers.Add("Cookie", "hr_session=" + cookie);
            check.Headers.Add("X-Requested-With", "test");
            check.Headers.TryAddWithoutValidation("User-Agent", Launcher);
            using var response = await server!.Http.SendAsync(check, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.True(Alive(cookie));
        Assert.Empty(alerts.Where(a => a.Contains("keeps reading")));
    }

    [Fact]
    public async Task ThroughTheServerThirtyRefusedReadsEndTheSession()
    {
        await Start([]);
        var account = Account();
        state.CreateAccount(9000, "target", null);
        Assert.NotNull(state.Store.AccountByHandle("target"));
        var cookie = Session(account, "app");
        for (var i = 0; i < State.ReadsPerMinute; i++) Assert.True(state.ReadAllowed(account));
        for (var i = 0; i < SessionGuard.RefusalsToRevoke - 1; i++)
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Call(cookie, "/hunters/target")).Status);
        Assert.True(Alive(cookie));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Call(cookie, "/hunters/target")).Status);  // the 30th is answered, then the session ends
        for (var wait = 0; wait < 100 && Alive(cookie); wait++) await Task.Delay(20, TestContext.Current.CancellationToken);  // the server counts it once the reply is out
        Assert.False(Alive(cookie));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(cookie, "/hunters/target")).Status);
    }

    // ---- sessions: sliding, the list, sign out everywhere

    [Fact]
    public void ASessionIsWrittenAtMostEveryTenMinutesAndAUsedOneLastsOnWhileAnUnusedOneEnds()
    {
        var account = Account();
        var cookie = Session(account);
        using (var con = state.Store.Open())
            con.Exec("UPDATE web_sessions SET expires_ts = ? WHERE account_id = ?", Store.Now() + 100, account);  // ends in 100 s
        Assert.NotNull(state.Store.ResolveWebSession(cookie));  // used a moment after its last write: not written, so it still ends in 100 s
        using (var con = state.Store.Open())
            Assert.True((long)con.Scalar("SELECT expires_ts FROM web_sessions WHERE account_id = ?", account)! <= Store.Now() + 100);
        using (var con = state.Store.Open())
            con.Exec("UPDATE web_sessions SET last_ts = last_ts - 700 WHERE account_id = ?", account);  // last written 11 minutes ago
        Assert.NotNull(state.Store.ResolveWebSession(cookie));  // used: written again and moved 30 days on
        using (var con = state.Store.Open())
            Assert.True((long)con.Scalar("SELECT expires_ts FROM web_sessions WHERE account_id = ?", account)! >= Store.Now() + (long)Lifetimes.Cookie.TotalSeconds - 5);
        using (var con = state.Store.Open())
            con.Exec("UPDATE web_sessions SET expires_ts = ? WHERE account_id = ?", Store.Now() - 1, account);
        Assert.Null(state.Store.ResolveWebSession(cookie));
        state.Store.PurgeExpired();  // the hourly purge: the ended session's row, its browser details with it, goes without a restart
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM web_sessions WHERE account_id = ?", account));
    }

    [Fact]
    public void TheDeviceListNamesEachSignInAndRevokesOnlyTheAccountsOwn()
    {
        var (mine, theirs) = (Account(), Account());
        var web = Session(mine);
        state.Store.SetBrowser(Store.Hash(web), "Firefox|Windows|d", "Firefox 133 \u00b7 Windows", "en");
        var app = Session(mine, "app", launcher: true);
        var old = Session(mine, kind: null);
        var stranger = Session(theirs);
        var devices = state.Store.DevicesOf(mine);
        Assert.Equal(3, devices.Count);
        Assert.Null(devices.Single(d => d.Id == Store.Hash(old)[..16]).Kind);  // a session of before the kinds
        var webRow = devices.Single(d => d.Id == Store.Hash(web)[..16]);
        Assert.Equal(("Firefox 133 \u00b7 Windows", "en"), (webRow.Label, webRow.Lang));
        Assert.True(devices.Single(d => d.Id == Store.Hash(app)[..16]).Launcher);
        Assert.False(state.Store.RevokeDevice(mine, Store.Hash(stranger)[..16]));  // another account's
        Assert.True(Alive(stranger));
        Assert.False(state.Store.RevokeDevice(mine, "zz"));
        Assert.True(state.Store.RevokeDevice(mine, Store.Hash(app)[..16]));
        Assert.False(Alive(app));
        Assert.True(Alive(web));
    }

    [Fact]
    public void SignOutEverywhereEndsEveryCookieSessionAndEveryGameTokenOfTheAccountOnly()
    {
        var (mine, theirs) = (Account(), Account());
        var sessions = new[] { Session(mine), Session(mine, "app"), Session(mine, kind: null) };
        var tokens = new[] { state.Store.CreateToken(mine, TimeSpan.FromDays(1)), state.Store.CreateToken(mine, Lifetimes.Refresh, Lifetimes.RefreshPrefix) };
        var (otherSession, otherToken) = (Session(theirs), state.Store.CreateToken(theirs, TimeSpan.FromDays(1)));
        Assert.Equal(3, state.Store.SignOutEverywhere(mine));
        Assert.All(sessions, s => Assert.False(Alive(s)));
        Assert.All(tokens, t => Assert.Null(state.Store.ResolveToken(t)));
        Assert.True(Alive(otherSession));
        Assert.Equal(theirs, state.Store.ResolveToken(otherToken));
    }

    [Fact]
    public async Task TheDevicesRoutesListRevokeAndSignOutEverywhereForTheSignedInPlayer()
    {
        await Start([]);
        var account = Account();
        var (mine, other) = (Session(account, "app"), Session(account));
        var token = state.Store.CreateToken(account, TimeSpan.FromDays(1));
        async Task<(HttpStatusCode Status, string Body, string[] Cookies)> Send(string method, string path, string cookie, string form = "")
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), "http://web.test" + path) { Content = new StringContent(form, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded") };
            request.Headers.Add("Cookie", "hr_session=" + cookie);
            request.Headers.Add("X-Requested-With", "test");
            request.Headers.TryAddWithoutValidation("User-Agent", Launcher);
            using var response = await server!.Http.SendAsync(request, TestContext.Current.CancellationToken);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response.Headers.TryGetValues("Set-Cookie", out var set) ? [.. set] : []);
        }
        var list = JsonNode.Parse((await Send("GET", "/account/devices", mine)).Body)!["devices"]!.AsArray();
        Assert.Equal(2, list.Count);
        Assert.Equal(1, list.Count(d => (bool)d!["current"]!));
        var otherId = Store.Hash(other)[..16];
        Assert.Equal(HttpStatusCode.NotFound, (await Send("POST", "/account/devices/revoke", mine, "id=" + Store.Hash(Session(Account()))[..16])).Status);  // not mine
        Assert.Equal(HttpStatusCode.OK, (await Send("POST", "/account/devices/revoke", mine, "id=" + otherId)).Status);
        Assert.False(Alive(other));
        Assert.True(Alive(mine));
        var all = await Send("POST", "/account/devices/signout-all", mine);
        Assert.Equal(HttpStatusCode.OK, all.Status);
        Assert.Contains(all.Cookies, c => c.StartsWith("hr_session=; Path=/; Max-Age=0"));
        Assert.False(Alive(mine));
        Assert.Null(state.Store.ResolveToken(token));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/account/devices", mine)).Status);
    }

    // ---- the website-session rule through the real pipeline: the guard's own 401, and what it keeps

    async Task<(HttpStatusCode Status, string Body, string[] Cookies)> Ask(string method, string path, string cookie, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "http://web.test" + path);
        request.Headers.Add("Cookie", "hr_session=" + cookie);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await server!.Http.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response.Headers.TryGetValues("Set-Cookie", out var set) ? [.. set] : []);
    }

    [Fact]
    public async Task ThroughTheServerTheGuardAnswersTheSignedOutBodyItselfAndANavigationKeepsTheSession()
    {
        Settings.TryNetwork("10.9.9.9", out var elsewhere);
        await Start([elsewhere]);
        var cookie = Session(Account());
        // a followed link (one from a browser or proxy without Fetch Metadata asks for HTML), a stale link and a GET of a POST-only route: the 401, the session stays, the cookie is not cleared
        foreach (var (method, path, headers) in new (string, string, (string, string)[])[]
                 {
                     ("GET", "/account/devices", [("Sec-Fetch-Mode", "navigate"), ("Sec-Fetch-Dest", "document")]),
                     ("GET", "/auth/me", [("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8")]),
                     ("GET", "/account/no-such-page", []),
                     ("GET", "/auth/launch", []),
                 })
        {
            var (status, body, set) = await Ask(method, path, cookie, headers);
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal("signed_out", (string)JsonNode.Parse(body)!["error"]!);
            Assert.Empty(set);
            Assert.True(Alive(cookie));
        }
        Assert.Contains("session refused, a navigation", Assert.Single(alerts));  // one an hour for the account
        // a route that answers without a session (the catalogue's reserves) and /auth/me, with and without the final slash: the guard's body, the route never runs
        foreach (var path in new[] { "/catalog/reserves", "/auth/me", "/auth/me/", "/catalog/reserves/" })
        {
            var copied = Session(Account());
            var (status, body, set) = await Ask("GET", path, copied);
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            var json = JsonNode.Parse(body)!;
            Assert.Equal(("signed_out", "signed_out"), ((string)json["status"]!, (string)json["error"]!));
            Assert.Contains(set, c => c.StartsWith("hr_session=; Path=/; Max-Age=0"));
            Assert.False(Alive(copied));
        }
    }

    [Fact]
    public async Task ThroughTheServerOnePagesParallelRequestsAreOneRevoke()
    {
        Settings.TryNetwork("10.9.9.9", out var elsewhere);
        await Start([elsewhere]);
        var account = Account();
        var copied = Session(account);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Ask("GET", "/auth/me", copied)));
        Assert.Contains("\U0001F36A", Assert.Single(alerts));
        Assert.Single(logs, l => l.Contains("session revoked"));
        now += 4000;  // past the account's alert hour
        Before(Session(account));
        Assert.Contains("sessions revoked of this account: 2", alerts[^1]);  // the second revoke, not the ninth
    }

    // ---- 3: the read caps

    [Fact]
    public void TheSixtiethReadOfAMinuteAlertsAndIsAnsweredAndThe121stIsRefused()
    {
        var reads = new List<(long, string)>();
        state.ReadAlert = (account, limit) => reads.Add((account, limit));
        for (var i = 0; i < State.ReadAlertPerMinute - 1; i++) Assert.True(state.ReadAllowed(7));
        Assert.Empty(reads);
        Assert.True(state.ReadAllowed(7));  // the 60th
        Assert.Equal([(7L, "60 profile or hunt reads a minute (alert only)")], reads);
        for (var i = State.ReadAlertPerMinute; i < State.ReadsPerMinute; i++) Assert.True(state.ReadAllowed(7));
        Assert.False(state.ReadAllowed(7));  // refused as it always was
        Assert.Single(reads);  // one alert an hour
    }

    [Fact]
    public void TheSixHundredthReadOfADayAlertsAndTheDayRefusalIsOffUntilItsSettingIsSet()
    {
        var reads = new List<(long, string)>();
        state.ReadAlert = (account, limit) => reads.Add((account, limit));
        for (var i = 0; i < State.ReadAlertPerDay - 1; i++)
        {
            Assert.True(state.ReadAllowed(7));
            if (i % 50 == 49) now += 60;  // never more than 50 a minute
        }
        Assert.Empty(reads);
        Assert.True(state.ReadAllowed(7));
        Assert.Equal("600 profile or hunt reads a day (alert only)", Assert.Single(reads).Item2);
        now += 60;
        for (var i = 0; i < 50; i++) Assert.True(state.ReadAllowed(7));  // past 600: still answered, the setting is off
        Assert.Equal(0, state.ReadRefusePerDay);
    }

    [Fact]
    public void WithTheDaySettingReadsPastItAreRefusedUntilMidnightUtc()
    {
        var reads = new List<(long, string)>();
        state.ReadAlert = (account, limit) => reads.Add((account, limit));
        now = 1_900_000_000 - 1_900_000_000 % 86400 + 80_000;  // 22:13 UTC
        state.ReadRefusePerDay = 100;
        for (var i = 0; i < 100; i++)
        {
            Assert.True(state.ReadAllowed(7));
            if (i % 50 == 49) now += 60;
        }
        Assert.False(state.ReadAllowed(7));
        Assert.Contains((7L, "100 profile or hunt reads a day"), reads);
        now += 3600;  // still today
        Assert.False(state.ReadAllowed(7));
        Assert.True(state.ReadAllowed(8));  // another account
        now = now - now % 86400 + 86400 + 5;  // just past midnight UTC
        Assert.True(state.ReadAllowed(7));
    }

    [Fact]
    public void TheDaysPeakMinuteAndTotalAreWrittenAtTheDaysEndAndKeptFourteenDays()
    {
        var log = new List<string>();
        state.ReadLog = log.Add;
        var (a, b) = (Account(), Account());
        var day = (long)now / 86400;
        for (var i = 0; i < 70; i++) state.ReadAllowed(a);  // 70 in one minute
        now += 120;
        for (var i = 0; i < 5; i++) state.ReadAllowed(a);
        state.ReadAllowed(b);
        now = (day + 1) * 86400 + 10;
        state.ReadAllowed(a);  // the first read of the next day writes the day before
        Assert.Equal([(day, 75L, 70L)], state.Store.ReadDaysOf(a));
        Assert.Equal([(day, 1L, 1L)], state.Store.ReadDaysOf(b));
        var line = Assert.Single(log);
        Assert.Contains($"2 accounts read, busiest minute 70 (account {a}), most in the day 75 (account {a})", line);
        state.FlushReadDays();  // today's so far, as the hourly purge and the shutdown do
        Assert.Equal([(day + 1, 1L, 1L), (day, 75L, 70L)], state.Store.ReadDaysOf(a));
        Assert.Single(log);  // only the day's end says it
        Assert.Equal(0, state.Store.PurgeReadDays((day + 14) * 86400 - 1));  // the day began 14 days ago less a second: kept
        Assert.Equal(2, state.Store.PurgeReadDays((day + 14) * 86400));  // 14 days after the day began: gone, without a restart
        Assert.Equal([(day + 1, 1L, 1L)], state.Store.ReadDaysOf(a));
    }

    [Fact]
    public void ARestartGoesOnFromTheDaysSavedCountsAndTheDaysCapStill()
    {
        var account = Account();
        for (var i = 0; i < 400; i++)
        {
            state.ReadAllowed(account);
            if (i % 100 == 99) now += 60;
        }
        state.FlushReadDays();  // the shutdown
        var next = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Clock = () => now, ReadRefusePerDay = 650 };
        for (var i = 0; i < 300; i++)
        {
            if (i < 250) Assert.True(next.ReadAllowed(account));
            else Assert.False(next.ReadAllowed(account));  // 650 in the day, the first stretch's 400 included
            if (i % 100 == 99) now += 60;
        }
        next.FlushReadDays();
        Assert.Equal(650L, state.Store.ReadDaysOf(account).Single().Reads);
    }

    [Fact]
    public void ReadCountsGoWithTheAccountAndAFlushNeverBringsThemBack()
    {
        var account = Account();
        state.Store.SaveReadDay(account, 20_000, 5, 3);
        state.ReadAllowed(account);  // a count in memory
        new Store(Db).DeleteAccount(account);  // by the command line, while the server holds it
        state.FlushReadDays();
        Assert.Empty(state.Store.ReadDaysOf(account));
        using var con = state.Store.Open();
        Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM read_days WHERE account_id = ?", account));
    }

    [Fact]
    public void ReadCountsInMemoryMoveWithAnAdoptedAccount()
    {
        var (from, to) = (Account(), state.Store.NextServerId());
        for (var i = 0; i < 3; i++) state.ReadAllowed(from);
        using (var con = state.Store.Open(from))
        {
            con.Begin();
            Restorer.Adopt(con, from, to);
            con.Commit();
        }
        state.MoveReadCounts(from, to);
        state.ReadAllowed(to);
        state.FlushReadDays();
        Assert.Empty(state.Store.ReadDaysOf(from));
        Assert.Equal(4L, state.Store.ReadDaysOf(to).Single().Reads);
    }

    [Theory]
    [InlineData(true)]  // the restore ran in this server (Restorer moves the counts it holds)
    [InlineData(false)]  // the restore ran in another process (the review command line)
    public void AnIdTakenAgainTheSameDayStartsWithoutTheDeletedAccountsCounts(bool restoredHere)
    {
        state.ReadRefusePerDay = 5;
        var (deleted, restored) = (Account(), Account());
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET created_ts = created_ts - 86400 WHERE id = ?", deleted);  // made before the one that takes its id (a deletion lies between them)
        for (var i = 0; i < 5; i++) Assert.True(state.ReadAllowed(deleted));
        Assert.False(state.ReadAllowed(deleted));  // the day's cap
        new Store(Db).DeleteAccount(deleted);  // by the command line, while this server holds its counts
        for (var i = 0; i < 2; i++) state.ReadAllowed(restored);
        using (var con = state.Store.Open(restored))  // a restore gives the new account the deleted one's id
        {
            con.Begin();
            Restorer.Adopt(con, restored, deleted);
            con.Commit();
        }
        if (restoredHere) state.MoveReadCounts(restored, deleted);
        Assert.True(state.ReadAllowed(deleted));  // not the deleted account's cap
        state.FlushReadDays();
        Assert.Equal(restoredHere ? 3L : 1L, state.Store.ReadDaysOf(deleted).Single().Reads);  // its own reads only (a restore elsewhere leaves its two earlier ones under the id it left: dropped)
        Assert.Empty(state.Store.ReadDaysOf(restored));
    }

    [Fact]
    public void TheReadAlertIsOneOfTheGuardsAlertsWithTheAccountAndTheCommand()
    {
        var account = Account();
        state.ReadAlert = (a, limit) => Guard.Raise(a, "\U0001F6A8", "Read limit hit", fields: [("limit", limit)]);
        for (var i = 0; i < State.ReadAlertPerMinute; i++) state.ReadAllowed(account);
        var alert = Assert.Single(alerts);
        Assert.Contains("\U0001F6A8 **Read limit hit**", alert);
        Assert.Contains($"review diagnostics {account}", alert);
        Assert.Contains("limit: 60 profile or hunt reads a minute (alert only)", alert);
    }
}
