using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>Mission texts in the player's language (docs/server.md, "Mission texts"): the original's, then ours, then English, per text; the pages, the game's catalogue, the daily and the event missions
/// show them; the rules never read them. Made-up missions and texts, and invented files: the real texts are game text and are not in the repository.</summary>
public class MissionTextTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly DateTimeOffset Start = new(2031, 3, 10, 0, 0, 0, TimeSpan.Zero);

    // 11 harvests a deer, 12 tracks and harvests (needs 11); pack 10 holds 12; the facts add the event's mission 11, a community mission and the daily templates of the daily tests
    const string Definitions = """
        {"missions": [
          {"id": 11, "title": "Harvest a Test Deer", "desc": "<b>Easy</b> money.", "dependencies": [], "rewards": [{"text": "100 gm$"}], "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]},
          {"id": 12, "title": "Track and Harvest", "desc": "Two steps.", "dependencies": [11], "rewards": [{"text": "250 gm$"}],
           "objectives": [{"id": 0, "title": "Locate Test Deer tracks."}, {"id": 1, "title": "Harvest a Test Deer."}]}],
         "mission_groups": [{"id": 10, "title": "Deer Pack", "desc": "All the deer.", "missions": [12]}]}
        """;

    static readonly Facts EventFacts = Fixtures.FactsNotJudgingAmmo("""
        {"format": 1,
         "events": {"season": {"title": "Season", "missions": [11], "items": [], "community": [{"id": 1, "title": "Spot a Test Deer", "target": 40, "gm": 7, "em": 0}]}}}
        """);

    // German, from the original: the title of 11 and the objectives of 11 and 12 (a rule that read them would find no animal in them); ours: the description of 11, the title of 12 and the pack's
    static readonly MissionTexts German = new(
        new() { ["de"] = new() { ["m11.title"] = "Erlege einen Testhirsch", ["m11.o0"] = "Erlege einen Testhirsch", ["m12.o0"] = "Finde Testhirsch-Spuren.", ["m12.o1"] = "Erlege einen Testhirsch." } },
        new()
        {
            ["de"] = new()
            {
                ["m11.title"] = "Unser Titel", ["m11.desc"] = "<b>Leicht</b> verdient.", ["m12.title"] = "Spuren und Ernte", ["g10.title"] = "Hirsch-Paket",
                ["cseason.1.title"] = "Entdecke einen Testhirsch"
            }
        });

    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        var catalogue = """{"season": 1, "items": [], "missions": [{"id": 11, "title": "Harvest a Test Deer", "desc": "Easy.", "objectives": [{"id": 0, "title": "Harvest a Test Deer"}]}], "mission_groups": [{"id": 10, "title": "Deer Pack", "desc": "All.", "missions": [11]}]}"""u8.ToArray();
        state = New("state.db", German, file: catalogue);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    State New(string db, MissionTexts texts, Facts? facts = null, byte[]? file = null)
    {
        var app = APP;
        foreach (var (key, value) in O(Definitions))
            app[key] = value!.DeepClone();
        app["locations"]![0]!["name"] = "Test Lodge";
        var s = new State(Path.Combine(tmp, db), Py.DumpBytes(CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false, facts: facts ?? EventFacts,
                          seasonal: new("season", "SEASON", [], Start, Start.AddDays(10)))  // the event mission 11 is there only while its event runs
        { Texts = texts, CatalogueFile = file };
        s.Clock = () => Start.ToUnixTimeSeconds() + 3600;
        return s;
    }

    static JsonNode[] Kill(int individual)
    {
        var events = AccountIsolationTests.Harvest(individual, 72270);
        events[0]["species"] = 1;
        events[0]["gender"] = 0;
        events[^1]["extended_species"] = 1;
        return events;
    }

    static JsonNode Mission(JsonNode page, int id) => page["missions"]!.AsArray().Single(m => (long)m!["id"]! == id)!;

    [Fact]
    public void TestATextIsTheOriginalsThenOursThenEnglish()
    {
        // a title, a description and an objective each take the first text they have: the original's (even when ours exists), ours, English
        Assert.Equal("Erlege einen Testhirsch", German.Text("de", "m11.title", "Harvest a Test Deer"));
        Assert.Equal("<b>Leicht</b> verdient.", German.Text("de", "m11.desc", "<b>Easy</b> money."));
        Assert.Equal("Finde Testhirsch-Spuren.", German.Text("de", "m12.o0", "Locate Test Deer tracks."));
        Assert.Equal("Spuren und Ernte", German.Text("de", "m12.title", "Track and Harvest"));
        Assert.Equal("Two steps.", German.Text("de", "m12.desc", "Two steps."));  // neither has it
        Assert.Equal("Harvest a Test Deer", German.Text("fr", "m11.title", "Harvest a Test Deer"));  // a language without texts
        Assert.Equal("Harvest a Test Deer", German.Text(null, "m11.title", "Harvest a Test Deer"));
        Assert.Equal("Harvest a Test Deer", German.Text("en_US", "m11.title", "Harvest a Test Deer"));
        var both = new MissionTexts(new() { ["de"] = new() { ["a"] = "original" } }, new() { ["de"] = new() { ["a"] = "ours", ["b"] = "" } });
        Assert.Equal("original", both.Text("de", "a", "english"));
        Assert.Equal("english", both.Text("de", "b", "english"));  // an empty text is no text
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("de_DE", "de")]
    [InlineData("DE-at", "de")]
    [InlineData("pt_BR", "pt-BR")]
    [InlineData("pt-pt", "pt-PT")]
    [InlineData("nb_NO", "nb")]
    [InlineData("no", "nb")]
    [InlineData("pt", null)]
    [InlineData("en_US", null)]
    [InlineData("en", null)]
    [InlineData("klingon", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("se_SV", "sv")]
    [InlineData("no_NO", "nb")]
    [InlineData("si_si", "sl")]
    public void TestTheLanguageIsTheLaunchersCodeOrTheGamesLocale(string? asked, string? code) => Assert.Equal(code, MissionTexts.Code(asked));

    [Fact]
    public void TestTheMissionsPageShowsTheTextsOfTheRequestsLanguageAndEnglishWhereItHasNone()
    {
        var english = state.WebMissions(ME)!;
        var german = state.WebMissions(ME, "de")!;
        var french = state.WebMissions(ME, "fr")!;
        Eq(english, french);  // no French texts: English whole
        Assert.Equal(("Erlege einen Testhirsch", "Leicht verdient.", "Erlege einen Testhirsch"), (Py.Str(Mission(german, 11)["title"]), Py.Str(Mission(german, 11)["desc"]), Py.Str(Mission(german, 11)["objectives"]![0])));
        Assert.Equal(("Spuren und Ernte", "Two steps.", "Finde Testhirsch-Spuren."), (Py.Str(Mission(german, 12)["title"]), Py.Str(Mission(german, 12)["desc"]), Py.Str(Mission(german, 12)["objectives"]![0])));
        Assert.Equal(("Harvest a Test Deer", "Easy money."), (Py.Str(Mission(english, 11)["title"]), Py.Str(Mission(english, 11)["desc"])));
        Assert.Equal("Erlege einen Testhirsch", Py.Str(Mission(german, 12)["needs"]![0]));  // the title of the mission it waits for
        var pack = german["groups"]![0]!;
        Assert.Equal(("Hirsch-Paket", "All the deer."), (Py.Str(pack["title"]), Py.Str(pack["desc"])));
        // only the words differ: ids, states, progress and the rest are the English page's
        foreach (var page in new[] { english, german })
            Assert.Equal("11,12", string.Join(",", page["missions"]!.AsArray().Select(m => (long)m!["id"]!)));
        Eq(Mission(english, 12)["objectives_done"], Mission(german, 12)["objectives_done"]);
        Eq(Mission(english, 12)["state"], Mission(german, 12)["state"]);
    }

    [Fact]
    public void TestTheEventPanelShowsTheEventMissionsAndTheCommunityMissionsInTheLanguage()
    {
        state = New("event.db", German);
        var german = state.EventPanel(ME, "de_DE")!;
        var english = state.EventPanel(ME)!;
        Assert.Equal(("Erlege einen Testhirsch", "Erlege einen Testhirsch", "Entdecke einen Testhirsch"),
            (Py.Str(german["missions"]![0]!["title"]), Py.Str(german["missions"]![0]!["objectives"]![0]!["title"]), Py.Str(german["community"]![0]!["title"])));
        Assert.Equal(("Harvest a Test Deer", "Harvest a Test Deer", "Spot a Test Deer"),
            (Py.Str(english["missions"]![0]!["title"]), Py.Str(english["missions"]![0]!["objectives"]![0]!["title"]), Py.Str(english["community"]![0]!["title"])));
    }

    [Fact]
    public void TestARuleReadsTheEnglishObjectiveWhateverTheLanguage()
    {
        // two states of one catalogue, one that has German texts and one that has none, see the same hunt: the German objective "Erlege einen Testhirsch" is no harvest rule, the English one is
        var plain = New("plain.db", new MissionTexts([], []));
        foreach (var s in new[] { state, plain })
        {
            Assert.True(s.MissionCall(ME, "activate", Encoding.ASCII.GetBytes("mission_id=11")));
            s.HeartbeatReply(ME, Events(Kill(71)));
            s.WebMissions(ME, "de");  // reading the German page changes nothing
        }
        Eq(Reply(plain.MissionsReply(ME)!), Reply(state.MissionsReply(ME)!));
        Assert.Equal("11", string.Join(",", Reply(state.MissionsReply(ME)!)["completed"]!.AsArray().Select(m => (long)m!)));
        Assert.Equal(plain.Wallet(ME)["gm"]!.GetValue<double>(), state.Wallet(ME)["gm"]!.GetValue<double>());
        Assert.Equal("completed", Py.Str(Mission(state.WebMissions(ME, "de")!, 11)["state"]));
        Eq(Mission(plain.WebMissions(ME)!, 12)["state"], Mission(state.WebMissions(ME, "de")!, 12)["state"]);
    }

    // #1320: the completion toasts speak the language of the account's launch, with the translated titles, and are the English ones for English, no launch or a language without a text
    static IEnumerable<string> Toasts(byte[] heartbeat) =>
        Reply(heartbeat)["updates"]!.AsArray().Where(u => (long)u!["update"]! == 3).Select(u => Py.Str(u!["text"]));

    [Fact]
    public void TestAToastIsInTheLaunchLanguageWithTheTranslatedTitlesAndEnglishOtherwise()
    {
        string Pending() => string.Join("|", Toasts(state.HeartbeatReply(ME, Events())));

        // mission 11: the title is the original's German one
        state.NoteLanguage(ME, "de_DE");
        Assert.True(state.MissionCall(ME, "activate", Encoding.ASCII.GetBytes("mission_id=11")));
        state.HeartbeatReply(ME, Events(Kill(71)));
        Assert.Equal("Mission Erlege einen Testhirsch abgeschlossen.", Pending());

        // mission 12 has two objectives: the first one's toast names the mission (ours) and the objective (the original's)
        Assert.True(state.MissionCall(ME, "activate", Encoding.ASCII.GetBytes("mission_id=12")));
        state.HeartbeatReply(ME, Events());
        state.HeartbeatReply(ME, Events(O("""{"event": 7, "individual": 72, "species": 1, "gender": 0, "weight_grams": 50000, "texture": 0}"""), O("""{"event": 12, "individual": 72, "track_type": 2}""")));
        Assert.Equal("Mission \"Spuren und Ernte\", Ziel \"Finde Testhirsch-Spuren.\" abgeschlossen.", Pending());

        // the next launch is French: no texts for it, so the titles stay English inside the French template
        state.NoteLanguage(ME, "fr_FR");
        state.HeartbeatReply(ME, Events(Kill(74)));
        Assert.Equal("Mission Track and Harvest accomplie.", Pending());
    }

    // #1395: the game's toast font draws the letters of most languages (Cyrillic too) but not every one: ě, ğ, ı, İ, ș and ț are drawn as nothing
    [Theory]
    [InlineData("Миссия \"Тест\", задача \"Ёж\" выполнена.", true)]
    [InlineData("Misja \"Ukończona\": ąćęłńóśźż ĄĆĘŁŃÓŚŹŻ", true)]
    [InlineData("Küldetés teljesítve: tűz, őz, ŐŰ", true)]
    [InlineData("Misija dokončana: čšž ČŠŽ", true)]
    [InlineData("Tägliche Mission: Ärger, Straße, über", true)]
    [InlineData("Misión del año: señor, ¡hola!", true)]
    [InlineData("Missão concluída: ação, coração, à", true)]
    [InlineData("Uppdrag slutfört: åäö, øæ, ÅÄÖ", true)]
    [InlineData("Misiunea finalizată: ă â î, ş ţ", true)]
    [InlineData("Line one\nLine two", true)]
    [InlineData("", true)]
    [InlineData("Mise splněna", false)]
    [InlineData("Görevi tamamlandı", false)]
    [InlineData("Yağmur", false)]
    [InlineData("İstanbul", false)]
    [InlineData("Misiunea întâlnire la Brașov", false)]
    [InlineData("Cățel", false)]
    [InlineData("¿Qué?", false)]
    [InlineData("Hunt 狩猟", false)]
    [InlineData("Deer 🦌", false)]
    public void TestTheToastFontDrawsTheLettersOfMostLanguagesAndNotEveryOne(string text, bool drawn) => Assert.Equal(drawn, MissionTexts.ToastCanDraw(text));

    // #1395: look-alikes the font draws replace the characters it lacks, so one apostrophe or dash does not turn a French or Russian toast English
    [Theory]
    [InlineData("l\u2019objectif \u00AB\u00A0Test\u00A0\u00BB", "l'objectif \u00AB\u00A0Test\u00A0\u00BB")]
    [InlineData("\u201CQuoted\u201D \u2018x\u2019 \u201Ey\u201C", "\"Quoted\" 'x' \"y\"")]
    [InlineData("A \u2013 B \u2014 C \u2212 D", "A - B - C - D")]
    [InlineData("Wait\u2026", "Wait...")]
    [InlineData("\u041C\u0438\u0441\u0441\u0438\u044F \u2116 5", "\u041C\u0438\u0441\u0441\u0438\u044F No 5")]
    [InlineData("a\u2009b\u202Fc\u200Bd", "a b cd")]
    [InlineData("\u00BFQu\u00E9?", "Qu\u00E9?")]
    [InlineData("Mentenan\u021B\u0103 \u0218\u021A", "Mentenan\u0163\u0103 \u015E\u0162")]
    [InlineData("Plain \u0416 text", "Plain \u0416 text")]
    [InlineData("Mise splněna", "Mise splněna")]  // no look-alike for ě: it stays and the toast falls back
    public void TestToastLettersReplacesWhatTheFontLacksByWhatItDraws(string text, string expected) => Assert.Equal(expected, MissionTexts.ToastLetters(text));

    [Fact]
    public void TestAToastWithATypographicApostropheOrADashStaysInItsLanguage()
    {
        Func<string?, string> french = l => l is null ? "Mission \"T\" completed." : "Mission \u00AB\u00A0l\u2019\u00E9l\u00E8ve\u00A0\u00BB \u2013 accomplie\u2026";
        Assert.Equal("Mission \u00AB\u00A0l'\u00E9l\u00E8ve\u00A0\u00BB - accomplie...", MissionTexts.ForToast(french, "fr"));
        Func<string?, string> russian = l => l is null ? "Mission \"T\" completed." : "\u041C\u0438\u0441\u0441\u0438\u044F \u201C\u041E\u0445\u043E\u0442\u0430\u201D \u2014 \u043F\u043E\u0434\u0432\u0438\u0433 \u0432 \u0434\u0435\u0440\u0435\u0432\u043D\u0435\u2019";
        Assert.Equal("\u041C\u0438\u0441\u0441\u0438\u044F \"\u041E\u0445\u043E\u0442\u0430\" - \u043F\u043E\u0434\u0432\u0438\u0433 \u0432 \u0434\u0435\u0440\u0435\u0432\u043D\u0435'", MissionTexts.ForToast(russian, "ru"));
        Assert.Equal("Mission \"T\" completed.", MissionTexts.ForToast(l => l is null ? "Mission \"T\" completed." : "Mise \"T\" spln\u011Bna.", "cs"));  // not drawable even after the mapping
        Assert.Equal("Mission 'T' completed.", MissionTexts.ForToast(l => l is null ? "Mission \u2019T\u2019 completed." : "Mise \u011B", "cs"));  // the English toast is mapped too
    }

    // #1395: a toast keeps its language when the font can draw all of it, else it is the English toast with the English titles; the letters go out as they are, never as \uXXXX escapes
    [Fact]
    public void TestAToastTheFontCannotDrawIsEnglishWholeAndTheHeartbeatCarriesItsLettersAsTheyAre()
    {
        var texts = new MissionTexts(
            new()
            {
                ["ru"] = new() { ["m11.title"] = "Охота на оленя" },
                ["ro"] = new() { ["m11.title"] = "Vânătoare de cerb" },
                ["tr"] = new() { ["m11.title"] = "Geyik avı" },
                ["cs"] = new() { ["m11.title"] = "Lov jelena", ["m12.title"] = "Stopy ve sněhu", ["m12.o0"] = "Najdi stopy." },
            }, []);

        string Finish(string launch, string db)
        {
            state = New(db, texts);
            state.NoteLanguage(ME, launch);
            Assert.True(state.MissionCall(ME, "activate", Encoding.ASCII.GetBytes("mission_id=11")));
            state.HeartbeatReply(ME, Events(Kill(71)));
            var reply = state.HeartbeatReply(ME, Events());
            Assert.DoesNotContain("\\u", Encoding.UTF8.GetString(reply));
            return string.Join("|", Toasts(reply));
        }

        Assert.Equal(MissionTexts.MissionDone("ru", "Охота на оленя"), Finish("ru_RU", "ru.db"));
        Assert.Equal(MissionTexts.MissionDone("ro", "Vânătoare de cerb"), Finish("ro_RO", "ro.db"));
        Assert.Equal("Mission Harvest a Test Deer completed.", Finish("tr_TR", "tr.db"));  // the title's ı: the whole toast is English

        // Czech: the fixed words and this title can be drawn; the second mission's title has ě, so its objective's toast is English, the titles too
        Assert.Equal(MissionTexts.MissionDone("cs", "Lov jelena"), Finish("cs_CZ", "cs.db"));
        Assert.True(state.MissionCall(ME, "activate", Encoding.ASCII.GetBytes("mission_id=12")));
        state.HeartbeatReply(ME, Events());
        state.HeartbeatReply(ME, Events(O("""{"event": 7, "individual": 72, "species": 1, "gender": 0, "weight_grams": 50000, "texture": 0}"""), O("""{"event": 12, "individual": 72, "track_type": 2}""")));
        Assert.Equal("Mission \"Track and Harvest\", objective \"Locate Test Deer tracks.\" completed.", string.Join("|", Toasts(state.HeartbeatReply(ME, Events()))));
    }

    // #2153: no notice may turn English by its own fixed words: with plain ASCII values, every language's notices can be drawn (after the look-alikes, as the game gets them)
    [Fact]
    public void TestTheFixedWordingOfEveryNoticeCanBeDrawnInEveryLanguage()
    {
        foreach (var language in MissionTexts.Languages)
            foreach (var text in new[]
            {
                MissionTexts.Notice(language).Welcome, Skills.LevelUpText("tracking", "Deer", 2, language), Skills.LevelUpText("spotting", "Deer", 2, language),
                MissionTexts.MissionDone(language, "T"), MissionTexts.ObjectiveDone(language, "T", "O"), MissionTexts.CommunityDone(language, "T"), MissionTexts.DailyDone(language, "T"),
                MissionTexts.SpecialReward(language, "T"),
                Maintenance.ToastText(language, 600, 0),  // the planned-downtime notice
            })
                Assert.True(MissionTexts.ToastCanDraw(MissionTexts.ToastLetters(text)), $"{language}: {text}");
    }

    [Fact]
    public void TestTheWrongAmmunitionWarningOfEveryLanguageCanBeDrawnAndIsItsOwn()
    {
        var english = MissionTexts.WrongAmmunition(null, "A", "S");
        foreach (var language in MissionTexts.Languages)
        {
            var text = MissionTexts.WrongAmmunition(language, "A", "S");
            Assert.True(text != english && text.Contains(": A\n") && text.Contains(": S."), $"{language}: {text}");
            Assert.True(MissionTexts.ToastCanDraw(MissionTexts.ToastLetters(text)), $"{language}: {text}");
        }
    }

    [Fact]
    public void TestEveryLauncherLanguageHasItsOwnToastTextsAndTheOthersAreEnglish()
    {
        var english = (MissionTexts.MissionDone(null, "T"), MissionTexts.ObjectiveDone(null, "T", "O"), MissionTexts.CommunityDone(null, "T"), MissionTexts.DailyDone(null, "T"));
        Assert.Equal(("Mission T completed.", "Mission \"T\", objective \"O\" completed.", "Community mission \"T\" completed.", "Daily mission T completed."), english);
        foreach (var language in MissionTexts.Languages)
        {
            var (mission, objective, community, daily) = (MissionTexts.MissionDone(language, "T"), MissionTexts.ObjectiveDone(language, "T", "O"), MissionTexts.CommunityDone(language, "T"), MissionTexts.DailyDone(language, "T"));
            Assert.True(mission.Contains('T') && objective.Contains('T') && objective.Contains('O') && community.Contains('T') && daily.Contains('T'), language);
            Assert.True(mission != english.Item1 && objective != english.Item2 && community != english.Item3 && daily != english.Item4 && daily != mission, language);
            Assert.Equal((mission, objective, community, daily), (MissionTexts.MissionDone(language.Replace('-', '_'), "T"), MissionTexts.ObjectiveDone(language.Replace('-', '_'), "T", "O"), MissionTexts.CommunityDone(language.Replace('-', '_'), "T"), MissionTexts.DailyDone(language.Replace('-', '_'), "T")));
        }
        foreach (var other in new[] { "et_EE", "hr_HR", "ka_KA", "en_US", "", null })  // the game has them, the launcher does not: English
            Assert.Equal(english.Item1, MissionTexts.MissionDone(other, "T"));
        Assert.Equal("Mission {0} accomplie.", MissionTexts.MissionDone("fr", "{0}"));  // a title with braces is text, never a placeholder
    }

    [Fact]
    public void TestTheDailyMissionFollowsTheLanguageAndItsConditionsStayThoseOfTheEnglishTitle()
    {
        var templates = DailyMissionTests.DailyFacts;
        var texts = new Dictionary<string, string>();
        foreach (var t in templates.DailyTemplates)
        {
            texts[$"d{t.Id}.title"] = "DE " + t.Title;
            foreach (var (o, i) in t.Objectives.Select((o, i) => (o, i + 1)))
                texts[$"d{t.Id}.o{i}"] = "DE " + o;
        }
        var daily = New("daily.db", new MissionTexts(new() { ["de"] = texts }, []), templates);
        daily.Clock = () => (new DateOnly(2031, 3, 10).DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) * 86400.0 + 43200;
        JsonNode Today(string? lang) => Reply(daily.DailyCalendarReply(ME, lang)!)["calendar"]!.AsArray().Single(e => (bool)e!["today"]!)!;
        var english = Today(null);
        var german = Today("de_DE");
        var title = Py.Str(english["mission"]!["title"]);
        Assert.Equal(("DE " + title, "DE " + title + "."), (Py.Str(german["mission"]!["title"]), Py.Str(german["mission"]!["description"])));
        var englishObjectives = JsonNode.Parse((string)english["objectives"]!)!.AsArray();
        var germanObjectives = JsonNode.Parse((string)german["objectives"]!)!.AsArray();
        Assert.Equal(englishObjectives.Count, germanObjectives.Count);
        for (var i = 0; i < englishObjectives.Count; i++)
        {
            Assert.Equal("DE " + Py.Str(englishObjectives[i]!["objective_data"]!["title"]), Py.Str(germanObjectives[i]!["objective_data"]!["title"]));
            Assert.Equal(Py.Str(englishObjectives[i]!["objective_data"]!["conditions"]), Py.Str(germanObjectives[i]!["objective_data"]!["conditions"]));  // the rule is the English title's
        }
        Assert.Equal("DE " + title, Py.Str(daily.WebDaily(ME, "de")!["missions"]!.AsArray().Single(m => Py.Str(m!["title"]).Length > 0)!["title"]));
    }

    /// <summary>`mission_texts_dir` and `item_texts_dir` changed in settings.json while the server runs (#1974): the next catalogue request of a language already asked is in the new texts.</summary>
    [Fact]
    public async Task TestAnEditOfTheTextFoldersReachesTheNextCatalogueRequest()
    {
        async Task<JsonNode> German() => JsonNode.Parse((await server.SendAsync("POST", "api.test", Replay.APPLICATION, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes("oauth_consumer_key=k&lang=de_DE"))).Body)!;
        Assert.Equal("Erlege einen Testhirsch", Py.Str((await German())["missions"]![0]!["title"]));
        var (missions, items, file) = (Path.Combine(tmp, "mt"), Path.Combine(tmp, "it"), Path.Combine(tmp, "settings.json"));
        Directory.CreateDirectory(missions);
        Directory.CreateDirectory(items);
        File.WriteAllText(Path.Combine(missions, "de.mt.json"), """{"m11.title": "Neuer Titel"}""");
        File.WriteAllText(Path.Combine(items, "de.mt.json"), """{"i9001.name": "Neue Büchse"}""");
        var watch = new GmBonusWatch(state, file) { Log = _ => { } };
        File.WriteAllText(file, SettingsJson("{}"));
        watch.Check();
        File.WriteAllText(file, SettingsJson($$"""{"mission_texts_dir": {{JsonValue.Create(missions).ToJsonString()}}, "item_texts_dir": {{JsonValue.Create(items).ToJsonString()}}}"""));
        watch.Check();
        Assert.Equal("Neuer Titel", Py.Str((await German())["missions"]![0]!["title"]));
        var catalogue = """{"items": [{"id": 9001, "name": "Rifle"}]}"""u8.ToArray();
        Assert.Equal("Neue Büchse", Py.Str(JsonNode.Parse(state.Localized(catalogue, "de_DE"))!["items"]![0]!["name"]));  // what the catalogue route answers from
    }

    [Fact]
    public async Task TestTheGamesCatalogueIsInTheLanguageItAsksForOnEveryRoute()
    {
        async Task<JsonNode> Ask(string method, string path, string lang)
        {
            var reply = method == "GET"
                ? await server.SendAsync("GET", "api.test", path + "?lang=" + lang)
                : await server.SendAsync("POST", "api.test", path, [("Content-Type", "application/x-www-form-urlencoded")], Encoding.ASCII.GetBytes("oauth_consumer_key=k&lang=" + lang));
            Assert.Equal(200, reply.Status);
            return JsonNode.Parse(reply.Body)!;
        }
        foreach (var method in new[] { "POST" })
            foreach (var path in new[] { Replay.APPLICATION, Replay.CLIENT_APPLICATION })
            {
                var german = await Ask(method, path, "de_DE");
                var english = await Ask(method, path, "en_US");
                Assert.True(("Erlege einen Testhirsch", "<b>Leicht</b> verdient.", "Erlege einen Testhirsch", "Hirsch-Paket") ==
                            (Py.Str(german["missions"]![0]!["title"]), Py.Str(german["missions"]![0]!["desc"]), Py.Str(german["missions"]![0]!["objectives"]![0]!["title"]), Py.Str(german["mission_groups"]![0]!["title"])),
                            $"{method} {path}: {german}");
                Assert.Equal(path == Replay.APPLICATION ? ("Harvest a Test Deer", "Easy.", "All.") : ("Harvest a Test Deer", "<b>Easy</b> money.", "All the deer."), (Py.Str(english["missions"]![0]!["title"]), Py.Str(english["missions"]![0]!["desc"]), Py.Str(english["mission_groups"]![0]!["desc"])));
                Assert.Equal(11, (long)german["missions"]![0]!["id"]!);  // the ids stay
            }
        var recorded = "{}"u8.ToArray();
        Assert.Same(recorded, state.Localized(recorded, "fr"));  // a language without texts: the reply itself
        var once = state.Localized(Encoding.ASCII.GetBytes("""{"missions": []}"""), "de");
        Assert.Equal("""{"missions": []}""", Encoding.ASCII.GetString(once));
    }

    // ---- the files (game text: never in the repository; the tests make invented ones)

    const string FixtureEnglish = """
        {"missions": [
          {"id": 1, "title": "Harvest a Test Deer at Nowhere Pond", "desc": "Be quick.", "objectives": [{"id": 0, "title": "Harvest a Test Deer at Nowhere Pond."}]},
          {"id": 2, "title": "Second", "desc": "<b>Again</b>.", "objectives": [{"id": 0, "title": "Spot a Test Deer."}]}],
         "mission_groups": [], "species": [{"id": 1, "name": "Test Deer"}], "items": [], "reserves": [],
         "locations": [{"id": 1, "name": "Nowhere Pond", "type": "LODGE"}]}
        """;

    const string FixtureGerman = """
        {"missions": [
          {"id": 1, "title": "Erlege einen Testhirsch bei Nirgendwo-Teich", "desc": "Sei schnell.", "objectives": [{"id": 0, "title": "Erlege einen Testhirsch bei Nirgendwo-Teich."}]},
          {"id": 2, "title": "Second", "desc": "<b>Nochmal</b>.", "objectives": [{"id": 0, "title": "Entdecke einen Testhirsch."}]}],
         "mission_groups": [], "species": [{"id": 1, "name": "Testhirsch"}], "items": [], "reserves": [],
         "locations": [{"id": 1, "name": "Nirgendwo-Teich", "type": "LODGE"}]}
        """;

    /// <summary>The folder the tool builds from invented replies: English and German.</summary>
    string Built(out string apps)
    {
        var dir = Path.Combine(tmp, "texts");
        apps = Path.Combine(tmp, "apps");
        Directory.CreateDirectory(apps);
        File.WriteAllText(Path.Combine(tmp, "en.json"), FixtureEnglish);
        File.WriteAllText(Path.Combine(apps, "app-de_DE.json"), FixtureGerman);
        File.WriteAllText(Path.Combine(apps, "app-en_US.json"), FixtureEnglish);  // English is skipped
        var output = new StringWriter();
        Assert.Equal(0, MissionTextsTool.Run([dir, "build", Path.Combine(tmp, "en.json"), apps], output, output));
        return dir;
    }

    [Fact]
    public void TestTheToolBuildsTheFilesInTheFolderItIsGivenFromTheRepliesAndTheNameCheckPassesOnThem()
    {
        var dir = Built(out _);
        var german = MissionTexts.ReadFile(Path.Combine(dir, "de.original.json"));
        Assert.Equal(["m1.title", "m1.desc", "m1.o0", "m2.desc", "m2.o0"], german.Keys);  // only what differs from English: not the title "Second"
        Assert.Equal("Sei schnell.", german["m1.desc"]);
        Assert.Empty(MissionTexts.ReadFile(Path.Combine(dir, "de.mt.json")));  // ours starts empty
        var todo = MissionTexts.ReadFile(Path.Combine(dir, "todo", "de.json"));
        Assert.Equal("Second", todo["m2.title"]);  // what neither file has, with its English text
        Assert.DoesNotContain("m1.title", todo.Keys);
        Assert.Contains("m1.title", MissionTexts.ReadFile(Path.Combine(dir, "todo", "fr.json")).Keys);  // a language with no texts at all: everything
        Assert.False(File.Exists(Path.Combine(dir, "en_US.original.json")));
        Assert.Equal(new Dictionary<string, string> { ["Nowhere Pond"] = "Nirgendwo-Teich", ["Test Deer"] = "Testhirsch" }, MissionTexts.ReadFile(Path.Combine(dir, "names", "de.json")));
        Assert.Empty(MissionTextsTool.Check(dir));  // empty .mt.json files
        // a translation is loaded from the folder: the original wins, ours fills the rest
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), """{"m1.title": "Unser Testhirsch bei Nirgendwo-Teich", "m2.title": "Zweite"}""");
        Assert.Empty(MissionTextsTool.Check(dir));
        // the operator's names have no English file entry: check accepts every key family, and still refuses an empty text and a made-up key
        var names = """
            {"m2.title": "Zweite", "k1000001.name": "Oberes Rentier", "kplace.1": "{0}: 1. Platz", "t.Christmas 2026 Daily": "Weihnachten 2026 Täglich", "coat.87": "Kaminfeuer",
             "colour.Red": "Rot", "label.Christmas present": "Weihnachtsgeschenk", "toast.present": "Geschenk ({0}): {1}.{2}", "toast.comp.place": ": Platz {0}"}
            """;
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), names);
        Assert.Empty(MissionTextsTool.Check(dir));
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), names.Replace("""{"m2.title""", """{"x1.name": "Nein", "toast.and": "", "m2.title"""));
        Assert.Equal(["de toast.and: empty", "de x1.name: no such text"], MissionTextsTool.Check(dir).Order());
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), """{"m1.title": "Unser Testhirsch bei Nirgendwo-Teich", "m2.title": "Zweite"}""");
        var texts = MissionTexts.Load(dir);
        Assert.Equal(("Erlege einen Testhirsch bei Nirgendwo-Teich", "Zweite"), (texts.Text("de_DE", "m1.title", "x"), texts.Text("de", "m2.title", "x")));
        // #2286: a text of the fix file, the listed half-translated originals, wins over the original's
        File.WriteAllText(Path.Combine(dir, "de.fix.json"), """{"m1.title": "Ganz übersetzt"}""");
        Assert.Equal("Ganz übersetzt", MissionTexts.Load(dir).Text("de", "m1.title", "x"));
        // an empty text of the fix file, or a broken file, leaves the original's text
        File.WriteAllText(Path.Combine(dir, "de.fix.json"), """{"m1.title": ""}""");
        Assert.Equal("Erlege einen Testhirsch bei Nirgendwo-Teich", MissionTexts.Load(dir).Text("de", "m1.title", "x"));
        File.WriteAllText(Path.Combine(dir, "de.fix.json"), "{ not json");
        var said = new StringWriter();
        Assert.Equal("Erlege einen Testhirsch bei Nirgendwo-Teich", MissionTexts.Load(dir, said).Text("de", "m1.title", "x"));
        Assert.Contains("the original's texts stay", said.ToString());
        File.WriteAllText(Path.Combine(dir, "de.fix.json"), """{"m1.title": "Ganz übersetzt"}""");
        var output = new StringWriter();
        Assert.Equal(0, MissionTextsTool.Run([dir, "todo"], output, output));
        Assert.DoesNotContain("m2.title", MissionTexts.ReadFile(Path.Combine(dir, "todo", "de.json")).Keys);
        Assert.Equal(1, MissionTextsTool.Run([dir], output, output));  // no command
    }

    [Fact]
    public void TestAMissingFolderOrFileOrABrokenFileMeansEnglishNotAnError()
    {
        Assert.Equal("English", MissionTexts.Load(Path.Combine(tmp, "nowhere")).Text("de", "m1.title", "English"));
        var dir = Path.Combine(tmp, "partial");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "de.original.json"), """{"m1.title": "Titel"}""");  // no de.mt.json, no other language
        File.WriteAllText(Path.Combine(dir, "fr.original.json"), "{ not json");
        File.WriteAllText(Path.Combine(dir, "es.original.json"), """{"m1.title": 3}""");
        File.WriteAllText(Path.Combine(dir, "it.original.json"), """{"m1.title": "a", "m1.title": "b"}""");  // a duplicate key: .NET refuses it with an ArgumentException
        File.WriteAllText(Path.Combine(dir, "nl.mt.json"), """{"m1.title": "a", "m1.title": "b"}""");
        var log = new StringWriter();
        var texts = MissionTexts.Load(dir, log);
        Assert.Equal(("Titel", "English", "English", "English", "English", "English"),
            (texts.Text("de", "m1.title", "English"), texts.Text("de", "m1.desc", "English"), texts.Text("fr", "m1.title", "English"), texts.Text("es", "m1.title", "English"), texts.Text("it", "m1.title", "English"), texts.Text("nl", "m1.title", "English")));
        Assert.Equal(4, log.ToString().Split("is not read").Length - 1);  // one line for each broken file, then what was loaded
        Assert.EndsWith("de" + Environment.NewLine, log.ToString());
        Assert.Throws<InvalidDataException>(() => MissionTexts.ReadFile(Path.Combine(dir, "it.original.json")));
        MissionTexts.Load(dir);  // no log: no line
        Assert.Equal("English", MissionTexts.None.Text("de", "m1.title", "English"));
    }

    [Fact]
    public void TestTheNameCheckReportsAFileItCannotReadAndGoesOn()
    {
        var dir = Path.Combine(tmp, "texts");
        Directory.CreateDirectory(Path.Combine(dir, "names"));
        File.WriteAllText(Path.Combine(dir, MissionTextsTool.English), """{"m1.o0": "Spot a Test Deer"}""");
        File.WriteAllText(Path.Combine(dir, "names", "fr.json"), """{"Test Deer": "Cerf test"}""");
        File.WriteAllText(Path.Combine(dir, "de.mt.json"), """{"m1.o0": "a", "m1.o0": "b"}""");
        File.WriteAllText(Path.Combine(dir, "fr.mt.json"), """{"m1.o0": "Reperer un Cerf test"}""");
        var problems = MissionTextsTool.Check(dir);
        Assert.Equal(1, problems.Count);
        Assert.StartsWith("de: ", problems[0]);
        Assert.Contains("de.mt.json", problems[0]);
        var output = new StringWriter();
        Assert.Equal(1, MissionTextsTool.Run([dir, "check"], output, output));
        Assert.Contains("1 problem", output.ToString());
    }

    [Fact]
    public async Task TestTheCurrentBuildAsksForTheCatalogueWithTheGamesLangAndGetsGerman()
    {
        // the current build posts JSON `{lang}` to its own web host with `?locale=` its interface default: `lang` is the game's language
        async Task<JsonNode> Ask(Loopback on, string method, string path, string lang)
        {
            var reply = method == "GET"
                ? await on.SendAsync("GET", "game_web.test", $"{path}?lang={lang}")
                : await on.SendAsync("POST", "game_web.test", $"{path}?locale=en_US", [("Content-Type", "application/json")], Encoding.ASCII.GetBytes($$"""{"lang": "{{lang.ToLowerInvariant()}}"}"""));
            Assert.Equal(200, reply.Status);
            return JsonNode.Parse(reply.Body)!;
        }
        foreach (var (on, method, path) in new[] { (server, "POST", "/v1/application/client_application"), (server, "POST", "/v1/application/application") })  // the player state's own reply, the catalogue file
        {
            var german = await Ask(on, method, path, "de_DE");
            var english = await Ask(on, method, path, "en_US");
            Assert.True("Erlege einen Testhirsch" == Py.Str(german["missions"]![0]!["title"]) && "Hirsch-Paket" == Py.Str(german["mission_groups"]![0]!["title"]), $"{method} {path}: {german}");
            Assert.NotEqual("Erlege einen Testhirsch", Py.Str(english["missions"]![0]!["title"]));
        }
    }

    [Fact]
    public void TestTheNameCheckFailsOnATranslationThatLosesAName()
    {
        var dir = Path.Combine(tmp, "texts");
        Directory.CreateDirectory(Path.Combine(dir, "names"));
        File.WriteAllText(Path.Combine(dir, MissionTextsTool.English), """{"m1.o0": "Harvest a Test Deer in Nowhere Falls", "m1.o1": "Spot two Test Deer"}""");
        File.WriteAllText(Path.Combine(dir, "names", "de.json"), """{"Test Deer": "Testhirsch", "Nowhere Falls": "Nowhere Falls"}""");
        void Ours(string json) => File.WriteAllText(Path.Combine(dir, "de.mt.json"), json);
        Ours("{}");
        Assert.Empty(MissionTextsTool.Check(dir));
        Ours("""{"m1.o0": "Erlege einen Testhirsch in Nowhere Falls", "m1.o1": "Entdecke zwei Testhirsche"}""");  // the game's word, an inflected one too, and the name as it is
        Assert.Empty(MissionTextsTool.Check(dir));
        Ours("""{"m1.o0": "Erlege einen Test Deer in nowhere-falls"}""");  // the English name unchanged, whatever its case and punctuation
        Assert.Empty(MissionTextsTool.Check(dir));
        Ours("""{"m1.o0": "Erlege einen Hirsch in Nowhere Falls"}""");
        Assert.Equal(["de m1.o0: protected name lost: Test Deer"], MissionTextsTool.Check(dir));
        Ours("""{"m1.o0": "Erlege einen Testhirsch in Nirgendwofälle", "m1.o1": "Entdecke zwei Hirsche", "m9.o0": "x", "m1.title": " "}""");
        Assert.Equal(["de m1.o0: protected name lost: Nowhere Falls", "de m1.o1: protected name lost: Test Deer", "de m9.o0: no such text", "de m1.title: no such text"], MissionTextsTool.Check(dir));
        Ours("""{"m1.o0": " "}""");
        Assert.Equal(["de m1.o0: empty"], MissionTextsTool.Check(dir));
    }
}
