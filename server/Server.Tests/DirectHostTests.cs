using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The game's web host under the project's own name (`game_direct_host`): routed as `game_web_host`, every reply naming the direct host (docs/server.md#the-game-without-the-player-kit). Through the real HTTP pipeline.</summary>
public class DirectHostTests : StateTestBase, IAsyncLifetime
{
    const string Canonical = "www.game.test", Direct = "play.site.test";  // a canonical name a proxy's header may carry (no `_`)
    const long Account = Store.FirstServerId;
    const long Avatar = 1000000;
    static readonly byte[] Picture = [0x89, (byte)'P', (byte)'N', (byte)'G', 0, .. Encoding.ASCII.GetBytes("https://" + Canonical + " " + Canonical), 0, 0xff];
    // the canonical host in every written form: after https:// and http://, protocol-relative, JSON-escaped, URL-encoded, bare; then longer names that hold it, which stay as they are
    const string Forms = "https://" + Canonical + "/a http://" + Canonical + "/b //" + Canonical + "/c https:\\/\\/" + Canonical + "\\/d http:\\/\\/" + Canonical + "\\/e "
                         + "https%3A%2F%2F" + Canonical + "%2Ff http%3A%2F%2F" + Canonical + "%2Fg " + Canonical + " " + Longer;
    const string Longer = "https://xwww.game.test/ https://cdn.www.game.test/ https://www.game.test.evil.test/ https://www.game.testing.com/";
    static readonly string[] LongerNames = ["cdn.www.game.test", "xwww.game.test", "www.game.test.evil.test", "www.game.testing.com"];
    static readonly byte[] JsonText = Encoding.ASCII.GetBytes("{\"url\": \"https://" + Canonical + "/x\", \"esc\": \"https:\\/\\/" + Canonical + "\\/y\"}");
    static readonly byte[] RawText = Encoding.ASCII.GetBytes("raw https://" + Canonical + "/z");

    readonly JsonObject cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    Loopback server = null!;
    Replay.Game game = null!;

    public async ValueTask InitializeAsync()
    {
        var connect = CONNECT;
        connect["account"]!["avatar_url"] = $"https://{Canonical}/media/avatar/256/{Avatar}.png";
        connect["config"] = new JsonObject { ["domains"] = new JsonObject { ["web"] = $"https://{Canonical}", ["subdomains"] = new JsonObject { ["avatar"] = $"https://{Canonical}/media/avatar/" } } };
        state = new State(Db, Py.DumpBytes(connect), $"https://{Canonical}", $"https://{Canonical}/icon.png", APP, LOCALE, TEXTURES, offline: false,
            avatars: (JsonArray)JsonNode.Parse($$"""[{"id": {{Avatar}}, "url": "https://{{Canonical}}/media/avatar/256/{{Avatar}}.png", "gender": "m"}]""")!);
        state.CreateAccount(Account, "tester");
        state.Store.SetAvatar(Account, $"https://{Canonical}/photos/{Account}/avatar.jpg", null);  // an imported avatar's stored link
        using (var con = state.Store.Open(Account))
        {
            con.Begin();
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "51", O("""{"id": 51, "trophy_id": 1756, "name": "Halloween 2026 Run", "image": "https://www.test/content/trophies/halloween_2026_mission.png", "hidden": false, "ts": 1666000000}"""));
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "52", O($$"""{"id": 52, "trophy_id": 7, "name": "Stored", "image": "https://{{Canonical}}/content/trophies/stored.png", "hidden": false, "ts": 1666000000}"""));  // a stored picture link
            con.Commit();
        }
        var mirror = Path.Combine(tmp, "mirror", Canonical);
        void Mirror(string path, byte[] body)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(mirror, path))!);
            File.WriteAllBytes(Path.Combine(mirror, path), body);
        }
        Mirror("client/index.html", Encoding.ASCII.GetBytes($"<html><head><link rel=\"manifest\" href=\"/manifest.webmanifest\"></head><body><script>var x=\"{Forms}\";</script></body></html>"));
        Mirror("static/app/1.0/client.js", Encoding.ASCII.GetBytes($"var x=\"{Forms}\";"));
        Mirror("manifest.webmanifest", Encoding.ASCII.GetBytes($"{{\"start_url\": \"https://{Canonical}/client\"}}"));
        Mirror("dist/main.js", Encoding.ASCII.GetBytes(LodgeEditor));
        Mirror("content/pictures/deer.png", Picture);
        Mirror("content/hosts.txt", Encoding.ASCII.GetBytes("see api.game.test, game.test and http://map.test/x; Domain=.game.test; connect-src https://*.game.test"));  // only check-hosts reads these
        Mirror("content/notes.zzz", Encoding.ASCII.GetBytes("https://" + Canonical + "/n"));  // an unknown extension: served as application/octet-stream, so not rewritten
        Directory.CreateDirectory(Path.Combine(tmp, "mirror", "gameserver.test"));
        File.WriteAllText(Path.Combine(tmp, "mirror", "gameserver.test", "upload.json"), "{\"next\": \"https://api2.game.test/\"}");  // the path mapping's own host
        Directory.CreateDirectory(Path.Combine(tmp, "images"));
        File.WriteAllBytes(Path.Combine(tmp, "images", $"avatar-{Avatar}.png"), Picture);
        cfg["images_dir"] = Path.Combine(tmp, "images");
        cfg["install_dir"] = Path.Combine(tmp, "install");  // no archives: the mirror answers
        cfg["game_web_host"] = Canonical;
        cfg["game_direct_host"] = Direct;
        Mirror("content/page.json", JsonText);
        Mirror("content/raw.bin", RawText);  // a binary type: served as it is
        game = new Replay.Game(cfg, state, Path.Combine(tmp, "mirror"));
        server = await Loopback.StartAsync(game, tmp, trustedProxies: [IPNetwork.Parse("127.0.0.1/32")]);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>A reply as written; Robots: the values of its `X-Robots-Tag` and NoTransform: whether its `Cache-Control` has `no-transform` (HTML replies of the direct host only), both kept apart from the headers so the comparisons leave them out.</summary>
    sealed record Got(int Status, List<(string Name, string Value)> Headers, byte[] Body, string[] Robots, bool NoTransform)
    {
        public bool Binary => Headers.Any(h => h.Name == "Content-Type" && (h.Value.StartsWith("image/", StringComparison.Ordinal) || h.Value == "application/octet-stream"));
        public string Text => Encoding.Latin1.GetString(Body);
        /// <summary>The headers and a text body: a binary body may hold any bytes, the host's among them.</summary>
        public string All => string.Join("\n", Headers.Select(h => $"{h.Name}: {h.Value}")) + "\n" + (Binary ? "" : Text);
    }

    /// <summary>The request as the client sends it to <paramref name="host"/>: the direct host, or the canonical one through the trusted proxy's header. The reply as written, its Content-Length checked.</summary>
    static async Task<Got> Fetch(Loopback on, string host, string method, string path, IEnumerable<(string, string)>? headers = null, byte[]? body = null)
    {
        var url = new Uri($"http://{(host == Canonical ? "proxy.test" : host)}{path}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = new ByteArrayContent(body ?? []) };
        if (host == Canonical) request.Headers.TryAddWithoutValidation("X-Game-Host", Canonical);
        foreach (var (name, value) in headers ?? [])
            if (!request.Headers.TryAddWithoutValidation(name, value))
                request.Content.Headers.TryAddWithoutValidation(name, value);
        using var response = await on.Http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (response.StatusCode != HttpStatusCode.NoContent && method != "HEAD")
            Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
        List<(string Name, string Value)> all = [.. response.Headers.Concat(response.Content.Headers).Where(h => h.Key != "Date").SelectMany(h => h.Value.Select(v => (h.Key, v)))];
        var noTransform = all.Any(h => IsNoTransform(h));
        return new((int)response.StatusCode, [.. all.Where(h => h.Name != "X-Robots-Tag").Select(h => h.Name == "Cache-Control" ? (h.Name, WithoutNoTransform(h.Value)) : h).Where(h => h.Item2.Length > 0)], bytes, [.. all.Where(h => h.Name == "X-Robots-Tag").Select(h => h.Value)], noTransform);
    }

    static bool IsNoTransform((string Name, string Value) h) => h.Name == "Cache-Control" && h.Value.Split(',').Any(d => d.Trim() == DirectHost.NoTransform);

    /// <summary>A `Cache-Control` value without its `no-transform` (empty when that was all).</summary>
    static string WithoutNoTransform(string value) => string.Join(", ", value.Split(',').Select(d => d.Trim()).Where(d => d != DirectHost.NoTransform));

    Task<Got> Fetch(string host, string method, string path, IEnumerable<(string, string)>? headers = null, byte[]? body = null) => Fetch(server, host, method, path, headers, body);

    /// <summary>The canonical reply as the direct one must read: each written form of the canonical host named for the direct host, the longer names that hold it kept (set aside first, by their literal text).</summary>
    static string Named(string s)
    {
        for (var i = 0; i < LongerNames.Length; i++) s = s.Replace(LongerNames[i], $"\u0001{i}\u0001");
        s = s.Replace("http://" + Canonical, "https://" + Direct).Replace("http:\\/\\/" + Canonical, "https:\\/\\/" + Direct)
            .Replace("http%3A%2F%2F" + Canonical, "https%3A%2F%2F" + Direct).Replace(Canonical, Direct);
        for (var i = 0; i < LongerNames.Length; i++) s = s.Replace($"\u0001{i}\u0001", LongerNames[i]);
        return s;
    }

    /// <summary>The text without the longer names, which hold the canonical one and stay.</summary>
    static string Bare(string s) => LongerNames.Aggregate(s, (t, n) => t.Replace(n, ""));

    /// <summary>Tokens, ids and times differ from one call to the next.</summary>
    static string Mask(string s) => Regex.Replace(s, @"[A-Za-z0-9_-]{20,}|\d+", "#");

    /// <summary>The direct host's reply is the canonical one naming the direct host: a text body and the headers with the name replaced, a binary body byte for byte. Neither names the other host.
    /// Only the direct one is marked not to be indexed.</summary>
    static void SameButNamed(Got canonical, Got direct, bool names = true)
    {
        Assert.Equal(canonical.Status, direct.Status);
        Assert.Empty(canonical.Robots);
        Assert.Equal([DirectHost.NoIndex], direct.Robots);
        Assert.False(canonical.NoTransform);
        Assert.Equal(direct.Headers.Any(h => h.Name == "Content-Type" && h.Value.StartsWith("text/html", StringComparison.Ordinal)), direct.NoTransform);  // an HTML reply is marked, no other
        Assert.DoesNotContain(Direct, canonical.All, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Canonical, Bare(direct.All), StringComparison.OrdinalIgnoreCase);
        if (names) Assert.Contains(Canonical, canonical.All, StringComparison.Ordinal);  // there was something to rewrite
        if (canonical.Binary)
            Assert.Equal(canonical.Body, direct.Body);
        Assert.Equal(Mask(Named(canonical.All)), Mask(direct.All));
    }

    async Task<Got> Twice(string method, string path, (string, string)[] headers, byte[]? body = null, bool names = true)
    {
        var canonical = await Fetch(Canonical, method, path, headers, body);
        var direct = await Fetch(Direct, method, path, headers, body);
        SameButNamed(canonical, direct, names);
        return direct;
    }

    static byte[] Json(string json) => Encoding.UTF8.GetBytes(json);

    /// <summary>The lodge editor's three address builders: the game's built-in domain with a prefix, a name no certificate covers.</summary>
    const string LodgeEditor = "var a='https://api.' + getObj().getServer() + '/v1',b='https://apiv2.' + getObj().getServer(),c='https://static.' + getObj().getServer();";

    /// <summary>No leak (docs/server.md#the-game-without-the-player-kit): every reply to the direct host is the game web host's, naming the direct host and never the canonical one, and the other way round.</summary>
    [Fact]
    public async Task TestNoLeakTheDirectHostIsAnsweredAsTheGameWebHostAndEveryReplyNamesIt()
    {
        var access = game.Tokens!.Access(Account, GameTokens.GameScope);
        (string, string)[] bearer = [("Authorization", "Bearer " + access), ("Content-Type", "application/json")];

        // the mirror: the page, its script and manifest (text, rewritten), a picture (binary, untouched)
        var page = await Twice("GET", "/client", []);
        Assert.Contains("https://" + Direct + "/b", page.Text);  // plain http becomes https
        await Twice("GET", "/static/app/1.0/client.js", []);
        await Twice("GET", "/manifest.webmanifest", []);
        // HEAD: the headers of the rewritten GET, its Content-Length included
        var head = await Twice("HEAD", "/manifest.webmanifest", [], names: false);
        Assert.Contains(("Content-Length", (await Fetch(Direct, "GET", "/manifest.webmanifest")).Body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)), head.Headers);
        Assert.Empty(head.Body);
        // a JSON file (body rewritten), a binary one (served as it is)
        var json = await Twice("GET", "/content/page.json", []);
        Assert.Equal("{\"url\": \"https://" + Direct + "/x\", \"esc\": \"https:\\/\\/" + Direct + "\\/y\"}", json.Text);
        Assert.Equal(RawText, (await Twice("GET", "/content/raw.bin", [], names: false)).Body);
        var picture = await Twice("GET", "/content/pictures/deer.png", [], names: false);
        Assert.Equal(Picture, picture.Body);
        Assert.Equal(Picture, (await Twice("GET", $"/media/avatar/256/{Avatar}.png", [], names: false)).Body);

        // the lodge editor's builders become the page's own origin, the direct host's, never a prefixed name
        var editor = (await Twice("GET", "/dist/main.js", [], names: false)).Text;
        Assert.DoesNotContain("getServer()", editor);
        Assert.Equal(3, Regex.Count(editor, Regex.Escape("window.location.origin")));

        // /v1/ calls the path mapping moves to the api role: the avatar list, the trophy rows (a stored picture link among them)
        await Twice("POST", "/v1/avatar/getavatars", bearer, Json("{}"));
        Assert.Contains($"https://{Direct}/content/trophies/stored.png", (await Twice("POST", "/v1/trophy/list", bearer, Json($$"""{"user_id": {{Account}}}"""))).Text);
        await Twice("POST", "/auth/jwt/refresh", [("Content-Type", "application/json"), ("Cookie", $"{ProtocolLiterals.RefreshCookie}={game.Tokens!.Refresh(Account, 1)}"), ("X-App-Id", "client")],
            Json("""{"application_token": "x"}"""), names: false);

        // the game server's RPCs: connect, then a heartbeat with the connect's toast and a photo's upload URL, the upload and the photo
        async Task<Got[]> Hunt(string host)
        {
            var session = state.Store.CreateToken(Account, Lifetimes.Session);
            (string, string)[] client = [.. bearer, ("X-Hun-Session", session), ("X-App-Id", "client")];
            var connect = await Fetch(host, "POST", ProtocolLiterals.WebRpcBase + "/connect", client, Json("""{"client_version": 1, "g_data": {}, "suspicious_dll": 0}"""));
            var beat = await Fetch(host, "POST", ProtocolLiterals.WebRpcBase + "/heartbeat", client, Json("""{"events": [{"event": 4, "hash": 5, "photo_type": 2}]}"""));
            var url = new Uri((string)JsonNode.Parse(beat.Body)!["updates"]!.AsArray().Single(u => u!["url"] is not null)!["url"]!);
            Assert.Equal(host, url.Host);
            var upload = await Fetch(host, "POST", url.PathAndQuery, client, Fixtures.PhotoJpeg());
            var photo = await Fetch(host, "GET", new Uri((string)JsonNode.Parse(upload.Body)!["mediaLink"]!).AbsolutePath);
            // answered: the other host's heartbeat below is a second photo, not this one sent again (#2375)
            await Fetch(host, "POST", ProtocolLiterals.WebRpcBase + "/heartbeat", client, Json("""{"events": []}"""));
            return [connect, beat, upload, photo];
        }
        var (canonicalHunt, directHunt) = (await Hunt(Canonical), await Hunt(Direct));
        Assert.Contains(JsonNode.Parse(directHunt[1].Body)!["updates"]!.AsArray(), u => (string?)u!["destination"] == $"https://{Direct}/icon.png");  // the toast
        Assert.Equal($"https://{Direct}/photos/{Account}/avatar.jpg", (string?)JsonNode.Parse(directHunt[0].Body)!["account"]!["avatar_url"]);  // the imported avatar's stored link
        for (var i = 0; i < canonicalHunt.Length; i++)
            SameButNamed(canonicalHunt[i], directHunt[i], names: i < 3);
        Assert.Equal(Fixtures.PhotoJpeg(), directHunt[3].Body);
    }

    // run by DirectHostConsoleTests: the lines are the server's, written on its own threads
    internal async Task TestTheHuntKeepsHowItsGameReachedTheServerAndTheConnectLogsIt()
    {
        (string, string)[] Client() =>
            [("Authorization", "Bearer " + game.Tokens!.Access(Account, GameTokens.GameScope)), ("Content-Type", "application/json"), ("X-Hun-Session", state.Store.CreateToken(Account, Lifetimes.Session)), ("X-App-Id", "client")];
        string? Stored()
        {
            using var con = state.Store.Open(Account);
            return con.Scalar("SELECT connection FROM expeditions WHERE account_id = $a ORDER BY id DESC LIMIT 1") as string;
        }
        var body = Json("""{"client_version": 1, "g_data": {}, "suspicious_dll": 0}""");
        var (old, output) = (Console.Out, new StringWriter());
        Console.SetOut(output);  // the server's lines never reach Fixtures.ConsoleText: the routes run on the loopback server's threads
        try
        {
            Assert.Equal(200, (await Fetch(Direct, "POST", ProtocolLiterals.WebRpcBase + "/connect", Client(), body)).Status);
            Assert.Equal("direct", Stored());
            Assert.Equal(200, (await Fetch(Canonical, "POST", ProtocolLiterals.WebRpcBase + "/connect", Client(), body)).Status);  // the same hunt, reached through the old setup's name
            Assert.Equal("kit", Stored());
        }
        finally { Console.SetOut(old); }
        var lines = output.ToString().Split('\n').Select(l => l.Trim()).ToList();
        Assert.Contains($"connect account {Account} via direct", lines);
        Assert.Contains($"connect account {Account} via kit", lines);
    }

    [Fact]
    public async Task TestThePagesOriginIsTheDirectHostsForADirectRequestAndAForeignOneIsStillRefused()
    {
        Assert.Equal(204, (await Fetch(Direct, "POST", "/auth/signout", [("Origin", "https://" + Direct)])).Status);
        Assert.Equal(204, (await Fetch(Canonical, "POST", "/auth/signout", [("Origin", "https://" + Canonical)])).Status);
        foreach (var foreign in new[] { "https://" + Canonical, "https://evil.test", "http://" + Direct })
            Assert.Equal(400, (await Fetch(Direct, "POST", "/auth/signout", [("Origin", foreign)])).Status);
        Assert.Equal(400, (await Fetch(Canonical, "POST", "/auth/signout", [("Origin", "https://" + Direct)])).Status);
    }

    [Fact]
    public async Task TestAnUntrustedPeerCannotNameTheDirectHostAndTheDirectHostReachesNoOtherRoute()
    {
        Assert.Equal(200, (await Fetch(Direct, "GET", "/client")).Status);
        await using var untrusted = await Loopback.StartAsync(game, tmp);
        using var named = new HttpRequestMessage(HttpMethod.Get, "http://proxy.test/client");
        named.Headers.TryAddWithoutValidation("X-Game-Host", Direct);
        Assert.Equal(HttpStatusCode.NotFound, (await untrusted.Http.SendAsync(named)).StatusCode);
        // the admin API and the website's own routes are not the game web host's (the website's /stats pages redirect: TestTheWebsitesPathsRedirectToTheProjectsSiteOnTheDirectHostOnly)
        foreach (var path in new[] { "/admin/status", "/account/me", "/swagger/index.html" })
        {
            var reply = await Fetch(Direct, "GET", path);
            Assert.Equal((404, "", DirectHost.NoIndex), (reply.Status, reply.Text, Assert.Single(reply.Robots)));
        }
        Assert.Equal(200, (await Fetch("web.test", "GET", "/stats/game")).Status);
    }

    [Fact]
    public async Task TestWithoutTheSettingTheDirectNameIsAnUnknownHost()
    {
        cfg.Remove("game_direct_host");
        await using var plain = await Loopback.StartAsync(new Replay.Game(cfg, state, Path.Combine(tmp, "mirror")), tmp, trustedProxies: [IPNetwork.Parse("127.0.0.1/32")]);
        var direct = await Fetch(plain, Direct, "GET", "/client");
        Assert.Equal((404, 0), (direct.Status, direct.Robots.Length));  // nor marked
        Assert.Equal(200, (await Fetch(plain, Canonical, "GET", "/client")).Status);
    }

    /// <summary>The website's pages and files (docs/server.md#the-game-without-the-player-kit): on the direct host a redirect to the same path and query on the project's site
    /// (`web_host`), whatever the method, naming neither game host; under the canonical name served from the mirror as before. The game loads none of them; the in-game page's
    /// store links and header logo lead there too.</summary>
    [Theory]
    [InlineData("/", "?a=1", "index.html")]
    [InlineData("/index.html", "?a=1", "index.html")]
    [InlineData("/login", "?a=1", "login/index.html")]
    [InlineData("/store", "?a=1", "store/index.html")]
    [InlineData("/store", "?id=1", "store/index.html")]  // an item tile of the in-game page
    [InlineData("/store/", "?id=1", "store/index.html")]  // a locked avatar
    [InlineData("/store/", "?category=8&type=30", "store/index.html")]  // the no-tents text
    [InlineData("/stats", "?a=1", "stats/index.html")]
    [InlineData("/stats/hunters", "?a=1", "stats/hunters/index.html")]
    [InlineData("/stats//evil.test/x", "?a=1", "stats/evil.test/x/index.html")]  // a name after `//` stays in the path
    [InlineData("/static/app/1.0/web.js", "?a=1", "static/app/1.0/web.js")]
    [InlineData("/static/app/1.0/web.css", "?a=1", "static/app/1.0/web.css")]
    [InlineData("/static/app/1.0/manifest.webmanifest", "?a=1", "static/app/1.0/manifest.webmanifest")]
    [InlineData("/static/app/1.0/browserconfig.xml", "?a=1", "static/app/1.0/browserconfig.xml")]
    [InlineData("/favicon.ico", "?a=1", "favicon.ico")]
    [InlineData("/apple-touch-icon.png", "?a=1", "apple-touch-icon.png")]
    [InlineData("/apple-touch-icon-precomposed.png", "?a=1", "apple-touch-icon-precomposed.png")]
    [InlineData("/static/icon-192x192.png", "?a=1", "static/icon-192x192.png")]
    [InlineData("/static/favicon.ico", "?a=1", "static/favicon.ico")]
    [InlineData("/static/favicon.png", "?a=1", "static/favicon.png")]
    public async Task TestTheWebsitesPathsRedirectToTheProjectsSiteOnTheDirectHostOnly(string path, string query, string file)
    {
        byte[] body = [0x89, 0x50, 0x4E, 0x47, .. Encoding.ASCII.GetBytes("the website's https://" + Canonical + "/")];  // a .png of the mirror is served only when it starts as one (#1498)
        var mirrored = Path.Combine(tmp, "mirror", Canonical, file);
        Directory.CreateDirectory(Path.GetDirectoryName(mirrored)!);
        File.WriteAllBytes(mirrored, body);

        var canonical = await Fetch(Canonical, "GET", path + query);
        Assert.Equal(200, canonical.Status);
        Assert.Equal(body, canonical.Body);
        Assert.Empty(canonical.Robots);
        foreach (var method in new[] { "GET", "HEAD", "POST" })
        {
            var direct = await Fetch(Direct, method, path + query);
            var location = direct.Headers.Single(h => h.Name == "Location").Value;
            Assert.Equal((302, $"https://web.test{path}{query}", "web.test"), (direct.Status, location, new Uri(location).Host));
            Assert.Empty(direct.Body);
            Assert.Equal([DirectHost.NoIndex], direct.Robots);
            Assert.DoesNotContain(Canonical, direct.All, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A path that only looks like a website one is answered as the game web host's: the game page's own files in the same versioned folder (mirrored: served on both
    /// hosts), and other near names.</summary>
    [Fact]
    public async Task TestAPathThatOnlyLooksLikeAWebsitePathIsTheGamesOnTheDirectHost()
    {
        string[] files = ["static/app/1.0/libs.js", "static/app/1.0/client.css", "static/app/1.0/libs.css", "static/app/1.0/locale/en_us.js", "static/static/img/favicon.ico"];
        foreach (var file in files)
        {
            var mirrored = Path.Combine(tmp, "mirror", Canonical, file);
            Directory.CreateDirectory(Path.GetDirectoryName(mirrored)!);
            File.WriteAllBytes(mirrored, Encoding.ASCII.GetBytes("var game=\"https://" + Canonical + "/\";"));
        }
        foreach (var path in files.Select(f => "/" + f).Append("/static/app/1.0/client.js"))
            Assert.Equal(200, (await Twice("GET", path, [], names: !path.EndsWith(".ico", StringComparison.Ordinal))).Status);  // the icon is binary: served as it is
        foreach (var path in new[] { "/store-items.json", "/statsx", "/stats.json", "/loginx", "/index.htm", "/static/app/1.0/webgui/index.html", "/static/app/1.0/x/web.js",
                     "/static/app/web.js", "/static/favicon", "/static/icons.png", "/robots.txt.bak", "//evil.test/", "//evil.test/store" })
            Assert.NotEqual(302, (await Twice("GET", path, [], names: false)).Status);
    }

    [Fact]
    public async Task TestRobotsTxtOnTheDirectHostDisallowsEverything()
    {
        var robots = await Fetch(Direct, "GET", "/robots.txt");
        Assert.Equal((200, "User-agent: *\nDisallow: /\n", DirectHost.NoIndex), (robots.Status, robots.Text, Assert.Single(robots.Robots)));
        Assert.Contains(("Content-Type", "text/plain; charset=utf-8"), robots.Headers);
        var canonical = await Fetch(Canonical, "GET", "/robots.txt");
        Assert.Equal((404, 0), (canonical.Status, canonical.Robots.Length));  // the canonical host's as before
    }

    [Fact]
    public void TestTheStartSaysWhichDirectHostIsInForceAndWhetherItIsAnnounced()
    {
        Assert.Equal($"direct host: {Direct}, answered as {Canonical}; game_direct off: not announced", DirectHost.StartLine(cfg));
        cfg["game_direct"] = true;
        Assert.Equal($"direct host: {Direct}, answered as {Canonical}; game_direct on: GET /stats/game announces it", DirectHost.StartLine(cfg));
        cfg.Remove("game_direct_host");
        Assert.Null(DirectHost.StartLine(cfg));
    }

    [Fact]
    public void TestABinaryBodyIsUntouchedAndAMissingContentTypeIsSniffed()
    {
        var direct = new DirectHost(Canonical, Direct);
        var text = Encoding.ASCII.GetBytes("see https://" + Canonical + "/x");
        Assert.Equal("see https://" + Direct + "/x", Encoding.ASCII.GetString(direct.Rewrite(new Reply(200, [], text, "state")).Body));
        Assert.Same(Picture, direct.Rewrite(new Reply(200, [], Picture, "state")).Body);  // a NUL byte: binary
        Assert.Same(Picture, direct.Rewrite(new Reply(200, [("Content-Type", "image/png")], Picture, "mirror")).Body);
        Assert.Same(text, direct.Rewrite(new Reply(200, [("Content-Type", "application/octet-stream")], text, "mirror")).Body);
        var cookie = direct.Rewrite(new Reply(200, [("Content-Type", "application/json"), ("Set-Cookie", $"r=1; Domain={Canonical}; Path=/")], JsonText, "state"));  // a header's host, a cookie's Domain too
        Assert.Contains(("Set-Cookie", $"r=1; Domain={Direct}; Path=/"), cookie.Headers);
        var moved = direct.Rewrite(new Reply(302, [("Location", "http://" + Canonical.ToUpperInvariant() + "/next")], [], "auth"));
        Assert.Equal(("Location", "https://" + Direct + "/next"), Assert.Single(moved.Headers));
        // the launch URL keeps the canonical host: the game only looks in it for its word
        var launch = $"{{\"url\": \"{ProtocolLiterals.LaunchScheme}://{Canonical}/s/lang/en_US\", \"page\": \"https://{Canonical}/\"}}";
        Assert.Equal($"{{\"url\": \"{ProtocolLiterals.LaunchScheme}://{Canonical}/s/lang/en_US\", \"page\": \"https://{Direct}/\"}}",
            Encoding.ASCII.GetString(direct.Rewrite(new Reply(200, [("Content-Type", "application/json")], Encoding.ASCII.GetBytes(launch), "auth")).Body));
    }

    [Theory]
    [InlineData("https://www.game.test/x", "https://play.site.test/x")]
    [InlineData("http://www.game.test/x", "https://play.site.test/x")]
    [InlineData("//www.game.test/x", "//play.site.test/x")]
    [InlineData("https:\\/\\/www.game.test\\/x", "https:\\/\\/play.site.test\\/x")]
    [InlineData("https%3A%2F%2Fwww.game.test%2Fx", "https%3A%2F%2Fplay.site.test%2Fx")]
    [InlineData("http%3a%2f%2fwww.game.test%2fx", "https%3a%2f%2fplay.site.test%2fx")]
    [InlineData("\"www.game.test\"", "\"play.site.test\"")]
    [InlineData("www.game.test", "play.site.test")]
    [InlineData("see www.game.test.", "see play.site.test.")]
    [InlineData("https://www.game.test:443/x", "https://play.site.test:443/x")]
    [InlineData("https://WWW.GAME.TEST/x", "https://play.site.test/x")]
    [InlineData("https://xwww.game.test/x", "https://xwww.game.test/x")]
    [InlineData("https://cdn.www.game.test/x", "https://cdn.www.game.test/x")]
    [InlineData("https://a-www.game.test/x", "https://a-www.game.test/x")]
    [InlineData("https://www.game.test.evil.test/x", "https://www.game.test.evil.test/x")]
    [InlineData("https://www.game.testing.com/x", "https://www.game.testing.com/x")]
    [InlineData("https://www.game.test-x.test/x", "https://www.game.test-x.test/x")]
    [InlineData("http://xwww.game.test/x", "http://xwww.game.test/x")]
    [InlineData("Domain=.www.game.test;", "Domain=.www.game.test;")]
    [InlineData("hunter://www.game.test/s", "hunter://www.game.test/s")]
    public void TestOnlyTheWholeCanonicalNameIsRewritten(string text, string named)
    {
        var direct = new DirectHost(Canonical, Direct);
        Assert.Equal(named, Encoding.ASCII.GetString(direct.Rewrite(new Reply(200, [("Content-Type", "text/plain")], Encoding.ASCII.GetBytes(text), "state")).Body));
        Assert.Equal(named, Assert.Single(direct.Rewrite(new Reply(302, [("Location", text)], [], "auth")).Headers).Value);
    }

    [Fact]
    public async Task TestAnEditOfSettingsJsonReachesTheNextRequestAndAHostKeepsItsValueUntilARestart()
    {
        var file = Path.Combine(tmp, "settings.json");
        void Write(string json)
        {
            var o = (JsonObject)cfg.DeepClone();
            foreach (var (key, value) in JsonNode.Parse(json)!.AsObject().ToList()) o[key] = value?.DeepClone();
            File.WriteAllText(file, SettingsJson(o.ToJsonString()));
        }
        Write("{}");
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file, Settings.Load(file), game) { Log = log.Add };
        // images_dir and avatar_uploads_dir: read from the game's settings at each request, like game_build and the webhooks (Alerts read game.Cfg when they send)
        var (images, uploads) = (Path.Combine(tmp, "images2"), Path.Combine(tmp, "uploads2"));
        Directory.CreateDirectory(Path.Combine(uploads, "242"));
        Directory.CreateDirectory(images);
        byte[] other = [.. Picture, 1], jpeg = [255, 216, 255, 1];
        File.WriteAllBytes(Path.Combine(images, $"avatar-{Avatar}.png"), other);
        File.WriteAllBytes(Path.Combine(uploads, "242", "77.jpg"), jpeg);
        Write($$"""{"game_build": 4242, "upload_account_files": 3, "link_discord": "https://discord.test/invite", "web_host": "elsewhere.test", "images_dir": {{JsonValue.Create(images).ToJsonString()}}, "avatar_uploads_dir": {{JsonValue.Create(uploads).ToJsonString()}}}""");
        watch.Check();
        Assert.Equal(other, (await Fetch(Canonical, "GET", $"/media/avatar/256/{Avatar}.png")).Body);
        Assert.Equal(jpeg, (await Fetch(Canonical, "GET", "/media/avatar/uploads/thumb/242x242/77.jpg")).Body);
        Assert.Equal("""{"build": 4242}""", (await Fetch("web.test", "GET", "/stats/game")).Text);  // read from the game's settings at each request
        Assert.Equal(3, ((Uploads)server.Services.GetService(typeof(Uploads))!).AccountFiles);  // set again from the new settings
        Assert.Equal("https://discord.test/invite", (string?)game.Cfg["link_discord"]);
        Assert.Equal("web.test", (string?)game.Cfg["web_host"]);  // a host only a restart takes
        Assert.Contains("web_host: changed, needs a restart", log);
        Assert.Contains($"game_build: changed, read from {file}", log);
        Assert.Contains("4242", state.SettingsStart);  // the settings version a kill records: the values in force
        Assert.DoesNotContain("elsewhere.test", state.SettingsStart);

        var pages = game.PageTexts;
        Write($$"""{"page_texts_dir": {{JsonValue.Create(images).ToJsonString()}}}""");
        watch.Check();
        Assert.NotSame(pages, game.PageTexts);  // the in-game page's texts: read from the game at each request
    }

    [Fact]
    public async Task TestStatsGameAnnouncesTheDirectHostWhileTheSwitchIsOn()
    {
        async Task<string> Stats() => (await Fetch("web.test", "GET", "/stats/game")).Text;
        Assert.Equal("""{"build": null}""", await Stats());
        Assert.Contains(("Cache-Control", "no-store"), (await Fetch("web.test", "GET", "/stats/game")).Headers);  // the switch reaches a launcher at its next start
        state.GameDirect = true;
        Assert.Equal($$"""{"build": null, "direct_host": "{{Direct}}"}""", await Stats());

        // flipped at run time by an edit of settings.json
        var file = Path.Combine(tmp, "settings.json");
        var log = new List<string>();
        var watch = new GmBonusWatch(state, file) { Log = log.Add };
        File.WriteAllText(file, SettingsJson($$"""{"game_direct_host": "{{Direct}}", "game_direct": false}"""));
        watch.Check();
        Assert.Equal("""{"build": null}""", await Stats());
        Assert.Equal($"game_direct: direct mode off, read from {file}", Assert.Single(log));

        // without the host in force nothing is announced
        cfg.Remove("game_direct_host");
        await using var plain = await Loopback.StartAsync(new Replay.Game(cfg, state, Path.Combine(tmp, "mirror")), tmp);
        state.GameDirect = true;
        Assert.Equal("""{"build": null}""", (await Fetch(plain, "web.test", "GET", "/stats/game")).Text);
    }

    [Fact]
    public async Task TestStatsGameTurnsTheDecompressionPatchOffOnlyWhileTheSwitchIsOff()
    {
        async Task<string> Stats() => (await Fetch("web.test", "GET", "/stats/game")).Text;
        Assert.Equal("""{"build": null}""", await Stats());  // left out: on
        state.GameCompression = false;
        Assert.Equal("""{"build": null, "compression": false}""", await Stats());
        state.GameDirect = true;
        Assert.Equal($$"""{"build": null, "direct_host": "{{Direct}}", "compression": false}""", await Stats());
    }

    [Fact]
    public async Task TestStatsGameAnnouncesTheDirectHostOnlyToALauncherOfAtLeastTheMinimum()
    {
        async Task<Got> Stats(string? agent) => await Fetch("web.test", "GET", "/stats/game", agent is null ? [] : [("User-Agent", agent)]);
        var announced = $$"""{"build": null, "direct_host": "{{Direct}}"}""";
        state.GameDirect = true;
        foreach (var agent in new[] { null, "HunterResurgence-Launcher/0.48.0", "curl/8.0" })  // no minimum: every requester, as before
            Assert.Equal(announced, (await Stats(agent)).Text);
        state.GameDirectMinLauncher = new Version(0, 48, 1);
        foreach (var (agent, gets) in new (string?, bool)[]
                 {
                     ("HunterResurgence-Launcher/0.47.9", false), ("HunterResurgence-Launcher/0.48.0", false),  // below
                     ("HunterResurgence-Launcher/0.48.1", true), ("HunterResurgence-Launcher/0.48.2", true), ("HunterResurgence-Launcher/0.49.0", true), ("HunterResurgence-Launcher/1.0.0", true),  // equal, above
                     ("HunterResurgence-Launcher/0.48.1-test.654", true), ("HunterResurgence-Launcher/0.48.0-test.654", false), ("HunterResurgence-Launcher/0.48.1+abc", true),  // the numeric core counts
                     (null, false), ("Mozilla/5.0", false), ("OtherLauncher/0.49.0", false), ("XHunterResurgence-Launcher/0.49.0", false),  // no or another product
                     ("HunterResurgence-Launcher/x", false), ("HunterResurgence-Launcher/0.49", false), ("HunterResurgence-Launcher/0.49.0.1", false),  // no version it can read
                     ("HunterResurgence-Launcher/0.100.0", true), ("Mozilla/5.0 HunterResurgence-Launcher/0.48.1", true),  // numbers, not text; another product first
                     ("HunterResurgence-Launcher/0.0.0-dev", false),  // a local build without a version
                 })
        {
            var reply = await Stats(agent);
            Assert.True((gets ? announced : """{"build": null}""") == reply.Text, $"{agent}: {reply.Text}");
            Assert.Contains(("Cache-Control", "no-store"), reply.Headers);  // the answer depends on the requester: never kept
        }
        state.GameDirectMinLauncher = new Version(0, 48, 9);  // a text comparison would order 0.48.10 before 0.48.9
        Assert.Equal(announced, (await Stats("HunterResurgence-Launcher/0.48.10")).Text);
        Assert.Equal("""{"build": null}""", (await Stats("HunterResurgence-Launcher/0.48.8")).Text);
        state.GameDirect = false;  // the switch off wins
        Assert.Equal("""{"build": null}""", (await Stats("HunterResurgence-Launcher/0.49.0")).Text);
    }

    [Fact]
    public void TestCheckHostsCountsTheFormsAndListsWhatTheRewriteDoesNotCover()
    {
        string Run(out int code, params string[] allow)
        {
            var output = new StringWriter();
            code = CheckHosts.Run(game, Db, allow, output);
            return output.ToString().ReplaceLineEndings("\n");
        }
        state.CreateAccount(Account + 1, "zebra");
        state.Store.SetAvatar(Account + 1, "https://img.game.test/a.jpg", null);
        using (var con = state.Store.Open(Account))
            PlayerRows.AddTrophy(con, "/v1/Trophy/list", "53", O("""{"id": 53, "image": "https://cdn.game.test/x.png"}"""));
        var report = Run(out var code);
        Assert.Equal(1, code);
        // the page and the script each hold every form once; the JSON file one more escaped one
        foreach (var (form, n) in new[] { ("relative", 2), ("json_https", 3), ("json_http", 2), ("encoded_https", 2), ("encoded_http", 2), ("http", 2) })
            Assert.Contains($"\n  {form,-14} {n}\n", report);
        Assert.Matches(@"\n  https +\d+\n", report);
        // inside bodies the rewrite skips, by the same Content-Type the server sends: a picture, a file of an unknown extension, a file typed as binary
        Assert.Contains($"\n  mirror/{Canonical}/content/notes.zzz 1 in mirror/{Canonical}/content/notes.zzz\n", report);
        Assert.Contains($"\n  mirror/{Canonical}/content/pictures/deer.png 2 in", report);
        Assert.Contains($"\n  mirror/{Canonical}/content/raw.bin 1 in", report);
        // longer names that hold the canonical one, names under its domain (a leading `.` or `*.` too), in every mirror folder a direct request reaches, and the stored links
        Assert.Contains($"\n  cdn.www.game.test 2 in mirror/{Canonical}/client/index.html, mirror/{Canonical}/static/app/1.0/client.js\n", report);
        foreach (var name in new[] { "xwww.game.test 2", "www.game.test.evil.test 2", "www.game.testing.com 2" })
            Assert.Contains($"\n  {name} in", report);
        foreach (var name in new[] { "api.game.test", "game.test", ".game.test", "*.game.test" })
            Assert.Contains($"\n  {name} 1 in mirror/{Canonical}/content/hosts.txt\n", report);
        Assert.Contains("\n  api2.game.test 1 in mirror/gameserver.test/upload.json\n", report);
        Assert.Contains("\n  img.game.test 1 in accounts.avatar_url\n", report);
        Assert.Contains("\n  cdn.game.test 1 in trophies.node\n", report);
        Assert.Contains("\n  http://map.test 1 in", report);
        Assert.DoesNotContain("zebra", report);  // counts and sources, never a row's content
        string[] names = ["cdn.www.game.test", "xwww.game.test", "www.game.test.evil.test", "www.game.testing.com", "api.game.test", "GAME.test", ".game.test", "*.game.test", "api2.game.test", "img.game.test", "cdn.game.test"];
        Assert.Contains("api.game.test 1 (allowed)", Run(out code, names));
        Assert.Equal(1, code);  // the skipped bodies are not allowed yet
        var allowed = Run(out code, [.. names, $"mirror/{Canonical}/content/notes.zzz", $"mirror/{Canonical}/content/pictures/deer.png", $"mirror/{Canonical}/content/raw.bin"]);
        Assert.True(code == 0, allowed);
    }

    [Fact]
    public void TestCheckHostsNeverWritesTheDatabase()
    {
        var empty = Path.Combine(tmp, "empty.db");  // a database file the server never made: a store that migrates would write its schema
        File.WriteAllBytes(empty, []);
        Assert.ThrowsAny<Exception>(() => CheckHosts.Run(game, empty, [], new StringWriter()));  // read-only: no table is read, none is made
        Assert.Equal(0, new FileInfo(empty).Length);
    }

    /// <summary>Cloudflare injects its bot-detection script into HTML replies that lack `Cache-Control: no-transform` (#1132; docs/server.md#the-game-without-the-player-kit): an HTML reply of the direct host has it, added to the reply's own `Cache-Control` or alone, once.</summary>
    [Theory]
    [InlineData(null, "no-transform")]
    [InlineData("", "no-transform")]
    [InlineData("no-cache", "no-cache, no-transform")]
    [InlineData("public, max-age=60", "public, max-age=60, no-transform")]
    [InlineData("no-cache, no-transform", "no-cache, no-transform")]
    [InlineData("No-Transform, max-age=0", "No-Transform, max-age=0")]
    public void TestAnHtmlReplyGetsNoTransformOnce(string? have, string want)
    {
        List<(string Name, string Value)> headers = [("Content-Type", "TEXT/HTML; charset=utf-8"), ("ETag", "\"1\"")];
        if (have is not null) headers.Add(("Cache-Control", have));
        var reply = new DirectHost(Canonical, Direct).Rewrite(new Reply(200, headers, "<p>hi</p>"u8.ToArray(), "mirror"));
        Assert.Equal([want], reply.Headers.Where(h => h.Name == "Cache-Control").Select(h => h.Value));
        Assert.Contains(("ETag", "\"1\""), reply.Headers);  // no other header is touched
        Assert.Equal("<p>hi</p>"u8.ToArray(), reply.Body);
    }

    [Fact]
    public async Task TestOnlyHtmlRepliesOfTheDirectHostCarryNoTransform()
    {
        Directory.CreateDirectory(Path.Combine(tmp, "mirror", Canonical, "content"));
        File.WriteAllText(Path.Combine(tmp, "mirror", Canonical, "content", "plain.html"), "<html><body>x</body></html>");
        var page = await Fetch(Direct, "GET", "/client");  // the in-game page has a Cache-Control of its own, kept
        Assert.True(page.NoTransform);
        Assert.Contains(("Cache-Control", "no-cache"), page.Headers);
        var plain = await Fetch(Direct, "GET", "/content/plain.html");  // none: the directive alone
        Assert.True(plain.NoTransform);
        Assert.DoesNotContain(plain.Headers, h => h.Name == "Cache-Control");
        Assert.Equal([DirectHost.NoIndex], plain.Robots);
        Assert.False((await Fetch(Canonical, "GET", "/content/plain.html")).NoTransform);  // the canonical host's reply is as it was
        foreach (var path in new[] { "/static/app/1.0/client.js", "/manifest.webmanifest", "/content/page.json", "/content/pictures/deer.png", "/robots.txt", "/store", "/stats/game" })
            Assert.False((await Fetch(Direct, "GET", path)).NoTransform, path);  // scripts, JSON, pictures, the redirect and robots.txt are no HTML
    }
}

/// <summary>The direct host test that reads the console: a server writes its lines on threads of its own, which only the console itself holds, so it runs alone (`ProcessState`) in the class above.</summary>
[Collection("ProcessState")]
public class DirectHostConsoleTests
{
    [Fact]
    public async Task TestTheHuntKeepsHowItsGameReachedTheServerAndTheConnectLogsIt()
    {
        await using var direct = new DirectHostTests();
        await direct.InitializeAsync();
        await direct.TestTheHuntKeepsHowItsGameReachedTheServerAndTheConnectLogsIt();
    }
}
