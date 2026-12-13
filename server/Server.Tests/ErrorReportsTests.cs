using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resurgence.Server;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What an error report may carry (<see cref="ErrorReports.Scrub(SentryEvent)"/>, the BeforeSend of the server and the website) and what a review alert becomes in it.</summary>
public class ErrorReportsTests
{
    [Theory]
    [InlineData("Cookie")]
    [InlineData("cookie")]
    [InlineData("Authorization")]
    [InlineData("X-Hun-Session")]
    [InlineData("X-Forwarded-For")]
    [InlineData("Forwarded")]
    [InlineData("X-Real-IP")]
    [InlineData("X-Client-ASN")]
    [InlineData("CF-Connecting-IP")]
    [InlineData("CF-IPCountry")]
    [InlineData("X-Game-Host")]
    [InlineData("Referer")]
    [InlineData("User-Agent")]
    [InlineData("Accept-Language")]
    [InlineData("X-Web-Agent")]
    [InlineData("X-Web-CH-UA")]
    [InlineData("X-Web-Lang")]
    [InlineData("Sec-CH-UA-Platform")]
    public void AHeaderThatCarriesTheSessionACredentialTheClientsAddressOrItsBrowserIsDropped(string name)
    {
        var e = new SentryEvent();
        e.Request.Headers[name] = "secret";
        e.Request.Headers["Accept"] = "text/html";

        ErrorReports.Scrub(e);

        Assert.Equal("Accept", Assert.Single(e.Request.Headers.Keys));
    }

    [Fact]
    public void CookiesTheQueryTheBodyTheClientsAddressAndEveryAddressInATextAreTakenOut()
    {
        var e = new SentryEvent
        {
            Message = new SentryMessage { Message = "sign-in from {Address}", Formatted = "sign-in from 198.51.100.4" },
            SentryExceptions = [new Sentry.Protocol.SentryException { Type = "IOException", Value = "peer [2001:db8::7]:443 reset" }],
        };
        e.Request.Url = "https://198.51.100.1/account?token=secret";
        e.Request.QueryString = "token=secret";
        e.Request.Cookies = "session=secret";
        e.Request.Data = """{"password":"secret"}""";
        e.Request.Env["REMOTE_ADDR"] = "198.51.100.4";
        e.Request.Env["SERVER_PORT"] = "8080";
        e.Request.Headers["Via"] = "1.1 198.51.100.4";
        e.SetTag("peer", "198.51.100.4");
        e.SetExtra("steam", "76561190000000001");  // invented: below the first id Steam gives out

        ErrorReports.Scrub(e);

        Assert.Equal(("https://<ip>/account", null, null, null), (e.Request.Url, e.Request.QueryString, e.Request.Cookies, e.Request.Data));
        Assert.Equal("SERVER_PORT", Assert.Single(e.Request.Env.Keys));
        Assert.Equal("1.1 <ip>", e.Request.Headers["Via"]);
        Assert.Equal(("sign-in from {Address}", "sign-in from <ip>"), (e.Message!.Message, e.Message.Formatted));
        Assert.Equal("peer [<ip>]:443 reset", Assert.Single(e.SentryExceptions!).Value);
        Assert.Equal("<ip>", e.Tags["peer"]);
        Assert.Equal("<steam id>", e.Extra["steam"]);
    }

    [Fact]
    public void TheUserIsOnlyTheNumericAccountId()
    {
        var account = new SentryEvent { User = new SentryUser { Id = "2000000123", Username = "bob", Email = "bob@example.com", IpAddress = "198.51.100.4" } };
        var install = new SentryEvent { User = new SentryUser { Id = "5d1e7a0c-install-id", Username = "bob" } };

        ErrorReports.Scrub(account);
        ErrorReports.Scrub(install);

        Assert.Equal(("2000000123", null, null, null), (account.User.Id, account.User.Username, account.User.Email, account.User.IpAddress));
        Assert.Equal((null, null), (install.User.Id, install.User.Username));
    }

