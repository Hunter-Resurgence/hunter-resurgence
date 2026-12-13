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
    public void AHeaderThatCarriesTheSessionACredentialOrTheClientsAddressIsDropped(string name)
    {
        var e = new SentryEvent();
        e.Request.Headers[name] = "secret";
        e.Request.Headers["User-Agent"] = "Mozilla/5.0";

        ErrorReports.Scrub(e);

        Assert.Equal("User-Agent", Assert.Single(e.Request.Headers.Keys));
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
    public void ATransactionsNameAndAddressNeverHoldAHandle()
    {
        var t = new SentryTransaction("GET /user/bob_x/score/", "http.server");
        t.Request.Url = "https://198.51.100.1/user/bob_x/score/?token=secret";

        ErrorReports.Scrub(t);

        Assert.Equal(("GET /user/{handle}/score/", "https://<ip>/user/{handle}/score/"), (t.Name, t.Request.Url));
    }

    [Fact]
    public void TheSignInLinkIsNeverTracedAndNoLogEntryIsAnEvent()
    {
        var traced = new Sentry.AspNetCore.SentryAspNetCoreOptions();
        var untraced = new Sentry.AspNetCore.SentryAspNetCoreOptions();
        ErrorReports.Configure(traced, "https://public@sentry.invalid/1", null, 0.5);
        ErrorReports.Configure(untraced, "https://public@sentry.invalid/1", null, 0);
        // the key the SDK's ASP.NET Core integration gives the request's path under (SamplingExtensions.TryGetHttpPath)
        double? Sample(string path) => traced.TracesSampler!(new TransactionSamplingContext(new TransactionContext("GET", "http.server"), new Dictionary<string, object?> { ["__HttpPath"] = path }));

        Assert.Equal<(double?, double?, double?)>((0, 0, null), (Sample("/auth/link/0f1e2d3c4b5a"), Sample("/auth/link"), Sample("/user/bob_x/score/")));  // null: the rate
        Assert.Equal<(double?, double?)>((0.5, null), (traced.TracesSampleRate, untraced.TracesSampleRate));
        Assert.Null(untraced.TracesSampler);
        Assert.Equal(LogLevel.None, traced.MinimumEventLevel);
    }

    [Fact]
    public void AnAlertIsAWarningOfItsKindForItsAccountWithoutItsHandleOrAddress()
    {
        var e = Alerts.Event(Alerts.Text("\U0001F441", "Held account", null, ("handle", Alerts.Handle("bob_x")), ("account", 2000000123L), ("action", "sign-in"),
            ("time", "2026-12-13 10:00:00Z"), ("address", "`203.0.113.9`")));

        Assert.Equal((SentryLevel.Warning, "Held account"), (e.Level, e.Message?.Message));
        Assert.Equal(["alert", "Held account"], e.Fingerprint);
        Assert.Equal(("Held account", "\U0001F441", "2000000123"), (e.Tags["alert"], e.Tags["alert.emoji"], e.Tags["account"]));
        Assert.Equal("2000000123", e.User.Id);
        Assert.Equal(["action", "time"], e.Extra.Keys.Order());
    }

    [Fact]
    public void ABannedSignInAlertKeepsNoSteamIdAndAnAddressInAnotherFieldIsTakenOut()
    {
        const string steamId = "76561190000000001";
        var e = Alerts.Event(Alerts.Text("\U0001F6AB", "Banned Steam id tried to sign in", null, ("steam id", $"`{steamId}`"), ("steam", Alerts.Steam(steamId)), ("account", null),
            ("route", "web"), ("note", "from 198.51.100.4")));

        Assert.Equal(["alert", "Banned Steam id tried to sign in"], e.Fingerprint);
        Assert.Null(e.User.Id);
        Assert.False(e.Tags.ContainsKey("account"));
        Assert.Equal(["note"], e.Extra.Keys.Order());
        Assert.Equal("from <ip>", e.Extra["note"]);
    }

    [Fact]
    public void ASessionGuardAlertKeepsNoRouteHandleOrAddress()
    {
        var e = Alerts.Event(Alerts.Text("\U0001F9ED", "One session, two browsers \u2014 session revoked", "review diagnostics 2000000123", ("handle", Alerts.Handle("bob_x")), ("account", 2000000123L),
            ("route", "`GET /user/bob_x/score/`"), ("browsers", "Chrome 144 \u00b7 Windows \u2192 Firefox 133 \u00b7 Windows"), ("address", "203.0.113.9 ZZ AS64500"), ("session age", "3 d 2 h")));

        Assert.Equal("2000000123", e.User.Id);
        Assert.Equal(["browsers", "run", "session age"], e.Extra.Keys.Order());
        Assert.DoesNotContain(e.Extra.Values, v => v?.ToString()?.Contains("bob_x", StringComparison.Ordinal) == true);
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
            foreach (var leak in new[] { "secret", "203.0.113.7", "203.0.113.9", "bob_x", "ACCESS_VIOLATION", "e0000001", "logged only", "Location change" })
                Assert.DoesNotContain(leak, text);
    }
}
