using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resurgence.Server;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol;
using Sentry.Protocol.Envelopes;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>What an error report may carry (<see cref="ErrorReports.Scrub(SentryEvent)"/>, the BeforeSend of the server and the website) and what a review alert becomes in it.</summary>
public class ErrorReportsTests
{
    static SentryEvent Failure(string? name = null, string? url = null)
    {
        var e = new SentryEvent { TransactionName = name, SentryExceptions = [new SentryException { Type = "System.IO.IOException", Value = "peer 198.51.100.4 reset" }] };
        e.Request.Url = url;
        return e;
    }

    [Fact]
    public void AnEventIsBuiltNewFromAnAllowlistAndNothingTheSdkAddedLeaves()
    {
        var frames = new SentryStackTrace { Frames = [new SentryStackFrame { Function = "Resurgence.Server.Admin.Misses", InApp = true }] };
        var mechanism = new Mechanism { Type = "SentryMiddleware.UnhandledException", Handled = false, Description = "bob@example.com", HelpLink = "https://help.test/bob_x" };
        mechanism.Data["token"] = "secret-token";
        var e = new SentryEvent
        {
            Level = SentryLevel.Error, Release = "abc123", Environment = "production", ServerName = "host-7", Logger = "x",
            SentryExceptions = [new SentryException { Type = "System.IO.IOException", Module = "System.Private.CoreLib", Value = "bob@example.com /profile/bob_x?token=secret-token", Stacktrace = frames, Mechanism = mechanism }],
            SentryThreads = [new SentryThread { Name = "bob's thread" }],
            DebugImages = [new DebugImage { CodeFile = "C:/Users/bob/x.dll" }],
        };
        e.SetTag("task", "stale hunts");
        e.SetTag("route.controller", "Profile");
        e.SetTag("RequestPath", "/profile/bob_x");
        e.SetExtra("note", "bob@example.com");
        e.Contexts["Current Culture"] = new Dictionary<string, string> { ["Name"] = "de-DE" };
        e.Contexts["Current UI Culture"] = new Dictionary<string, string> { ["Name"] = "de-DE" };
        e.Contexts["trace"] = new Dictionary<string, string> { ["trace_id"] = "0123" };
        e.Modules["Some.Library"] = "1.0";
        e.AddBreadcrumb(new Breadcrumb("GET /profile/bob_x", "http"));
        e.Request.Headers["From"] = "bob@example.com";
        e.Request.Headers["baggage"] = "sentry-trace_id=0123,leak=1";
        e.Request.Headers["X-Hub-Signature-256"] = "sha256=abc";
        e.Request.Env["SERVER_NAME"] = "host-7";
        e.Request.Cookies = "hr_session=secret";
        e.Request.QueryString = "token=secret";
        e.Request.Data = """{"password":"secret"}""";

        var clean = ErrorReports.Scrub(e);

        Assert.Equal((SentryLevel.Error, "abc123", "production", "x"), (clean.Level, clean.Release, clean.Environment, clean.Logger));
        var x = Assert.Single(clean.SentryExceptions!);
        Assert.Equal(("System.IO.IOException", "System.Private.CoreLib", null), (x.Type, x.Module, x.Value));
        Assert.Same(frames, x.Stacktrace);
        Assert.Equal(("SentryMiddleware.UnhandledException", false, null, null), (x.Mechanism!.Type, x.Mechanism.Handled, x.Mechanism.Description, x.Mechanism.HelpLink));
        Assert.Empty(x.Mechanism.Data);
        Assert.Equal(("stale hunts", 1), (clean.Tags["task"], clean.Tags.Count));
        Assert.Empty(clean.Extra);
        Assert.Empty(clean.Contexts);
        Assert.Empty(clean.Modules);
        Assert.Empty(clean.Breadcrumbs);
        Assert.Empty(clean.SentryThreads!);
        Assert.Null(clean.DebugImages);
        Assert.Null(clean.ServerName);
        Assert.Empty(clean.Request.Headers);
        Assert.Empty(clean.Request.Env);
        Assert.Equal((null, null, null), (clean.Request.Cookies, clean.Request.QueryString, clean.Request.Data));
    }