    [Theory]
    [InlineData("from 203.0.113.9", "from <ip>")]
    [InlineData("from 203.0.113.9:443.", "from <ip>:443.")]
    [InlineData("peer:203.0.113.9 reset", "peer:<ip> reset")]
    [InlineData("ip=203.0.113.9", "ip=<ip>")]
    [InlineData("range 10.0.0.0/8 banned", "range <ip> banned")]
    [InlineData("v6 2001:db8::1 and ::1", "v6 <ip> and <ip>")]
    [InlineData("mapped ::ffff:203.0.113.9", "mapped <ip>")]
    [InlineData("prefix 2001:db8:1:2::/64", "prefix <ip>")]
    [InlineData("zone fe80::1%eth0 up", "zone <ip> up")]
    [InlineData("steam 76561190000000001, [profile](<https://steamcommunity.com/profiles/76561190000000001>)", "steam <steam id>, [profile](<https://steamcommunity.com/profiles/<steam id>>)")]
    [InlineData("steam 76561200123456789.", "steam <steam id>.")]
    [InlineData("at 10:00:00, launcher 0.48.1, build 1.2.3.4.5, hash dead:beef:cafe, 999.1.1.1", "at 10:00:00, launcher 0.48.1, build 1.2.3.4.5, hash dead:beef:cafe, 999.1.1.1")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36 Edg/144.0.0.0",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36 Edg/144.0.0.0")]
    [InlineData("System.Runtime, Version=10.0.0.0, Culture=neutral", "System.Runtime, Version=10.0.0.0, Culture=neutral")]
    public void AddressesAndSteamIdsAreTakenOutOfATextAndNothingElse(string text, string expected) => Assert.Equal(expected, ErrorReports.ScrubText(text));

    [Theory]
    // the server's hand-routed game hosts: no endpoint, no template
    [InlineData("https://web.test/user/bob_x/score/", null, "https://web.test/user/{handle}/score/", null)]
    [InlineData("https://web.test/auth/link/0f1e2d3c4b5a", null, "https://web.test/auth/link/{code}", null)]
    // a matched endpoint: its template, its parameters by name alone
    [InlineData("https://web.test/user/bob_x/score/", "GET /user/{handle}/score/", "https://web.test/user/{handle}/score/", "GET /user/{handle}/score/")]
    [InlineData("https://web.test/hunters/bob_x/trophies", "GET /hunters/{handle}/trophies", "https://web.test/hunters/{handle}/trophies", "GET /hunters/{handle}/trophies")]
    [InlineData("https://web.test/auth/link/0f1e2d3c4b5a", "GET /auth/link/{code}", "https://web.test/auth/link/{code}", "GET /auth/link/{code}")]
    [InlineData("https://web.test/profile/bob_x/trophies", "GET /profile/{Handle}/{Tab}", "https://web.test/profile/{Handle}/{Tab}", "GET /profile/{Handle}/{Tab}")]
    [InlineData("https://web.test/store/item/12", "GET /store/item/{Id:int}", "https://web.test/store/item/{Id}", "GET /store/item/{Id}")]
    // the website's pages that name a person or carry a referral code, where no endpoint matched; and a transaction named by its path
    [InlineData("https://web.test/profile/bob_x", null, "https://web.test/profile/{handle}", null)]
    [InlineData("https://web.test/messages/bob_x", null, "https://web.test/messages/{handle}", null)]
    [InlineData("https://web.test/new-message/bob_x", null, "https://web.test/new-message/{handle}", null)]
    [InlineData("https://web.test/join/REF0001", null, "https://web.test/join/{code}", null)]
    [InlineData("https://web.test/hunters/bob_x/dogs", "GET /hunters/bob_x/dogs", "https://web.test/hunters/{handle}/dogs", "GET /hunters/{handle}/dogs")]
    [InlineData("https://web.test/admin/misses", "GET /admin/misses", "https://web.test/admin/misses", "GET /admin/misses")]
    public void AnEventsAddressAndNameNeverHoldAHandleOrASecretOfThePath(string url, string? name, string expectedUrl, string? expectedName)
    {
        var e = new SentryEvent { TransactionName = name };
        e.Request.Url = url;

        ErrorReports.Scrub(e);

        Assert.Equal((expectedUrl, expectedName), (e.Request.Url, e.TransactionName));
    }

    [Fact]
    public void OnlyErrorsAreTrackedAndNoLogEntryIsAnEvent()
    {
        var o = new Sentry.AspNetCore.SentryAspNetCoreOptions();
        ErrorReports.Configure(o, "https://public@sentry.invalid/1", null);

        Assert.Equal((null, null), (o.TracesSampleRate, o.TracesSampler));
        Assert.Equal(LogLevel.None, o.MinimumEventLevel);
    }

    [Fact]
    public void AnAlertIsAWarningOfItsKindForItsAccountWithoutItsHandleOrAddress()
    {
        var e = Alerts.Event(Alerts.Text("\U0001F441", "Held account", null, ("handle", Alerts.Handle("bob_x")), ("account", 2000000123L), ("action", "sign-in"),
            ("time", "2026-12-13 10:00:00Z"), ("address", "`203.0.113.9`"), ("attempts", 3)));

        Assert.Equal((SentryLevel.Warning, "Held account"), (e.Level, e.Message?.Message));
        Assert.Equal(["alert", "Held account"], e.Fingerprint);
        Assert.Equal(("Held account", "\U0001F441", "2000000123"), (e.Tags["alert"], e.Tags["alert.emoji"], e.Tags["account"]));
        Assert.Equal("2000000123", e.User.Id);
        Assert.Empty(e.Extra);  // what the account did, when and from where, and every other field, stays in the channel
    }

    [Fact]
    public void ABannedSignInAlertKeepsNoSteamIdOrOtherField()
    {
        const string steamId = "76561190000000001";
        var e = Alerts.Event(Alerts.Text("\U0001F6AB", "Banned Steam id tried to sign in", null, ("steam id", $"`{steamId}`"), ("steam", Alerts.Steam(steamId)), ("account", null),
            ("route", "web"), ("note", "from 198.51.100.4")));

        Assert.Equal(["alert", "Banned Steam id tried to sign in"], e.Fingerprint);
        Assert.Null(e.User.Id);
        Assert.False(e.Tags.ContainsKey("account"));
        Assert.Empty(e.Extra);
    }

    [Fact]
    public void AnAlertSendsNoFieldButItsAccount()
    {
        var e = Alerts.Event(Alerts.Text("\U0001F4DD", "Problem report", "review reports", ("account", 2000000123L), ("hunterscore", 4200), ("earlier ban", "2026-01-02 until 2026-02-03"),
            ("reason", "restore failed: 203.0.113.9"), ("reference", "r-1"), ("last new key", "2026-12-13 09:00:00Z"), ("launches", "a1, b2")));

        Assert.Equal("2000000123", e.User.Id);
        Assert.Empty(e.Extra);
    }

    [Theory]
    [InlineData("https://public@sentry.invalid/1", true)]
    [InlineData("https://public@sentry.invalid/", false)]
    [InlineData("https://sentry.invalid/1", false)]
    [InlineData("http://public@sentry.invalid/1", false)]
    [InlineData("ftp://public@sentry.invalid/1", false)]
    [InlineData("sentry.invalid", false)]
    public void TheDsnOfBothAppsIsHttpsWithAKeyAndAProject(string dsn, bool ok)
    {
        if (ok) Assert.Equal(dsn, ErrorReports.CheckDsn("SENTRY_DSN", dsn));
        else
        {
            var message = Assert.Throws<InvalidDataException>(() => ErrorReports.CheckDsn("SENTRY_DSN", dsn)).Message;
            Assert.StartsWith("SENTRY_DSN:", message);
            Assert.DoesNotContain("public@", message);
        }
    }

    [Fact]
    public void ASessionGuardAlertKeepsNoRouteHandleAddressBrowserOrOtherAccount()
    {
        var e = Alerts.Event(Alerts.Text("\U0001F9ED", "One session, two browsers \u2014 session revoked", "review diagnostics 2000000123", ("handle", Alerts.Handle("bob_x")), ("account", 2000000123L),
            ("route", "`GET /user/bob_x/score/`"), ("browsers", "Chrome 144 \u00b7 Windows \u2192 Firefox 133 \u00b7 Windows"), ("address", "203.0.113.9 ZZ AS64500"), ("session age", "3 d 2 h"),
            ("browser", "Firefox 133"), ("other accounts", "2000000124, 2000000125"), ("key", "ecdsa")));

        Assert.Equal("2000000123", e.User.Id);
        Assert.Empty(e.Extra);
    }
}

