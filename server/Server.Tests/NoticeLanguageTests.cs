using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The welcome and level-up notices, the launch language across a restart and the bonus period's names by language (#2127).</summary>
public class NoticeLanguageTests : MissionTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    static readonly ItemTexts Names = new(new MissionTexts(new()
    {
        ["de"] = new() { ["s1.name"] = "Testhirsch (Typisch)", ["i5.name"] = "Testb\u00FCchse", ["i53.name"] = "Testpatrone", ["i70.name"] = "Testpfeil \u011B" },
        ["tr"] = new() { ["s1.name"] = "Test Karaca", ["i5.name"] = "Test T\u00FCfe\u011Fi", ["i53.name"] = "Test Sa\u00E7ma Kartu\u015Flar\u0131" },
        ["cs"] = new() { ["s1.name"] = "Test Jelen\u011B", ["i53.name"] = "Test patrona" },
    }, []));
    static string Missions => Catalogue(["Harvest a Test Deer"]);
    Loopback server = null!;

    public async ValueTask InitializeAsync()
    {
        state = New("notices.db", Missions, itemTexts: Names);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>`POST /auth/launch` of the start page; returns the launch URL's session token.</summary>
    async Task<string> Launch(string lang)
    {
        var reply = await server.SendAsync("POST", "web.test", "/auth/launch",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), ("Cookie", $"{SignIn.SessionCookie}={state.Store.CreateWebSession(ME, TimeSpan.FromHours(1))}")],
            Encoding.UTF8.GetBytes("lang=" + lang));
        Assert.Equal(200, reply.Status);
        return Regex.Match((string)JsonNode.Parse(reply.Body)!["url"]!, "/([0-9a-f]{40})/lang/").Groups[1].Value;
    }

    static string Texts(IEnumerable<JsonNode?> updates) => string.Join("|", updates.Where(u => (long)u!["update"]! == 3).Select(u => (string)u!["text"]!));

    // the deer may be hit with ammunition 52 only: 53 and 70 are warned about
    [Theory]
    [InlineData("de_DE", 53, "Nicht waidgerechte Munition: Testpatrone\nTier: Testhirsch. Siehe Mitteilungen")]
    [InlineData("en_US", 53, "Not permitted: Test Slug Shells may not be used on Test Deer. See your inbox.")]
    [InlineData("de_DE", 70, "Nicht waidgerechte Munition: Test Tracer Arrows\nTier: Testhirsch. Siehe Mitteilungen")]  // a name with a letter the toast font lacks goes in English
    [InlineData("tr_TR", 53, "Cephaneye izin yok: Test Slug Shells\nHayvan: Test Karaca. Detaylar mesajlarda")]  // the ammunition's Turkish name has an \u0131
    [InlineData("cs_CZ", 53, "Nepovolen\u00E9 st\u0159elivo: Test patrona\nZv\u00ED\u0159e: Test Deer. Viz Zpr\u00E1vy")]  // the animal's Czech name has an \u011B
    public async Task TheWrongAmmunitionWarningIsInTheLaunchLanguage(string lang, int ammunition, string warning)
    {
        await server.DisposeAsync();
        state = New("ammo.db", Missions, permitted: [52], itemTexts: Names);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
        var session = await Launch(lang);
        (string, string)[] game = [("Authorization", "Bearer " + state.Store.CreateToken(ME)), ("X-Hun-Session", session)];
        async Task<string> Beat(params JsonNode[] events) => Texts(JsonNode.Parse((await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, game,
            Encoding.UTF8.GetBytes(new JsonObject { ["events"] = new JsonArray(events.Select(e => (JsonNode?)e.DeepClone()).ToArray()) }.ToJsonString()))).Body)!["updates"]!.AsArray());
        await server.SendAsync("POST", "gameserver.test", Replay.CONNECT, game, "{}"u8.ToArray());
        var first = await Beat(Shot(9, ammunition: ammunition)[..2]);  // the spawn and the hit
        Assert.Contains(warning, first + "|" + await Beat());

        // the inbox message of the same hit, in the launch language too
        using var con = state.Store.Open(ME);
        var inbox = (string)con.Scalar("SELECT content FROM messages WHERE account_id = $a AND sender = ?", State.SYSTEM_SENDER)!;
        if (lang is "de_DE" or "en_US")
            Assert.StartsWith(lang == "de_DE" ? "Nicht waidgerechte Munition f\u00FCr dieses Tier: Testhirsch (Typisch). Waidgerecht: " : "Wrong ammunition for Test Deer. Permitted: ", inbox);
    }

    [Theory]
    [InlineData("de_DE", "Community-Server Hunter Resurgence\nFortschritt wird auf dem Community-Server gespeichert", "Testhirsch (Sichtungen): Level 2 erreicht", "Testb\u00FCchse: Level 2 erreicht")]
    [InlineData("en_US", State.TOAST_TEXT, "Test Deer Spotting: level 2 reached", "Test Rifle: level 2 reached")]
    // a name with a letter the toast font lacks goes in English: the Turkish rifle's, the Czech deer's
    [InlineData("tr_TR", "Hunter Resurgence topluluk sunucusu\nOyun ilerlemeniz topluluk sunucusuna kaydedilir", "Test Karaca (tespit etme): 2. seviyeye eri\u015Ftiniz", "Test Rifle: 2. seviyeye eri\u015Ftiniz")]
    [InlineData("cs_CZ", "Komunitn\u00ED server Hunter Resurgence\nPostup se ukl\u00E1d\u00E1 na komunitn\u00EDm serveru", "Test Deer (pozorov\u00E1n\u00ED): dosa\u017Eena \u00FArove\u0148 2", "Test Rifle: dosa\u017Eena \u00FArove\u0148 2")]
    public async Task TheGameHearsTheWelcomeAndTheLevelUpsInTheLaunchLanguage(string lang, string welcome, string species, string weapon)
    {
        using (var con = state.Store.Open(ME))  // a real account starts with a skill per species; this fixture's connect has none
            con.Exec("INSERT INTO skills (account_id, kind, key, xp) VALUES ($a, 'spotting', 1, ?)", Skills.FRESH_XP);
        var session = await Launch(lang);
        (string, string)[] game = [("Authorization", "Bearer " + state.Store.CreateToken(ME)), ("X-Hun-Session", session)];
        async Task<string> Beat(params JsonNode[] events) => Texts(JsonNode.Parse((await server.SendAsync("POST", "gameserver.test", Replay.HEARTBEAT, game,
            Encoding.UTF8.GetBytes(new JsonObject { ["events"] = new JsonArray(events.Select(e => (JsonNode?)e.DeepClone()).ToArray()) }.ToJsonString()))).Body)!["updates"]!.AsArray());
        await server.SendAsync("POST", "gameserver.test", Replay.CONNECT, game, "{}"u8.ToArray());
        await server.SendAsync("POST", "gameserver.test", Replay.CONNECT, game, "{}"u8.ToArray());  // one welcome however often the game connects
        var hit = O("""{"event": 1, "individual": 9, "weapon_id": 5, "ammunition_id": 10, "animal_state": 3}""");
        var first = await Beat([O("""{"event": 7, "individual": 9, "species": 1}"""), .. Enumerable.Repeat(hit, 8), .. Enumerable.Repeat(O("""{"event": 11, "individual": 9}"""), 8)]);
        var all = first + "|" + await Beat();
        Assert.Single(Regex.Matches(all, Regex.Escape(welcome)));
        Assert.Contains(species, all);
        Assert.Contains(weapon, all);
    }

    [Fact]
    public async Task AHuntStartedInGermanStillHearsGermanAfterARestart()
    {
        ActivateAll();
        await Launch("de_DE");
        state = New("notices.db", Missions);  // the restart: a new State on the same database
        var kill = AccountIsolationTests.Harvest(71, 72270);
        (kill[0]["species"], kill[0]["gender"], kill[^1]["extended_species"]) = (1, 0, 1);  // a male Test Deer
        var texts = Texts(Hb(kill)) + Texts(Hb());
        Assert.Contains("Mission Harvest a Test Deer abgeschlossen.", texts);
    }

    [Fact]
    public async Task TheConfirmKillScreenNamesTheBonusInTheLaunchLanguage()
    {
        state.LoadHarvestGmBonuses(Settings.ParseHarvestGmBonus(JsonNode.Parse(
            """{"multiplier": 2, "until": "2099-01-01T00:00:00Z", "name": "Holiday weekend", "names": {"de": "Feiertagswochenende"}}"""), (long)state.Clock()));
        foreach (var (lang, name) in new[] { ("de_DE", "Feiertagswochenende"), ("fr_FR", "Holiday weekend"), ("en_US", "Holiday weekend") })
        {
            await Launch(lang);
            var screen = await server.SendAsync("GET", "game_web.test", "/v1/harvest/screen", [("Authorization", "Bearer " + state.Store.CreateToken(ME))]);
            Assert.Equal(name, (string?)JsonNode.Parse(screen.Body)!["bonus"]!["name"]);
        }
    }

    [Theory]
    [InlineData("""{"xx": "Name"}""")]
    [InlineData("""{"en": "Name"}""")]
    [InlineData("""{"de": " "}""")]
    [InlineData("""{"de": 2}""")]
    [InlineData("""["Name"]""")]
    public void NamesThatAreNotByLanguageRefuseTheSettings(string names) =>
        Assert.Throws<InvalidDataException>(() => Settings.ParseHarvestGmBonus(JsonNode.Parse($$"""{"multiplier": 2, "until": "2099-01-01T00:00:00Z", "names": {{names}}}"""), 0));

    [Fact]
    public void EveryLauncherLanguageHasItsOwnNotices()
    {
        var english = MissionTexts.Notice(null);
        foreach (var language in MissionTexts.Languages)
        {
            var notice = MissionTexts.Notice(language);
            Assert.True(notice.Welcome != english.Welcome && notice.Welcome.Contains("Hunter Resurgence") && notice.Welcome.Count(c => c == '\n') == 1, language);
            Assert.True(notice.LevelUp != english.LevelUp && notice.LevelUp.Contains("{0}") && notice.LevelUp.Contains("{1}"), language);
            Assert.True(notice.Tracking.Contains("{0}") && notice.Spotting.Contains("{0}") && notice.Tracking != notice.Spotting, language);
        }
    }
}
