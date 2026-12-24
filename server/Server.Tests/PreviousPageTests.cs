using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;
using static Resurgence.Server.Replay;

namespace Resurgence.Server.Tests;

/// <summary>`/client` on a mirror with no page: the previous page of the install's archives (invented here) with its stand-in for the game's object, and this server's own lodge pages.
/// The served scripts are run in node with a stub page and a game whose answers are promises.</summary>
public class PreviousPageTests : IAsyncLifetime
{
    readonly string tmp = Directory.CreateTempSubdirectory("previouspage").FullName;
    string Mirror => Path.Combine(tmp, "mirror");
    Loopback server = null!;
    Game game = null!;
    JsonObject cfg = null!;

    const string Index = "<!doctype html><html><head><title>t</title><link rel=\"stylesheet\" type=\"text/css\" href=\"compiled_client.css\"><script>var inline = 1</script></head>"
        + "<body><div id=\"main\"></div><script src=\"compiled_client.min.js\"></script></body></html>";

    // what the served page's script reads and does, by route; `hunter` answers it at once
    const string Program = """
        var route = location.hash.slice(1).split("/")[0], read = {};
        if (route === "inventory") read = { inventory: hunter.getInventory(), locale: hunter.getLocale(), auth: hunter.getAuthToken(), slots: hunter.getScenarioSlotsWhitelist() };
        if (route === "options") {
          read.before = hunter.getSettingValue(3);
          hunter.saveSettingValues([{ setting_id: 3, setting_value: 5 }]);
          read.after = hunter.getSettingValue(3);
        }
        if (route === "localteams") read = { timer: hunter.getTimer(), players: hunter.getPlayerList() };
        if (route === "confirm_kill") { ewcallback.setConfirmKillScore = function (s) { console.log("score " + s); }; }
        console.log(JSON.stringify(read));
        hunter.resumeGame();
        """;

    static string Repeat(string text, int count) => string.Join("\n", Enumerable.Repeat(text, count));

    /// <summary>A script with every place the server changes, inside a comment, and <see cref="Program"/> after it.</summary>
    static string Script(int pictures = 113) => "/*\n" + string.Join("\n",
        Repeat("\"https://apiv2.\"+hunter.getServer()+\"/a\"", 3),
        Repeat("\"http://api.\"+hunter.getServer()+\"/b\"", 6),
        Repeat("\"http://api.\"+s.server+\"/c\"", 6),
        "return\"www.\"+hunter.getServer()", "return\"http://static.\"+hunter.getServer()",
        "src=\"http://static.'+hunter.getServer()+\"/static/img/lock.png\"",  // the 114th picture address
        Repeat(@"url(\'static/img/bare.png\')", 2),
        "href=\"http://client.'+hunter.getServer()+t.url+'\"",
        "if(t){var n=b[t];n.name=1}",
        "this.syncRefilledItems(e,hunter.refillAmmoItems(e)),this.items.trigger(\"change\")",
        "var t=this.getAmmoItemsToRefill(),e=hunter.refillAmmoItems(t);this.syncRefilledItems(t,e)",
        "a.status=hunter.storePurchase(t,e),a.type_id=e,a.item_id=t,n.resolve(a)",
        ".tab-row a\").click(function(t){I.updateServerPositions(function(){I.updateClientPositions()})})",
        "toggleSet:function(){l(\".set-missions\",this.$el).toggle()}",
        "toggleDetails:function(){l(\".mission-details\",this.$el).toggle()}",
        "e.find(\".set-missions\").toggle(),",
        "e.ethical?u(!0,e):u(!1)",
        "i(\"#onClickTaxidermize\").click(",
        Repeat("\"http://static.site.test/static/img/a.png\"", pictures),
        string.Join("\n", Enumerable.Range(0, 33).Select(id => $"id:{id},name:\"EHunter_S{id}\"")))
        + "\n*/\n" + Program;

    static readonly string Style = Repeat(".a{background:url(//static.site.test/static/img/a.png)}", 66) + "\n@font-face{src:url(/static/font/a.woff)}";