/// <summary>The error-tracking SDK on the real server: started only with `sentry_dsn`; then a failure and a review alert reach it cleaned, and the game's own crash reports never do.</summary>
[Collection("ProcessState")]  // the SDK is process-wide (SentrySdk)
[Trait("Category", "Integration")]
public class ErrorTrackingTests : StateTestBase
{
    const string Dsn = "https://public@sentry.invalid/1";
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };

    /// <summary>The SDK's transport: the payload of every event it would send, never a network call.</summary>
    sealed class Captured : ITransport
    {
        readonly List<JsonObject> events = [];

        public JsonObject[] Events { get { lock (events) return [.. events]; } }

        public async Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
        {
            foreach (var item in envelope.Items.Where(i => i.TryGetType() == "event"))
            {
                using var bytes = new MemoryStream();
                await item.SerializeAsync(bytes, null, cancellationToken);
                var payload = JsonNode.Parse(Encoding.UTF8.GetString(bytes.ToArray()).Split('\n', 2)[1])!.AsObject();  // the item's header line, then its payload
                lock (events) events.Add(payload);
            }
        }
    }

    static byte[] CrashEnvelope(long account)
    {
        var report = new JsonObject
        {
            ["event_id"] = "e0000001", ["level"] = "fatal", ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["user"] = new JsonObject { ["id"] = account.ToString() },
            ["exception"] = new JsonObject { ["values"] = new JsonArray(new JsonObject { ["type"] = "ACCESS_VIOLATION", ["value"] = "read at 0" }) },
        }.ToJsonString();
        return Encoding.UTF8.GetBytes($$"""{"event_id":"e0000001"}""" + "\n" + $$"""{"type":"event","length":{{Encoding.UTF8.GetByteCount(report)}}}""" + "\n" + report + "\n");
    }

    [Fact]
    public async Task WithoutADsnTheSdkIsNeverStarted()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        await using var server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);

        Assert.Null(server.Services.GetService(typeof(IHub)));
        Assert.False(SentrySdk.IsEnabled);
    }

    [Fact]
    public async Task WithADsnAFailureAndAnAlertAreReportedCleanedAndTheGamesCrashReportIsNot()
    {
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["sentry_dsn"] = Dsn;
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        var player = state.Store.NextServerId();
        state.CreateAccount(player, "player", null);
        var sent = new Captured();
        try
        {
            await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, sentryTransport: sent);
            Assert.True(SentrySdk.IsEnabled);

            var crash = await server.SendAsync("POST", "crash.test", "/api/34/envelope/", [], CrashEnvelope(player));
            Assert.Equal((204, "sink"), (crash.Status, crash.Source));
            using (var con = state.Store.Open())
                Assert.Equal(1L, (long)con.Scalar("SELECT COUNT(*) FROM crash_reports")!);  // kept in the server's database

            File.WriteAllText(Path.Combine(tmp, "misses.jsonl"), "{\"host\": \n");  // a line cut by a crash mid-append: the admin route throws
            using var failing = new HttpRequestMessage(HttpMethod.Get, "http://localhost/admin/misses?token=secret");
            failing.Headers.Add("Cookie", "session=secret");
            failing.Headers.Add("Authorization", "Bearer secret");
            failing.Headers.Add("CF-Connecting-IP", "203.0.113.7");
            failing.Headers.Add("User-Agent", "Mozilla/5.0 (Probe)");
            failing.Headers.Add("Accept-Language", "xx-probe");
            Assert.Equal(HttpStatusCode.InternalServerError, (await server.Http.SendAsync(failing, TestContext.Current.CancellationToken)).StatusCode);  // answered as without the SDK

            // a log entry of an error is the log's alone (the framework's carry what they like, Blazor's failed navigation the page's address)
            server.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tests").LogError(new InvalidOperationException("logged only"), "Location change to {Uri} failed", "https://web.test/profile/bob_x");
            Alerts.Review(cfg, Alerts.Text("\U0001F441", "Held account", null, ("handle", Alerts.Handle("bob_x")), ("account", player), ("action", "sign-in"), ("address", "`203.0.113.9`")));
            // the middleware reports after the reply is written, so the client can be ahead of it
            for (var i = 0; i < 250 && sent.Events.Length < 2; i++)
            {
                await SentrySdk.FlushAsync(TimeSpan.FromSeconds(1));
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            SentrySdk.Close();
        }

        var events = sent.Events;
        var failure = Assert.Single(events, e => e["exception"] is not null);
        Assert.EndsWith("/admin/misses", (string)failure["request"]!["url"]!);
        var alert = Assert.Single(events, e => (string?)e["tags"]?["alert"] == "Held account");
        Assert.Equal(("warning", player.ToString()), ((string?)alert["level"], (string?)alert["user"]?["id"]));
        foreach (var text in events.Select(e => e.ToJsonString()))
            foreach (var leak in new[] { "secret", "203.0.113.7", "203.0.113.9", "bob_x", "ACCESS_VIOLATION", "e0000001", "logged only", "Location change", "Probe", "xx-probe", "sign-in" })
                Assert.DoesNotContain(leak, text);
    }
}
