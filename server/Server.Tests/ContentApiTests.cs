using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The content packages (docs/server.md#content-packages): the operator's files as they lie in <c>content/</c>, and nothing else of the data folder; who gets them with `content_sign_in`, and the daily counts.</summary>
[Trait("Category", "Integration")]
public class ContentApiTests : IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));

    readonly string tmp = Directory.CreateTempSubdirectory("contentapi").FullName;
    string Folder => Path.Combine(tmp, "content");
    State state = null!;
    Replay.Game game = null!;
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        game = new Replay.Game((JsonObject)Cfg.DeepClone(), state, tmp);
        server = await Loopback.StartAsync(game, tmp);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        DeleteDir(tmp);
    }

    Task<HttpResponseMessage> Get(string path, string host = "web.test", string? session = null, RangeHeaderValue? range = null, DateTimeOffset? ifRange = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}{path}");
        if (session is not null) request.Headers.Add("Cookie", $"{SignIn.SessionCookie}={session}");
        request.Headers.Range = range;
        if (ifRange is { } since) request.Headers.IfRange = new(since);
        return server.Http.SendAsync(request);
    }

    void Publish()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, ContentApi.ListFile), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(Folder, ContentApi.SignatureFile), [4, 5]);
        File.WriteAllBytes(Path.Combine(Folder, "pack_v1.arc"), [6, 7, 8, 9]);
    }

    void SignInRequired(bool on) => game.Cfg = new JsonObject(game.Cfg.Where(kv => kv.Key != "content_sign_in").Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone()))) { ["content_sign_in"] = on };

    /// <summary>A website session of a new account of the Steam id ending <paramref name="n"/>.</summary>
    string Session(int n, TimeSpan? lifetime = null)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, "player" + n, Steam(n));
        return state.Store.CreateWebSession(id, lifetime ?? TimeSpan.FromDays(1), "web");
    }

    static string Steam(int n) => (76561190000000100 + n).ToString();

    /// <summary>Status, every header but the date, and the body.</summary>
    static async Task<string> Whole(HttpResponseMessage r, bool cacheControl = true) =>
        $"{(int)r.StatusCode}\n" + string.Join("\n", r.Headers.Concat(r.Content.Headers).Where(h => h.Key != "Date" && (cacheControl || h.Key != "Cache-Control")).Select(h => $"{h.Key}: {string.Join(", ", h.Value)}").Order())
        + "\n" + Convert.ToHexString(await r.Content.ReadAsByteArrayAsync());

    /// <summary>One request of each kind: the three routes, a range, ranges under `If-Range` and names that are not there.</summary>
    static readonly (string Path, RangeHeaderValue? Range, DateTimeOffset? IfRange)[] Requests =
    [
        ("/content/list", null, null), ("/content/list.sig", null, null), ("/content/files/pack_v1.arc", null, null), ("/content/files/pack_v1.arc", new(1, 2), null),
        ("/content/files/pack_v1.arc", new(1, 2), new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)), ("/content/files/pack_v1.arc", new(9, null), null),
        ("/content/files/missing.arc", null, null), ("/content/files/pack_v1.exe", null, null),
    ];

    async Task<List<string>> Answers(string? session, bool cacheControl = true)
    {
        var answers = new List<string>();
        foreach (var (path, range, ifRange) in Requests)
            using (var r = await Get(path, session: session, range: range, ifRange: ifRange))
                answers.Add(await Whole(r, cacheControl));
        return answers;
    }

    [Fact]
    public async Task TheListItsSignatureAndTheFilesAreServedAsTheyLieAndNothingElseIs()
    {
        Publish();
        File.WriteAllText(Path.Combine(tmp, "secret.arc"), "outside the folder");

        using var l = await Get("/content/list");
        Assert.Equal([1, 2, 3], await l.Content.ReadAsByteArrayAsync());
        Assert.Equal("no-cache", l.Headers.CacheControl?.ToString());
        Assert.Equal([4, 5], await (await Get("/content/list.sig")).Content.ReadAsByteArrayAsync());
        Assert.Equal([6, 7, 8, 9], await (await Get("/content/files/pack_v1.arc")).Content.ReadAsByteArrayAsync());

        foreach (var path in new[] { "/content/files/list.json", "/content/files/list.sig", "/content/files/missing.arc", "/content/files/..%2Fsecret.arc", "/content/files/pack_v1.exe", "/content/files/pack_v1.arc%0A", "/content/files/pack_v1.ARC" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get(path)).StatusCode);
    }

    [Fact]
    public async Task ABlockListIsServedWithRangesAndNoNameReachesAnotherFolder()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "sub"));
        File.WriteAllBytes(Path.Combine(Folder, "pack_v1.blocks"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(Folder, "sub", "pack_v1.blocks"), "below the folder");
        File.WriteAllText(Path.Combine(tmp, "secret.blocks"), "outside the folder");

        using var whole = await Get("/content/files/pack_v1.blocks");
        Assert.Equal([1, 2, 3, 4], await whole.Content.ReadAsByteArrayAsync());
        using var part = await Get("/content/files/pack_v1.blocks", range: new(1, 2));
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("bytes 1-2/4", part.Content.Headers.ContentRange?.ToString());
        Assert.Equal([2, 3], await part.Content.ReadAsByteArrayAsync());

        foreach (var name in new[] { "..%2Fsecret.blocks", "..%5Csecret.blocks", "sub%2Fpack_v1.blocks", "sub%5Cpack_v1.blocks", "sub/pack_v1.blocks", "pack_v1.tab.blocks", ".blocks", "pack_v1.BLOCKS" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get($"/content/files/{name}")).StatusCode);
    }

    [Fact]
    public async Task WithoutAListTheAnswerIs404AndOnlyTheWebsitesHostAnswers()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/content/list")).StatusCode);
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(Path.Combine(Folder, ContentApi.ListFile), [1]);
        Assert.Equal(HttpStatusCode.OK, (await Get("/content/list")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await Get("/content/list", "other.test")).StatusCode);
    }

    [Fact]
    public async Task WithoutTheSettingEveryCookieGetsTheAnswersOfNone()
    {
        Publish();
        var (valid, expired, banned, held) = (Session(1), Session(2, TimeSpan.FromSeconds(-1)), Session(3), Session(4));
        state.Store.Ban(Steam(3), "test", 0);
        state.Store.HoldAccount(Steam(4), "test");

        var anyone = await Answers(null);
        Assert.StartsWith("200\n", anyone[0]);
        Assert.Contains("Cache-Control: no-cache", anyone[0]);
        Assert.StartsWith("206\n", anyone[3]);
        Assert.StartsWith("404\n", anyone[6]);
        Assert.DoesNotContain("Cache-Control", anyone[6]);
        foreach (var session in new[] { "wrong", expired, valid, banned, held })
            Assert.Equal(anyone, await Answers(session));
    }

    [Fact]
    public async Task WithTheSettingOnlyASignedInPlayerGetsTheFiles()
    {
        Publish();
        var (valid, expired, banned, held) = (Session(1), Session(2, TimeSpan.FromSeconds(-1)), Session(3), Session(4));
        state.Store.Ban(Steam(3), "test", 0);
        state.Store.HoldAccount(Steam(4), "test");
        var locked = Session(5);
        state.Store.LockSteam(Steam(5), "test", 0);
        var open = await Answers(null, cacheControl: false);
        SignInRequired(true);

        foreach (var (session, status, error) in new[] { (null, 401, "signed_out"), ("wrong", 401, "signed_out"), (expired, 401, "signed_out"), (locked, 401, "signed_out"), (banned, 403, "banned") })
            foreach (var (path, range, ifRange) in Requests)
            {
                using var r = await Get(path, session: session, range: range, ifRange: ifRange);
                Assert.Equal(status, (int)r.StatusCode);
                Assert.Equal($$"""{"error":"{{error}}"}""", await r.Content.ReadAsStringAsync());
                Assert.True(r.Headers.CacheControl is { Private: true, NoStore: true, NoCache: false });
                Assert.Null(r.Content.Headers.LastModified);
            }

        // signed in: what anyone got before, byte for byte and header for header but for the cache rule; a hold shows nowhere
        foreach (var session in new[] { valid, held })
        {
            Assert.Equal(open, await Answers(session, cacheControl: false));
            foreach (var (path, range, ifRange) in Requests)
            {
                using var r = await Get(path, session: session, range: range, ifRange: ifRange);
                Assert.Equal("no-store, private", r.Headers.CacheControl?.ToString());
            }
        }
        using var whole = await Get("/content/files/pack_v1.arc", session: valid);
        using var resumed = await Get("/content/files/pack_v1.arc", session: valid, range: new(2, null), ifRange: whole.Content.Headers.LastModified);
        Assert.Equal(HttpStatusCode.PartialContent, resumed.StatusCode);
        Assert.Equal([8, 9], await resumed.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task ALaunchersSessionGetsTheFilesAndHeadGetsNone()
    {
        Publish();
        var id = state.Store.NextServerId();
        state.CreateAccount(id, "launched", Steam(6));
        string Launched() => state.Store.CreateWebSession(id, TimeSpan.FromDays(1), "app", launcher: true);
        var (launcher, other) = (Launched(), Launched());
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? session, bool agent = true)
        {
            using var request = new HttpRequestMessage(method, $"http://web.test{path}");
            if (agent) request.Headers.Add("User-Agent", "HunterResurgence-Launcher/0.68.0");
            if (session is not null) request.Headers.Add("Cookie", $"{SignIn.SessionCookie}={session}");
            return await server.Http.SendAsync(request);
        }

        foreach (var on in new[] { false, true })
        {
            SignInRequired(on);
            foreach (var path in new[] { "/content/list", "/content/list.sig", "/content/files/pack_v1.arc" })
            {
                using var get = await Send(HttpMethod.Get, path, launcher);
                Assert.Equal(HttpStatusCode.OK, get.StatusCode);
                foreach (var session in new[] { null, launcher })
                {
                    using var head = await Send(HttpMethod.Head, path, session);
                    Assert.Equal(HttpStatusCode.NotFound, head.StatusCode);
                    Assert.Null(head.Content.Headers.LastModified);
                }
            }
        }

        // without the launcher's User-Agent the guard ends the session, and the request is one without a cookie
        using var ended = await Send(HttpMethod.Get, "/content/list", other, agent: false);
        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        Assert.Equal("no-store, private", ended.Headers.CacheControl?.ToString());
        Assert.Contains(ended.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SignIn.SessionCookie + "=;"));
        Assert.Null(state.Store.FindWebSession(other));
    }

    [Fact]
    public async Task TheSessionGuardAlsoCoversTheRoutesWhileTheSettingIsOn()
    {
        Publish();
        state.Guard.Config = new(state.Guard.Config.Modes, [System.Net.IPNetwork.Parse("10.0.0.0/8")]);
        string[] paths = ["/content/list", "/content/list.sig", "/content/files/pack_v1.arc"];
        for (var i = 0; i < paths.Length; i++)
        {
            var session = Session(10 + i);
            SignInRequired(false);
            using (var off = await Get(paths[i], session: session))
            {
                Assert.Equal(HttpStatusCode.OK, off.StatusCode);
                Assert.False(off.Headers.Contains("Set-Cookie"));
            }
            Assert.NotNull(state.Store.FindWebSession(session));
            SignInRequired(true);
            using var on = await Get(paths[i], session: session);
            Assert.Equal(HttpStatusCode.Unauthorized, on.StatusCode);
            Assert.True(on.Headers.CacheControl?.NoStore);
            Assert.Null(state.Store.FindWebSession(session));
        }
    }

    [Fact]
    public async Task TheSettingIsReadAgainWhileTheServerRuns()
    {
        Publish();
        var file = Path.Combine(tmp, "settings.json");
        List<string> log = [];
        var watch = new GmBonusWatch(state, file, null, game) { Log = log.Add };
        var edits = 0;
        async Task<HttpStatusCode> After(string json)
        {
            File.WriteAllText(file, SettingsJson(json));
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));  // the watch tells a change by the time
            watch.Check();
            using var r = await Get("/content/list");
            return r.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await After("{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, await After("""{"content_sign_in": true}"""));
        Assert.Equal($"content_sign_in: changed, read from {file}", log[^1]);
        Assert.Equal(HttpStatusCode.Unauthorized, await After("""{"content_sign_in": "yes"}"""));  // a wrong file changes nothing
        Assert.Contains("content_sign_in: true or false", log[^1]);
        Assert.Equal(HttpStatusCode.OK, await After("""{"content_sign_in": false}"""));
    }

    [Fact]
    public async Task ReadsAreCountedPerDayAndSessionAndADownloadInRangesOnce()
    {
        Publish();
        const long Day = 20_000;
        var now = Day * 86400.0 - 1;  // the last second of the day before
        state.Clock = () => now;
        var (valid, banned) = (Session(1), Session(3));
        state.Store.Ban(Steam(3), "test", 0);
        var counts = server.Services.GetRequiredService<ContentCounts>();
        async Task Read(string path, string? session = null, RangeHeaderValue? range = null) { using var r = await Get(path, session: session, range: range); }

        await Read("/content/list", valid);
        now += 1;
        await Read("/content/list");
        await Read("/content/list", "wrong");
        await Read("/content/list.sig", valid);  // goes with the list: not counted
        await Read("/content/files/pack_v1.arc", valid, new(0, 1));
        await Read("/content/files/pack_v1.arc", valid, new(2, 3));
        await Read("/content/files/pack_v1.arc", valid, new(null, 2));  // the file's end
        await Read("/content/files/missing.arc", valid);
        counts.Write();
        SignInRequired(true);
        await Read("/content/files/pack_v1.arc");  // refused requests are counted too
        await Read("/content/files/pack_v1.arc", banned);
        await Read("/content/files/pack_v1.arc", valid);
        counts.Write();

        Assert.Equal(
        [
            new ContentDay("2024-10-04", new(0, 1, 1), new(2, 1, 1)),
            new ContentDay("2024-10-03", new(1, 0, 0), new(0, 0, 0)),
        ], ContentCounts.Days(state.Store));

        now = (Day - 1 + ContentCounts.KeepDays) * 86400.0;  // the first day is KeepDays old
        await Read("/content/list", valid);
        counts.Write();
        Assert.Equal(["2025-01-01", "2024-10-04"], ContentCounts.Days(state.Store).Select(d => d.Day));
    }

    [Fact]
    public async Task WhatWasCountedIsWrittenWhenTheServerStops()
    {
        Publish();
        using (await Get("/content/list")) { }
        await server.DisposeAsync();
        Assert.Equal(new ContentSessions(0, 0, 1), Assert.Single(ContentCounts.Days(state.Store)).Lists);
        server = await Loopback.StartAsync(game, tmp);  // for DisposeAsync
    }
}