    [Fact]
    public void QueryFragmentAndTheClientsAddressNeverSurviveAndEveryAddressInATextIsTakenOut()
    {
        var e = Failure("GET /account/{id}", "https://198.51.100.1/account/7?token=secret#frag");
        e.Message = new SentryMessage { Message = "sign-in from {Address}", Formatted = "sign-in from 198.51.100.4" };
        e.Request.Method = "GET";
        e.SetTag("task", "peer 198.51.100.4");
        e.Fingerprint = ["alert", "from 198.51.100.4"];

        var clean = ErrorReports.Scrub(e);

        Assert.Equal(("GET", "https://<ip>/account/{id}"), (clean.Request.Method, clean.Request.Url));
        Assert.Equal(("sign-in from {Address}", "sign-in from <ip>"), (clean.Message!.Message, clean.Message.Formatted));
        Assert.Equal("peer <ip>", clean.Tags["task"]);
        Assert.Equal(["alert", "from <ip>"], clean.Fingerprint);
    }

    [Fact]
    public void TheUserIsOnlyTheNumericAccountId()
    {
        var account = new SentryEvent { User = new SentryUser { Id = "2000000123", Username = "bob", Email = "bob@example.com", IpAddress = "198.51.100.4" } };
        var install = new SentryEvent { User = new SentryUser { Id = "5d1e7a0c-install-id", Username = "bob" } };

        var (a, i) = (ErrorReports.Scrub(account), ErrorReports.Scrub(install));

        Assert.Equal(("2000000123", null, null, null), (a.User.Id, a.User.Username, a.User.Email, a.User.IpAddress));
        Assert.Equal((null, null), (i.User.Id, i.User.Username));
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
    // a matched endpoint: its template, its parameters by name alone
    [InlineData("https://web.test/user/bob_x/score/", "GET /user/{handle}/score/", "https://web.test/user/{handle}/score/", "GET /user/{handle}/score/")]
    [InlineData("https://web.test/auth/link/0f1e2d3c4b5a", "GET /auth/link/{code}", "https://web.test/auth/link/{code}", "GET /auth/link/{code}")]
    [InlineData("https://web.test/profile/bob_x/trophies", "GET /profile/{Handle}/{Tab}", "https://web.test/profile/{Handle}/{Tab}", "GET /profile/{Handle}/{Tab}")]
    [InlineData("https://web.test/store/item/12", "GET /store/item/{Id:int}", "https://web.test/store/item/{Id}", "GET /store/item/{Id}")]
    [InlineData("https://web.test/admin/misses", "GET /admin/misses", "https://web.test/admin/misses", "GET /admin/misses")]
    // no endpoint matched, or the game hosts' catch-all: the first word of the path at most, never a handle, a code, an address or another word of it
    [InlineData("https://web.test/user/bob_x/score/", null, "https://web.test/user/{path}", null)]
    [InlineData("https://web.test/user/bob_x/score/", "GET /{**path}", "https://web.test/user/{path}", "GET /{**path}")]
    [InlineData("https://web.test/auth/link/0f1e2d3c4b5a", null, "https://web.test/auth/{path}", null)]
    [InlineData("https://web.test/stats", null, "https://web.test/stats", null)]
    [InlineData("https://web.test/", null, "https://web.test/", null)]
    [InlineData("https://web.test", null, "https://web.test", null)]
    [InlineData("https://web.test/bob@example.com", null, "https://web.test/{path}", null)]
    [InlineData("https://web.test/Bob_X/dogs", null, "https://web.test/{path}", null)]
    [InlineData("https://web.test/203.0.113.9", null, "https://web.test/{path}", null)]
    // a name that is not a method and a template is dropped
    [InlineData("https://web.test/stats", "bob@example.com", "https://web.test/stats", null)]
    public void AFailuresAddressAndNameAreTheMatchedTemplateAndNeverAHandleOrASecretOfThePath(string url, string? name, string expectedUrl, string? expectedName)
    {
        var clean = ErrorReports.Scrub(Failure(name, url));

        Assert.Equal((expectedUrl, expectedName), (clean.Request.Url, clean.TransactionName));
    }

    [Fact]
    public void AnAlertAndATasksMessageCarryNoRequestWhateverRequestTheyWereRaisedIn()
    {
        var alert = Alerts.Event(Alerts.Text("\U0001FA7A", "Problem report", null, ("account", 2000000123L), ("trigger", "short")));
        alert.TransactionName = "POST /account/report";
        alert.Request.Method = "POST";
        alert.Request.Url = "https://web.test/account/report";
        alert.Request.Headers["X-Report-Trigger"] = "short";
        alert.Request.Headers["Content-Length"] = "1572864";
        alert.Request.Env["SERVER_NAME"] = "web.test";
        alert.Contexts["Current Culture"] = new Dictionary<string, string> { ["Name"] = "de-DE" };
        alert.SetTag("route.action", "Report");
        alert.SetExtra("x", "y");
        alert.AddBreadcrumb(new Breadcrumb("POST /account/report", "http"));

        var clean = ErrorReports.Scrub(alert);

        Assert.Equal((null, null, null), (clean.TransactionName, clean.Request.Method, clean.Request.Url));
        Assert.Empty(clean.Request.Headers);
        Assert.Empty(clean.Request.Env);
        Assert.Empty(clean.Contexts);
        Assert.Empty(clean.Extra);
        Assert.Empty(clean.Breadcrumbs);
        Assert.Equal(["account", "alert", "alert.emoji"], clean.Tags.Keys.Order());
        Assert.Equal(("Problem report", "2000000123"), (clean.Message!.Message, clean.User.Id));
        Assert.Equal(SentryLevel.Warning, clean.Level);
    }

    [Fact]
    public void NothingIsTracedAndNoLogEntryIsAnEvent()
    {
        var o = new Sentry.AspNetCore.SentryAspNetCoreOptions();
        ErrorReports.Configure(o, "https://public@sentry.invalid/1", null);

        Assert.False(o.AutoRegisterTracing);
        Assert.Equal(0, o.TracesSampleRate);
        Assert.Equal(0, o.TracesSampler!(null!));  // whatever the upstream's own decision: the sampler trumps it
        Assert.Equal(LogLevel.None, o.MinimumEventLevel);
        Assert.False(o.SendClientReports);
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

/// <summary>The SDK's transport: everything it would send, never a network call. <see cref="Whole"/> is each envelope as it goes out, header included; <see cref="Events"/> the payloads of its events.</summary>
sealed class Captured : ITransport
{
    readonly List<(string Whole, string[] Types, JsonObject[] Events)> sent = [];

    public string[] Whole { get { lock (sent) return [.. sent.Select(s => s.Whole)]; } }

    /// <summary>The type of every item of every envelope: only `event` may be in it.</summary>
    public string[] ItemTypes { get { lock (sent) return [.. sent.SelectMany(s => s.Types)]; } }

    public JsonObject[] Events { get { lock (sent) return [.. sent.SelectMany(s => s.Events)]; } }

    public async Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
    {
        using var all = new MemoryStream();
        await envelope.SerializeAsync(all, null, cancellationToken);
        var events = new List<JsonObject>();
        foreach (var item in envelope.Items.Where(i => i.TryGetType() == "event"))
        {
            using var bytes = new MemoryStream();
            await item.SerializeAsync(bytes, null, cancellationToken);
            events.Add(JsonNode.Parse(Encoding.UTF8.GetString(bytes.ToArray()).Split('\n', 2)[1])!.AsObject());  // the item's header line, then its payload
        }
        lock (sent) sent.Add((Encoding.UTF8.GetString(all.ToArray()), [.. envelope.Items.Select(i => i.TryGetType() ?? "")], [.. events]));
    }

    /// <summary>Flush until <paramref name="count"/> events have come (the middleware reports after the reply is written, so a client can be ahead of it).</summary>
    public Task WaitAsync(int count) => WaitAsync(events => events.Length >= count);

    /// <summary>The same until the events that came satisfy <paramref name="done"/>.</summary>
    public async Task WaitAsync(Func<JsonObject[], bool> done)
    {
        for (var i = 0; i < 250 && !done(Events); i++)
        {
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(1));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The first line of an envelope: its header (the event id, the SDK and, where a trace came with the request, its sampling context).</summary>
    public string[] Headers => [.. Whole.Select(w => w.Split('\n', 2)[0])];
}

/// <summary>What the SDK itself makes of an exception, whatever its text says (the real SDK, the real options, a fake transport): only its type and stack leave.</summary>
[Collection("ProcessState")]  // the SDK is process-wide (SentrySdk)
public class ErrorEnvelopeTests
{
    const string Dsn = "https://public@sentry.invalid/1";

    /// <summary>An exception, thrown and caught, whose text, data and inner exception hold a handle, an e-mail address, an address, a token and a code.</summary>
    static Exception Failure()
    {
        try
        {
            try { throw new InvalidOperationException("TypeError at /profile/bob_x?token=tok_abc123 for bob@example.com from 203.0.113.9 via /auth/link/c0de4242") { Data = { ["secret"] = "tok_abc123", ["Sentry:Tag.leak"] = "leaktag", ["Sentry:Extra.leak"] = "leakextra" } }; }
            catch (Exception inner) { throw new AggregateException("circuit of bob_x failed", inner); }
        }
        catch (Exception browserFailure) { return browserFailure; }
        throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public async Task AnExceptionsTextDataAndInnerTextNeverLeaveWhateverTheyHoldAndItsTypeAndStackDo()
    {
        var sent = new Captured();
        var options = new Sentry.AspNetCore.SentryAspNetCoreOptions { Transport = sent };
        ErrorReports.Configure(options, Dsn, null);
        using (SentrySdk.Init(options))
        {
            SentrySdk.CaptureException(Failure());  // a circuit's failure, as ClientAgents reports it
            ErrorReports.Capture(Failure(), "store sales");  // a task's, as the background loops do (the SDK drops the same exception captured twice)
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(5));
        }

        var all = string.Concat(sent.Whole);
        Assert.Equal(2, sent.Events.Length);
        foreach (var leak in new[] { "bob_x", "tok_abc123", "bob@example.com", "203.0.113.9", "c0de4242", "leaktag", "leakextra", "TypeError", "circuit of", "HResult", "\"contexts\"", "Current Culture" })
            Assert.DoesNotContain(leak, all);
        Assert.Contains("System.InvalidOperationException", all);
        Assert.Contains("System.AggregateException", all);
        Assert.Contains(nameof(Failure), all);  // the stack
        Assert.Equal("store sales", Assert.Single(sent.Events, e => e["tags"] is not null)["tags"]!["task"]!.ToString());
        Assert.All(sent.ItemTypes, t => Assert.Equal("event", t));
    }
}

/// <summary>The error-tracking SDK on the real server: started only with `sentry_dsn`; then a failure and a review alert reach it cleaned, and the game's own crash reports never do.</summary>
[Collection("ProcessState")]  // the SDK is process-wide (SentrySdk)
[Trait("Category", "Integration")]
public class ErrorTrackingTests : StateTestBase
{
    const string Dsn = "https://public@sentry.invalid/1";
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };

    // a request that comes with a trace somebody else sampled, and the headers that name a person, a browser or a service
    const string TraceId = "0123456789abcdef0123456789abcdef";
    static readonly (string, string)[] Incoming =
    [
        ("sentry-trace", $"{TraceId}-0123456789abcdef-1"), ("baggage", $"sentry-trace_id={TraceId},sentry-sampled=true,sentry-environment=leakenv,leak=bagvalue"),
        ("From", "probe@example.com"), ("X-Hub-Signature-256", "sigvalue"), ("User-Agent", "Mozilla/5.0 (Probe)"), ("Accept-Language", "xx-probe"),
        ("Authorization", "Bearer secret"), ("CF-Connecting-IP", "203.0.113.7"),
    ];

    static byte[] CrashEnvelope(long account)
    {
        var report = new JsonObject
        {
            ["event_id"] = "e0000001", ["level"] = "fatal", ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["user"] = new JsonObject { ["id"] = account.ToString() },
            ["exception"] = new JsonObject { ["values"] = new JsonArray(new JsonObject { ["type"] = "ACCESS_VIOLATION", ["value"] = "read at 0" }) },
        }.ToJsonString();
        return Encoding.UTF8.GetBytes($$"""{"event_id":"e0000001"}""" + "\n" + $$"""{"type":"event","length":{{Encoding.UTF8.GetByteCount(report)}}}""" + "\n" + report + "\n");
    }

    static byte[] Zip()
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(zip.CreateEntry("system.txt").Open()))
            w.Write("Windows, a graphics card");
        return ms.ToArray();
    }

    /// <summary>Nothing of the envelopes may name what the requests carried: no header, no trace, no sampling context in an envelope's header, no transaction.</summary>
    static void AssertNothingLeft(Captured sent, params string[] leaks)
    {
        Assert.All(sent.ItemTypes, t => Assert.Equal("event", t));
        Assert.All(sent.Headers, h => Assert.DoesNotContain("trace", h));
        foreach (var whole in sent.Whole)
            foreach (var leak in new[] { TraceId, "leakenv", "bagvalue", "baggage", "sentry-trace", "probe@example.com", "sigvalue", "Probe", "xx-probe", "Bearer", "secret", "203.0.113.7", "\"contexts\"", "Current Culture", "\"headers\"" }.Concat(leaks))
                Assert.DoesNotContain(leak, whole);
    }

    [Fact]
    public async Task APictureReadThatIsRefusedIsNotReportedAndNotKeptByAnyCache()
    {
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["sentry_dsn"] = Dsn;
        cfg["photo_store"] = JsonValue.Create(FakeR2.Config);
        var bucket = new FakeR2 { Fault = _ => FakeR2.Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable") };
        var r2 = new R2PhotoStore(FakeR2.Config, new HttpClient(bucket), PhotoReadLimits.Default with { BreakerFailures = 1 }, log: _ => { }) { Backoff = TimeSpan.Zero };
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = r2 };
        var sent = new Captured();
        try
        {
            await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, sentryTransport: sent);
            state.CreateAccount(8, "second");
            using var con = state.Store.Open(8);
            var id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, ts) VALUES ($a, 1, 2, 1)");
            var file = state.PhotoName(8, id, "2");
            con.Exec("UPDATE photos SET file = ? WHERE account_id = $a AND id = ?", file, id);
            var link = $"http://gameserver.test/photos/8/{file}";

            using var failed = await server.Http.GetAsync(link, TestContext.Current.CancellationToken);  // asked the bucket, and opened the breaker
            using var refused = await server.Http.GetAsync(link, TestContext.Current.CancellationToken);
            Assert.Equal((HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError), (failed.StatusCode, refused.StatusCode));
            Assert.True(refused.Headers.CacheControl?.NoStore);
            // the website's own picture route refuses the same way
            using var web = await server.Http.GetAsync("http://web.test/photos/8/avatar.jpg", TestContext.Current.CancellationToken);
            Assert.Equal((HttpStatusCode.InternalServerError, true), (web.StatusCode, web.Headers.CacheControl?.NoStore));
            await sent.WaitAsync(1);
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            SentrySdk.Close();
        }

