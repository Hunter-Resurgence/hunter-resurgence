using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;

namespace Resurgence.Server.Tests;

/// <summary>Routing through the real HTTP pipeline (Loopback): endpoints, fall-through to the archives and the mirror, misses.</summary>
public class ReplayTests : IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["install_dir"] = "no-install" };  // no such folder: an install with no archives

    static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G'];

    readonly string tmp = Directory.CreateTempSubdirectory("replay").FullName;
    readonly string mirror;
    Loopback server = null!;

    public ReplayTests() => mirror = Path.Combine(tmp, "mirror");

    public async ValueTask InitializeAsync() => server = await Loopback.StartAsync(new Game(Cfg, null, mirror));

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        Fixtures.DeleteDir(tmp);
    }

    /// <summary>The bytes of a PNG file's start and a text: what an archived picture begins with.</summary>
    static byte[] Pic(string text) => [0x89, 0x50, 0x4E, 0x47, .. Encoding.ASCII.GetBytes(text)];

    /// <summary>A mirror file's content: the first bytes its picture's name asks for (#1498), then the text; the text alone for any other name.</summary>
    static byte[] Content(string path, string text)
    {
        byte[] start = Path.GetExtension(path) switch { ".png" => Png, ".jpg" => [0xFF, 0xD8, 0xFF], ".gif" => [.. "GIF8"u8], _ => [] };
        return [.. start, .. Encoding.UTF8.GetBytes(text)];
    }

    static void Same((byte[] Body, string Source) expected, Reply actual)
    {
        Assert.Equal(expected.Body, actual.Body);
        Assert.Equal(expected.Source, actual.Source);
    }

    Task<Reply> R(string method, string host, string path, params (string, string)[] headers) => server.SendAsync(method, host, path, headers);

    [Fact]
    public async Task TestMeReportsStateWallet()
    {
        var state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(Fixtures.CONNECT), Fixtures.BASE, Fixtures.ICON,
            Fixtures.APP, Fixtures.LOCALE, Fixtures.TEXTURES);
        await using var withState = await Loopback.StartAsync(new Game(Cfg, state, mirror));
        var r = await withState.SendAsync("POST", "api.test", "/v1/Me/me");
        var body = JsonNode.Parse(r.Body)!;
        Assert.Equal(33.0, (double)body["gms"]!);
        Assert.Equal("state", r.Source);
    }

    [Fact]
    public async Task TestHeartbeatIsIdleStub() =>
        Same(("{\"updates\": [], \"err\": 0}"u8.ToArray(), "stub"), await R("POST", "gameserver.test", HEARTBEAT));

    [Fact]
    public async Task TestTheLauncherNewsHasNoPostsAndTheServerNoticeAsItsOnlySplash()
    {
        var r = await R("GET", "api.test", FEED_DATA);
        var feed = JsonNode.Parse(r.Body)!;
        Assert.Equal("patch", r.Source);
        Assert.Empty(feed["posts"]!.AsArray());
        var splash = Assert.Single(feed["splashes"]!.AsArray())!;
        Assert.Equal((Replay.NoticeSubject, Replay.NoticeText), ((string)splash["subject"]!, (string)splash["description"]!));
    }

    [Fact]
    public async Task TestMirrorFallbackAndNoEscape()
    {
        var f = Path.Combine(mirror, "static.test", "img", "c.png");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, Pic("img"));
        Same((Pic("img"), "mirror"), await R("GET", "static.test", "/img/c.png"));
        File.WriteAllText(Path.Combine(tmp, "secret.txt"), "x");
        Assert.Equal("miss", (await R("GET", "static.test", "/../../secret.txt")).Source);
    }

    [Fact]
    public async Task TestMissCarriesNoStoreButAMirrorHitDoesNot()
    {
        var f = Path.Combine(mirror, "static.test", "img", "n.png");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, Png);
        var hit = await R("GET", "static.test", "/img/n.png");
        Assert.DoesNotContain(hit.Headers, h => h.Name == "Cache-Control");
        foreach (var miss in new[] { await R("GET", "static.test", "/img/none.png"), await R("OPTIONS", "api.test", "/v1/x"), await R("POST", "api.test", "/v1/nothing") })
        {
            Assert.Equal("miss", miss.Source);
            Assert.Contains(("Cache-Control", "no-store"), miss.Headers);
        }
    }

    [Fact]
    public async Task TestTeamsTimerReadAcceptsTheRecordAndStaysFailSafe()
    {
        void Put(string path, string text)
        {
            var f = Path.Combine(mirror, "game_web.test", path);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        Put("static/app/9.9.9/client.js", "a({timer:e[4],x:1});b({timer:e[2]});");
        Put("static/app/9.9.8/client.js", "unrelated script");
        Put("client/index.html", "<script src=\"/static/app/9.9.9/client.js?t=v1\"></script>");
        var fixedScript = await R("GET", "game_web.test", "/static/app/9.9.9/client.js");
        var text = Encoding.UTF8.GetString(fixedScript.Body);
        Assert.Equal("patch", fixedScript.Source);
        Assert.DoesNotContain("timer:e[", text);
        Assert.Contains("(e[4])", text);
        Assert.Contains("(e[2])", text);
        Assert.Contains(("Cache-Control", "no-cache"), fixedScript.Headers);
        Put("static/app/9.9.7/client.js", "a({timer:e[4]});b({timer:e[4]});b({timer:e[2]});");
        Same(("a({timer:e[4]});b({timer:e[4]});b({timer:e[2]});"u8.ToArray(), "mirror"), await R("GET", "game_web.test", "/static/app/9.9.7/client.js"));
        Same(("unrelated script"u8.ToArray(), "mirror"), await R("GET", "game_web.test", "/static/app/9.9.8/client.js"));
        var page = await R("GET", "game_web.test", "/client");
        Assert.Contains("client.js?t=page14", Encoding.UTF8.GetString(page.Body));
    }

    [Fact]
    public async Task TestTheInGamePageLoadsNoTrackersOrPreload()
    {
        void Put(string path, string text)
        {
            var f = Path.Combine(mirror, "game_web.test", path);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        const string preload = "setTimeout(function(){a.load(\"/content/client-preload-images.json\")},2e3),", sentry = "\"localhost\"!==window.location.hostname&&e.init({dsn:";
        Put("static/app/9.9.9/client.js", "a({timer:e[4]});b({timer:e[2]});" + preload + sentry + "x});");
        Put("static/app/9.9.8/client.js", "b();" + preload + sentry + "x});");
        var both = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.9/client.js")).Body);
        Assert.DoesNotContain("timer:e[", both);
        Assert.DoesNotContain("client-preload-images", both);
        Assert.Contains("false&&e.init({dsn:", both);
        var only = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        Assert.DoesNotContain("client-preload-images", only);
        Assert.Contains("false&&e.init({dsn:", only);
        Put("client/index.html", "<script>require({\"google_tag_manager_id\": \"GTM-AB12\", \"google_analytics_id\": \"G-AB12\"})</script><script src=\"/static/app/9.9.9/client.js?t=v1\"></script>");
        var page = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/client")).Body);
        Assert.Contains("\"google_tag_manager_id\": \"\"", page);
        Assert.Contains("\"google_analytics_id\": \"\"", page);
        Assert.Contains("client.js?t=page14", page);
    }

    // #1320: the in-game page's texts follow its local storage's `locale` (its configuration is replaced by the page's own script), never the game's language: the served head writes the game's language there, and the loader holds the start page's scripts for it
    [Fact]
    public async Task TestTheInGamePageStoresTheGamesLanguageBeforeItsScriptsLoad()
    {
        var page = await ServedInGamePage();
        Assert.True(page.IndexOf("window.hrReady=", StringComparison.Ordinal) < page.IndexOf("</head>", StringComparison.Ordinal));
        Assert.Contains("Promise.resolve(window.hrReady)", page);  // the start page's scripts wait for it (FirstLoad)
        Assert.Contains("data-hr-src=\"/static/app/9.9.9/client.js", page);
    }

    // #2286: the page's script is asked for with the stored language unless it is English or unknown, so English is served as before
    [Theory]
    [InlineData("""{"locale":"fr_FR"}""", null, "/static/app/9.9.9/client.js?t=page14&lang=fr_FR")]
    [InlineData("""{"locale":"en_US"}""", null, "/static/app/9.9.9/client.js?t=page14")]
    [InlineData(null, null, "/static/app/9.9.9/client.js?t=page14")]
    // the Missions page stored the reply's "en_us" over the game's language: the next page opened asks for the game's all the same
    [InlineData("""{"locale":"en_us"}""", "fr_FR", "/static/app/9.9.9/client.js?t=page14&lang=fr_FR")]
    [InlineData("""{"locale":"fr_FR"}""", "en_US", "/static/app/9.9.9/client.js?t=page14")]
    public async Task TestTheInGamePageAsksForItsScriptInTheGamesLanguage(string? stored, string? game, string asked)
    {
        if (!HasNode()) return;
        var page = await ServedInGamePage();
        var from = page.IndexOf("<script>(function(){function put()", StringComparison.Ordinal) + "<script>".Length;
        var loader = page[from..page.IndexOf("</script>", from, StringComparison.Ordinal)];
        var src = System.Text.RegularExpressions.Regex.Match(page, "data-hr-src=\"(/static/app/9\\.9\\.9/client\\.js[^\"]*)\"").Groups[1].Value;
        var lines = await Node("var store={jStorage:" + System.Text.Json.JsonSerializer.Serialize(stored) + ",hrLocale:" + System.Text.Json.JsonSerializer.Serialize(game) + "};var localStorage={getItem:function(k){return store[k]===undefined?null:store[k]}};"
            + "var made=[];var location={hash:'#inventory'};var el={tagName:'SCRIPT',getAttribute:function(){return " + System.Text.Json.JsonSerializer.Serialize(src) + "},parentNode:{replaceChild:function(){}}};"
            + "var document={querySelectorAll:function(){return [el]},createElement:function(){var n={};made.push(n);return n},addEventListener:function(e,f){f()}};"
            + loader + ";console.log(made[0].src)");
        Assert.Equal(asked, lines[0]);
    }

    async Task<string> ServedInGamePage(Loopback? from = null)
    {
        var f = Path.Combine(mirror, "game_web.test", "client/index.html");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "<html><head><title>x</title></head><body><script src=\"/static/app/9.9.9/client.js?t=v1\"></script></body></html>");
        return Encoding.UTF8.GetString((await (from ?? server).SendAsync("GET", "game_web.test", "/client")).Body);
    }

    /// <summary>Runs the served `/client` head (its scripts that hold or add the page's files) in node on a page with the hash, the local storage and a game that answers <paramref name="getLocale"/>, and returns the storage
    /// as it is when the page's first script is put back (null: nothing stored).</summary>
    async Task<System.Text.Json.Nodes.JsonObject?> AtThePagesFirstScript(string? stored, string hash = "#loading/2", string getLocale = "en_US", ItemTexts? texts = null, bool storageThrows = false)
    {
        var state = new State(Path.Combine(tmp, $"{Guid.NewGuid():N}.db"), Py.DumpBytes(Fixtures.CONNECT), Fixtures.BASE, Fixtures.ICON, Fixtures.APP, Fixtures.LOCALE, Fixtures.TEXTURES);
        if (texts is not null) state.ItemTexts = texts;
        await using var withState = await Loopback.StartAsync(new Game(Cfg, state, mirror));
        var page = await ServedInGamePage(withState);
        var scripts = System.Text.RegularExpressions.Regex.Matches(page, "<script>(.*?)</script>", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value).Where(s => s.Contains("hrReady"));
        var js = "var window=globalThis,hooks={},store={};" + (stored is null ? "" : "store.jStorage=" + System.Text.Json.JsonSerializer.Serialize(stored) + ";")
            + "var localStorage={getItem:function(k){return store[k]===undefined?null:store[k]},setItem:function(k,v){if(" + (storageThrows ? "true" : "false") + ")throw new Error('full');store[k]=v}};"
            + "var location={hash:" + System.Text.Json.JsonSerializer.Serialize(hash) + "};window.hunter={getLocale:function(){return " + System.Text.Json.JsonSerializer.Serialize(getLocale) + "}};"
            + "var addEventListener=function(n,f){hooks[n]=f};var src={tagName:'SCRIPT',getAttribute:function(){return 'client.js'},parentNode:{replaceChild:function(){console.log(store.jStorage===undefined?'null':store.jStorage)}}};"
            + "var document={querySelectorAll:function(){return[src]},createElement:function(){return{}},addEventListener:addEventListener};"
            + string.Join(";", scripts) + ";(hooks.load||hooks.DOMContentLoaded)();";
        return System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(await Node(js)))?.AsObject();
    }

    // #2265: the loading page takes the reserve's name, and with it its picture, from the stored list, which only a later page wrote: an empty profile showed a black "LOADING"
    [Theory]
    [InlineData("de_de", "Tal \"</script>\" Ö")]  // the language the page is stored in, and a name that must neither end the script nor lose a letter
    [InlineData("fr_fr", "Test Reserve")]         // no text for the language
    public async Task TestAnEmptyProfilesLoadingPageHasTheReservesBeforeItsScriptsRun(string getLocale, string name)
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var texts = new ItemTexts(new(new() { ["de"] = new() { ["r2.name"] = "Tal \"</script>\" Ö" } }, []));
        var stored = await AtThePagesFirstScript(null, getLocale: getLocale, texts: texts);
        var reserve = Assert.Single(stored!["reserves"]!.AsArray())!;
        Assert.Equal((2, name), ((int)reserve["id"]!, (string)reserve["name"]!));
        Assert.Null(stored["globalApplicationToken"]);  // without the data's mark a later page loads the whole data over this list
    }

    [Theory]
    [InlineData("""{"reserves":[{"id":2,"name":"Stored","species":[1]}],"globalApplicationToken":"g","locale":"en_US"}""", "#loading/2")]  // the whole data
    [InlineData("""{"globalApplicationToken":"g","locale":"en_US"}""", "#loading/2")]                                                     // a marked storage gets no partial list
    [InlineData("""{"locale":"en_US"}""", "#inventory")]                                                                                  // a menu page loads the data itself
    public async Task TestTheReserveListNeverReplacesWhatThePageStored(string stored, string hash)
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        Assert.Equal(stored, (await AtThePagesFirstScript(stored, hash))!.ToJsonString());
    }

    [Fact]
    public async Task TestAReserveListWithoutTheDatasMarkIsRefreshed()  // the script's own, from before the server had this reserve
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var stored = await AtThePagesFirstScript("""{"reserves":[{"id":1,"name":"Stored"}],"locale":"en_US"}""");
        Assert.Equal("""[{"id":2,"name":"Test Reserve"}]""", stored!["reserves"]!.ToJsonString());
        Assert.Equal("en_US", (string)stored["locale"]!);  // the rest of the storage stays
    }

    [Fact]
    public async Task TestAStorageThatRefusesTheReserveListStillGetsThePagesScripts()
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        Assert.Null(await AtThePagesFirstScript(null, storageThrows: true));
    }

    /// <summary>Runs the served head script in node with a stub `window`, `localStorage` and the game's `getLocale` (<paramref name="getLocale"/>: JS source of its body, null: no `window.hunter`), and returns what it left: `{stored, ready, ms}`.</summary>
    async Task<System.Text.Json.Nodes.JsonObject> RunSeed(string? getLocale, string stored = "{\"token\":\"t\"}", bool storageThrows = false)
    {
        var page = await ServedInGamePage();
        var head = page[..page.IndexOf("</head>", StringComparison.Ordinal)];
        var from = head.LastIndexOf("<script>", head.IndexOf("window.hrReady=", StringComparison.Ordinal), StringComparison.Ordinal) + "<script>".Length;
        var script = head[from..head.IndexOf("</script>", from, StringComparison.Ordinal)];
        var js = "var store={jStorage:" + System.Text.Json.JsonSerializer.Serialize(stored) + "};var window=globalThis;"
            + "var localStorage={getItem:function(k){return store[k]===undefined?null:store[k]},setItem:function(k,v){if(" + (storageThrows ? "true" : "false") + ")throw new Error('full');store[k]=v}};"
            + (getLocale is null ? "" : "window.hunter={getLocale:function(){" + getLocale + "}};")
            + script + ";var t0=Date.now();window.hrReady.then(function(){var o=JSON.parse(store.jStorage);console.log(JSON.stringify({stored:o,game:store.hrLocale===undefined?null:store.hrLocale,ready:true,ms:Date.now()-t0}))});"
            + "setTimeout(function(){console.log(JSON.stringify({late:store.jStorage}))},2600);";
        var lines = await Node(js);
        var result = System.Text.Json.Nodes.JsonNode.Parse(lines[0])!.AsObject();
        result["late"] = System.Text.Json.Nodes.JsonNode.Parse(lines[1])!["late"]!.GetValue<string>();
        return result;
    }

    /// <summary>The lines a script printed in node (it must exit with 0).</summary>
    static async Task<string[]> Node(string js)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "seed-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(tmp, js);
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", $"\"{tmp}\"") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var lines = (await p.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            await p.WaitForExitAsync();
            Assert.Equal(0, p.ExitCode);
            return lines;
        }
        finally { File.Delete(tmp); }
    }

    // #1652: the game shows its browser when the page's load ends, so a menu page's load waits for its style sheets and scripts again (a load that ended on the bare page showed the previous page's last picture
    // and a black gap); only the start's `#loading` pages, which the game opens twice at once, get them after their load (#476). Runs the served loader in node with a stub page.
    [Theory]
    [InlineData("se_sv", "sv_se")]
    [InlineData("no_no", "nb_no")]
    [InlineData("si_si", "sl_si")]
    [InlineData("de_de", "de_de")]
    public async Task TestTheLodgeEditorReadsTheGamesSpellingAsOurs(string asked, string ours)  // #2173
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;
        await using var own = await Loopback.StartAsync(new Game(cfg, null, mirror));
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.9/webgui/index.html");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "<script src=\"/dist/main.js\"></script>");
        var page = Encoding.UTF8.GetString((await own.SendAsync("GET", "game_web.test", "/static/app/9.9.9/webgui/index.html")).Body);
        var from = page.IndexOf("<script>", StringComparison.Ordinal) + "<script>".Length;
        var js = "var window=globalThis;window.fetch=void 0;var location={origin:'https://game',pathname:'/static/app/9.9.9/webgui/index.html'};var src;"
            + "window.hunter={getLocale:function(){return Promise.resolve('" + asked + "')}};"
            + "var document={createElement:function(){return{}},head:{appendChild:function(s){src=s.src;s.onload()}},"
            + "body:{appendChild:function(){console.log(JSON.stringify({src:src,locale:window.hunter.getLocale()}));process.exit(0)}}};"
            + page[from..page.IndexOf("</script>", from, StringComparison.Ordinal)];
        var seen = JsonNode.Parse((await Node(js))[0])!;
        Assert.Equal($"/static/app/9.9.9/locale/{ours}.js", (string)seen["src"]!);
        Assert.Equal(ours, (string)seen["locale"]!);
    }

    [Theory]
    [InlineData("#inventory", "ready")]
    [InlineData("#missions", "ready")]
    [InlineData("#pause_menu", "ready")]
    [InlineData("#lodge_edit", "ready")]
    [InlineData("", "ready")]
    [InlineData("#loading", "after load")]
    [InlineData("#loading/3", "after load")]
    public async Task TestOnlyTheStartsLoadingPageGetsItsFilesAfterItsLoad(string hash, string when)
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var page = await ServedInGamePage();
        var at = page.IndexOf("querySelectorAll", StringComparison.Ordinal);
        var from = page.LastIndexOf("<script>", at, StringComparison.Ordinal) + "<script>".Length;
        var loader = page[from..page.IndexOf("</script>", at, StringComparison.Ordinal)];
        var js = "var window=globalThis,phase='parse',on={},put=[];window.addEventListener=function(t,f){on['w'+t]=f};var location={hash:" + System.Text.Json.JsonSerializer.Serialize(hash) + "};"
            + "var document={addEventListener:function(t,f){on['d'+t]=f},createElement:function(t){return{tagName:t}},"
            + "querySelectorAll:function(){return[{tagName:'SCRIPT',getAttribute:function(){return'/c.js'},parentNode:{replaceChild:function(n){put.push(phase+' '+n.src+' '+n.async)}}}]}};"
            + loader + ";phase='ready';on.dDOMContentLoaded&&on.dDOMContentLoaded();phase='load';on.wload&&on.wload();phase='after load';setTimeout(function(){console.log(JSON.stringify(put))},50)";
        Assert.Equal($"[\"{when} /c.js false\"]", Assert.Single(await Node(js)));  // put back once, as an ordered script, at the time named
    }

    [Fact]
    public async Task AScrollbarsSliderIsDraggedAndTheRestOfTheBarStaysTheBrowsers()
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var script = Replay.TimerFix.DragFix["<script>".Length..^"</script>".Length];
        // boxes of the missions list's size and one too low for a slider, their bars right of x 100; at the top the slider covers y 15 to 115
        var js = "var on={},addEventListener=function(t,f){on[t]=f},document={documentElement:{}};" + script + ";"
            + "function box(h,sh){return{clientHeight:h,scrollHeight:sh,scrollTop:0,clientWidth:100,clientLeft:0,clientTop:0,getBoundingClientRect:function(){return{left:0,top:0}}}}"
            + "function fire(n,t,x,y){on[n]({target:t,button:0,clientX:x,clientY:y})}"
            + "var a=box(986,9325);fire('mousedown',a,104,60);fire('mousemove',a,104,160);fire('mouseup',a,104,160);console.log(Math.round(a.scrollTop));"
            + "a.scrollTop=0;fire('mousedown',a,104,500);a.scrollTop=863;fire('mousemove',a,104,501);fire('mouseup',a,104,501);console.log(a.scrollTop);"  // the browser's page step, then a hand's 1
            + "a.scrollTop=0;fire('mousedown',a,104,5);fire('mousemove',a,104,6);console.log(a.scrollTop);"
            + "fire('mousedown',a,50,60);fire('mousemove',a,50,160);console.log(a.scrollTop);"
            + "var b=box(986,9325);fire('mousedown',a,104,60);fire('mousedown',b,50,300);fire('mousemove',b,50,340);console.log(a.scrollTop+' '+b.scrollTop);"  // the release was lost
            + "fire('mousedown',a,104,60);on.blur();fire('mousemove',a,104,160);console.log(a.scrollTop);"
            + "var c=box(40,200);fire('mousedown',c,104,20);fire('mousemove',c,104,22);console.log(c.scrollTop);";
        Assert.Equal(["975", "863", "0", "0", "0 0", "0", "0"], await Node(js));
    }

    // #2221: an invented page script holding the places the reserve box edits, with stubs for what the added code calls. `run` renders the missions page on a reply, stars a favourite, ticks another
    // "Filter in" block and unticks the box, and prints what each list holds. Mission 1 is of reserve 2, mission 2 of reserve 3, mission 3 of any.
    const string BoxPage = """
        var window={},handlers={},view,M=[{id:1,reserves:[2]},{id:2,reserves:[3]},{id:3,reserves:[]}];
        function el(){var o={length:0};["append","css","text","prop","parent","multiselect","val"].forEach(function(k){o[k]=function(){return o}});o.find=function(){return o};o.on=function(e,f){handlers[e]=f;return o};return o}
        function c(){return el()}
        var v=function(k){return k},r={v1:function(){return{catch:function(){}}}},Ctl,p={execute:function(n,f){Ctl.filters=f,Ctl.block_id=f.block_id,Ctl.render(f)}},a={missionFilterRegion:{show:function(x){view=x,x.onDomRefresh()}}};
        function lists(i,ms){return ms.filter(function(t){return!(0<i.reserve.length&&!i.reserve.some(function(e){return-1<t.reserves.indexOf(parseInt(e))}))}).map(function(t){return t.id}).join("")}
        function packs(n,ms){return ms.filter(function(t){return!(0<n.reserve.length&&!n.reserve.some(function(e){return-1<t.reserves.indexOf(parseInt(e))}))}).map(function(t){return t.id}).join("")}
        function D(o){this.options=o,this.filters={block_id:"all",reserve:[]},this.reserve_map={}}
        D.prototype={updateFilterIn:function(){this.filters.reserve=[],p.execute("applyFilters",this.filters),this.onDomRefresh()},onDomRefresh:function(){c("#reserves-multiselect").multiselect({})}};
        function run(reply){window={},handlers={};var o={},out={};
        Ctl={missionsData:reply,filters:{reserve:[]},block_id:null,render:function(f){this.shown=lists(f,M),this.favourites=packs(f,M)},
        start:function(){a.missionFilterRegion.show(new D({filter_data:o})),this.render(this.filters)},
        star:function(){this.favourites=packs("favourite"==this.block_id||"all"==this.block_id?this.filters:{reserve:[]},M)}};
        Ctl.start();out.open=Ctl.shown+"/"+Ctl.favourites;Ctl.star();out.star=Ctl.favourites;view.updateFilterIn();out.block=Ctl.shown;out.box=!!handlers.change;
        if(handlers.change){handlers.change.call({checked:false});out.unticked=Ctl.shown}return out}
        console.log(JSON.stringify([{only_this_reserve:true,hunt_reserve:2},{only_this_reserve:false,hunt_reserve:2},{only_this_reserve:true,hunt_reserve:null},{}].map(run)));
        """;

    async Task<Reply> BoxScript(string script)
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, script);
        return await R("GET", "game_web.test", "/static/app/9.9.8/client.js");
    }

    [Fact]
    public async Task TestTheReserveBoxFiltersTheListsAndUntickedTheyAreAsBefore()  // #2221
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var served = Encoding.UTF8.GetString((await BoxScript(BoxPage)).Body);
        var before = JsonNode.Parse(Assert.Single(await Node(BoxPage)))!.AsArray();
        var after = JsonNode.Parse(Assert.Single(await Node(served)))!.AsArray();
        // ticked in a hunt: the hunt's reserve and the mission of any, on opening, after a star and in another block; unticked on the page, everything
        Assert.Equal("""{"open":"13/13","star":"13","block":"13","box":true,"unticked":"123"}""", after[0]!.ToJsonString());
        foreach (var (at, box) in new[] { (1, true), (2, true), (3, false) })  // unticked, outside a hunt, a reply without the fields: the unedited page's lists
        {
            var (page, edited) = (before[at]!.AsObject(), after[at]!.AsObject());
            Assert.Equal(((string)page["open"]!, (string)page["star"]!, (string)page["block"]!, box), ((string)edited["open"]!, (string)edited["star"]!, (string)edited["block"]!, (bool)edited["box"]!));
        }
    }

    [Fact]
    public async Task TestAPageScriptThatLacksOnePlaceOfTheReserveBoxIsServedWithNoneOfItsEdits()  // #2221
    {
        var script = BoxPage.Replace("this.filters.reserve=[],", "this.filters.reserve.length=0,", StringComparison.Ordinal);
        var reply = await BoxScript(script);
        Assert.Equal(("mirror", script), (reply.Source, Encoding.UTF8.GetString(reply.Body)));
    }

    internal static bool HasNode()
    {
        try { using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", "-v") { RedirectStandardOutput = true })!; p.WaitForExit(); return p.ExitCode == 0; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    [Theory]
    [InlineData("return 'fr_FR'", "fr_FR")]                                  // at once
    [InlineData("return Promise.resolve('fr_fr')", "fr_FR")]                 // the game answers in lower case, a promise, as the current build does: the list's own code is written
    [InlineData("return Promise.resolve('PT_br')", "pt_BR")]
    [InlineData("return 'nb_no'", "nb_NO")]
    [InlineData("return Promise.resolve('se_sv')", "sv_SE")]  // the game's own spellings (#2173)
    [InlineData("return 'no_NO'", "nb_NO")]
    [InlineData("return 'si_si'", "sl_SI")]
    [InlineData("return 'et_EE'", null)]                                     // the game has it, the page has no text file for it
    [InlineData("return 'fr_fr/../x'", null)]                                // never a path into the page's script address
    [InlineData("return 42", null)]
    [InlineData("return ''", null)]
    [InlineData("throw new Error('no')", null)]
    [InlineData("return Promise.reject(new Error('no'))", null)]
    public async Task TestTheHeadScriptStoresOnlyALanguageThePageHasAndKeepsTheRestOfTheStorage(string getLocale, string? stored)
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var r = await RunSeed(getLocale);
        Assert.True(r["ms"]!.GetValue<double>() < 1500, "the scripts are not held for a failing or answered getLocale");
        Assert.Equal(stored, (string?)r["stored"]!["locale"]);
        Assert.Equal(stored, (string?)r["game"]);  // the same language under a key the page does not write (#2286)
        Assert.Equal("t", (string)r["stored"]!["token"]!);  // what the page stored stays
    }

    [Fact]
    public async Task TestTheHeadScriptSurvivesNoGameObjectACorruptStorageAndAStorageThatThrows()
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        Assert.Null((string?)(await RunSeed(null))["stored"]!["locale"]);
        Assert.Equal("de_DE", (string)(await RunSeed("return 'de_DE'", stored: "{not json"))["stored"]!["locale"]!);  // a corrupt storage is replaced
        Assert.True((await RunSeed("return 'de_DE'", storageThrows: true))["ready"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TestAGetLocaleThatNeverAnswersHoldsTheScriptsForTwoSecondsAndAnAnswerAfterThatWritesNothing()
    {
        Assert.SkipUnless(HasNode(), "node is not installed");
        var r = await RunSeed("return new Promise(function(ok){setTimeout(function(){ok('fr_FR')},2300)})");
        Assert.InRange(r["ms"]!.GetValue<double>(), 1800, 2600);
        Assert.Null((string?)r["stored"]!["locale"]);
        Assert.DoesNotContain("locale", r["late"]!.GetValue<string>());  // the late answer must not rewrite the storage the page has filled meanwhile
    }

    [Fact]
    public async Task TestTheMissionPanelWritesCarryThePlayersToken()
    {
        const string was = "x=r.v1(\"POST\",\"/v1/mission/missions\",{oauth_access_token:a,lang:i});y=r.v1(\"POST\",\"/v1/mission/activate\",{mission_id:t},{});z=r.v1(\"POST\",\"/v1/mission/activate_all_available\",{},{});"
            + "w=r.v1(\"POST\",\"/v1/mission/update_favourite\",{group_id:t,is_favourite:a},{});own=r.v1(\"POST\",\"/v1/mission/activate\",{mission_id:t,oauth_access_token:k},{});"
            + "other=r.v1(\"POST\",\"/v1/mission/update_other\",{a:1},{});";
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, was);
        var text = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        const string required = ",{authMode:\"required\"});";
        Assert.Contains("x=r.v1(\"POST\",\"/v1/mission/missions\",{oauth_access_token:a,lang:i});", text);  // the list already has its own
        Assert.Contains("y=r.v1(\"POST\",\"/v1/mission/activate\",{mission_id:t}" + required, text);
        Assert.Contains("z=r.v1(\"POST\",\"/v1/mission/activate_all_available\",{}" + required, text);
        Assert.Contains("w=r.v1(\"POST\",\"/v1/mission/update_favourite\",{group_id:t,is_favourite:a}" + required, text);
        Assert.Contains("own=r.v1(\"POST\",\"/v1/mission/activate\",{mission_id:t,oauth_access_token:k},{});", text);  // a write with its own token and an unrelated update_ call stay as they are
        Assert.Contains("other=r.v1(\"POST\",\"/v1/mission/update_other\",{a:1},{});", text);
    }

    [Fact]
    public async Task TestTheLoadoutSavesCarryThePlayersToken()
    {
        const string icon = "a=P.v1(\"PUT\",\"/game/user/loadout/\"+this.model.get(\"id\"),{name:this.model.get(\"name\"),color:this.model.get(\"color\"),items:this.model.get(\"items\")})",
            dialog = "b=P.v1(\"PUT\",\"/game/user/loadout/\"+e,{name:t.get(\"name\"),color:t.get(\"color\"),items:t.get(\"items\")})",
            list = "c=P.v1(\"GET\",\"/game/user/loadout\",void 0,{authMode:P.AUTH_MODE_REQUIRED});", lodge = "d=P.v1(\"PUT\",\"/game/user/lodges/\"+t.id+\"/settings\",{name:t.name},{headers:{}})";
        const string required = ",{authMode:\"required\"})";
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, icon + ",this.close();" + dialog + "}};" + list + lodge);
        var text = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        Assert.Equal(icon[..^1] + required + ",this.close();" + dialog[..^1] + required + "}};" + list + lodge, text);  // only the two saves, each once
        // a script already corrected, and one without the saves, are served as they are
        foreach (var script in new[] { text, list + lodge })
        {
            File.WriteAllText(f, script);
            Same((Encoding.UTF8.GetBytes(script), "mirror"), await R("GET", "game_web.test", "/static/app/9.9.8/client.js"));
        }
    }

    [Fact]
    public async Task TestTheLodgeDoorPageGetsPlayersAndFriendsTabsOnlyWhenAllItsPlacesAreFound()  // #1311
    {
        const string loaded = "this.$(\".lodge-select__loading\").remove(),e.n=6;break;", render = "renderLodge:function(e){return this.itemTemplate(",
            open = $"e.n=1,{ProtocolLiterals.PageBridge}.getLocalPlayerGuid();case 1:return i=e.v,console.log(\"lodge=\"";
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        async Task<string> Served(string script)
        {
            File.WriteAllText(f, script);
            return Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        }
        var text = await Served("a;" + loaded + "b;" + render + "c;" + open + "d;");
        Assert.Contains("remove(),this.hrOthers(i),e.n=6;break;", text);  // the list's load calls the tabs
        Assert.Contains("hrOthers:function(tok){", text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "renderLodge:function"));  // the method sits before the page's own, which stays
        Assert.Contains("return i=o(t.currentTarget).closest(\"[data-owner]\").data(\"owner\")||e.v,console.log(\"lodge=\"", text);  // a click names its list's owner, else the player's own
        Assert.Contains("/game/user/\"+u.id+\"/lodges", text);
        Assert.Contains("toggleClass(\"active\",j===i)", text);  // the chosen tab is marked, and the chosen person the same way (#1311)
        Assert.Contains("o(this).addClass(\"active\").siblings().removeClass(\"active\");show(u)", text);
        Assert.Contains("d(\"hun_webgui_trophy_lodge_selector_no_lodges_other\")", text);  // a list of another player's lodges that is empty names him (#1495); the page's own key is the player's own list's, which the page's template shows
        Assert.DoesNotContain("d(\"hun_webgui_trophy_lodge_selector_no_lodges\")", text);
        Assert.Contains(".replace(\"{name}\",function(){return u.name})", text);
        Assert.Contains(ProtocolLiterals.PageBridge + ".isHost()", text);  // the host and single player get the tabs at once
        Assert.Contains("\"/game/user/lodge_join\"", text);  // a joining player only when the server says his launcher patches his game
        // a script the rewrite already changed, and one missing any one of its three places, are served as they are (all or none)
        Assert.Equal(text, await Served(text));
        foreach (var missing in new[] { loaded, render, open })
        {
            var script = "a;" + loaded + "b;" + render + "c;" + open + "d;";
            script = script.Replace(missing, "x;");
            Assert.Equal(script, await Served(script));
        }
    }

    [Fact]
    public async Task TestTheInventoryTabLinksNavigateOnlyAfterTheSync()  // #1678
    {
        const string handler = "N(\".tab-row a\").click(function(e){L.updateServerPositions().then(function(){return L.updateClientPositions()}).catch(function(e){X(\"TAB_SYNC_FAILED\",\"Failed to sync inventory before tab navigation.\",e)})}),L.updateViewContainer()";
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        async Task<string> Served(string script)
        {
            File.WriteAllText(f, script);
            return Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        }
        var text = await Served("a;" + handler + ";b;");
        // the tab bar's own delegated click handler (history.stop, hash, reload) must not run at the click: the link's handler stops the click, and the bar's navigation runs after the sync
        Assert.Contains("click(function(e){var h=N(this).attr(\"href\").split(\"#\")[1];e.preventDefault(),e.stopPropagation(),L.hrGo=h,L.hrSync||(L.hrSync=Promise.race([", text);  // the click is stopped, the tab kept, and a click during a pending sync shares it
        Assert.Contains("L.updateServerPositions().then(function(){return L.updateClientPositions()}).catch(function(e){X(\"TAB_SYNC_FAILED\"", text);  // the game's copy is updated after the server's, and a failed sync is still reported
        Assert.Contains("setTimeout(e,5e3)})]).then(function(){var g=L.hrGo;L.hrSync=null,M.history.stop(),window.location.hash=g,window.location.reload()}))}),L.updateViewContainer()", text);  // one navigation, the bar's own, when done, failed or after 5 s
        Assert.DoesNotContain("window.location=g", text);  // a plain navigation by address is what the bar's reload beat (the first version)
        Assert.DoesNotContain("hasClass(\"active\")", text);  // the bar marks no active tab: every tab click saves, then navigates
        Assert.StartsWith("a;N(\".tab-row a\").click(", text);
        // a script already rewritten, and one without the handler or with it twice, are served as they are
        Assert.Equal(text, await Served(text));
        foreach (var script in new[] { "a;b;", handler + handler })
            Assert.Equal(script, await Served(script));
    }

    [Fact]
    public async Task TestTheMissionRowsTakeAClassWhenTheyOpen()
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        const string toggleSet = "toggleSet:function(){c(\".set-missions\",this.$el).toggle()}", toggleDetails = "toggleDetails:function(){c(\".mission-details\",this.$el).toggle()}", route = "l.length&&(l.find(\".set-missions\").toggle(),x())";
        File.WriteAllText(f, toggleSet + "," + toggleDetails + "," + route);
        var text = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        Assert.Contains("toggleSet:function(){c(\".set-missions\",this.$el).toggle(),c(\".set-row\",this.$el).first().toggleClass(\"hr-open\")}", text);
        Assert.Contains("toggleDetails:function(){c(\".mission-details\",this.$el).toggle(),c(\".mission-row\",this.$el).first().toggleClass(\"hr-open\")}", text);
        Assert.Contains("l.length&&(l.find(\".set-missions\").toggle(),l.find(\".set-row\").toggleClass(\"hr-open\"),x())", text);  // a pack the route opens by its id too
        // a text that is missing or doubled: the rewrite is skipped altogether (the first such script logs one warning, which a later one does not repeat)
        foreach (var script in new[] { toggleSet + "," + route, toggleSet + "," + toggleSet + "," + toggleDetails + "," + route })
        {
            File.WriteAllText(f, script);
            Assert.DoesNotContain("hr-open", Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body));
        }
    }

    [Fact]
    public async Task TestTheTaxidermizeButtonWaitsForTheServersAnswer()
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        // the two scripts' minified names: 3.0.81 (e, g) and 3.0.62 (e, f)
        foreach (var (a, g, loc) in new[] { ("e", "g", "n"), ("e", "f", "null") })
        {
            var localization = loc == "null" ? "" : $"var {loc}=e(\"localization\"),l=t(\"confirmkill/confirmkill_main\");";  // the module's own localization function, whose name the script's minifier chooses
            File.WriteAllText(f, $"{localization}function u(e){{h&&(clearTimeout(h),h=null),{a}.ethical?{g}(!0,{a}):{g}(!1),s(\"#confirm-kill-score\")}}");
            var text = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
            Assert.Contains($"({g}(!1),Promise.resolve({ProtocolLiterals.PageBridge}.getAccessToken()).then(function(t){{return fetch(\"/v1/harvest/screen\"", text);  // disabled until the answer
            Assert.Contains($".then(function(x){{x&&x.taxidermy===false||!{a}.ethical||{g}(!0,{a});!function(L){{", text);  // enabled unless the server says no
            Assert.Contains($"}},function(){{{a}.ethical&&{g}(!0,{a})}})),s(", text);  // and when the call fails
            Assert.Contains($"q.textContent=s;b.appendChild(q)}}", text);  // the notes carry text only
            Assert.Contains("x.credited_to)A(T(\"hr_shot_by\",\"Shot by {name}: the reward goes to him.\"", text);
            Assert.Contains("T(\"hr_harvest_bonus_named\",\"Harvest bonus x{multiplier}: {name}\"", text);
            Assert.Contains("T(\"hr_harvest_bonus\",\"Harvest bonus x{multiplier}\"", text);
            Assert.Contains($"}}({loc})}},function()", text);  // read with the module's localization function (English when not found)
        }
        File.WriteAllText(f, "a.ethical?f(!0,a):f(!1);b.ethical?f(!0,b):f(!1)");  // found twice: left as it is
        Assert.DoesNotContain("/v1/harvest/screen", Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body));
    }

    [Fact]
    public async Task TestTheConfirmKillPageBindsTheTaxidermizeClickOnceAndIgnoresTheScenerysNoScorePush()
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        const string click = "function g(e,t){e?s(\"#onClickTaxidermize\").click(function(){new b({model:new a.Model(t)})}).removeClass(\"disabled\"):s(\"#onClickTaxidermize\").unbind(\"click\").addClass(\"disabled\")}";
        const string push = "r.setConfirmKillScore=function(e){e=JSON.parse(e);s(\"#confirm-kill-score\").length?u(e):p=e}";
        File.WriteAllText(f, click + ";" + push);
        var text = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        // the enabling branch unbinds before it binds (a second push binds no second handler); the disabling branch is as it was
        Assert.Contains("e?s(\"#onClickTaxidermize\").unbind(\"click\").click(function(){new b(", text);
        Assert.Contains(":s(\"#onClickTaxidermize\").unbind(\"click\").addClass(\"disabled\")}", text);
        // a push whose score is exactly the game's text for a scenery carcass returns before it renders or keeps anything; any other push (an ordinary unscored harvest sends "No score. CSS: 0.0") goes on as before
        Assert.Contains("r.setConfirmKillScore=function(e){e=JSON.parse(e);if(e.score===\"No score: 0.0. CSS: 0.0\")return;s(\"#confirm-kill-score\").length?u(e):p=e}", text);
        // the guard names the whole scenery text: no prefix test, so the ordinary unscored harvest's "No score. CSS: 0.0" is not caught by it
        Assert.DoesNotContain("/^No score", text);
        Assert.DoesNotContain(".test(e.score)", text);
        // a text that is doubled: left as it is
        File.WriteAllText(f, click + ";" + click + ";" + push + ";" + push);
        text = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body);
        Assert.DoesNotContain("unbind(\"click\").click(", text);
        Assert.DoesNotContain("No score", text);
    }

    [Fact]
    public async Task TestThePageKeepsAnAvatarAddressAsTheServerSentItInsteadOfSendingItToTheOriginalsHost()
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.8/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        // the page's rewrite of every string of an API reply, as minified in 3.0.81 (the variable's name differs between builds; the host here is a stand-in)
        const string Rewrite = "a.replace(/^.*\\/(avatar\\/256\\/[^?#]+|uploads\\/[^?#]+)([?#].*)?$/i,\"https://avatar.example.test/uploads/$1$2\").replace(\"/uploads/uploads/thumb/242x242\",\"/uploads\")";
        foreach (var name in new[] { "a", "t" })
        {
            File.WriteAllText(f, $"x=function({name}){{return\"string\"==typeof {name}?" + Rewrite.Replace("a.replace", name + ".replace") + $":{name}}}");
            Assert.Equal($"x=function({name}){{return\"string\"==typeof {name}?{name}:{name}}}", Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body));  // the string stays as it is
        }
        File.WriteAllText(f, Rewrite + ";" + Rewrite);  // found twice: left as it is
        Assert.Equal(Rewrite + ";" + Rewrite, Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body));
        File.WriteAllText(f, "a.replace(/^.*\\/(avatar\\/256\\/[^?#]+)([?#].*)?$/i,\"https://avatar.example.test/uploads/$1$2\")");  // another rewrite: not ours
        Assert.Contains("avatar.example.test", Encoding.UTF8.GetString((await R("GET", "game_web.test", "/static/app/9.9.8/client.js")).Body));
    }

    [Fact]
    public async Task TestMissionsAndEditorPagesFillTheWindowInsteadOfAFixedBox()
    {
        var f = Path.Combine(mirror, "game_web.test", "client/index.html");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "<html><head><link href=\"/static/app/9.9.9/client.css\"></head><body></body></html>");
        var reply = await R("GET", "game_web.test", "/client");
        var page = Encoding.UTF8.GetString(reply.Body);
        Assert.EndsWith("</style></head><body></body></html>", page);  // after the page's own style sheets, in the head
        Assert.Contains("body#client_missions_page #main #page_body{box-sizing:border-box;width:100%;max-width:75rem;height:100%;margin:0 auto;display:flex;flex-direction:column}", page);
        Assert.Contains("body#client_missions_page #main #page_body #ajax_content{flex:1 1 0;min-height:0;max-height:none}", page);  // the list takes the height left in the box, its scrollbar stays inside
        Assert.Contains("html body#lodge_edit #main,html body#client_missions_page #main{flex:1 1 0;min-height:0;height:auto}", page);  // the frame is no longer cut off under the tab bar
        Assert.Contains("fieldset label:not([for=\"hide-completed\"]){display:block;width:auto}", page);  // the filters' labels stay above their controls (Search too) in a wide box
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "window\\.game=\\{\\}"));  // the key binding forwarder: once, defined only where the page has none, forwarding to ewcallback at call time
        Assert.Contains("if(g[n]===undefined)g[n]=function(){var c=window.ewcallback;if(c&&typeof c[n]==='function')return c[n].apply(c,arguments)}", page);
        Assert.Contains("['updateKeybinding','overrideKeybinding']", page);
        Assert.Contains("body#client_missions_page .set-row.hr-open .state-icon-container i,html body#client_missions_page .mission-row.hr-open .state-icon-container i{display:inline-block;transform:rotate(90deg)}", page);  // the arrow of an open pack or mission turns
        Assert.Contains("#lodge-main-view .inventory-item{content-visibility:auto}", page);  // the lodge's items out of view are not painted
        Assert.Contains(".inventory-bottom .backpack-view-container>.backpack-view{overflow-y:auto}.inventory-bottom .backpack-view-container>.backpack-view>.backpack-slot{align-self:flex-start;min-height:100%}", page);  // a full backpack scrolls (#1039)
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, System.Text.RegularExpressions.Regex.Escape(Replay.TimerFix.DragFix)));  // a scrollbar can be dragged (#1958)
        var style = page[page.IndexOf("<style>", StringComparison.Ordinal)..];
        Assert.DoesNotContain("px", style);  // nothing in it is a fixed size
        Assert.Contains(("Cache-Control", "no-cache"), reply.Headers);
        File.WriteAllText(f, "<html><body></body></html>");  // a page without a head is served as it is
        Same(("<html><body></body></html>"u8.ToArray(), "mirror"), await R("GET", "game_web.test", "/client"));
    }

    // #1972: what the launcher's switches say (LauncherBridgeTests: 14 and 15) is read by a script that runs before anything else of the page
    [Fact]
    public async Task TheInGamePageReadsItsSizeFromTheGamesBrowserFirst()
    {
        var f = Path.Combine(mirror, "game_web.test", "client/index.html");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "<!doctype html><html><HEAD lang=\"en\"><link rel=\"stylesheet\" href=\"/a.css\"></HEAD><body></body></html>");
        var page = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/client")).Body);
        Assert.StartsWith("<!doctype html><html><HEAD lang=\"en\"><script>(function(){try{", page);  // before the style sheet, so before the first paint
        Assert.SkipUnless(HasNode(), "node is not installed");
        var script = System.Text.RegularExpressions.Regex.Match(page, "<script>(.*?)</script>").Groups[1].Value;
        // a stub page per run: the fixed-width size the browser answers, the window's width and height, a probe that throws; [viewport tag, elements left in the page]
        var lines = await Node("var run=function(size,innerWidth,innerHeight,fails){var tag=null,left=0,document={documentElement:{appendChild:function(p){left++;return p},removeChild:function(){left--}},"
            + "createElement:function(){return{style:{}}},head:{appendChild:function(m){tag=m.name+' '+m.content}}},getComputedStyle=function(){if(fails)throw 1;return{fontSize:size+'px'}};"
            + script + ";return[tag,left]};console.log(JSON.stringify([run(13,1920,1080),run(16,1920,1080),run(14,1920,1080),run(15,1920,1080),run(15,1920,768),run(15,1280,1080),run(15,1920,300),run(15,1920,1080,true)]))");
        static string Tag(string k) => $"[\"viewport initial-scale={k},minimum-scale={k},maximum-scale={k},user-scalable=no\",0]";
        Assert.Equal($"[[null,0],[null,0],{Tag("1.25")},{Tag("1.5")},{Tag("1.0816901408450703")},{Tag("1.25")},{Tag("1")},[null,0]]", Assert.Single(lines).Trim());
    }

    [Fact]
    public async Task TestTheInGamePageFinishesLoadingBeforeItsScriptsAndStyleSheets()
    {
        var f = Path.Combine(mirror, "game_web.test", "client/index.html");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        const string Inline = "<script>var hunterSetLocale = function(s) {};</script>";
        File.WriteAllText(f, "<html><head><link href='https://fonts.example.test/css' rel='stylesheet' type='text/css'><link rel=\"icon\" href=\"/favicon.ico\">"
            + "<link rel=\"stylesheet\" href=\"/static/app/9.9.9/libs.css\">\n<link rel=\"stylesheet\" href=\"/static/app/9.9.9/client.css\"></head><body>" + Inline
            + "<script src=\"/static/app/9.9.9/libs.js?t=v1\"></script>\n<script src=\"/static/app/9.9.9/client.js?t=v1\"></script></body></html>");
        var page = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/client")).Body);
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"<link\b[^>]*rel=[""']?stylesheet|<script\b[^>]*\ssrc=", System.Text.RegularExpressions.RegexOptions.IgnoreCase), page);  // nothing the page's own load waits for
        Assert.Contains("<link rel=\"icon\" href=\"/favicon.ico\">", page);
        // every file is still named, in its place and order, so the window-fitting style after the sheets still wins and the scripts run as before
        string[] order = ["href='https://fonts.example.test/css' rel='hr-defer'", "<link rel=\"hr-defer\" href=\"/static/app/9.9.9/libs.css?t=page14\">", "<link rel=\"hr-defer\" href=\"/static/app/9.9.9/client.css?t=page14\">",
            "<style>html body#lodge_edit", Inline, "<script data-hr-src=\"/static/app/9.9.9/libs.js?t=v1\"></script>", "<script data-hr-src=\"/static/app/9.9.9/client.js?t=page14\"></script>"];
        var at = order.Select(s => page.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, at);
        Assert.Equal(at.Order().ToArray(), at);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "addEventListener\\(\"load\""));  // the loader that puts them back after the load event, once (run in a browser: PR #1233)
        File.WriteAllText(f, "<html><body><script src=\"/static/app/9.9.9/client.js\"></script></body></html>");  // a page without a head has no place for the loader: served as it is
        Assert.Contains("<script src=\"/static/app/9.9.9/client.js?t=page14\">", Encoding.UTF8.GetString((await R("GET", "game_web.test", "/client")).Body));
    }

    [Fact]
    public async Task TestTheRewrittenScriptIsAnsweredNotModifiedWhenTheBrowserHasIt()
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.9/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "a({timer:e[4]});b({timer:e[2]});");
        const string Script = "/static/app/9.9.9/client.js?t=page14";
        var full = await R("GET", "game_web.test", Script);
        Assert.Contains(("Cache-Control", "no-cache"), full.Headers);
        var tag = full.Headers.Single(h => h.Name == "ETag").Value;
        var again = await R("GET", "game_web.test", Script, ("If-None-Match", tag));
        Assert.Equal(304, again.Status);
        Assert.Empty(again.Body);
        Assert.Contains(("ETag", tag), again.Headers);
        Assert.Equal(304, (await R("GET", "game_web.test", Script, ("If-None-Match", "\"other\", W/" + tag))).Status);  // a list, a tag a proxy weakened
        using (var wire = new HttpRequestMessage(HttpMethod.Get, "http://game_web.test" + Script))
        {
            wire.Headers.TryAddWithoutValidation("If-None-Match", tag);
            using var answer = await server.Http.SendAsync(wire, TestContext.Current.CancellationToken);
            Assert.Equal(System.Net.HttpStatusCode.NotModified, answer.StatusCode);  // on the wire too
            Assert.Empty(await answer.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        }
        File.WriteAllText(f, "a({timer:e[4]});b({timer:e[2]});c();");  // changed: sent in full again
        var changed = await R("GET", "game_web.test", Script, ("If-None-Match", tag));
        Assert.Equal(200, changed.Status);
        Assert.NotEqual(tag, changed.Headers.Single(h => h.Name == "ETag").Value);
        File.WriteAllText(f, "unrelated script");  // served as it is (no no-cache): no tag
        Assert.DoesNotContain((await R("GET", "game_web.test", Script)).Headers, h => h.Name == "ETag");
    }

    [Fact]
    public async Task TestThePagesLoadRobotoFromThisServerAndNotFromGoogle()
    {
        void Put(string path, string text)
        {
            var f = Path.Combine(mirror, "game_web.test", path);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        const string Prefetch = "<link rel=\"dns-prefetch\" href=\"//fonts.googleapis.com\">\n        <link rel=\"dns-prefetch\" href=\"//fonts.gstatic.com\">\n        ";
        const string Sheet = "<link href='https://fonts.googleapis.com/css?family=Roboto' rel='stylesheet' type='text/css'>";
        Put("client/index.html", "<html><head>" + Prefetch + Sheet + "<link rel=\"stylesheet\" href=\"/static/app/9.9.9/client.css\"></head><body></body></html>");
        var reply = await R("GET", "game_web.test", "/client");
        var page = Encoding.UTF8.GetString(reply.Body);
        Assert.DoesNotContain("googleapis", page);
        Assert.DoesNotContain("gstatic", page);
        Assert.DoesNotContain("dns-prefetch", page);
        Assert.DoesNotContain("<style>@font-face", page[..page.IndexOf("<link rel=\"hr-defer\" href=\"/static/app/9.9.9/client.css?t=page14\">", StringComparison.Ordinal)]);  // the link is dropped, not replaced: client.css declares the Roboto that wins
        Assert.Contains(("Cache-Control", "no-cache"), reply.Headers);
        Put("client/index.html", "<html><head>" + Sheet + "</head><body></body></html>");  // a page without the two prefetch links keeps its Google link (and is still fitted to the window)
        Assert.Contains("googleapis", Encoding.UTF8.GetString((await R("GET", "game_web.test", "/client")).Body));

        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;
        await using var own = await Loopback.StartAsync(new Game(cfg, null, mirror));
        Put("static/app/9.9.9/webgui/index.html", "<head><link rel=\"stylesheet\" href=\"https://fonts.googleapis.com/css?family=Roboto:300,400,400italic,500,500italic,700,700italic\"><link rel=\"stylesheet\" href=\"//cdnjs.example.test/leaflet.css\" /></head><script src=\"/dist/main.js\"></script>");
        var frame = Encoding.UTF8.GetString((await own.SendAsync("GET", "game_web.test", "/static/app/9.9.9/webgui/index.html")).Body);
        Assert.DoesNotContain("googleapis", frame);
        Assert.StartsWith("<head><style>@font-face{font-family:'Roboto';font-style:normal;font-weight:300 700;src:url(/static/font/roboto-cyrillic-ext.woff2) format('woff2');unicode-range:U+0460-052F, U+1C80-1C8A, U+20B4, U+2DE0-2DFF, U+A640-A69F, U+FE2E-FE2F}", frame);  // Google's subsets and ranges, upright first
        Assert.Contains("@font-face{font-family:'Roboto';font-style:italic;font-weight:400 700;src:url(/static/font/roboto-latin-ext-italic.woff2) format('woff2');unicode-range:U+0100-02BA, ", frame);
        Assert.Contains("}</style><link rel=\"stylesheet\" href=\"//cdnjs.example.test/leaflet.css\" /></head>", frame);
        Assert.Contains("s.src=\"/dist/main.js?t=urls2\"", frame);  // the script rewrite of the same page still applies
        Put("static/app/9.9.8/webgui/index.html", "<head><link rel=\"stylesheet\" href=\"https://fonts.googleapis.com/css?family=Roboto:300,400\"></head>");  // another list of weights: not ours to replace
        Same(("<head><link rel=\"stylesheet\" href=\"https://fonts.googleapis.com/css?family=Roboto:300,400\"></head>"u8.ToArray(), "mirror"), await own.SendAsync("GET", "game_web.test", "/static/app/9.9.8/webgui/index.html"));
        Put("static/app/9.9.7/webgui/index.html", "<head><link rel=\"stylesheet\" href=\"//cdnjs.cloudflare.com/ajax/libs/leaflet/0.7.1/leaflet.css\" /></head>");
        Assert.Equal("<head><link rel=\"stylesheet\" href=\"/static/leaflet/0.7.1/leaflet.css\" /></head>", Encoding.UTF8.GetString((await own.SendAsync("GET", "game_web.test", "/static/app/9.9.7/webgui/index.html")).Body));  // the map's style sheet from this server
        Put("static/app/9.9.6/webgui/index.html", "<head><link rel=\"stylesheet\" href=\"//cdnjs.cloudflare.com/ajax/libs/leaflet/0.7.2/leaflet.css\" /></head>");  // another version: not ours
        Assert.Contains("0.7.2", Encoding.UTF8.GetString((await own.SendAsync("GET", "game_web.test", "/static/app/9.9.6/webgui/index.html")).Body));
    }

    [Fact]
    public async Task TestTheEmbeddedRobotoFilesAreServedWithTheirLicenceOnTheGameWebHostOnly()
    {
        List<(string, string, string)> files = [(GameAssets.Licence, "text/plain; charset=utf-8", "Copyright 2011 The Roboto Project Authors")];
        foreach (var subset in new[] { "cyrillic-ext", "cyrillic", "latin-ext", "latin" })
            files.AddRange([(GameAssets.FontPath(subset, false), "font/woff2", "wOF2"), (GameAssets.FontPath(subset, true), "font/woff2", "wOF2")]);
        foreach (var (path, type, start) in files)
        {
            var reply = await R("GET", "game_web.test", path);
            Assert.Equal(200, reply.Status);
            Assert.Equal("font", reply.Source);
            Assert.Contains(("Content-Type", type), reply.Headers);
            Assert.Contains(("Cache-Control", "public, max-age=604800"), reply.Headers);
            Assert.StartsWith(start, Encoding.UTF8.GetString(reply.Body));
            Assert.Equal("miss", (await R("GET", "static.test", path)).Source);  // the game web host's own path, not the static host's
        }
        Assert.True((await R("GET", "game_web.test", GameAssets.FontPath("latin", false))).Body.Length > 20000);
        Assert.Equal("miss", (await R("GET", "game_web.test", "/static/font/roboto-latin.woff")).Source);  // only the listed names
    }

    [Fact]
    public async Task TestTheEmbeddedLeafletFilesAreServedWithTheirLicenceOnTheGameWebHostOnly()
    {
        foreach (var (path, type, magic) in new[] { (GameAssets.LeafletCss, "text/css", "/* required styles */"), (GameAssets.LeafletFolder + "images/layers.png", "image/png", "\u0089PNG"),
                                                    (GameAssets.LeafletFolder + "images/layers-2x.png", "image/png", "\u0089PNG"), (GameAssets.LeafletFolder + "LICENSE.txt", "text/plain; charset=utf-8", "Copyright (c) 2010-2013, Vladimir Agafonkin") })
        {
            var reply = await R("GET", "game_web.test", path);
            Assert.Equal(200, reply.Status);
            Assert.Contains(("Content-Type", type), reply.Headers);
            Assert.StartsWith(magic, Encoding.Latin1.GetString(reply.Body));
            Assert.Equal("miss", (await R("GET", "static.test", path)).Source);
        }
        Assert.Contains("url(images/layers.png)", Encoding.UTF8.GetString((await R("GET", "game_web.test", GameAssets.LeafletCss)).Body));  // the pictures are asked relative to the style sheet
        Assert.Equal("miss", (await R("GET", "game_web.test", GameAssets.LeafletFolder + "images/other.png")).Source);
    }

    void PutMirror(string host, string path, string text)
    {
        var f = Path.Combine(mirror, host, path);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, Content(path, text));
    }

    [Fact]
    public async Task TestThePageAsksForTheStyleSheetUnderTheTokenSoACachedCopyIsNotUsed()
    {
        // #465: the game's browser kept the sheet it fetched before the pictures moved (Cloudflare gives every .css file max-age=14400), so the page names the sheet under the token that changed with it
        PutMirror("game_web.test", "client/index.html", "<head><link rel=\"stylesheet\" href=\"/static/app/9.9.9/libs.css?t=old\"><link rel=\"stylesheet\" href=\"/static/app/9.9.9/client.css?t=old\"><script src=\"/static/app/9.9.9/client.js\"></script></head>");
        var page = Encoding.UTF8.GetString((await R("GET", "game_web.test", "/client")).Body);
        Assert.Contains("href=\"/static/app/9.9.9/client.css?t=page14\"", page);
        Assert.Contains("src=\"/static/app/9.9.9/client.js?t=page14\"", page);
        Assert.Contains("href=\"/static/app/9.9.9/libs.css?t=page14\"", page);  // libs.css is rewritten the same way
    }

    [Fact]
    public async Task TestTheMissionsPagesPawsAreAnsweredWhereTheMirrorAndTheInstallLackThem()
    {
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;  // no archives here
        await using var own = await Loopback.StartAsync(new Game(cfg, null, mirror));
        string[] paths = ["/content/img/missions/paw_icon.png", "/static/img/missions/paw_icon.png"];  // the moved in-game sheet, and the website's web.css as it is
        foreach (var path in paths)
        {
            var paws = await own.SendAsync("GET", "game_web.test", path);
            Assert.Equal(200, paws.Status);
            Assert.Contains(("Content-Type", "image/png"), paws.Headers);
            Assert.Equal(GameAssets.Paw, paws.Body);
        }
        Assert.Equal<byte>([0x89, (byte)'P', (byte)'N', (byte)'G'], GameAssets.Paw[..4]);
        Assert.Equal((30, 15), (GameAssets.Paw[19], GameAssets.Paw[23]));  // the sheet's sprite: two 15 px paws
        Assert.Equal(404, (await own.SendAsync("GET", "static.test", paths[0])).Status);
        var page = Path.Combine(mirror, "game_web.test", "static/img/missions/paw_icon.png");
        Directory.CreateDirectory(Path.GetDirectoryName(page)!);
        File.WriteAllText(page, "<!DOCTYPE html><html></html>");  // a page saved under the picture's name leaves our drawing (#1498)
        foreach (var path in paths)
            Assert.Equal(GameAssets.Paw, (await own.SendAsync("GET", "game_web.test", path)).Body);
        PutMirror("game_web.test", "static/img/missions/paw_icon.png", "original");  // the operator's copy comes first
        foreach (var path in paths)
            Same((Pic("original"), "mirror"), await own.SendAsync("GET", "game_web.test", path));
    }

    [Fact]
    public async Task TestTheStyleSheetsPicturesUnderStaticImgAreAskedForUnderContentImgAndAnswered()
    {
        const string ClothingBarRule = "\n.client .equipment-view-container[data-current-view=\"clothing\"] .inventory-bottom{display:none}\n";
        const string Sheet = "a{background:url('/static/img/slots/rifle_sil.png')}\nb{background:url(\"//static.example.test/static/img/dog_sil.png?v=3\")}\nc{background:url(https://static.example.test/static/img/character/male.png)}\n"
            + "d{background:url(../../img/ui/gun.gif)}\ne{background:url( /static/img/cube.jpg )}\n"
            + "f{background:url(/static/svg/trash.svg)}\ng{background:url('/static/img/clip.webm')}\nh{background:url(../img/missions/x.png)}\ni{background:url(images/ui.png)}\n"
            + "j{background:url(data:image/png;base64,AAAA)}\nk{background:url(\"/content/loading/reserve_0.jpg\")}\nl{background:url('/static/img/odd name.png')}\nm{background:url(/static/img/ui/frag.svg#icon)}\nn{background:url(/static/img/ui/q.png?v=2#x)}";
        const string Moved = "a{background:url('/content/img/slots/rifle_sil.png')}\nb{background:url(\"/content/img/dog_sil.png?v=3\")}\nc{background:url(/content/img/character/male.png)}\n"
            + "d{background:url(/content/img/ui/gun.gif)}\ne{background:url(/content/img/cube.jpg)}\n"
            + "f{background:url(/static/svg/trash.svg)}\ng{background:url('/static/img/clip.webm')}\nh{background:url(../img/missions/x.png)}\ni{background:url(images/ui.png)}\n"  // not a picture, outside static/img (../img is below static/app), relative to the sheet
            + "j{background:url(data:image/png;base64,AAAA)}\nk{background:url(\"/content/loading/reserve_0.jpg\")}\nl{background:url('/static/img/odd name.png')}\nm{background:url(/content/img/ui/frag.svg#icon)}\nn{background:url(/content/img/ui/q.png?v=2#x)}";
        foreach (var name in new[] { "client.css", "libs.css" })
        {
            PutMirror("game_web.test", "static/app/9.9.9/" + name, Sheet);
            var sheet = await R("GET", "game_web.test", "/static/app/9.9.9/" + name);
            Assert.Equal(name == "client.css" ? Moved + ClothingBarRule : Moved, Encoding.UTF8.GetString(sheet.Body));
            Assert.Contains(("Cache-Control", "no-cache"), sheet.Headers);
        }
        PutMirror("game_web.test", "static/app/9.9.9/web.css", Sheet);  // a style sheet the game does not load: as it is
        Same((Encoding.UTF8.GetBytes(Sheet), "mirror"), await R("GET", "game_web.test", "/static/app/9.9.9/web.css"));
        PutMirror("game_web.test", "static/app/9.9.9/client.css", "a{background:url(images/ui.png)}");  // nothing to move: the rule is added all the same
        var unmoved = await R("GET", "game_web.test", "/static/app/9.9.9/client.css");
        Assert.Equal("a{background:url(images/ui.png)}" + ClothingBarRule, Encoding.UTF8.GetString(unmoved.Body));
        Assert.Contains(("Cache-Control", "no-cache"), unmoved.Headers);
        PutMirror("game_web.test", "static/app/9.9.9/libs.css", "a{background:url(images/ui.png)}");  // nothing to move and nothing to add: as it is
        Same(("a{background:url(images/ui.png)}"u8.ToArray(), "mirror"), await R("GET", "game_web.test", "/static/app/9.9.9/libs.css"));

        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;  // the archives are asked for these addresses too (none here), so the settings name the install
        await using var own = await Loopback.StartAsync(new Game(cfg, null, mirror));
        PutMirror("game_web.test", "static/img/slots/rifle_sil.png", "rifle");
        PutMirror("game_web.test", "static/img/character/male.png", "male");
        PutMirror("game_web.test", "static/img/ui/gun.gif", "gun");
        PutMirror("game_web.test", "static/img/cube.jpg", "cube");
        PutMirror("static.test", "static/img/cube.jpg", "other");  // the game web host's copy first
        PutMirror("static.test", "static/img/dog_sil.png", "dog");  // else the static host's
        PutMirror("static.test", "static/img/clip.webm", "clip");
        foreach (var (path, body, type) in new[] { ("/content/img/slots/rifle_sil.png", "rifle", "image/png"), ("/content/img/dog_sil.png", "dog", "image/png"), ("/content/img/character/male.png", "male", "image/png"),
                                                   ("/content/img/ui/gun.gif", "gun", "image/gif"), ("/content/img/cube.jpg", "cube", "image/jpeg") })
        {
            var picture = await own.SendAsync("GET", "game_web.test", path);
            Same((Content(path, body), "mirror"), picture);
            Assert.Contains(("Content-Type", type), picture.Headers);
        }
        var none = (await own.SendAsync("GET", "game_web.test", "/content/img/slots/unknown.png"));
        Assert.Equal(404, none.Status);  // not in the mirror, nor in the archives (none here)
        Assert.Equal("miss", none.Source);
        Assert.Equal("miss", (await own.SendAsync("GET", "game_web.test", "/content/img/clip.webm")).Source);  // not a picture
        Assert.Equal("miss", (await own.SendAsync("GET", "static.test", "/content/img/dog_sil.png")).Source);  // only the game web host's route
        // names the pattern refuses, whatever the mirror holds: an escaped slash or backslash, a name that starts with a dot, a segment over 79 characters
        PutMirror("game_web.test", "static/img/.hidden.png", "hidden");
        PutMirror("game_web.test", "static/img/slots/.x.png", "hidden");
        PutMirror("game_web.test", "static/img/" + new string('a', 79) + ".png", "long");
        PutMirror("game_web.test", "static/img/" + new string('b', 75) + ".png", "fits");
        PutMirror("game_web.test", "static/img/" + new string('c', 80) + "/x.png", "long folder");
        foreach (var path in new[] { "/content/img/..%2Fslots/rifle_sil.png", "/content/img/slots%5Crifle_sil.png", "/content/img/slots%2Frifle_sil.png", "/content/img/.hidden.png", "/content/img/slots/.x.png",
                                     "/content/img/" + new string('a', 79) + ".png", "/content/img/" + new string('c', 80) + "/x.png" })
            Assert.Equal("miss", (await own.SendAsync("GET", "game_web.test", path)).Source);
        Same((Pic("fits"), "mirror"), await own.SendAsync("GET", "game_web.test", "/content/img/" + new string('b', 75) + ".png"));  // 79 characters with the extension: the longest name
    }

    [Fact]
    public async Task TestTheLoaderPictureOfTheContentFolderIsTheStaticHostsFile()
    {
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;  // the archives are asked too (none here)
        await using var own = await Loopback.StartAsync(new Game(cfg, null, mirror));
        Assert.Equal(404, (await own.SendAsync("GET", "game_web.test", "/content/ajax-loader2.gif")).Status);  // a mirror without the file
        PutMirror("static.test", "static/img/ajax-loader2.gif", "loader");
        var loader = await own.SendAsync("GET", "game_web.test", "/content/ajax-loader2.gif");
        Same((Content(".gif", "loader"), "mirror"), loader);
        Assert.Contains(("Content-Type", "image/gif"), loader.Headers);
        Assert.Equal("miss", (await own.SendAsync("GET", "static.test", "/content/ajax-loader2.gif")).Source);  // only the game web host's route
        Assert.Equal("miss", (await own.SendAsync("GET", "game_web.test", "/content/ajax-loader3.gif")).Source);  // only that file
    }

    [Fact]
    public async Task TestThePageCopiesAnAmmunitionStackAsItIs()
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.6/client.js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        const string Clonable = "isItemClonable:function(e){return 3===e.get(\"cat\")&&1==this.unlimited_ammo&&0==e.get(\"equippedSlot\")}";
        File.WriteAllText(f, "x," + Clonable + ",y");
        Same((Encoding.UTF8.GetBytes("x," + Clonable + ",y"), "mirror"), await R("GET", "game_web.test", "/static/app/9.9.6/client.js"));
    }

    [Fact]
    public async Task TestLodgeEditorTalksToThisHostAndStaysFailSafe()
    {
        void Put(string path, string text)
        {
            var f = Path.Combine(mirror, "game_web.test", path);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;
        await using var own = await Loopback.StartAsync(new Game(cfg, null, mirror));
        Put("dist/main.js", "function a(){return 'https://api.' + getObj().getServer() + '/v1';}function b(){return 'https://apiv2.' + getObj().getServer();}function c(){return 'https://static.' + getObj().getServer();}var i=s + '/static/img/lodge/slots/' + n,j='https://static.example.test/static/img/lodge/slots/' + m,k=s + '/static/img/items/256/' + n,l=s + '/static/img/map/' + n;var g={top: this.props.offset.y / 0.9, left: this.props.offset.x / 0.9};");
        Put("static/app/9.9.9/webgui/index.html", "<script src=\"/dist/main.js\"></script>");
        var script = await own.SendAsync("GET", "game_web.test", "/dist/main.js");
        Assert.Equal("patch", script.Source);
        Assert.Equal("function a(){return window.location.origin + '/v1';}function b(){return window.location.origin + '/v1';}function c(){return window.location.origin;}var i=s + '/content/lodge/slots/' + n,j='/content/lodge/slots/' + m,k=s + '/content/items/256/' + n,l=s + '/static/img/map/' + n;var g={top: this.props.offset.y, left: this.props.offset.x};", Encoding.UTF8.GetString(script.Body));  // the lodge and item pictures are asked for under /content, which this server answers; the dragged picture is at the mouse's position, not divided by the zoom the page no longer has
        Assert.Contains(("Cache-Control", "no-cache"), script.Headers);
        var frame = await own.SendAsync("GET", "game_web.test", "/static/app/9.9.9/webgui/index.html");
        var page = Encoding.UTF8.GetString(frame.Body);
        Assert.StartsWith("<style>._2nkM,._2m_7,._1bAk,.XHcy,._3Y-A,._35mG{zoom:1}html,body{min-height:100%}body{background:#050505 linear-gradient(rgba(40,41,43,.65),rgba(7,5,12,.3))}body .OjlL,body ._15Yq{background:none;box-sizing:border-box;padding:2vmin}body .TfqS.fit,body ._1P0L.fit{box-sizing:border-box;width:100%;max-width:80rem;max-height:100%;overflow:auto}", page);  // the editor's panel is the window's size, not a fixed box; the other pages' panels are not touched
        Assert.Contains("</style><script>(function(){var n=window.hunter,f=window.fetch,g=0,L=\"\",u,z=function(x){u=x;};window.setURL=z;", page);  // before the script runs: requests that carry no token get the player's, and the game's functions that answer with a promise are made to answer at once
        Assert.DoesNotContain("px", page[..page.IndexOf("</style>", StringComparison.Ordinal)]);  // no fixed size in the style
        Assert.Contains("body .TfqS ._2nkM,body ._1P0L .XHcy{height:auto}", page);  // both scripts' names
        Assert.Contains("body ._2JVh ._2Ubp,body ._2JVh .w3T7,body ._3eN0 ._30FN,body ._3eN0 ._1UXP{zoom:calc(1/var(--z,1))}", page);  // the tooltips stay where the icon's measured position puts them inside the zoomed map
        Assert.Contains("img[src*=\"lodge/layouts/\"]", page);  // the map is scaled to the room that is left
        Assert.EndsWith("g();})();</script>" + Replay.TimerFix.DragFix, page);  // the frame is a document of its own: its lists' scrollbars get the script too (#1958)
        Assert.DoesNotContain("<script src=\"/dist/main.js\">", page);  // the page's own tag is replaced: the script is added once the answers are in, under the new token
        Assert.Contains("s.src=\"/dist/main.js?t=urls2\"", page);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, System.Text.RegularExpressions.Regex.Escape(Replay.TimerFix.DragFix)));
        Assert.Contains("window.hunter.getAuthToken()", page);
        Assert.Contains("hunterSetLocale", page);
        Assert.Contains("window.setURL(u)", page);  // the game asks the frame for the editor's route as soon as it has loaded, before the script: a stand-in keeps it and hands it to the script's own
        Assert.Contains(("Cache-Control", "no-cache"), frame.Headers);
        Put("static/app/9.9.8/webgui/index.html", "<script src=\"/other.js\"></script>");
        Same(("<script src=\"/other.js\"></script>"u8.ToArray(), "mirror"), await own.SendAsync("GET", "game_web.test", "/static/app/9.9.8/webgui/index.html"));  // a page without the tag is served as it is
        Put("dist/main.js", "function b(){return 'https://apiv2.' + getObj().getServer();}");  // a script without all three texts is served as it is
        Same(("function b(){return 'https://apiv2.' + getObj().getServer();}"u8.ToArray(), "mirror"), await own.SendAsync("GET", "game_web.test", "/dist/main.js"));
    }

    [Fact]
    public async Task TestLocaleScriptGetsTheHideAndPlayersLodgesLabelsOnlyWhenItLacksThem()  // the players label is the door page's tab (#1311), in the script's language
    {
        void Put(string name, string text)
        {
            var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.9/locale", name);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        async Task<(string Source, string Text)> Get(string name)
        {
            var reply = await R("GET", "game_web.test", $"/static/app/9.9.9/locale/{name}.js");
            return (reply.Source, Encoding.UTF8.GetString(reply.Body));
        }
        Put("en_us.js", "hunterSetLocale({\n\"a\": \"A\"\n});\n");
        Put("ru_ru.js", "hunterSetLocale({\n\"hun_web_gui_hide\": \"X\",\n\"a\": \"A\"\n});\n");
        Put("de_de.js", "hunterSetLocale({\n\"hr_players_lodges\": \"Y\",\n\"a\": \"A\"\n});\n");
        Put("fr_fr.js", "hunterSetLocale({\n\"hun_web_gui_hide\": \"X\",\n\"hr_players_lodges\": \"Y\"\n});\n");
        Put("xx_xx.js", "hunterSetLocale({\n\"a\": \"A\"\n});\n");
        Put("yy_yy.js", "something else");
        Assert.Equal(("patch", "hunterSetLocale({\n\"hun_web_gui_hide\": \"Hide\",\"hr_players_lodges\": \"Players Lodges\",\"hun_webgui_trophy_lodge_selector_no_lodges_other\": \"{name} doesn't own any lodges yet.\",\"hr_shot_by\": \"Shot by {name}: the reward goes to him.\",\"hr_harvest_bonus\": \"Harvest bonus x{multiplier}\",\"hr_harvest_bonus_named\": \"Harvest bonus x{multiplier}: {name}\",\"hr_ui_only_this_reserve\": \"Only this reserve\",\n\"a\": \"A\"\n});\n"), await Get("en_us"));
        Assert.Equal(("patch", "hunterSetLocale({\n\"hr_players_lodges\": \"\\u0417\\u0430\\u043b\\u044b \\u0438\\u0433\\u0440\\u043e\\u043a\\u043e\\u0432\",\"hun_webgui_trophy_lodge_selector_no_lodges_other\": \"{name} doesn't own any lodges yet.\",\"hr_shot_by\": \"Shot by {name}: the reward goes to him.\",\"hr_harvest_bonus\": \"Harvest bonus x{multiplier}\",\"hr_harvest_bonus_named\": \"Harvest bonus x{multiplier}: {name}\",\"hr_ui_only_this_reserve\": \"\\u0422\\u043e\\u043b\\u044c\\u043a\\u043e \\u044d\\u0442\\u043e \\u043e\\u0445\\u043e\\u0442\\u0443\\u0433\\u043e\\u0434\\u044c\\u0435\",\n\"hun_web_gui_hide\": \"X\",\n\"a\": \"A\"\n});\n"), await Get("ru_ru"));  // the language's own words, as escapes
        Assert.Equal(("patch", "hunterSetLocale({\n\"hun_web_gui_hide\": \"Hide\",\"hun_webgui_trophy_lodge_selector_no_lodges_other\": \"{name} doesn't own any lodges yet.\",\"hr_shot_by\": \"Shot by {name}: the reward goes to him.\",\"hr_harvest_bonus\": \"Harvest bonus x{multiplier}\",\"hr_harvest_bonus_named\": \"Harvest bonus x{multiplier}: {name}\",\"hr_ui_only_this_reserve\": \"Nur dieses Revier\",\n\"hr_players_lodges\": \"Y\",\n\"a\": \"A\"\n});\n"), await Get("de_de"));  // an existing label stays
        Assert.Equal(("patch", "hunterSetLocale({\n\"hun_webgui_trophy_lodge_selector_no_lodges_other\": \"{name} doesn't own any lodges yet.\",\"hr_shot_by\": \"Shot by {name}: the reward goes to him.\",\"hr_harvest_bonus\": \"Harvest bonus x{multiplier}\",\"hr_harvest_bonus_named\": \"Harvest bonus x{multiplier}: {name}\",\"hr_ui_only_this_reserve\": \"Seulement cette r\\u00e9serve\",\n\"hun_web_gui_hide\": \"X\",\n\"hr_players_lodges\": \"Y\"\n});\n"), await Get("fr_fr"));  // only the label it lacks is added
        Assert.Contains("\"hr_players_lodges\": \"Players Lodges\"", (await Get("xx_xx")).Text);  // an unknown language: English
        Assert.Equal("mirror", (await Get("yy_yy")).Source);
        // every page language has its own text
        foreach (var lang in new[] { "cs_cz", "da_dk", "de_de", "es_es", "fi_fi", "fr_fr", "hu_hu", "it_it", "nb_no", "nl_nl", "pl_pl", "pt_br", "pt_pt", "ro_ro", "ru_ru", "sl_si", "sv_se", "tr_tr" })
        {
            Put(lang + ".js", "hunterSetLocale({\n});\n");
            var label = System.Text.RegularExpressions.Regex.Match((await Get(lang)).Text, "\"hr_players_lodges\": \"([^\"]+)\"").Groups[1].Value;
            Assert.NotEqual("", label);
            // the six languages whose game texts of the other two labels are English get the English too, so the bar is not mixed
            if (lang is "cs_cz" or "da_dk" or "nl_nl" or "ro_ro" or "sl_si" or "tr_tr") Assert.Equal("Players Lodges", label);
            else Assert.NotEqual("Players Lodges", label);
            var box = System.Text.RegularExpressions.Regex.Match((await Get(lang)).Text, "\"hr_ui_only_this_reserve\": \"([^\"]+)\"").Groups[1].Value;
            Assert.NotEqual("", box);
            Assert.NotEqual("Only this reserve", box);
        }
    }

    [Theory]
    [InlineData("se_sv", "sv_se")]
    [InlineData("no_NO", "nb_no")]
    [InlineData("si_si", "sl_si")]
    [InlineData("sl_si", "sl_si")]
    public async Task ALocaleScriptAskedForInTheGamesSpellingIsServed(string asked, string file)  // #2173
    {
        var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.9/locale", file + ".js");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, "hunterSetLocale({\n\"hr_marker\": \"" + file + "\"\n});\n");
        var reply = await R("GET", "game_web.test", $"/static/app/9.9.9/locale/{asked}.js");
        Assert.Equal(200, reply.Status);
        Assert.Contains($"\"hr_marker\": \"{file}\"", Encoding.UTF8.GetString(reply.Body));
    }

    [Fact]
    public async Task TestLocaleScriptsAreServedWithTheOperatorsPageTextsWhereTheOriginalLeftEnglishAndByteIdenticalWithoutThem()  // #1335
    {
        void Put(string name, string text)
        {
            var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.9/locale", name);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        const string French = "hunterSetLocale({\n\"filter\": \"Filter\",\n\"done\": \"Cach\\u00e9s\",\n\"hun_web_gui_hide\": \"X\",\n\"hr_players_lodges\": \"Y\",\n\"hun_webgui_trophy_lodge_selector_no_lodges_other\": \"Z\",\n\"hr_shot_by\": \"S\",\n\"hr_harvest_bonus\": \"B\",\n\"hr_harvest_bonus_named\": \"N\",\n\"hr_ui_only_this_reserve\": \"R\"\n});\n";
        Put("fr_fr.js", French);
        Put("cs_cz.js", French.Replace("Cach\\u00e9s", "Done"));
        var folder = Path.Combine(tmp, "page-texts");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "en.json"), "{\"filter\": \"Filter\", \"done\": \"Done\", \"hun_web_gui_hide\": \"X\"}");
        File.WriteAllText(Path.Combine(folder, "fr.mt.json"), "{\"filter\": \"Filtre \u00e9\", \"done\": \"Fait\"}");
        File.WriteAllText(Path.Combine(folder, "cs.mt.json"), "{\"done\": \"Hotovo\"}");
        async Task<byte[]> Body(Loopback l, string code) => (await l.SendAsync("GET", "game_web.test", $"/static/app/9.9.9/locale/{code}.js", [])).Body;
        await using var plain = await Loopback.StartAsync(new Game(Cfg, null, mirror));
        await using var without = await Loopback.StartAsync(new Game(Cfg, null, mirror) { PageTexts = PageTexts.Load(Path.Combine(tmp, "none")) });
        File.WriteAllText(Path.Combine(folder, "fr.mt.json"), "{}");
        await using var empty = await Loopback.StartAsync(new Game(Cfg, null, mirror) { PageTexts = PageTexts.Load(folder) });
        Assert.Equal(await Body(plain, "fr_fr"), await Body(without, "fr_fr"));
        Assert.Equal(Encoding.Latin1.GetBytes(French), await Body(empty, "fr_fr"));  // an empty file: as recorded (nothing is added to this script)
        File.WriteAllText(Path.Combine(folder, "fr.mt.json"), "{\"filter\": \"Filtre \u00e9\", \"done\": \"Fait\"}");
        await using var own = await Loopback.StartAsync(new Game(Cfg, null, mirror) { PageTexts = PageTexts.Load(folder) });
        var fr = Encoding.Latin1.GetString(await Body(own, "fr_fr"));
        Assert.Equal("hunterSetLocale({\n\"filter\": \"Filtre \\u00e9\",\n\"done\": \"Cach\\u00e9s\",\n\"hun_web_gui_hide\": \"X\",\n\"hr_players_lodges\": \"Y\",\n\"hun_webgui_trophy_lodge_selector_no_lodges_other\": \"Z\",\n\"hr_shot_by\": \"S\",\n\"hr_harvest_bonus\": \"B\",\n\"hr_harvest_bonus_named\": \"N\",\n\"hr_ui_only_this_reserve\": \"R\"\n});\n", fr);  // the English one is ours, the original's text stays
        var parsed = PageTexts.ReadScript(fr);
        Assert.Equal(["filter", "done", "hun_web_gui_hide", "hr_players_lodges", "hun_webgui_trophy_lodge_selector_no_lodges_other", "hr_shot_by", "hr_harvest_bonus", "hr_harvest_bonus_named", "hr_ui_only_this_reserve"], parsed.Keys);
        Assert.Equal("Hotovo", PageTexts.ReadScript(Encoding.Latin1.GetString(await Body(own, "cs_cz")))["done"]);  // Czech is served the same way
        Assert.Equal(await Body(plain, "cs_cz"), await Body(without, "cs_cz"));
    }

    [Fact]
    public async Task TestTheLodgeShowLabelIsShowInEveryLanguageOrTheOperatorsTextAndTheHideLabelStaysHide()  // #1554
    {
        void Put(string name, string text)
        {
            var f = Path.Combine(mirror, "game_web.test", "static/app/9.9.9/locale", name);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, text);
        }
        string Script(string show) => $"hunterSetLocale({{\n\"hun_web_gui_show\": \"{show}\",\n\"hr_players_lodges\": \"Y\",\n\"hun_webgui_trophy_lodge_selector_no_lodges_other\": \"Z\",\n\"hr_shot_by\": \"S\",\n\"hr_harvest_bonus\": \"B\",\n\"hr_harvest_bonus_named\": \"N\",\n\"hr_ui_only_this_reserve\": \"R\"\n}});\n";
        Put("en_us.js", Script("Hide/Show Lodge in Multiplayer"));
        Put("fr_fr.js", Script("Masquer/Afficher le Lodge en multijoueur"));
        Put("de_de.js", Script("Lodge im Mehrspielermodus ein-/ausblenden"));
        var folder = Path.Combine(tmp, "page-texts");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "en.json"), "{\"hun_web_gui_hide\": \"Hide\", \"hun_web_gui_show\": \"Show\"}");
        File.WriteAllText(Path.Combine(folder, "fr.mt.json"), "{\"hun_web_gui_show\": \"Afficher\"}");
        async Task<Dictionary<string, string>> Served(Loopback l, string code) => PageTexts.ReadScript(Encoding.Latin1.GetString((await l.SendAsync("GET", "game_web.test", $"/static/app/9.9.9/locale/{code}.js", [])).Body));
        await using var plain = await Loopback.StartAsync(new Game(Cfg, null, mirror));
        await using var own = await Loopback.StartAsync(new Game(Cfg, null, mirror) { PageTexts = PageTexts.Load(folder) });
        foreach (var l in new[] { plain, own })
        {
            Assert.Equal("Show", (await Served(l, "en_us"))["hun_web_gui_show"]);
            Assert.Equal("Show", (await Served(l, "de_de"))["hun_web_gui_show"]);
            Assert.Equal("Hide", (await Served(l, "fr_fr"))["hun_web_gui_hide"]);
        }
        Assert.Equal("Show", (await Served(plain, "fr_fr"))["hun_web_gui_show"]);  // the original's French "Hide/Show" text is not kept
        Assert.Equal("Afficher", (await Served(own, "fr_fr"))["hun_web_gui_show"]);
    }

    [Fact]
    public async Task TestGameWebMapTilesFallBackToTheMapHostFolder()
    {
        foreach (var (host, path, bytes) in new[] { ("map.test", "v7/tiles/2/3/3.jpg", Content(".jpg", "map")), ("map.test", "v7/tiles/2/4/0.jpg", Content(".jpg", "out")), ("map.test", "v7/tiles/2/0/4.jpg", Content(".jpg", "out")), ("map.test", "v7/tiles/6/0/0.jpg", Content(".jpg", "out")), ("game_web.test", "content/map/v7/tiles/1/0/0.jpg", Content(".jpg", "own")), ("map.test", "v7/tiles/1/0/0.jpg", Content(".jpg", "map")) })
        {
            var f = Path.Combine(mirror, host, path);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllBytes(f, bytes);
        }
        Same((Content(".jpg", "map"), "mirror"), await R("GET", "game_web.test", "/content/map/v7/tiles/2/3/3.jpg"));
        Same((Content(".jpg", "own"), "mirror"), await R("GET", "game_web.test", "/content/map/v7/tiles/1/0/0.jpg"));
        Assert.Equal("miss", (await R("GET", "game_web.test", "/content/map/v7/tiles/2/4/0.jpg")).Source);
        Assert.Equal("miss", (await R("GET", "game_web.test", "/content/map/v7/tiles/2/0/4.jpg")).Source);
        Assert.Equal("miss", (await R("GET", "game_web.test", "/content/map/v7/tiles/6/0/0.jpg")).Source);
    }

    [Fact]
    public async Task TestArchiveAnswersOnlyPicturesPagesAndTiles()
    {
        var d = Path.Combine(tmp, "game", "archives");
        Directory.CreateDirectory(d);
        byte[] json = "{\"a\": 1}"u8.ToArray(), exe = [0x4D, 0x5A, 0x90, 0, 3, 0, 0, 0];
        (uint Hash, byte[] Data, uint Flags)[] records =
        [
            (ArcList.NameHash("p.png"), Pic("p"), 0), (ArcList.NameHash("j.png"), json, 0), (ArcList.NameHash("b.jpg"), exe, 0),  // by name: a picture, a data file, a binary
            (ArcList.NameHash("e.png"), [], 1), (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\img\x\e.png")), Pic("e"), 0),  // pinned to the folder
            (ArcList.NameHash("f.png"), [], 1), (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\img\x\f.png")), json, 0),
            (ArcList.NameHash("g.png"), [], 1), (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\img\x\g.png")), exe, 0),
            (ArcList.NameHash("s.svg"), " \n<?xml version=\"1.0\"?><svg></svg>"u8.ToArray(), 0), (ArcList.NameHash("h.svg"), "<html><body><svg></svg></body></html>"u8.ToArray(), 0), (ArcList.NameHash("k.svg"), "<svgdata/>"u8.ToArray(), 0),
            (ArcList.NameHash("w.webp"), [0x52, 0x49, 0x46, 0x46, 1, 0, 0, 0, 0x57, 0x45, 0x42, 0x50], 0),
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\map\v7\tiles\1\0\0.jpg")), json, 0),  // a map address, but not a picture
        ];
        var arc = new MemoryStream();
        using (var tab = new BinaryWriter(File.Create(Path.Combine(d, "pc0.tab"))))
        {
            tab.Write(0x800u);
            foreach (var (h, data, flags) in records)
            {
                tab.Write(h);
                tab.Write((uint)arc.Length);
                tab.Write((uint)data.Length);
                tab.Write(flags);
                arc.Write(data);
            }
        }
        File.WriteAllBytes(Path.Combine(d, "pc0.arc"), arc.ToArray());
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;
        await using var withArchives = await Loopback.StartAsync(new Game(cfg, null, mirror));
        Task<Reply> Get(string path, string host = "static.test") => withArchives.SendAsync("GET", host, path);
        Same((Pic("p"), "archive"), await Get("/static/img/x/p.png"));
        Same((Pic("e"), "archive"), await Get("/static/img/x/e.png"));
        Same((" \n<?xml version=\"1.0\"?><svg></svg>"u8.ToArray(), "archive"), await Get("/static/img/x/s.svg"));
        Same(([0x52, 0x49, 0x46, 0x46, 1, 0, 0, 0, 0x57, 0x45, 0x42, 0x50], "archive"), await Get("/static/img/x/w.webp"));
        foreach (var path in new[] { "/static/img/x/j.png", "/static/img/x/b.jpg", "/static/img/x/f.png", "/static/img/x/g.png", "/static/img/x/h.svg", "/static/img/x/k.svg" })
            Assert.Equal((404, "miss", 0), ((await Get(path)) is var r ? (r.Status, r.Source, r.Body.Length) : default));
        Assert.Equal("miss", (await Get("/v7/tiles/1/0/0.jpg", "map.test")).Source);
    }

    [Fact]
    public async Task TestArchiveExactHitsBeforeMirrorBasenameHitsAfter()
    {
        var d = Path.Combine(tmp, "game", "archives");
        Directory.CreateDirectory(d);
        (uint Hash, byte[] Data, uint Flags)[] records =
        [
            (ArcList.NameHash("x.png"), Pic("item"), 0),  // only x.png in the archives, any directory
            (ArcList.NameHash("0.jpg"), "other dir"u8.ToArray(), 1),  // basename in several dirs
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\map\v7\tiles\1\0\0.jpg")), Pic("tile"), 0),
            (ArcList.NameHash("0.png"), Pic("other 0"), 0),  // an unrelated archived 0.png (a heart hit asks for <species>/0.png)
            (ArcList.NameHash("5.png"), Array.Empty<byte>(), 1),  // an organ overlay name shared by species folders
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\img\animal_organs\24\5.png")), Pic("organ"), 0),
            (ArcList.NameHash("classy.png"), Array.Empty<byte>(), 1),  // a picture name shared by folders (the lodge's layout has one too)
            (ArcList.NameHash("only.svg"), "<svg>layout"u8.ToArray(), 0),  // a layout picture only the archive has: its name is in no other folder
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\img\lodge\lodges\classy.png")), Pic("lodge"), 0),
            (ArcList.NameHash("index.html"), Array.Empty<byte>(), 1),  // two index.html pages: the classic page and the app's
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\index.html")), "classic page"u8.ToArray(), 0),
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webguiv2\index.html")), "app page"u8.ToArray(), 0),
            (ArcList.NameHash("outline_sil.png"), Pic("outline"), 0),
            (ArcList.NameHash("shared.png"), Array.Empty<byte>(), 1),
            (ArcList.HashLittle(Encoding.ASCII.GetBytes(@"webgui\static\img\character\shared.png")), Pic("shared"), 0),
            (ArcList.NameHash("ajax-loader2.gif"), Pic("loader gif"), 0),
            (ArcList.NameHash("main.js"), "bundle"u8.ToArray(), 0),
        ];
        var arc = new MemoryStream();
        using (var tab = new BinaryWriter(File.Create(Path.Combine(d, "pc0.tab"))))
        {
            tab.Write(0x800u);
            foreach (var (h, data, flags) in records)
            {
                tab.Write(h);
                tab.Write((uint)arc.Length);
                tab.Write((uint)data.Length);
                tab.Write(flags);
                arc.Write(data);
            }
        }
        File.WriteAllBytes(Path.Combine(d, "pc0.arc"), arc.ToArray());
        foreach (var (host, path) in new[] { ("static.test", "/static/img/items/256/x.png"), ("map.test", "/v7/tiles/1/0/0.jpg"), ("map.test", "/v7/tiles/2/0/0.jpg"), ("static.test", "/static/img/animal_organs/26/female.png"), ("static.test", "/static/img/lodge/lodges/rustic.png"), ("static.test", "/static/img/lodge/skulls/skull_x.png"), ("static.test", "/static/img/lodge/other/z.png"), ("static.test", "/static/img/trophies/halloween_2022_mission.png"), ("static.test", "/static/img/trophies/Bow_Event_Gold.png") })
        {
            var f = Path.Combine(mirror, host, path.TrimStart('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllBytes(f, Content(path, "mirror"));
        }
        var cfg = (JsonObject)Cfg.DeepClone();
        cfg["install_dir"] = tmp;
        await using var withArchives = await Loopback.StartAsync(new Game(cfg, null, mirror));
        Task<Reply> Get(string host, string path) => withArchives.SendAsync("GET", host, path);
        Same((Pic("tile"), "archive"), await Get("map.test", "/v7/tiles/1/0/0.jpg"));
        Same((Content(".png", "mirror"), "mirror"), await Get("static.test", "/static/img/items/256/x.png"));
        Same((Pic("item"), "archive"), await Get("static.test", "/static/img/items/1024/x.png"));
        Same((Content(".jpg", "mirror"), "mirror"), await Get("map.test", "/v7/tiles/2/0/0.jpg"));
        Assert.Equal("miss", (await Get("map.test", "/v7/tiles/3/0/0.jpg")).Source);
        Same((Pic("organ"), "archive"), await Get("game_web.test", "/content/animal_organs/24/5.png"));
        Same((Content(".png", "mirror"), "mirror"), await Get("game_web.test", "/content/animal_organs/26/female.png"));
        Assert.Equal("miss", (await Get("game_web.test", "/content/animal_organs/25/5.png")).Source);  // another species' overlay of that name is never served
        Assert.Equal("miss", (await Get("game_web.test", "/content/animal_organs/24/0.png")).Source);  // an unrelated archived 0.png is never the overlay
        Same((Pic("lodge"), "archive"), await Get("game_web.test", "/content/lodge/lodges/classy.png"));
        Same(("<svg>layout"u8.ToArray(), "archive"), await Get("game_web.test", "/content/lodge/layouts/only.svg"));
        Same((Content(".png", "mirror"), "mirror"), await Get("game_web.test", "/content/lodge/lodges/rustic.png"));
        Assert.Equal("miss", (await Get("game_web.test", "/content/lodge/lodges/unknown.png")).Source);
        Assert.Equal("miss", (await Get("game_web.test", "/content/lodge/lodges/..%2Fx.png")).Source);  // a name outside the pattern
        Same((Content(".png", "mirror"), "mirror"), await Get("game_web.test", "/content/lodge/skulls/skull_x.png"));  // the editor's own pictures: the static host's folder
        Same((Content(".png", "mirror"), "mirror"), await Get("game_web.test", "/content/trophies/halloween_2022_mission.png"));  // an award's picture, the address of the award list: the static host's folder
        Same((Content(".png", "mirror"), "mirror"), await Get("game_web.test", "/content/trophies/Bow_Event_Gold.png"));  // the original's file names have capitals
        Assert.Equal("miss", (await Get("game_web.test", "/content/trophies/halloween_2022_x.png")).Source);  // an unknown name
        Assert.Equal("miss", (await Get("game_web.test", "/content/trophies/..%2Fx.png")).Source);  // a name outside the pattern
        Assert.Equal("miss", (await Get("static.test", "/content/trophies/halloween_2022_mission.png")).Source);  // only the game web host's route
        Assert.Equal("miss", (await Get("game_web.test", "/static/img/trophies/halloween_2022_mission.png")).Source);  // the original's static address is not a route here: the list sends the content one
        Assert.Equal("miss", (await Get("game_web.test", "/content/lodge/other/z.png")).Source);
        Same(("app page"u8.ToArray(), "archive"), await Get("game_web.test", "/static/app/3.0.81/webgui/index.html"));  // the lodge editor frame: the app's page, not the other index.html
        Same(("bundle"u8.ToArray(), "archive"), await Get("game_web.test", "/dist/main.js"));
        Assert.Equal("miss", (await Get("static.test", "/static/app/3.0.81/webgui/index.html")).Source);  // only the game web host's page
        Same((Pic("outline"), "archive"), await Get("game_web.test", "/content/img/slots/outline_sil.png"));  // a moved style-sheet picture the mirror lacks: the archive's `static/img` picture of that name
        Same((Pic("shared"), "archive"), await Get("game_web.test", "/content/img/character/shared.png"));  // a name in several folders: the one of that folder
        Same((Pic("item"), "archive"), await Get("game_web.test", "/content/img/items/1024/x.png"));
        Same((Content(".png", "mirror"), "mirror"), await Get("game_web.test", "/content/img/items/256/x.png"));  // the mirror's copy first
        Same((Pic("loader gif"), "archive"), await Get("game_web.test", "/content/ajax-loader2.gif"));
        Assert.Equal("miss", (await Get("game_web.test", "/content/img/slots/other.png")).Source);  // in neither
        Assert.Equal("miss", (await Get("static.test", "/content/img/slots/outline_sil.png")).Source);  // only the game web host's route
        Assert.Equal("miss", (await Get("game_web.test", "/static/app/3.0.81/webgui/other.html")).Source);
    }

    [Fact]
    public async Task TestStateAnswersOnlyItsExactMethodAndPath()
    {
        var state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(Fixtures.CONNECT), Fixtures.BASE, Fixtures.ICON,
            Fixtures.APP, Fixtures.LOCALE, Fixtures.TEXTURES);
        var u11 = JsonNode.Parse(state.HeartbeatReply(Fixtures.ME, Encoding.ASCII.GetBytes(
            "{\"events\": [{\"event\": 4, \"hash\": 1, \"photo_type\": 2}, {\"event\": 3, \"individual\": 9, \"extended_species\": 17}]}")))!["updates"]![0]!;
        var media = new Uri((string)JsonNode.Parse(state.UploadReply(Fixtures.ME, new Uri((string)u11["url"]!).Query.TrimStart('?'), Fixtures.PhotoJpeg()).Body)!["mediaLink"]!).AbsolutePath;
        await using var withState = await Loopback.StartAsync(new Game(Cfg, state, mirror));
        async Task<string> Source(string method, string host, string path, params (string, string)[] headers) =>
            (await withState.SendAsync(method, host, path, headers)).Source;
        // routing ignores case and a trailing slash; the handlers don't
        Assert.Equal("state", await Source("POST", "gameserver.test", HEARTBEAT));
        Assert.Equal("miss", await Source("POST", "gameserver.test", HEARTBEAT.ToUpperInvariant()));
        Assert.Equal("miss", await Source("POST", "gameserver.test", HEARTBEAT + "/"));
        Assert.Equal("state", await Source("GET", "apiv2.test", "/game/user/harvest/1"));
        // a CORS preflight for a state endpoint is the replay's, a HEAD for a stored photo the state's
        Assert.Equal("miss", await Source("OPTIONS", "api.test", BUY, ("Origin", "https://web.test"), ("Access-Control-Request-Method", "POST")));
        Assert.Equal("state", await Source("OPTIONS", "apiv2.test", "/game/user/harvest/1", ("Origin", "https://web.test"), ("Access-Control-Request-Method", "GET")));
        Assert.Equal("state", await Source("HEAD", "gameserver.test", media));
    }

    [Fact]
    public async Task TestLocalhostCorsOnlyForSwaggerOrigin()
    {
        async Task<string?> AllowOrigin(string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://gameserver.test" + HEARTBEAT) { Content = new ByteArrayContent([]) };
            request.Headers.Add("Origin", origin);
            using var response = await server.Http.SendAsync(request);
            return response.Headers.TryGetValues("Access-Control-Allow-Origin", out var v) ? v.Single() : null;
        }
        Assert.Equal("http://localhost", await AllowOrigin("http://localhost"));
        Assert.Null(await AllowOrigin("http://localhost:3000"));
        Assert.Null(await AllowOrigin("https://evil.test"));
    }

    [Fact]
    public async Task TestMissDefaults()
    {
        var r = await R("POST", "api.test", "/v1/Nope/nope");
        Assert.Equal(200, r.Status);
        Assert.Equal("null"u8.ToArray(), r.Body);
        Assert.Equal("{\"err\": 0}"u8.ToArray(), (await R("POST", "gameserver.test", "/json/x")).Body);
        r = await R("GET", "apiv2.test", "/game/user/1/x");
        Assert.Equal((404, "not_found"), (r.Status, (string)JsonNode.Parse(r.Body)!["code"]!));
        r = await R("OPTIONS", "apiv2.test", "/game/user/harvest/9", ("Origin", "https://web.test"));
        Assert.Equal("miss", r.Source);
        Assert.Contains(("Access-Control-Allow-Origin", "https://web.test"), r.Headers);
        r = await R("POST", "telemetry.test", "/collect");
        Assert.Equal((204, "sink"), (r.Status, r.Source));
    }

    [Fact]
    public async Task TestLengthsAndHeadOnTheWire()
    {
        var f = Path.Combine(mirror, "static.test", "img", "h.png");
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, Pic("image bytes"));
        using var head = await server.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "http://static.test/img/h.png"), TestContext.Current.CancellationToken);
        Assert.Equal((HttpStatusCode.OK, 15L, 0), (head.StatusCode, head.Content.Headers.ContentLength, (await head.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length));
        using var sink = await server.Http.PostAsync("http://telemetry.test/collect", new ByteArrayContent([]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, sink.StatusCode);
        Assert.False(sink.Content.Headers.Contains("Content-Length"));
    }
}
