using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;

namespace Resurgence.Server.Tests;

/// <summary>Page texts (docs/server.md, "Page texts"): the tool's files and check, and the merge into a served locale script. Invented texts only.</summary>
public class PageTextTests : IDisposable
{
    readonly string tmp = Directory.CreateTempSubdirectory("pagetexts").FullName;
    public void Dispose() => Directory.Delete(tmp, true);

    const string English = "hunterSetLocale({\n\"hun_web_gui_show\": \"Hide/Show Lodge in Multiplayer\",\n\"filter\": \"Filter\",\n\"done\": \"Hide completed\",\n\"ok\": \"OK\",\n\"link\": \"Visit <a href=\\\"%s\\\">the Test Deer page</a> {name}<br>\",\n\"num\": \"12\",\n\"avail\": \"Available\",\n\"kit\": \"Test Rifle, Test Mount, Test Pose, Dog\"\n});\n";
    const string French = "hunterSetLocale({\n\"hun_web_gui_show\": \"Masquer/Afficher la loge en multijoueur\",\n\"filter\": \"Filter\",\n\"done\": \"Cach\\u00e9s\",\n\"ok\": \"OK\",\n\"link\": \"Link\",\n\"num\": \"12\",\n\"kit\": \"Trousse\"\n});\n";

    const string Catalogue = """{"missions": [], "mission_groups": [], "species": [{"id": 1, "name": "Test Deer"}, {"id": 2, "name": "Dog", "define": "DOG"}], "items": [{"id": 1, "name": "Test Rifle", "cat": 1}, {"id": 2, "name": "Test Mount", "cat": 17}, {"id": 3, "name": "Test Pose", "cat": 17}], "reserves": [], "locations": []}""";
    const string CatalogueFr = """{"missions": [], "mission_groups": [], "species": [{"id": 1, "name": "Cerf test"}, {"id": 2, "name": "Dog", "define": "DOG"}], "items": [{"id": 1, "name": "Test Rifle", "cat": 1}, {"id": 2, "name": "Test Mount", "cat": 17}, {"id": 3, "name": "Pose test", "cat": 17}], "reserves": [], "locations": []}""";

    string Built()
    {
        var locales = Path.Combine(tmp, "locale");
        var apps = Path.Combine(tmp, "apps");
        Directory.CreateDirectory(locales);
        Directory.CreateDirectory(apps);
        File.WriteAllText(Path.Combine(locales, "en_us.js"), English);
        File.WriteAllText(Path.Combine(locales, "fr_fr.js"), French);
        File.WriteAllText(Path.Combine(tmp, "en-catalogue.json"), Catalogue);
        File.WriteAllText(Path.Combine(apps, "app-fr_FR.json"), CatalogueFr);
        var dir = Path.Combine(tmp, "texts");
        var output = new StringWriter();
        Assert.Equal(0, PageTextsTool.Run([dir, "build", locales, Path.Combine(tmp, "en-catalogue.json"), apps], output, output));
        return dir;
    }

    [Fact]
    public void TestBuildWritesTheEnglishTheOriginalsTheNamesAndTheTodoOfTextsWithALetterThatStayEnglish()
    {
        var dir = Built();
        var english = MissionTexts.ReadFile(Path.Combine(dir, "en.json"));
        var fixedWords = FixedTexts.Words.Select(w => w.Key).Where(k => k.StartsWith("hr_ui_", StringComparison.Ordinal)).Distinct().ToArray();  // the words the pages' scripts hold (FixedTexts)
        Assert.Equal(["hun_web_gui_hide", "hr_players_lodges", "hun_webgui_trophy_lodge_selector_no_lodges_other", "hr_shot_by", "hr_harvest_bonus", "hr_harvest_bonus_named", "hr_ui_only_this_reserve", "hun_web_gui_show", "filter", "done", "ok", "link", "num", "avail", "kit", .. fixedWords], english.Keys);  // the served English script: the labels the server adds come first
        Assert.Equal("Hide", english["hun_web_gui_hide"]);
        Assert.Equal("Show", english["hun_web_gui_show"]);  // the original's "Hide/Show Lodge in Multiplayer" is replaced (#1554)
        Assert.Equal(["hr_players_lodges", "hr_ui_only_this_reserve", "done", "link", "kit"], MissionTexts.ReadFile(Path.Combine(dir, "fr.original.json")).Keys);  // the original's French differs here; the labels are the server's own French
        Assert.Equal(["hun_web_gui_hide", "hun_webgui_trophy_lodge_selector_no_lodges_other", "hr_shot_by", "hr_harvest_bonus", "hr_harvest_bonus_named", "hun_web_gui_show", "filter", "ok", "avail", .. fixedWords], MissionTexts.ReadFile(Path.Combine(dir, "todo", "fr.json")).Keys);  // "12" has no letter
        Assert.Equal([("Test Deer", "Cerf test"), ("Test Pose", "Pose test"), ("Test Rifle", "Test Rifle")], MissionTexts.ReadFile(Path.Combine(dir, "names", "fr.json")).OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => (n.Key, n.Value)));  // not Test Mount (an item that is no weapon, left English by the game) and not Dog (the companion)
        Assert.Equal("{}\n", File.ReadAllText(Path.Combine(dir, "fr.mt.json")));
        Assert.False(File.Exists(Path.Combine(dir, "todo", "de.json")));  // no script for German

