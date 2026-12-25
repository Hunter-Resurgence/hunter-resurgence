using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>The words the pages' scripts hold as fixed English (docs/server.md, "Page texts", #2286). Invented texts only: the script is made of the places the server looks for.</summary>
public class FixedTextTests : IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["install_dir"] = "no-install" };

    // a script with every place as often as the table says, one to a line
    static string ScriptOf(FixedTexts.Place[] places) =>
        string.Concat(places.SelectMany(p => Enumerable.Repeat((p.Find ?? p.Source.Replace("§", "")) + "\n", p.Count)));

    static readonly string[] Keys = [.. FixedTexts.Words.Select(w => w.Key).Distinct()];

    readonly string tmp = Directory.CreateTempSubdirectory("fixedtexts").FullName;
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        var app = Path.Combine(tmp, "mirror", "game_web.test", "static", "app", "9.9.9");
        Directory.CreateDirectory(Path.Combine(app, "locale"));
        File.WriteAllText(Path.Combine(app, "client.js"), ScriptOf(FixedTexts.Page), Encoding.Latin1);
        var texts = Path.Combine(tmp, "page-texts");
        Directory.CreateDirectory(texts);
        var english = FixedTexts.Words.DistinctBy(w => w.Key).ToDictionary(w => w.Key, w => w.English);
        File.WriteAllText(Path.Combine(texts, "en.json"), JsonSerializer.Serialize(english));
        foreach (var lang in MissionTexts.Languages)
        {
            // the original's script of the language: its own keys, left English, which ours fill
            File.WriteAllText(Path.Combine(app, "locale", PageTexts.FileCode(lang) + ".js"),
                "hunterSetLocale({\n" + string.Join(",\n", english.Where(e => !e.Key.StartsWith("hr_ui_", StringComparison.Ordinal)).Select(e => $"{JsonSerializer.Serialize(e.Key)}: {JsonSerializer.Serialize(e.Value)}")) + "\n});\n");
            File.WriteAllText(Path.Combine(texts, lang + ".mt.json"), JsonSerializer.Serialize(Keys.ToDictionary(k => k, k => $"{lang}:{k} é\"'<")));
        }
        var state = new State(Path.Combine(tmp, "state.db"), Py.DumpBytes(Fixtures.CONNECT), Fixtures.BASE, Fixtures.ICON, Fixtures.APP, Fixtures.LOCALE, Fixtures.TEXTURES);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, Path.Combine(tmp, "mirror")) { PageTexts = PageTexts.Load(texts) }, tmp);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        Fixtures.DeleteDir(tmp);
    }

    async Task<Reply> Script(string query) => await server.SendAsync("GET", "game_web.test", "/static/app/9.9.9/client.js" + query, []);

    [Fact]
    public async Task TestThePageScriptHoldsNoEnglishWordInAnyOfTheLanguages()
    {
        var english = (await Script("?t=page13")).Body;
        Assert.Equal(Encoding.Latin1.GetBytes(ScriptOf(FixedTexts.Page)), english);
        foreach (var lang in MissionTexts.Languages)
        {
            var reply = await Script("?t=page13&lang=" + GameTokens.GameLanguageOf(lang));
            var script = Encoding.Latin1.GetString(reply.Body);
            foreach (var place in FixedTexts.Page)
            {
                var left = place.Find ?? place.Source.Replace("§", "");
                Assert.False(script.Contains(left, StringComparison.Ordinal), $"{lang}: still English: {left}");
            }
            // a value a script compares stays: only the shown word beside it changes
            Assert.Contains($"group:1,name:\"{lang}:inventory_category_weapon \\u00e9\\u0022\\u0027<\"", script);
            Assert.Contains($"title=\"{lang}:hr_ui_close \\u00e9&quot;\\u0027&lt;\"", script);  // entities where the word stands in markup
            Assert.Contains(reply.Headers, h => h.Name == "ETag");
        }
        Assert.Equal(english, (await Script("?t=page13&lang=en_US")).Body);
        Assert.Equal(english, (await Script("?t=page13&lang=zz")).Body);
    }

    // the version of the lodge editor's script is the client's own word, and a locale script is answered for any: it must not add a copy of the script
    [Fact]
    public void TestInventedPageVersionsShareOneRewrittenScript()
    {
        var script = Encoding.Latin1.GetBytes(ScriptOf(FixedTexts.Editor));
        var locale = Encoding.UTF8.GetBytes("hunterSetLocale({\n\"hr_ui_back_to_lodge\": \"Retour\"\n});\n");
        Reply Made(string app) => FixedTexts.Serve(new("GET", "game_web.test", "/dist/main.js", $"?lang=fr_FR&app={app}", _ => null, [], true),
            r => new(200, [], r.Path == "/dist/main.js" ? [.. script] : [.. locale], "test"))!;

        var first = Made("x0").Body;
        Assert.Contains("Retour", Encoding.Latin1.GetString(first));
        for (var i = 1; i < 5; i++) Assert.Same(first, Made($"x{i}").Body);
    }

    [Fact]
    public void TestAWordWithoutATextAndAPlaceThatChangedStayAsTheyAre()
    {
        var script = ScriptOf(FixedTexts.Page);
        Assert.Same(script, FixedTexts.Apply(script, FixedTexts.Page, new Dictionary<string, string> { ["menu_dogs"] = "Dogs", ["cli_ok"] = " " }));  // the English text is no translation
        List<FixedTexts.Place> missing = [];
        var changed = script.Replace("group:18,name:\"Dogs\"", "group:18,name:\"Hounds\"", StringComparison.Ordinal);
        var said = FixedTexts.Apply(changed, FixedTexts.Page, new Dictionary<string, string> { ["menu_dogs"] = "Chiens", ["menu_missions"] = "Objectifs" }, missing.Add);
        Assert.Equal(["group:18,name:\"§Dogs§\""], missing.Select(p => p.Source));
        Assert.Equal(changed.Replace("title:\"Missions\",url:\"missions\"", "title:\"Objectifs\",url:\"missions\"", StringComparison.Ordinal), said);
    }

    [Fact]
    public async Task TestTheLodgeEditorsScriptIsAskedForInTheLanguageOnly()
    {
        var path = Path.Combine(tmp, "mirror", "game_web.test", "dist");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "main.js"), ScriptOf(FixedTexts.Editor), Encoding.Latin1);
        async Task<string> Main(string query) => Encoding.Latin1.GetString((await server.SendAsync("GET", "game_web.test", "/dist/main.js" + query, [])).Body);
        Assert.Contains("' Back to lodge'", await Main("?t=urls2"));
        Assert.Contains("' fr:hr_ui_back_to_lodge \\u00e9\\u0022\\u0027<'", await Main("?t=urls2&lang=fr_fr&app=9.9.9"));
        Assert.Contains("' Back to lodge'", await Main("?t=urls2&lang=fr_fr&app=../.."));
    }
}