    static void Archive(string install, params (string Name, string Text)[] files)
    {
        var arc = Path.Combine(install, "game", "archives", "pc0.arc");
        Directory.CreateDirectory(Path.GetDirectoryName(arc)!);
        var data = new MemoryStream();
        using (var tab = new BinaryWriter(File.Create(Path.ChangeExtension(arc, ".tab"))))
        {
            tab.Write(0x800u);
            foreach (var (name, text) in files)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                foreach (var v in new[] { ArcList.NameHash(name), (uint)data.Length, (uint)bytes.Length, 0u }) tab.Write(v);
                data.Write(bytes);
            }
        }
        File.WriteAllBytes(arc, data.ToArray());
    }

    static (string, string)[] Files(string script) =>
    [
        ("index.html", Index), ("compiled_client.min.js", script), ("compiled_client.css", Style),
        ("classy.png", "GIF89a, a lodge's card"), ("en_us.js", "hunterSetLocale({\n\"filter\": \"Filter\"\n});"), ("de_de.js", "hunterSetLocale({\n\"filter\": \"Filtern\"\n});"),
    ];

    JsonObject Config(string install, string? pages = null)
    {
        var o = new JsonObject(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["install_dir"] = install };
        o["client_pages"] = ClientPages.ParseSetting(pages is null ? null : JsonNode.Parse(pages));
        return o;
    }

    public async ValueTask InitializeAsync()
    {
        Archive(tmp, Files(Script()));
        cfg = Config(tmp);
        game = new Game(cfg, null, Mirror);
        server = await Loopback.StartAsync(game);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        Fixtures.DeleteDir(tmp);
    }

    Task<Reply> Get(string path, params (string, string)[] headers) => server.SendAsync("GET", "game_web.test", path, headers);

    async Task<string> Text(string path) => Encoding.UTF8.GetString((await Get(path)).Body);

    void MirrorPage()
    {
        var file = Path.Combine(Mirror, "game_web.test", "client", "index.html");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "<!doctype html><html><head><title>mirror</title></head><body><div id=\"main\"></div><script src=\"/static/app/9.9.9/client.js\"></script></body></html>");
    }

    static List<string> InlineScripts(string page) => [.. Regex.Matches(page, @"<script>([\s\S]*?)</script>").Select(m => m.Groups[1].Value)];

    static string Table(string page) => Regex.Match(page, @"\}\)\((\{""lodge[^)]*\})\);").Groups[1].Value;

    [Fact]
    public async Task WithoutAMirrorPageClientIsTheInstallsPageWithOwnLodgePages()
    {
        var reply = await Get("/client?cb=4");
        var page = Encoding.UTF8.GetString(reply.Body);
        Assert.Equal((200, "patch"), (reply.Status, reply.Source));
        Assert.Contains(reply.Headers, h => h is ("Cache-Control", "no-cache"));
        Assert.Contains("<title>t</title>", page);
        Assert.DoesNotContain("var inline", page);
        Assert.DoesNotContain("compiled_client", page);
        Assert.Single(Regex.Matches(page, Regex.Escape(Replay.TimerFix.DragFix)));  // a scrollbar can be dragged (#1958)
        Assert.Equal(["lodge_select", "lodge_edit"], JsonNode.Parse(Table(page))!.AsObject().Select(p => p.Key));
        var lodge = (string)JsonNode.Parse(Table(page))!["lodge_edit"]!;
        Assert.Contains("\"/game-management/lodge-edit\"", await Text(lodge));
    }

    [Fact]
    public async Task AMirrorPageIsServedAsItIsUnlessARouteIsSetToTheOwnPageAndTheSettingIsReadAgain()
    {
        MirrorPage();
        var reply = await Get("/client");
        var plain = Encoding.UTF8.GetString(reply.Body);
        Assert.Contains("<title>mirror</title>", plain);
        Assert.DoesNotContain("/own/", plain);
        Assert.DoesNotContain("/previous/", plain);

        game.Cfg = Config(tmp, """{"lodge_select": "own", "lodge_edit": "default"}""");
        var own = await Text("/client");
        Assert.Contains("<title>mirror</title>", own);
        Assert.Equal(["lodge_select"], JsonNode.Parse(Table(own))!.AsObject().Select(p => p.Key));
        Assert.True(own.IndexOf("/own/lodge.js", StringComparison.Ordinal) < own.IndexOf("data-hr-src=", StringComparison.Ordinal), "the switch runs before the page's scripts are added");

        game.Cfg = Config(tmp, "{}");
        Assert.Equal(plain, await Text("/client"));
    }

    [Theory]
    [InlineData("""{"pause_menu": "own"}""")]
    [InlineData("""{"lodge_select": "mirror"}""")]
    [InlineData("""["lodge_select"]""")]
    public void APageNameOrValueTheServerHasNotRefusesTheSetting(string setting) =>
        Assert.Throws<InvalidDataException>(() => ClientPages.ParseSetting(JsonNode.Parse(setting)));

    [Fact]
    public async Task TheInstallsFilesAreServedWithAddressesOfThisServerCompressedAndKeptByTheirToken()
    {
        var page = await Text("/client");
        var tokens = Regex.Match(InlineScripts(page).Single(s => s.Contains("\"settings\"")), @"""css"":""(\w+)"",""js"":""(\w+)""");
        var js = await Text($"/previous/client.js?v={tokens.Groups[2].Value}");
        var comment = js[..js.IndexOf("*/", StringComparison.Ordinal)];
        foreach (var gone in new[] { "getServer()+", "s.server+", "static/img", "static.site.test", "http://" })
            Assert.DoesNotContain(gone, comment);
        Assert.Equal((3, 114 + 2), (Regex.Count(comment, "\"/v1/a\""), Regex.Count(comment, "/content/img/")));

        var css = await Get($"/previous/client.css?v={tokens.Groups[1].Value}", ("Accept-Encoding", "gzip, br"));
        Assert.Contains(css.Headers, h => h is ("Content-Encoding", "gzip"));
        Assert.Contains(css.Headers, h => h.Name == "Cache-Control" && h.Value.Contains("immutable"));
        var unpacked = new MemoryStream();
        using (var zip = new GZipStream(new MemoryStream(css.Body), CompressionMode.Decompress)) zip.CopyTo(unpacked);
        var plain = (await Get("/previous/client.css")).Body;
        Assert.Equal(plain, unpacked.ToArray());
        Assert.Equal(66, Regex.Count(Encoding.UTF8.GetString(plain), "url\\(/content/img/a\\.png\\)"));
        Assert.Contains("url(/static/font/a.woff)", Encoding.UTF8.GetString(plain));

        var words = await Text("/static/app/previous/locale/de_de.js");  // the install's, with the server's labels
        Assert.Contains("\"filter\": \"Filtern\"", words);
        Assert.Contains("\"hun_web_gui_error\"", words);
    }

    [Fact]
    public async Task APageOfAnotherBuildOrAMissingFileIsNotServedAndOneLineSaysWhy()
    {
        var other = Path.Combine(tmp, "other");
        Archive(other, Files(Script(pictures: 112)));
        var log = new StringWriter();
        Assert.Null(PreviousPage.Load(other, log));
        Assert.Matches(@"^in-game pages: .*picture addresses: found 113 times, not 114.*\r?\n$", log.ToString());

        var lacking = Path.Combine(tmp, "lacking");
        Archive(lacking, [.. Files(Script()).Where(f => f.Item1 != "compiled_client.css")]);
        log = new StringWriter();
        Assert.Null(PreviousPage.Load(lacking, log));
        Assert.Matches(@"^in-game pages: .*lack webgui/compiled_client\.css.*\r?\n$", log.ToString());

        game = new Game(Config(other), null, Mirror);
        await using var own = await Loopback.StartAsync(game);
        var reply = await own.SendAsync("GET", "game_web.test", "/client");
        Assert.Equal((404, "miss"), (reply.Status, reply.Source));  // as without the page
    }

    /// <summary>Runs the served page's head scripts in node on a stub page at <paramref name="hash"/>, then what they add; returns the printed lines.</summary>
    /// <param name="setup">Script that runs before the page's: it changes what the game, the server or the clock of the stub page do.</param>
    async Task<string[]> Run(string hash, string setup = "")
    {
        var page = await Text("/client");
        var served = new JsonObject
        {
            ["head"] = new JsonArray([.. InlineScripts(page).Select(s => (JsonNode?)s)]), ["script"] = await Text("/previous/client.js"),
            ["lodge"] = await Text("/own/lodge.js"), ["hash"] = hash, ["setup"] = setup,
        };
        const string Harness = """
            const vm = require("vm"), served = SERVED;
            globalThis.window = globalThis;
            globalThis.location = { hash: served.hash, origin: "https://game_web.test" };
            const ready = [], added = [];
            const answer = v => () => Promise.resolve(v);
            window.hunter = {
              getServer: answer("s"), getLocale: answer("de_de"), getAccessToken: answer("token"), getInventory: answer('{"items":[1]}'), getScenarioSlotsWhitelist: answer([2]),
              getSettingValue: id => Promise.resolve(id * 10), getTimer: answer({ time: 7, running: true }), getPlayerList: answer([{ name: "p" }]),
              getSliderSettings: answer({}), getActionMap: answer({}), getGroupList: answer([]), getConfirmKillInfo: answer({}), getViewInfo: answer({}),
              saveSettingValues: answer(), resumeGame: () => { console.log("resumed"); setTimeout(() => process.exit(0)); },
            };
            class Element {
              constructor() { this.children = []; this.listeners = {}; this.style = {}; this.className = ""; this.own = ""; }
              get classList() { return { toggle: () => {} }; }
              append(...nodes) { this.children.push(...nodes); }
              appendChild(node) { this.children.push(node); return node; }
              replaceChildren(...nodes) { this.own = ""; this.children = nodes; }
              set textContent(v) { this.own = String(v); this.children = []; }
              remove() { this.removed = true; if (this.own.startsWith("Something")) console.log("cleared"); }
              get textContent() { return [this.own, ...this.children.map(c => c.textContent)].filter(t => t).join("|"); }
              set innerHTML(v) { throw new Error("a page puts no markup in"); }
              addEventListener(name, run) { this.listeners[name] = run; }
              click() { this.listeners.click(); }
            }
            const main = new Element();
            function add(element) {
              setTimeout(() => {
                const src = element.src || element.href;
                if (!src) return;
                if (globalThis.noTexts && src.includes("/locale/")) return element.onerror();
                added.push(src);
                if (src.includes("/locale/") && globalThis.words) window.hunterSetLocale(globalThis.words);
                if (src.startsWith("/own/lodge.js")) vm.runInThisContext(served.lodge);
                if (src.startsWith("/previous/client.js")) {
                  console.log("added " + added.filter(a => a !== src).map(a => a.split("?")[0]).sort().join(" "));
                  if (location.hash === "#confirm_kill") {
                    window.ewcallback.setConfirmKillScore('{"score":"No score: 0.0. CSS: 0.0"}');
                    window.ewcallback.setConfirmKillScore('{"score":"12"}');
                  }
                  vm.runInThisContext(served.script);
                }
                if (element.onload) element.onload();
              });
            }
            globalThis.addEventListener = (name, run) => { if (!name.startsWith("mouse")) setTimeout(run); };  // nobody moves the mouse here
            globalThis.document = {
              head: { appendChild: add, insertBefore: add, querySelector: () => null },
              body: { appendChild: element => {
                if (element.src || element.href) return add(element);
                if (!element.children.length) return;
                const failed = element.own.startsWith("Something");
                if (failed || globalThis.seeWaiting) console.log("shown " + element.textContent);
                if (failed) setTimeout(() => element.children[0].click());
              } },
              getElementById: () => main,
              createElement: () => new Element(),
              addEventListener: (name, run) => ready.push(run),
              querySelectorAll: () => [],
            };
            console.warn = m => console.log("warn " + (m.message || m));
            vm.runInThisContext(served.setup);
            served.head.forEach(s => vm.runInThisContext(s));
            setTimeout(() => ready.forEach(run => run()));
            setTimeout(() => process.exit(2), 10000);
            """;
        var file = Path.Combine(tmp, "page.js");
        File.WriteAllText(file, Harness.Replace("SERVED", served.ToJsonString()));
        using var node = Process.Start(new ProcessStartInfo("node", $"\"{file}\"") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var printed = await node.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = await node.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await node.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(node.ExitCode == 0, $"exit {node.ExitCode}: {errors}");
        return printed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    [Theory]
    [InlineData("inventory", """{"inventory":{"items":[1]},"locale":"de_de","auth":"token","slots":[2]}""")]
    [InlineData("options", """{"before":30,"after":5}""")]
    [InlineData("localteams", """{"timer":7,"players":[{"name":"p"}]}""")]
    [InlineData("pause_menu", "{}")]
    public async Task ThePageReadsTheGamesAnswersAtOnce(string route, string read)
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        Assert.Equal(["added /previous/client.css /static/app/previous/locale/de_de.js", read, "resumed"], await Run("#" + route));
    }

    [Fact]
    public async Task AGameAnswerThatFailsIsAskedAgainAndOneThatNeverComesIsToldToThePlayer()
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        var late = await Run("#inventory", """let asked = 0; window.hunter.getInventory = () => asked++ ? Promise.resolve('{"items":[2]}') : Promise.reject(new Error("busy"));""");
        Assert.Contains("\"inventory\":{\"items\":[2]}", late[1]);

        var never = await Run("#inventory", """window.hunter.getInventory = () => Promise.reject(new Error("gone"));""");
        Assert.Equal(["warn in-game page: the game gave no getInventory", "shown Something went wrong.|Resume game", "resumed"], never);
    }

    [Fact]
    public async Task ThePageStartsWithoutTexts()
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        Assert.Equal(["warn in-game page: no texts", "added /previous/client.css", "{}", "resumed"], await Run("#pause_menu", "globalThis.noTexts = true;"));
    }

    [Fact]
    public async Task ALodgesCardPictureComesFromTheInstallWhereItHoldsOne()
    {
        var held = await Get("/content/lodge/lodges/classy.png");
        Assert.Equal((200, "GIF89a, a lodge's card"), (held.Status, Encoding.UTF8.GetString(held.Body)));
        Assert.Equal(404, (await Get("/content/lodge/lodges/texas.png")).Status);
    }

    [Fact]
    public async Task APageThatWaitsForTheGameSaysSoAfterHalfASecondAndTheGamesKeyClosesIt()
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        var printed = await Run("#inventory", """
            globalThis.seeWaiting = true;
            globalThis.words = { hr_loading: "Laden..." };
            window.hunter.getInventory = () => new Promise(() => {});
            setTimeout(() => console.log("quiet"), 400);
            setTimeout(() => window.ewcallback.closeRequest(), 800);
            """);
        Assert.Equal(["quiet", "shown Laden...|Resume game", "resumed"], printed);
    }

    [Fact]
    public async Task APageWhoseAnswersComeAtOnceShowsNoWaitingMessage()
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        var printed = await Run("#inventory", """
            globalThis.seeWaiting = true;
            window.hunter.resumeGame = () => setTimeout(() => process.exit(0), 700);
            """);
        Assert.DoesNotContain(printed, line => line.StartsWith("shown", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(401, "")]
    [InlineData(200, "{\"errorCode\": 5, \"message\": \"token expired\"}")]
    public async Task ARefusedTokenIsSaidWithTheWayBackToTheGame(int status, string body)
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        var printed = await Run("#inventory", """
            globalThis.XMLHttpRequest = class {
              constructor() { this.listeners = {}; }
              addEventListener(name, run) { this.listeners[name] = run; }
              send() { setTimeout(() => this.listeners.load.call(this)); }
            };
            const answer = (status, responseText) => Object.assign(new XMLHttpRequest(), { status, responseText }).send();
            let calls = 0;
            window.hunter.resumeGame = () => {
              if (calls++) { console.log("back"); process.exit(0); }
              answer(200, '{"errorCode": 50}');
              setTimeout(() => { console.log("saving"); answer(STATUS, BODY); }, 100);
            };
            """.Replace("STATUS", status.ToString()).Replace("BODY", JsonSerializer.Serialize(body)));
        Assert.Equal(["saving", "warn in-game page: the server refused the token", "shown Something went wrong.|Resume game", "back"],
            printed.Where(line => !line.StartsWith('{') && !line.StartsWith("added", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(1000000)]  // the PC's clock is fast
    [InlineData(-1000000)]  // slow
    public async Task ARenewedTokenIsHandedOutAndOneOlderThanItsLifeIsNot(int clockAhead)
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        var printed = await Run("#pause_menu", """
            const jwt = n => "h." + Buffer.from(JSON.stringify({ n, iat: Math.floor(wall() / 1000), exp: Math.floor(wall() / 1000) + 900 })).toString("base64url") + ".s";
            const wall = Date.now.bind(Date);
            Date.now = () => wall() + CLOCK * 1000;
            const which = t => t ? JSON.parse(Buffer.from(t.split(".")[1], "base64url")).n : String(t);
            let give = () => Promise.resolve(jwt(1)), ran = false;
            window.hunter.getAccessToken = () => give();
            const every = setInterval;
            globalThis.setInterval = run => every(run, 20); // the page renews every 30 s
            window.hunter.resumeGame = () => {
              if (ran) return;
              ran = true;
              const second = jwt(2), third = jwt(3);
              give = () => Promise.resolve(second);
              setTimeout(() => {
                console.log("renewed " + which(window.hunter.getAccessToken()));
                give = () => Promise.reject(new Error("no"));
                setTimeout(() => {
                  const steady = performance.now.bind(performance);
                  performance.now = () => steady() + 1000000;
                  console.log("expired " + which(window.hunter.getAccessToken()) + " " + which(window.hunter.getAuthToken()));
                  give = () => Promise.resolve(third);
                  setTimeout(() => {
                    console.log("back " + which(window.hunter.getAccessToken()));
                    process.exit(0);
                  }, 100);
                }, 100);
              }, 100);
            };
            """.Replace("CLOCK", clockAhead.ToString()));
        Assert.Equal(["renewed 2", "warn in-game page: the game gave no new token in the old one's life", "shown Something went wrong.|Resume game", "expired undefined undefined", "cleared", "back 3"],
            printed.Where(line => line is not "{}" && !line.StartsWith("added", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheOwnLodgeSelectionListsLodgesWithNamesAsTextUsesTheTokenOfTheMomentAndSaysWhenItFails()
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        var printed = await Run("#lodge_select", """
            let current = "one";
            Object.assign(window.hunter, {
              getAccessToken: () => Promise.resolve(current), isHost: () => Promise.resolve(true), getLocalPlayerGuid: () => Promise.resolve(1),
              getPlayerList: () => Promise.resolve([{ user_id: 1, name: "me" }, { user_id: 2, name: "Al" }]),
            });
            const lodge = (id, name, locked) => ({ id, name, lodge_engine_id: 1, locked });
            const replies = {
              "/v1/game/user/lodges": [lodge(10, "<i>Mine</i>")], "/v1/gameengine/trophylodge/lodge/1": { image_url: "a.png" },
              "/v1/Me/friends": { friends: [{ id: 3, handle: "Bo" }] }, "/v1/game/user/3/lodges": [lodge(11, "Hut"), lodge(12, "Shut", true)],
            };
            globalThis.fetch = (path, init) => {
              if (path === "/v1/game/user/3/lodges") console.log("sent " + init.headers.Authorization);
              return Promise.resolve({ ok: path in replies, status: path in replies ? 200 : 500, text: () => Promise.resolve(JSON.stringify(replies[path])) });
            };
            const find = (node, label) => node.textContent === label && node.listeners.click ? node : node.children.map(c => find(c, label)).find(c => c);
            const click = label => find(main_(), label).click();
            const main_ = () => document.getElementById("main");
            const list = () => main_().children[0].children[3].textContent;
            const later = run => setTimeout(run, 100);
            later(() => {
              const picture = main_().children[0].children[3].children[0].children[0];
              picture.listeners.error();
              if (!picture.removed) console.log("a broken picture stays");
              console.log("mine " + list());
              current = "two";
              click("Friends Lodges");
              click("Bo");
              later(() => {
                console.log("friend " + list());
                click("Players Lodges");
                click("Al");
                later(() => { console.log("player " + list()); process.exit(0); });
              });
            });
            """);
        Assert.Equal(["mine <i>Mine</i>|Hide|Rename Lodge", "sent Bearer two", "friend Hut", "warn /v1/game/user/2/lodges 500", "player Something went wrong."],
            printed.Where(line => !line.StartsWith("added", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AScorePushedBeforeThePageListensReachesItAndASceneryCarcasssTextDoesNot()
    {
        Assert.SkipUnless(ReplayTests.HasNode(), "node is not installed");
        Assert.Equal(["""score {"score":"12"}""", "{}", "resumed"], (await Run("#confirm_kill"))[1..]);
    }
}