        Assert.Single(sent.Events, e => e["exception"] is not null && e["request"]?["url"] is not null);  // the failed read's alone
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
    public async Task APictureReadThatFailsIsSentNotToBeStoredAndStillReported()
    {
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["sentry_dsn"] = Dsn;
        var store = new PhotoServingTests.CountingStore { Fail = true };
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false) { Photos = store };
        state.CreateAccount(8, "owner");
        var sent = new Captured();
        static bool Failure(JsonObject e) => e["exception"] is not null && ((string?)e["request"]?["url"])?.EndsWith("/photos/8/avatar.jpg") == true;
        try
        {
            await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, sentryTransport: sent);
            using var reply = await server.Http.GetAsync("http://web.test/photos/8/avatar.jpg", TestContext.Current.CancellationToken);
            Assert.Equal((HttpStatusCode.InternalServerError, true), (reply.StatusCode, reply.Headers.CacheControl?.NoStore));
            await sent.WaitAsync(events => events.Any(Failure));
        }
        finally
        {
            SentrySdk.Close();
        }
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
        // the SDK is process-wide: another test's unobserved task failure is an event too, without an address
        static bool Failure(JsonObject e) => e["exception"] is not null && e["request"]?["url"] is not null;
        static bool Alert(JsonObject e) => (string?)e["tags"]?["alert"] == "Held account";
        try
        {
            await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, sentryTransport: sent);
            Assert.True(SentrySdk.IsEnabled);

            var crash = await server.SendAsync("POST", "crash.test", "/api/34/envelope/", [], CrashEnvelope(player));
            Assert.Equal((204, "sink"), (crash.Status, crash.Source));
            using (var con = state.Store.Open())
                Assert.Equal(1L, (long)con.Scalar("SELECT COUNT(*) FROM crash_reports")!);  // kept in the server's database

            // a request that succeeds, with a trace somebody else sampled: no transaction (the SDK would send it with the request's address and headers, past the event's cleaning)
            using var traced = new HttpRequestMessage(HttpMethod.Get, "http://localhost/stats/game?token=secret");
            foreach (var (name, value) in Incoming) traced.Headers.TryAddWithoutValidation(name, value);
            await server.Http.SendAsync(traced, TestContext.Current.CancellationToken);

            File.WriteAllText(Path.Combine(tmp, "misses.jsonl"), "{\"host\": \n");  // a line cut by a crash mid-append: the admin route throws
            using var failing = new HttpRequestMessage(HttpMethod.Get, "http://localhost/admin/misses?token=secret");
            failing.Headers.Add("Cookie", "session=secret");
            foreach (var (name, value) in Incoming) failing.Headers.TryAddWithoutValidation(name, value);
            Assert.Equal(HttpStatusCode.InternalServerError, (await server.Http.SendAsync(failing, TestContext.Current.CancellationToken)).StatusCode);  // answered as without the SDK

            // a log entry of an error is the log's alone (the framework's carry what they like, Blazor's failed navigation the page's address)
            server.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tests").LogError(new InvalidOperationException("logged only"), "Location change to {Uri} failed", "https://web.test/profile/bob_x");
            Alerts.Review(cfg, Alerts.Text("\U0001F441", "Held account", null, ("handle", Alerts.Handle("bob_x")), ("account", player), ("action", "sign-in"), ("address", "`203.0.113.9`")));
            await sent.WaitAsync(events => events.Any(Failure) && events.Any(Alert));
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            SentrySdk.Close();
        }

        var events = sent.Events;
        var failure = Assert.Single(events, Failure);
        Assert.EndsWith("/admin/misses", (string)failure["request"]!["url"]!);
        Assert.Null(failure["request"]!["headers"]);
        Assert.Null(failure["exception"]!["values"]![0]!["value"]);  // the exception's text never leaves
        var alert = Assert.Single(events, Alert);
        Assert.Equal(("warning", player.ToString()), ((string?)alert["level"], (string?)alert["user"]?["id"]));
        AssertNothingLeft(sent, "203.0.113.9", "bob_x", "ACCESS_VIOLATION", "e0000001", "logged only", "Location change", "sign-in");
    }

    [Fact]
    public async Task AnAlertRaisedWhileAnsweringARealRequestCarriesNothingOfThatRequest()
    {
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["sentry_dsn"] = Dsn;
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        var player = state.Store.NextServerId();
        state.CreateAccount(player, "player", null);
        var cookie = state.Store.CreateWebSession(player, TimeSpan.FromDays(1));
        var sent = new Captured();
        // the SDK is process-wide: a failed task nobody looked at, of any test before this one, is an event too, whenever the garbage collector finds it
        static bool Stray(JsonObject e) => e["exception"]?["values"]?.AsArray().Any(x => (string?)x!["mechanism"]?["type"] == "UnobservedTaskException") == true;
        try
        {
            await using var server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, sentryTransport: sent);
            List<(string, string)> headers = [("Content-Type", "application/zip"), ("X-Report-Trigger", "short"), ("X-Requested-With", "launcher"), ("Cookie", "hr_session=" + cookie), .. Incoming[..4]];  // not the browser: a new browser on a session is the session guard's alert
            var reply = await server.SendAsync("POST", "web.test", "/account/report", headers, Zip());  // raises the Problem report alert inside the request
            Assert.Equal(200, reply.Status);
            await sent.WaitAsync(events => events.Any(e => !Stray(e)));
            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            SentrySdk.Close();
        }

        var alert = Assert.Single(sent.Events, e => !Stray(e));
        Assert.Equal(("warning", "Problem report", player.ToString()), ((string?)alert["level"], (string?)alert["tags"]!["alert"], (string?)alert["user"]!["id"]));
        Assert.Null(alert["request"]);
        Assert.Null(alert["transaction"]);
        Assert.Null(alert["contexts"]);
        AssertNothingLeft(sent, "/account/report", "X-Report-Trigger", "Content-Length", "launcher", "web.test", "hr_session", "short");
    }
}