        File.WriteAllText(Path.Combine(dir, "fr.mt.json"), """{"filter": "Filtre", "ok": "OK"}""");
        var output = new StringWriter();
        Assert.Equal(0, PageTextsTool.Run([dir, "todo"], output, output));
        Assert.Equal(["hun_web_gui_hide", "hun_webgui_trophy_lodge_selector_no_lodges_other", "hr_shot_by", "hr_harvest_bonus", "hr_harvest_bonus_named", "hun_web_gui_show", "avail", .. fixedWords], MissionTexts.ReadFile(Path.Combine(dir, "todo", "fr.json")).Keys);
    }

    [Fact]
    public void TestCheckReportsAnUnknownKeyAnEmptyTextALostPlaceholderOrMarkupAndALostName()
    {
        var dir = Built();
        string[] Problems(string mt)
        {
            File.WriteAllText(Path.Combine(dir, "fr.mt.json"), mt);
            return [.. PageTextsTool.Check(dir)];
        }
        Assert.Empty(Problems("{}"));
        Assert.Empty(Problems("""{"filter": "Filtre", "link": "{name}<br>Voir <a href=\"%s\">la page du Cerf test</a>"}"""));  // the order of the words is the translator's
        Assert.Equal(["fr nope: no such text"], Problems("""{"nope": "x"}"""));
        Assert.Equal(["fr filter: empty"], Problems("""{"filter": " "}"""));
        Assert.Equal(["fr link: placeholders or markup differ: expected </a> <a href=\"%s\"> <br> {name}, found </a> <a href=\"%s\"> {name}"], Problems("""{"link": "Voir <a href=\"%s\">le Cerf test</a> {name}"}"""));  // <br> lost
        Assert.Equal(["fr link: placeholders or markup differ: expected </a> <a href=\"%s\"> <br> {name}, found </a> <a href=\"%d\"> <br> {nom}"], Problems("""{"link": "Voir <a href=\"%d\">le Cerf test</a> {nom}<br>"}"""));
        Assert.Equal(["fr link: protected name lost: Test Deer"], Problems("""{"link": "Voir <a href=\"%s\">le cerf d'essai</a> {name}<br>"}"""));
        File.Delete(Path.Combine(dir, "names", "fr.json"));
        Assert.Contains("names", Assert.Single(Problems("""{"filter": "Filtre"}""")));  // the names file is needed once there are texts
        var output = new StringWriter();
        Assert.Equal(1, PageTextsTool.Run([dir, "check"], output, output));
        Assert.Equal(1, PageTextsTool.Run([dir], output, output));  // no command
    }

    [Fact]
    public void TestAWeaponNamedWithAnotherActionsWordIsASlipOfTheOriginalsAndOnlyThat()
    {
        static JsonObject Weapons(params (int Id, string Name)[] items) => new() { ["items"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject { ["id"] = i.Id, ["cat"] = 1, ["name"] = i.Name }).ToArray()) };
        var english = Weapons((1, "A1 Bolt Action Rifle"), (2, "A2 Bolt Action Rifle"), (3, "A3 Bolt Action Rifle"), (4, "B1 Lever Action Rifle"), (5, "B2 Lever Action Rifle"), (6, "B3 Lever Action Rifle"), (7, "C Bolt Action Rifle"));
        var good = Weapons((1, "Carabine verrou A1"), (2, "Carabine verrou A2"), (3, "Carabine verrou A3"), (4, "Carabine levier B1"), (5, "Carabine levier B2"), (6, "Carabine levier B3"), (7, "Carabine verrou C"));
        var words = ActionWords.From(english, [good, Weapons((1, "Gewehr x"))]);
        Assert.True(words.Slip("C Bolt Action Rifle", "Carabine levier C"));  // a bolt action rifle with the lever word
        Assert.False(words.Slip("C Bolt Action Rifle", "Carabine verrou C"));
        Assert.False(words.Slip("C Bolt Action Rifle", "Carabine C"));  // no action word at all: left as the game has it
        Assert.False(words.Slip("C Bolt Action Rifle", "Carabine levier verrou C"));  // its own word is there too
        Assert.False(words.Slip("Test Pistol", "Carabine levier C"));  // an English name with no action
    }

    static JsonObject Items(params (int Id, string Name)[] items) => new() { ["items"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject { ["id"] = i.Id, ["cat"] = 1, ["name"] = i.Name }).ToArray()) };

    [Fact]
    public void TestANameKeepsItsEnglishWordWhereTheGamesReplyHasAnotherCalibre()
    {
        var english = Items((1, ".308 Test Rifle"), (2, "Plain Rifle"));
        var theirs = Items((1, ".300 Fusil d'essai"), (2, "Fusil simple"));
        var names = MissionTextsTool.NamesOf(english, theirs, [".308 Test Rifle and Plain Rifle"]);
        Assert.Equal(".308 Test Rifle", names[".308 Test Rifle"]);  // the game's word names a .300
        Assert.Equal("Fusil simple", names["Plain Rifle"]);  // no figure to lose: the game's word
        Assert.Equal(".308 Fusil d'essai", MissionTextsTool.NamesOf(english, Items((1, ".308 Fusil d'essai"), (2, "x")), [".308 Test Rifle"])[".308 Test Rifle"]);  // the same figure: the game's word
    }

    [Fact]
    public void TestANameKeepsItsEnglishWordWhereTheGamesReplyNamesAnotherAction()
    {
        var english = Items((1, "A1 Bolt Action Rifle"), (2, "A2 Bolt Action Rifle"), (3, "A3 Bolt Action Rifle"), (4, "B1 Lever Action Rifle"), (5, "B2 Lever Action Rifle"), (6, "B3 Lever Action Rifle"), (7, "C Bolt Action Rifle"));
        var theirs = Items((1, "Carabine verrou A1"), (2, "Carabine verrou A2"), (3, "Carabine verrou A3"), (4, "Carabine levier B1"), (5, "Carabine levier B2"), (6, "Carabine levier B3"), (7, "Carabine levier C"));
        string[] texts = ["C Bolt Action Rifle and A1 Bolt Action Rifle"];
        var names = MissionTextsTool.NamesOf(english, theirs, texts, ActionWords.From(english, [Items((1, "Carabine verrou A1"), (2, "Carabine verrou A2"), (3, "Carabine verrou A3"), (4, "Carabine levier B1"), (5, "Carabine levier B2"), (6, "Carabine levier B3"), (7, "Carabine verrou C"))]));  // the words are learned from the replies that have them right
        Assert.Equal("C Bolt Action Rifle", names["C Bolt Action Rifle"]);  // a bolt action rifle named with the lever word
        Assert.Equal("Carabine verrou A1", names["A1 Bolt Action Rifle"]);
        Assert.Equal("Carabine levier C", MissionTextsTool.NamesOf(english, theirs, texts)["C Bolt Action Rifle"]);  // without the rule it is the game's word
    }

    [Fact]
    public void TestAScriptWithUtf8TextIsServedAsItIsAndTheToolReadsItAsUtf8()
    {
        var script = "hunterSetLocale({\n\"a\": \"Доступные\",\n\"b\": \"Hidden\"\n});\n";  // the original's Russian script holds raw UTF-8 text
        var dir = Path.Combine(tmp, "ru");
        Directory.CreateDirectory(Path.Combine(dir, "locale"));
        File.WriteAllText(Path.Combine(dir, "locale", "en_us.js"), "hunterSetLocale({\n\"a\": \"Available\",\n\"b\": \"Hidden\"\n});\n");
        File.WriteAllText(Path.Combine(dir, "locale", "ru_ru.js"), script);
        var output = new StringWriter();
        Assert.Equal(0, PageTextsTool.Run([Path.Combine(dir, "texts"), "build", Path.Combine(dir, "locale")], output, output));
        Assert.Equal("Доступные", MissionTexts.ReadFile(Path.Combine(dir, "texts", "ru.original.json"))["a"]);  // not "Ð\u0094Ð¾…"
        File.WriteAllText(Path.Combine(dir, "texts", "ru.mt.json"), """{"b": "Скрытые"}""");
        var texts = PageTexts.Load(Path.Combine(dir, "texts"));
        var served = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(script));  // the server's view: the bytes as Latin-1
        Assert.Contains("\"b\": \"\\u0421\\u043a\\u0440\\u044b\\u0442\\u044b\\u0435\"", texts.Merge("ru_ru", served));
        Assert.Contains(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("Доступные")), texts.Merge("ru_ru", served));  // the original's bytes stay
    }

    [Fact]
    public void TestTheMergedScriptIsMadeOncePerLanguageWhileItsBodyStaysTheSameBytes()
    {
        var pages = PageTexts.None;
        var made = 0;
        byte[]? Make(byte[] body) { made++; return [1]; }
        Assert.Equal([1], pages.Serve("fr_fr", [5, 6], Make));
        Assert.Equal([1], pages.Serve("fr_fr", [5, 6], Make));  // another array of the same bytes
        Assert.Equal(1, made);
        pages.Serve("fr_fr", [5, 7], Make);  // the script changed
        pages.Serve("de_de", [5, 7], Make);  // another language
        Assert.Equal(3, made);
    }

    PageTexts Texts(string mt)
    {
        var dir = Path.Combine(tmp, "served");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "en.json"), """{"hun_web_gui_hide": "Hide", "filter": "Filter", "done": "Hide completed", "ok": "OK", "avail": "Available"}""");
        File.WriteAllText(Path.Combine(dir, "fr.mt.json"), mt);
        return PageTexts.Load(dir);
    }

    [Fact]
    public void TestMergeFillsWhatTheOriginalLeftEnglishOrLackedKeepsItsOwnTextsTheKeysAndTheWrapper()
    {
        var texts = Texts("""{"filter": "Filtre \u00e0 l'\u00e9t\u00e9 \"x\"", "done": "Masqu\u00e9s", "avail": "Disponible", "hun_web_gui_hide": "Masquer", "unknown": "no"}""");
        var served = texts.Merge("fr_fr", French);
        Assert.StartsWith("hunterSetLocale({\n\"avail\": \"Disponible\",\n\"hun_web_gui_hide\": \"Masquer\",\n\"hun_web_gui_show\": \"Masquer/Afficher la loge en multijoueur\",\n\"filter\": \"Filtre \\u00e0 l'\\u00e9t\\u00e9 \\\"x\\\"\",\n\"done\": \"Cach\\u00e9s\",\n", served);  // the original's French stays; the lacked keys come first
        Assert.EndsWith("\"kit\": \"Trousse\"\n});\n", served);
        Assert.True(served.All(c => c is '\n' or (>= ' ' and <= '~')));  // Latin-1 safe
        var parsed = PageTexts.ReadScript(served);
        Assert.Equal("Filtre \u00e0 l'\u00e9t\u00e9 \"x\"", parsed["filter"]);
        Assert.Equal("Cach\u00e9s", parsed["done"]);
        Assert.Equal("OK", parsed["ok"]);
        Assert.Equal(["avail", "hun_web_gui_hide", "hun_web_gui_show", "filter", "done", "ok", "link", "num", "kit"], parsed.Keys);  // the recorded keys in order, plus the lacked ones of ours that the English has
        Assert.Equal("Cach\u00e9s", PageTexts.ReadScript(French)["done"]);
        // the server's labels come after the merge: ours for the hide label, the server's French for the players tab
        var reply = Replay.TimerFix.Labelled("fr_fr", served);
        Assert.Equal("Masquer", PageTexts.ReadScript(reply)["hun_web_gui_hide"]);
        Assert.Equal("Les loges des joueurs", PageTexts.ReadScript(reply)["hr_players_lodges"]);
    }

    [Fact]
    public void TestWithoutTextsForTheLanguageTheScriptIsTheSameString()
    {
        Assert.Same(French, PageTexts.None.Merge("fr_fr", French));
        Assert.Same(French, Texts("{}").Merge("fr_fr", French));  // an empty file
        var texts = Texts("""{"filter": "Filtre"}""");
        Assert.Same(English, texts.Merge("de_de", English));  // another language
        Assert.Same("something else", texts.Merge("fr_fr", "something else"));
        Assert.Same(French, Texts("""{"done": "Autre", "nope": "x"}""").Merge("fr_fr", French));  // the original's text, and a key the English lacks
    }

    [Fact]
    public void TestAFileThatCannotBeReadMeansNoTextsAndALogLine()
    {
        var log = new StringWriter();
        Assert.Same(French, PageTexts.Load(Path.Combine(tmp, "missing"), log).Merge("fr_fr", French));
        var dir = Path.Combine(tmp, "broken");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "en.json"), """{"filter": "Filter"}""");
        File.WriteAllText(Path.Combine(dir, "fr.mt.json"), """{"filter": "a", "filter": "b"}""");
        Assert.Same(French, PageTexts.Load(dir, log).Merge("fr_fr", French));
        Assert.Contains("fr.mt.json", log.ToString());
    }
}
