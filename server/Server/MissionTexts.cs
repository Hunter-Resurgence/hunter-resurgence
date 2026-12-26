// Mission texts in the player's language (docs/server.md, "Mission texts"): titles, descriptions and objectives are display only, the rules always read the English ones.
// A text is looked up by key in the original's own translation, then in ours (machine translated), else it stays English.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public sealed class MissionTexts
{
    /// <summary>The 18 languages with texts: the launcher's, English apart.</summary>
    public static readonly string[] Languages = [.. Games.Languages.Where(l => l != "en")];

    /// <summary>No texts at all: every text stays English.</summary>
    public static MissionTexts None => new([], []);

    readonly Dictionary<string, Dictionary<string, string>> original, ours;

    /// <summary>Texts by language code (`fr`, `pt-BR`) and key: <paramref name="original"/> is what the game's original served, <paramref name="ours"/> our translation of what it did not.</summary>
    public MissionTexts(Dictionary<string, Dictionary<string, string>> original, Dictionary<string, Dictionary<string, string>> ours) => (this.original, this.ours) = (original, ours);

    /// <summary>Adds every text, in a fixed order, to <paramref name="hash"/>: equal texts give an equal hash in every run of the server.</summary>
    public void AddTo(IncrementalHash hash)
    {
        foreach (var set in (Dictionary<string, Dictionary<string, string>>[])[original, ours])
        {
            foreach (var (lang, texts) in set.OrderBy(l => l.Key, StringComparer.Ordinal))
                foreach (var (key, text) in texts.OrderBy(t => t.Key, StringComparer.Ordinal))
                    hash.AppendData(Encoding.UTF8.GetBytes($"{lang}\0{key}\0{text}\0"));
            hash.AppendData([1]);
        }
    }

    /// <summary>The texts of the files in <paramref name="dir"/> (setting `mission_texts_dir`, which is not in the repository: it is game text): per language `&lt;code&gt;.original.json` and `&lt;code&gt;.mt.json`,
    /// and `&lt;code&gt;.fix.json`, ours for the texts the original left half in English, which win over its own.
    /// A missing folder, a missing file or a file that cannot be read as a flat JSON object of texts (broken JSON, a duplicate key, a text that is not a string) means no texts for it (English), never an error;
    /// <paramref name="log"/> (the server's start; none for the admin commands) gets one line for it and one for what was loaded; <paramref name="what"/> names the texts in them (`item`: <see cref="ItemTexts"/> loads its folder the same way).</summary>
    public static MissionTexts Load(string dir, TextWriter? log = null, string what = "mission")
    {
        if (!Directory.Exists(dir))
        {
            log?.WriteLine($"{what} texts: no folder {dir}: the {what}s stay English");
            return None;
        }
        Dictionary<string, Dictionary<string, string>> Read(string suffix)
        {
            Dictionary<string, Dictionary<string, string>> read = [];
            foreach (var lang in Languages)
            {
                var path = Path.Combine(dir, $"{lang}.{suffix}.json");
                if (!File.Exists(path))
                    continue;
                try { read[lang] = ReadFile(path); }
                catch (Exception e)  // whatever is wrong with a file of ours: the language stays English, the server starts
                {
                    log?.WriteLine($"{what} texts: {path} is not read ({e.Message}): {(suffix == "fix" ? "the original's texts stay" : "English for it")}");
                }
            }
            return read;
        }
        var original = Read("original");
        // the listed exceptions to "the original's text wins": a text it translated only in part (#2286)
        foreach (var (lang, fixes) in Read("fix"))
            foreach (var (key, text) in fixes.Where(f => f.Value.Length > 0))  // an empty text is a missing one: it hides nothing
                (original.TryGetValue(lang, out var texts) ? texts : original[lang] = [])[key] = text;
        var ours = Read("mt");
        log?.WriteLine($"{what} texts: {dir}: {string.Join(", ", original.Keys.Union(ours.Keys).Order())}");
        return new(original, ours);
    }

    /// <summary>A flat JSON object of texts by key; <see cref="InvalidDataException"/> (with the file's name) for anything else: not JSON, not an object, a duplicate key, a value that is not a string.</summary>
    public static Dictionary<string, string> ReadFile(string path)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject o && o.All(p => p.Value is JsonValue v && v.TryGetValue<string>(out _)))
                return o.ToDictionary(p => p.Key, p => (string)p.Value!);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException($"{path}: {e.Message}", e);
        }
        throw new InvalidDataException($"{path}: not a flat JSON object of texts");
    }

    /// <summary>The code of the language a request names, one of <see cref="Languages"/>: the launcher's code (`pt-BR`, `fr`) or the game's (`fr_FR`, `pt_br`), a regional tag as its language (`de-AT`), `no` and `nn` as
    /// Norwegian bokmål; null for English and for anything else (a bare `pt` too: it names no one of the two).</summary>
    public static string? Code(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;
        if (Array.IndexOf(Languages, tag) >= 0)  // already a code: a caller that read it once asks again for each text
            return tag;
        tag = GameTokens.Ours(tag.Trim()).Replace('_', '-');
        var code = Games.LanguageOf(tag);
        if (code.Length == 0)
        {
            var primary = tag.Split('-')[0].ToLowerInvariant();
            code = primary is "no" or "nn" ? "nb" : primary == "pt" ? "" : Games.LanguageOf(primary);
        }
        return code is "" or "en" ? null : code;
    }

    /// <summary>The language the request asks for (its `lang` or `locale`, in the query or the form), as <see cref="Code"/> reads it.</summary>
    public static string? RequestLanguage(Req r) =>
        Replay.RequestParams(r.Query, r.Body, r.Header("Content-Type")).FirstOrDefault(p => p.Name is "lang" or "locale").Values?.FirstOrDefault();

    // Added by hand to `<lang>.mt.json`: they are in neither en.json nor `todo`, so the translation tool never asks for them; without one the player sees English.
    // `k<competition id>.name` a competition; `kplace.<n>` the trophy of place n, {0} the competition; `t.<English trophy name>` a trophy that is no competition place; `coat.<id>` a coat in a competition's rule;
    // `colour.<Red|Green|Blue|Silver|Purple|Golden>` a present; `label.<label>` the presents' label in the gift toast.
    // Toasts: `toast.present` {0} colour, {1} amounts, {2} standing; `toast.and` joins two amounts and must hold its own spaces; `toast.stand.below|equal|above` {0} the player's pickups, {1} the number needed (`below` only);
    // `toast.gift` {0} label, {1} tier, {2} gifts; `toast.refund` {0} gm$, {1} item; `toast.comp` {0} competition; `toast.comp.place` {0} place, added when the place changed.
    // No key on purpose for the mission reward bonus's name (shown nowhere) and the store sales' names (none needed yet).
    static readonly System.Text.RegularExpressions.Regex OperatorKeys = new(@"^(k\d+\.name|kplace\.\d+|t\..+|coat\.\d+|colour\..+|label\..+|toast\..+)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A key of the operator's names (competitions, trophies, coats, colours, event labels, toasts of the event): the texts have no English file entry for it, the English being in the code or the settings.</summary>
    public static bool IsOperatorKey(string key) => OperatorKeys.IsMatch(key);

    /// <summary>A template (`{0}`, `{1}`) of <paramref name="key"/> in the language, else <paramref name="english"/>, filled with <paramref name="args"/>; a plain replace, so a stray brace in a translation is no error.</summary>
    public string Say(string? lang, string key, string english, params string[] args)
    {
        var text = Text(lang, key, english);
        for (var i = 0; i < args.Length; i++)
            text = text.Replace($"{{{i}}}", args[i]);
        return text;
    }

    /// <summary>The text of <paramref name="key"/> in the language: the original's, else ours, else <paramref name="english"/>.</summary>
    public string Text(string? lang, string key, string english) =>
        Nearer(key, Code(lang) is { } code && (original.GetValueOrDefault(code)?.GetValueOrDefault(key) ?? ours.GetValueOrDefault(code)?.GetValueOrDefault(key)) is { Length: > 0 } text ? text : english);

    // The in-game toasts of a finished mission, objective, community mission and daily mission, in the 18 languages: the mission, then the mission and its objective, then the community mission, then the daily one (each title in the language, by `Text`).
    // Machine made like the other texts we translate; the words are the original's for mission and objectives where it has them. English for any other language.
    static readonly (string Mission, string Objective, string Community, string Daily) English = ("Mission {0} completed.", "Mission \"{0}\", objective \"{1}\" completed.", "Community mission \"{0}\" completed.", "Daily mission {0} completed.");
    static readonly Dictionary<string, (string Mission, string Objective, string Community, string Daily)> Toasts = new()
    {
        ["cs"] = ("Mise {0} dokončena.", "Mise \"{0}\", cíl \"{1}\" dosažen.", "Komunitní mise \"{0}\" dokončena.", "Denní mise {0} dokončena."),
        ["da"] = ("Mission {0} gennemført.", "Mission \"{0}\", mål \"{1}\" gennemført.", "Fællesskabsmission \"{0}\" gennemført.", "Daglig mission {0} gennemført."),
        ["de"] = ("Mission {0} abgeschlossen.", "Mission \"{0}\", Ziel \"{1}\" abgeschlossen.", "Community-Mission \"{0}\" abgeschlossen.", "Tägliche Mission {0} abgeschlossen."),
        ["es"] = ("Misión {0} completada.", "Misión \"{0}\", objetivo \"{1}\" completado.", "Misión de la comunidad \"{0}\" completada.", "Misión diaria {0} completada."),
        ["fi"] = ("Tehtävä {0} suoritettu.", "Tehtävä \"{0}\", tavoite \"{1}\" suoritettu.", "Yhteisötehtävä \"{0}\" suoritettu.", "Päivittäistehtävä {0} suoritettu."),
        ["fr"] = ("Mission {0} accomplie.", "Mission \"{0}\", objectif \"{1}\" accompli.", "Mission communautaire \"{0}\" accomplie.", "Mission quotidienne {0} accomplie."),
        ["hu"] = ("{0} küldetés teljesítve.", "\"{0}\" küldetés, \"{1}\" feladat teljesítve.", "\"{0}\" közösségi küldetés teljesítve.", "{0} napi küldetés teljesítve."),
        ["it"] = ("Missione {0} completata.", "Missione \"{0}\", obiettivo \"{1}\" completato.", "Missione della comunità \"{0}\" completata.", "Missione giornaliera {0} completata."),
        ["nb"] = ("Oppdrag {0} fullført.", "Oppdrag \"{0}\", mål \"{1}\" fullført.", "Fellesskapsoppdrag \"{0}\" fullført.", "Daglig oppdrag {0} fullført."),
        ["nl"] = ("Missie {0} voltooid.", "Missie \"{0}\", doelstelling \"{1}\" voltooid.", "Communitymissie \"{0}\" voltooid.", "Dagelijkse missie {0} voltooid."),
        ["pl"] = ("Misja {0} ukończona.", "Misja \"{0}\", cel \"{1}\" ukończony.", "Misja społeczności \"{0}\" ukończona.", "Misja dzienna {0} ukończona."),
        ["pt-BR"] = ("Missão {0} concluída.", "Missão \"{0}\", objetivo \"{1}\" concluído.", "Missão da comunidade \"{0}\" concluída.", "Missão diária {0} concluída."),
        ["pt-PT"] = ("Missão {0} concluída.", "Missão \"{0}\", objetivo \"{1}\" concluído.", "Missão da comunidade \"{0}\" concluída.", "Missão diária {0} concluída."),
        ["ro"] = ("Misiunea {0} a fost finalizată.", "Misiunea \"{0}\", obiectivul \"{1}\" a fost finalizat.", "Misiunea comunității \"{0}\" a fost finalizată.", "Misiunea zilnică {0} a fost finalizată."),
        ["ru"] = ("Миссия {0} выполнена.", "Миссия \"{0}\", задача \"{1}\" выполнена.", "Миссия сообщества \"{0}\" выполнена.", "Ежедневная миссия {0} выполнена."),
        ["sl"] = ("Misija {0} dokončana.", "Misija \"{0}\", naloga \"{1}\" dokončana.", "Skupnostna misija \"{0}\" dokončana.", "Dnevna misija {0} dokončana."),
        ["sv"] = ("Uppdrag {0} slutfört.", "Uppdrag \"{0}\", mål \"{1}\" slutfört.", "Communityuppdrag \"{0}\" slutfört.", "Dagligt uppdrag {0} slutfört."),
        ["tr"] = ("{0} görevi yerine getirildi.", "\"{0}\" görevi, \"{1}\" hedefi yerine getirildi.", "\"{0}\" topluluk görevi yerine getirildi.", "{0} günlük görevi yerine getirildi."),
    };

    static (string Mission, string Objective, string Community, string Daily) Toast(string? lang) => Code(lang) is { } code ? Toasts[code] : English;

    // The welcome notice of the connect and the level-up notices (#2127), in the same 18 languages: the welcome, then "{0}: level {1} reached" and the skill's name for tracking and spotting a species.
    static readonly (string Welcome, string LevelUp, string Tracking, string Spotting) EnglishNotice = (State.TOAST_TEXT, "{0}: level {1} reached", "{0} Tracking", "{0} Spotting");
    // The welcome is two short lines to fit the game's toast: keep translations as short.
    static readonly Dictionary<string, (string Welcome, string LevelUp, string Tracking, string Spotting)> Notices = new()
    {
        ["cs"] = ("Komunitní server Hunter Resurgence\nPostup se ukládá na komunitním serveru", "{0}: dosažena úroveň {1}", "{0} (stopování)", "{0} (pozorování)"),
        ["da"] = ("Fællesskabsserveren Hunter Resurgence\nDine fremskridt gemmes på fællesskabsserveren", "{0}: niveau {1} nået", "{0} (sporing)", "{0} (observation)"),
        ["de"] = ("Community-Server Hunter Resurgence\nFortschritt wird auf dem Community-Server gespeichert", "{0}: Level {1} erreicht", "{0} (Spurensuche)", "{0} (Sichtungen)"),
        ["es"] = ("Servidor de la comunidad Hunter Resurgence\nEl progreso se guarda en el servidor de la comunidad", "{0}: nivel {1} alcanzado", "{0} (seguimiento)", "{0} (marcar)"),
        ["fi"] = ("Hunter Resurgence -yhteisöpalvelin\nEdistyminen tallennetaan yhteisöpalvelimelle", "{0}: taso {1} saavutettu", "{0} (jäljitys)", "{0} (havainnointi)"),
        ["fr"] = ("Serveur communautaire Hunter Resurgence\nProgression enregistrée sur le serveur communautaire", "{0} : niveau {1} atteint", "{0} (pistage)", "{0} (repérage)"),
        ["hu"] = ("Hunter Resurgence közösségi szerver\nAz előrehaladásodat a közösségi szerver menti", "{0}: {1}. szint elérve", "{0} (nyomkövetés)", "{0} (megfigyelés)"),
        ["it"] = ("Server della comunità Hunter Resurgence\nI progressi vengono salvati sul server della comunità", "{0}: livello {1} raggiunto", "{0} (rilevamento)", "{0} (avvistamento)"),
        ["nb"] = ("Fellesskapsserveren Hunter Resurgence\nFremgangen lagres på fellesskapsserveren", "{0}: nivå {1} nådd", "{0} (sporing)", "{0} (observering)"),
        ["nl"] = ("Communityserver Hunter Resurgence\nJe voortgang wordt op de communityserver opgeslagen", "{0}: niveau {1} bereikt", "{0} (volgen)", "{0} (spotten)"),
        ["pl"] = ("Serwer społeczności Hunter Resurgence\nPostępy są zapisywane na serwerze społeczności", "{0}: osiągnięto poziom {1}", "{0} (tropienie)", "{0} (wypatrywanie)"),
        ["pt-BR"] = ("Servidor da comunidade Hunter Resurgence\nO progresso é salvo no servidor da comunidade", "{0}: nível {1} alcançado", "{0} (rastreamento)", "{0} (focalização)"),
        ["pt-PT"] = ("Servidor da comunidade Hunter Resurgence\nO progresso é guardado no servidor da comunidade", "{0}: nível {1} alcançado", "{0} (rastreamento)", "{0} (focalização)"),
        ["ro"] = ("Serverul comunității Hunter Resurgence\nProgresul este salvat pe serverul comunității", "{0}: nivelul {1} atins", "{0} (urmărire)", "{0} (observare)"),
        ["ru"] = ("Сервер сообщества Hunter Resurgence\nПрогресс сохраняется на сервере сообщества", "{0}: достигнут уровень {1}", "{0} (тропление)", "{0} (обнаружение)"),
        ["sl"] = ("Skupnostni strežnik Hunter Resurgence\nNapredek se shranjuje na skupnostnem strežniku", "{0}: dosežena stopnja {1}", "{0} (sledenje)", "{0} (opazovanje)"),
        ["sv"] = ("Communityservern Hunter Resurgence\nDina framsteg sparas på communityservern", "{0}: nivå {1} uppnådd", "{0} (spårning)", "{0} (identifiering)"),
        ["tr"] = ("Hunter Resurgence topluluk sunucusu\nOyun ilerlemeniz topluluk sunucusuna kaydedilir", "{0}: {1}. seviyeye eriştiniz", "{0} (iz sürme)", "{0} (tespit etme)"),
    };

    /// <summary>The welcome and level-up texts of the language.</summary>
    public static (string Welcome, string LevelUp, string Tracking, string Spotting) Notice(string? lang) => Code(lang) is { } code ? Notices[code] : EnglishNotice;

    // The warning of a hit with ammunition the animal may not be hit with: {0} the ammunition's name, {1} the species'; after colons, so that no language puts a case ending on them.
    const string EnglishWrongAmmunition = "Not permitted: {0} may not be used on {1}. See your inbox.";
    static readonly Dictionary<string, string> WrongAmmunitions = new()
    {
        ["cs"] = "Nepovolené střelivo: {0}\nZvíře: {1}. Viz Zprávy",
        ["da"] = "Ammunition ikke tilladt: {0}\nDyr: {1}. Se dine meddelelser",
        ["de"] = "Nicht waidgerechte Munition: {0}\nTier: {1}. Siehe Mitteilungen",
        ["es"] = "Munición no permitida: {0}\nAnimal: {1}. Mira tus mensajes",
        ["fi"] = "Ammus ei ole sallittu: {0}\nEläin: {1}. Katso viestit",
        ["fr"] = "Munitions non autorisées : {0}\nAnimal : {1}. Voir vos messages",
        ["hu"] = "Nem megengedett lőszer: {0}\nÁllat: {1}. Lásd: Üzenetek",
        ["it"] = "Munizioni non consentite: {0}\nAnimale: {1}. Leggi i messaggi",
        ["nb"] = "Ammunisjon ikke tillatt: {0}\nDyr: {1}. Se meldingene dine",
        ["nl"] = "Munitie niet toegestaan: {0}\nDier: {1}. Zie je berichten",
        ["pl"] = "Niedozwolona amunicja: {0}\nZwierzę: {1}. Zobacz wiadomości",
        ["pt-BR"] = "Munição não permitida: {0}\nAnimal: {1}. Veja suas mensagens",
        ["pt-PT"] = "Munição não permitida: {0}\nAnimal: {1}. Veja as suas mensagens",
        ["ro"] = "Muniție neacceptată: {0}\nAnimal: {1}. Vedeți mesajele",
        ["ru"] = "Боеприпасы не разрешены: {0}\nЖивотное: {1}. См. сообщения",
        ["sl"] = "Nedovoljeno strelivo: {0}\nŽival: {1}. Glej sporočila",
        ["sv"] = "Otillåten ammunition: {0}\nDjur: {1}. Se dina meddelanden",
        ["tr"] = "Cephaneye izin yok: {0}\nHayvan: {1}. Detaylar mesajlarda",
    };

    /// <summary>The wrong-ammunition warning in the language; the names are the caller's, in the same language.</summary>
    public static string WrongAmmunition(string? lang, string ammunition, string species) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, Code(lang) is { } code ? WrongAmmunitions[code] : EnglishWrongAmmunition, ammunition, species);

    /// <summary>"Mission {title} completed." in the language; the titles are the caller's (<see cref="Text"/>).</summary>
    public static string MissionDone(string? lang, string title) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Toast(lang).Mission, title);

    /// <summary>"Mission "{title}", objective "{objective}" completed." in the language.</summary>
    public static string ObjectiveDone(string? lang, string title, string objective) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Toast(lang).Objective, title, objective);

    /// <summary>"Daily mission {title} completed." in the language.</summary>
    public static string DailyDone(string? lang, string title) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Toast(lang).Daily, title);

    /// <summary>"Community mission "{title}" completed." in the language.</summary>
    public static string CommunityDone(string? lang, string title) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Toast(lang).Community, title);

    static readonly (string Given, string Next) EnglishSpecial = ("Special reward: {0}.", "Next special reward: {0}. Hard missions to go: {1}.");
    static readonly Dictionary<string, (string Given, string Next)> Special = new()
    {
        ["cs"] = ("Speciální bonus: {0}.", "Další zvláštní odměna: {0}. Zbývá těžkých misí: {1}."),
        ["da"] = ("Særlig belønning: {0}.", "Næste særlige belønning: {0}. Svære missioner tilbage: {1}."),
        ["de"] = ("Sonderbelohnung: {0}.", "Nächste Sonderbelohnung: {0}. Noch schwere Missionen: {1}."),
        ["es"] = ("Recompensa especial: {0}.", "Próxima recompensa especial: {0}. Misiones difíciles restantes: {1}."),
        ["fi"] = ("Erikoispalkinto: {0}.", "Seuraava erikoispalkinto: {0}. Vaikeita tehtäviä jäljellä: {1}."),
        ["fr"] = ("Récompense spéciale : {0}.", "Prochaine récompense spéciale : {0}. Missions difficiles restantes : {1}."),
        ["hu"] = ("Különleges jutalom: {0}.", "Következő különleges jutalom: {0}. Hátralévő nehéz küldetések: {1}."),
        ["it"] = ("Ricompensa speciale: {0}.", "Prossima ricompensa speciale: {0}. Missioni difficili rimanenti: {1}."),
        ["nb"] = ("Spesialbelønning: {0}.", "Neste spesialbelønning: {0}. Vanskelige oppdrag igjen: {1}."),
        ["nl"] = ("Speciale beloning: {0}.", "Volgende speciale beloning: {0}. Resterende moeilijke missies: {1}."),
        ["pl"] = ("Nagroda specjalna: {0}.", "Następna nagroda specjalna: {0}. Pozostałe trudne misje: {1}."),
        ["pt-BR"] = ("Recompensa especial: {0}.", "Próxima recompensa especial: {0}. Missões difíceis restantes: {1}."),
        ["pt-PT"] = ("Recompensa especial: {0}.", "Próxima recompensa especial: {0}. Missões difíceis em falta: {1}."),
        ["ro"] = ("Recompensă specială: {0}.", "Următoarea recompensă specială: {0}. Misiuni dificile rămase: {1}."),
        ["ru"] = ("Особая награда: {0}.", "Следующая особая награда: {0}. Осталось сложных миссий: {1}."),
        ["sl"] = ("Posebna nagrada: {0}.", "Naslednja posebna nagrada: {0}. Preostale težke misije: {1}."),
        ["sv"] = ("Specialbelöning: {0}.", "Nästa specialbelöning: {0}. Svåra uppdrag kvar: {1}."),
        ["tr"] = ("Özel ödül: {0}.", "Sonraki özel ödül: {0}. Kalan zor görevler: {1}."),
    };

    static (string Given, string Next) SpecialTexts(string? lang) => Code(lang) is { } code ? Special[code] : EnglishSpecial;

    /// <summary>"Special reward: {reward}." of a daily mission streak, in the language (#1518).</summary>
    public static string SpecialReward(string? lang, string reward) => string.Format(System.Globalization.CultureInfo.InvariantCulture, SpecialTexts(lang).Given, reward);

    /// <summary>The website's line of the next special reward and the Hard missions left to it.</summary>
    public static string NextSpecialReward(string? lang, string reward, long left) => string.Format(System.Globalization.CultureInfo.InvariantCulture, SpecialTexts(lang).Next, reward, left);

    /// <summary>Whether the game's in-game toast can draw every character of <paramref name="text"/> (#1395). Its font has Basic Latin, the Latin-1 letters, Latin Extended-A except U+011A to U+0140 and the Cyrillic
    /// letters of Russian: Polish, Hungarian, Slovene, Nordic, German, French, Spanish, Portuguese, Italian, Dutch and Russian texts are drawn; Czech "ě", Turkish "ğ", "ı" and "İ", Romanian "ș" and "ț" (the
    /// cedilla "ş" and "ţ" are drawn) are not: a character it lacks is drawn as nothing. A line break is the toast's own. The Czech and Turkish notices are worded without those letters.</summary>
    public static bool ToastCanDraw(string text) =>
        text.All(c => c is '\n' or >= ' ' and <= '~' or >= '\u00A0' and <= '\u00BE' or >= '\u00C0' and <= '\u0119' or >= '\u0141' and <= '\u017F' or >= '\u0401' and <= '\u0451');

    /// <summary>The characters the toast font lacks that it has a look-alike for (#1395): typographic quotes and apostrophes, dashes, the ellipsis and the wide or thin spaces as their ASCII forms, Romanian comma-below
    /// "ș" and "ț" as the cedilla "ş" and "ţ" it draws, and the Spanish inverted question mark dropped (the "?" at the end stays). Without this a French or Russian text with an apostrophe from the original's translation
    /// would fall back to English for one character. No letter is stripped of its diacritic: a Czech or Turkish title with such a letter keeps falling back.</summary>
    public static string ToastLetters(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
            switch (c)
            {
                case '\u2018' or '\u2019' or '\u201A' or '\u201B' or '\u2032': sb.Append('\''); break;
                case '\u201C' or '\u201D' or '\u201E' or '\u201F' or '\u2033': sb.Append('"'); break;
                case >= '\u2010' and <= '\u2015' or '\u2212': sb.Append('-'); break;
                case '\u2026': sb.Append("..."); break;
                case '\u2116': sb.Append("No"); break;
                case >= '\u2002' and <= '\u200A' or '\u202F' or '\u205F' or '\u3000': sb.Append(' '); break;
                case '\u0218': sb.Append('\u015E'); break;
                case '\u0219': sb.Append('\u015F'); break;
                case '\u021A': sb.Append('\u0162'); break;
                case '\u021B': sb.Append('\u0163'); break;
                case '\u200B' or '\u00BF': break;
                default: sb.Append(c); break;
            }
        return sb.ToString();
    }

    /// <summary>A translated name to insert into a toast's sentence (an item's, a species', a competition's), or <paramref name="english"/> when the toast font cannot draw it: the sentence then stays in the player's
    /// language. Not for mission titles: a toast with one the font lacks is English whole (<see cref="ForToast"/>).</summary>
    public static string ToastName(string translated, string english) => ToastCanDraw(ToastLetters(translated)) ? translated : english;

    /// <summary>The text of a toast <paramref name="say"/> builds in the language (<see cref="ToastLetters"/> applied), or all of it in English (titles too) when the toast font cannot draw a character of it
    /// (<see cref="ToastCanDraw"/>): a mixed toast would lose its translated words.</summary>
    public static string ForToast(Func<string?, string> say, string? lang)
    {
        var text = ToastLetters(say(lang));
        return ToastCanDraw(text) ? text : ToastLetters(say(null));
    }

    // #1291: the Halloween 2026 event's objectives 17 and 26 of mission 1201 ask for a harvest from less than 3 m (10 ft); they ask less than 4 m (13 ft) instead. Their title says so in every
    // language, whoever wrote it (the original's, ours, the recorded English one): the 3 and the 10 are the only numbers of it that are not a percentage. Delete with the event (ends 2026-12-15).
    // An operator's mission_rules.json entry for these must state its own distance: the shorter one comes from the code only for the built-in reading.
    public static readonly (long Mission, long Objective)[] NearerObjectives = [(1201, 17), (1201, 26)];
    static readonly Regex Metres = new(@"(?<!\d)3(?!\d)", RegexOptions.CultureInvariant), Feet = new(@"(?<!\d)10(?!\d)", RegexOptions.CultureInvariant);

    /// <summary>The text of <paramref name="key"/> (`m1201.o17`) with its distance of 4 m (13 ft), when it is one of <see cref="NearerObjectives"/>; any other key's text as it is.</summary>
    static string Nearer(string key, string text) =>
        NearerObjectives.Any(n => key == $"m{n.Mission}.o{n.Objective}") ? Feet.Replace(Metres.Replace(text, "4"), "13") : text;

    /// <summary>The English titles of <see cref="NearerObjectives"/> in the catalogue, in place: the rules read them (a title says "less than 4m" and the reader makes <c>distance: &lt;4 m</c> of it).</summary>
    public static void FixTitles(JsonObject catalogue)
    {
        foreach (var (mission, objective) in NearerObjectives)
            foreach (var o in (catalogue["missions"] as JsonArray ?? []).OfType<JsonObject>().Where(m => Py.IsNum(m["id"]) && Py.L(m["id"]) == mission)
                         .SelectMany(m => (m["objectives"] as JsonArray ?? []).OfType<JsonObject>()).Where(o => Py.IsNum(o["id"]) && Py.L(o["id"]) == objective))
                if (o["title"] is JsonValue v && v.TryGetValue<string>(out var title))
                    o["title"] = Nearer($"m{mission}.o{objective}", title);
    }

    /// <summary>The catalogue's missions and mission groups (their titles, descriptions and objectives) in the language, in place. The ids and everything else stay as they are.</summary>
    public bool Apply(JsonObject catalogue, string? lang)
    {
        var changed = false;
        void Set(JsonObject o, string field, string key)
        {
            if (o[field] is JsonValue v && v.TryGetValue<string>(out var english) && Text(lang, key, english) is var text && text != english)
                (o[field], changed) = (text, true);
        }
        foreach (var m in (catalogue["missions"] as JsonArray ?? []).OfType<JsonObject>().Where(m => Py.IsNum(m["id"])))
        {
            var id = Py.L(m["id"]);
            Set(m, "title", $"m{id}.title");
            Set(m, "desc", $"m{id}.desc");
            foreach (var o in (m["objectives"] as JsonArray ?? []).OfType<JsonObject>().Where(o => Py.IsNum(o["id"])))
                Set(o, "title", $"m{id}.o{Py.L(o["id"])}");
        }
        foreach (var g in (catalogue["mission_groups"] as JsonArray ?? []).OfType<JsonObject>().Where(g => Py.IsNum(g["id"])))
        {
            Set(g, "title", $"g{Py.L(g["id"])}.title");
            Set(g, "desc", $"g{Py.L(g["id"])}.desc");
        }
        return changed;
    }
}
