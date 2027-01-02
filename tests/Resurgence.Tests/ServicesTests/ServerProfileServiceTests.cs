using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Resurgence.Services;
using Resurgence.Services.Mocks;

namespace Resurgence.Tests.ServicesTests;

public class ServerProfileServiceTests
{
    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    /// <summary>Signed in as "fox": the server spells the handle "Fox".</summary>
    sealed class Fox : ISessionService
    {
        public event Action? Changed { add { } remove { } }
        public Task<Session?> CurrentAsync() => Task.FromResult<Session?>(new Session("fox", 0));
        public string? SignInUrl(string next) => null;
        public Task<Result> SetHandleAsync(string handle) => throw new NotSupportedException();
        public Task SignOutAsync() => throw new NotSupportedException();
        public Task<StartOutcome> StartAsync() => throw new NotSupportedException();
        public Task<bool> LicenseAcceptedAsync() => throw new NotSupportedException();
        public Task AcceptLicenseAsync() => throw new NotSupportedException();
    }

    static ServerProfileService Make(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler) { BaseAddress = new Uri("http://server.test:8080") };
        return new(client, client, new ServerCookie { Value = "abc", Host = "site.test" }, new Fox(), new MockProfileService(), NullLogger<ServerProfileService>.Instance);
    }

    static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task ARealPlayersHeaderIsTheServers()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"handle": "Fox", "hunterscore": 1234, "rank": 2, "membership": "Hunter", "avatar": "https://web.test/media/avatar/256/1000000.png", "background": "exploration_3.png"}"""));
        var p = await Make(fake).ProfileAsync("fox");
        Assert.Equal(("Fox", 1234, 2, true, "Hunter", "avatar-1000000", "exploration_3"), (p!.Handle, p.HunterScore, p.Rank, p.Own, p.Membership, p.Avatar, p.Background));
        Assert.Same(ServerProfileService.Tabs, p.Tabs);
        Assert.Equal("/hunters/fox", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
    }

    [Theory]
    [InlineData(", \"background\": null")]
    [InlineData("")]
    [InlineData(", \"background\": \"\"")]
    public async Task AHeaderWithoutABackgroundHasNone(string member) =>
        Assert.Null((await Make(new Fake(_ => Json(HttpStatusCode.OK, "{\"handle\": \"Fox\", \"hunterscore\": 1, \"rank\": 2" + member + "}"))).ProfileAsync("fox"))!.Background);

    // the live site never shows the mock: a handle the server does not know is no profile, not a fictional hunter
    [Theory]
    [InlineData("Hunter05")]
    [InlineData("Hunter01")]
    public async Task AnUnknownHandleIsNoProfile(string handle) =>
        Assert.Null(await Make(new Fake(_ => Json(HttpStatusCode.NotFound, """{"error": "not found"}"""))).ProfileAsync(handle));

    // PL20: a visitor-typed handle goes into the request path
    [Fact]
    public async Task TheHandleIsEscapedIntoOnePathSegment()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.NotFound, "{}"));
        await Make(fake).ProfileAsync("a/b ?c");
        Assert.EndsWith("/hunters/a%2Fb%20%3Fc", Assert.Single(fake.Seen).RequestUri!.OriginalString);
    }

    // PL21: fix b22a8c9
    [Fact]
    public async Task AnotherPlayersProfileIsNotOwnAndNotOnline()
    {
        var p = await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"handle":"Owl","hunterscore":5,"rank":3}"""))).ProfileAsync("Owl");
        Assert.Equal(("Owl", 5, 3, false, false), (p!.Handle, p.HunterScore, p.Rank, p.Own, p.Online));
    }

    [Fact]
    public async Task TheStatisticsAreTheServersTotals()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """
            {"weapons":[{"weapon":"Rifle","ammo":"Bullet","shots":4,"accuracy":75.0,"kills":1,"killsPerHit":33.3,"longest":null,"weaponId":5,"ammoId":10}],
             "animals":[{"name":"Deer","spotted":3,"tracked":2,"harvested":1}],"collectables":[],"distanceKm":5.0,"huntSeconds":7200}
            """));
        var t = await Make(fake).TotalsAsync("a b");
        Assert.EndsWith("/hunters/a%20b/statistics?collectables=1", Assert.Single(fake.Seen).RequestUri!.OriginalString);
        Assert.Equal(new WeaponStat("Rifle", "Bullet", 4, 75.0, 1, 33.3, null, 5, 10), Assert.Single(t.Weapons));
        Assert.Equal(new SpeciesStat("Deer", 3, 2, 1), Assert.Single(t.Animals));
        Assert.Equal((0, 5.0, 7200), (t.Collectables.Count, t.DistanceKm, t.HuntSeconds));
    }

    [Fact]
    public async Task TheStatisticsCarryThePartOfThisServerWhenTheServerSendsIt()
    {
        var t = await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"weapons":[],"animals":[],"collectables":[],"distanceKm":2005.0,"huntSeconds":3250800,"distanceKmHere":5.0,"huntSecondsHere":10800}"""))).TotalsAsync("fox");
        Assert.Equal((2005.0, 3250800, (double?)5.0, (int?)10800), (t.DistanceKm, t.HuntSeconds, t.DistanceKmHere, t.HuntSecondsHere));
    }

    [Fact]
    public async Task AnOlderServerSendsNoPartAndTheTotalsStand()
    {
        var t = await Make(new Fake(_ => Json(HttpStatusCode.OK, """{"weapons":[],"animals":[],"collectables":[],"distanceKm":5.0,"huntSeconds":7200}"""))).TotalsAsync("fox");
        Assert.Equal((5.0, 7200, (double?)null, (int?)null), (t.DistanceKm, t.HuntSeconds, t.DistanceKmHere, t.HuntSecondsHere));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, """{"handle": "Owl", "hunterscore": 5}""")]  // an answer without the lists
    public async Task AFailedStatisticsAnswerIsAnEmptyTotals(HttpStatusCode code, string body)
    {
        var t = await Make(new Fake(_ => Json(code, body))).TotalsAsync("Owl");
        Assert.Equal((0, 0, 0, 0.0, 0), (t.Weapons.Count, t.Animals.Count, t.Collectables.Count, t.DistanceKm, t.HuntSeconds));
    }

    [Fact]
    public async Task TheHistoryIsThePageOfTheServersHunts()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"page":2,"pages":3,"total":90,"rows":[{"id":12,"start":1700000100,"seconds":3600,"reserve":"Reserve","lodge":"Border Lodge","collectables":2,"kills":1}]}"""));
        var page = await Make(fake).HistoryAsync("a b", 2);
        Assert.EndsWith("/hunters/a%20b/hunts?page=2", Assert.Single(fake.Seen).RequestUri!.PathAndQuery);
        Assert.Equal((2, 3, 90), (page.Number, page.Pages, page.Total));
        Assert.Equal(new HistoryRow(12, new DateTime(2023, 11, 14, 22, 15, 0, DateTimeKind.Utc), 3600, "Reserve", "Border Lodge", 2, 1), Assert.Single(page.Rows));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedHistoryAnswerIsAnEmptyPage(HttpStatusCode code, string body)
    {
        var page = await Make(new Fake(_ => Json(code, body))).HistoryAsync("fox", 1);
        Assert.Equal((0, 1, 1), (page.Rows.Count, page.Number, page.Pages));
    }

    const string Hunt = """
        {"id":12,"reserve":"Reserve","lodge":"Border Lodge","start":1700000100,"end":null,"weapons":[{"weapon":"Rifle","ammo":"Bullet","shots":1,"accuracy":100.0,"kills":1,"killsPerHit":100.0,"longest":82.0}],
         "animals":[{"name":"Deer","spotted":0,"tracked":0,"harvested":1}],"collectables":[],"achievements":[],"distanceKm":4.0,"seconds":3600,"antlers":[],
         "kills":[{"id":5,"species":"Deer","weapon":"Rifle","ammo":"Bullet","distanceM":82.0,"score":120.5,"weightKg":64.35,"when":1700000500,"sheet":false,"harvestValue":70.25,"shots":2,"weaponsUsed":["Rifle","Shotgun"],"define":"mule_deer","gender":"female","texture":"albino","scoreType":"T","speciesId":26,"organs":[1,11]}]}
        """;

    [Fact]
    public async Task AHuntIsTheServersHuntWithItsStatisticsAndKills()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Hunt));
        var service = Make(fake);
        var hunt = await service.ExpeditionAsync("fox", 12);
        Assert.Equal("/hunters/fox/hunts/12", fake.Seen[0].RequestUri!.AbsolutePath);
        Assert.Equal((12L, "Reserve", "Border Lodge", null, 4.0, 3600), (hunt!.Id, hunt.Reserve, hunt.Lodge, hunt.End, hunt.DistanceKm, hunt.Seconds));
        Assert.Equal(new WeaponStat("Rifle", "Bullet", 1, 100.0, 1, 100.0, 82.0), Assert.Single(hunt.Weapons));
        Assert.Equal(new SpeciesStat("Deer", 0, 0, 1), Assert.Single(hunt.Animals));
        var kill = Assert.Single(hunt.Kills);
        Assert.Equal(new Kill(5, "Deer", "Rifle", "Bullet", 82.0, 120.5, 64.35, new DateTime(2023, 11, 14, 22, 21, 40, DateTimeKind.Utc), null, false, 70.25, 2, kill.WeaponsUsed, "mule_deer", "female", "albino", "T", 26, kill.Organs), kill);  // no sheet to open
        Assert.Equal([1, 11], kill.Organs);
        Assert.Equal(["Rifle", "Shotgun"], kill.WeaponsUsed);
        await service.ExpeditionAsync("fox", null);
        Assert.Equal("/hunters/fox/hunts/latest", fake.Seen[1].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task AHuntListsItsPickupsAndTheAchievementsItEarned()
    {
        var service = Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"id":12,"reserve":"Reserve","lodge":"","start":1700000100,"end":1700003700,"weapons":[],"animals":[],"distanceKm":0,"seconds":3600,"kills":[],
             "collectables":[{"name":"Fungus","score":12.5,"ts":1700000500}],"antlers":[{"species":"Deer","double":true,"score":40.25,"define":"mule_deer","ts":1700000500}],"achievements":[{"title":"Walker","description":"Walk 10 km","icon":"0/7_90","value":10}]}
            """)));
        var hunt = await service.ExpeditionAsync("fox", 12);
        Assert.Equal(new Pickup("Fungus", 12.5, new DateTime(2023, 11, 14, 22, 21, 40, DateTimeKind.Utc)), Assert.Single(hunt!.Collectables));
        Assert.Equal(new ShedAntler("Deer", true, 40.25, "mule_deer", new DateTime(2023, 11, 14, 22, 21, 40, DateTimeKind.Utc)), Assert.Single(hunt.Antlers));
        Assert.Equal(new Achievement("Walker", "Walk 10 km", new DateOnly(2023, 11, 14), "0/7_90", 10), Assert.Single(hunt.Achievements));
    }

    [Fact]
    public async Task AShedAntlerOfAHuntKeepsItsSheetId()
    {
        var service = Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"id":12,"reserve":"Reserve","lodge":"","start":1700000100,"end":1700003700,"weapons":[],"animals":[],"distanceKm":0,"seconds":3600,"kills":[],
             "antlers":[{"id":99,"species":"Deer","double":true,"score":40.25,"define":"mule_deer","ts":1700000500}]}
            """)));
        Assert.Equal(99, Assert.Single((await service.ExpeditionAsync("fox", 12))!.Antlers).Id);
    }

    [Fact]
    public async Task AShedAntlersSheetIsItsShortSheetFromTheAntlerRoute()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"id":99,"species":"Deer","double":true,"score":40.25,"define":"mule_deer","ts":1700000500,"expeditionId":12}"""));
        var sheet = await Make(fake).SheetAsync("fox", "antler", 99);
        Assert.Equal("/hunters/fox/antler/99", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal(("shed", "Deer", true, 40.25, "mule_deer", 12L, new DateTime(2023, 11, 14, 22, 21, 40, DateTimeKind.Utc)), (sheet!.Kind, sheet.Species, sheet.Double, sheet.Score, sheet.Define, sheet.ExpeditionId, sheet.When));
        Assert.Empty(sheet.Rows);
    }

    [Fact]
    public async Task AnUnknownShedAntlerIsNoSheet() => Assert.Null(await Make(new Fake(_ => Json(HttpStatusCode.NotFound, """{"error":"not found"}"""))).SheetAsync("fox", "antler", 99));

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AnUnknownOrFailedHuntIsNoHunt(HttpStatusCode code, string body) => Assert.Null(await Make(new Fake(_ => Json(code, body))).ExpeditionAsync("fox", 12));

    [Fact]
    public async Task TheScoreSheetIsTheServersSheet()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """
            {"kind":"score","species":"Deer","facts":[{"label":"B. Tip-to-tip spread","value":20.0}],"rows":[{"label":"F. Main beam length","a":22.0,"b":24.0,"c":2.0}],"abnormal":[{"right":1.5,"left":0.0}],
             "sums":[{"label":"Total","value":195.0}],"weapon":"Rifle","scope":true,"ammo":"Bullet","distanceM":60.0,"state":"Idle","bodyPart":"Body","stance":"Prone","platform":"None","weightKg":130.0,
             "type":"Common (M)","woundTime":6.0,"integrity":100,"shotLocation":"Place (1, 2)","shots":1,"when":1700000500,"expeditionId":12,"score":195.0,"harvestValue":90.0,"carcass":true}
            """));
        var sheet = await Make(fake).SheetAsync("fox", "score", 5);  // the server decides the kind of a kill's sheet
        Assert.Equal("/hunters/fox/score/5", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal(("score", "Deer", 195.0, 12L, 100), (sheet!.Kind, sheet.Species, sheet.Score, sheet.ExpeditionId, sheet.Integrity));
        Assert.True(sheet.Carcass);
        Assert.Equal(new SheetRow("F. Main beam length", 22.0, 24.0, 2.0), Assert.Single(sheet.Rows));
        Assert.Equal((1.5, 0.0), Assert.Single(sheet.Abnormal));
        Assert.Equal(new DateTime(2023, 11, 14, 22, 21, 40, DateTimeKind.Utc), sheet.When);
    }

    // an elk's crown points and a bison row's place on the horn cross the wire; a server that sends none leaves them null
    [Fact]
    public async Task AnElksCrownPointsAndAHornsLocationAreRead()
    {
        var sheet = await Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"kind":"antler","species":"Roosevelt Elk","facts":[],"rows":[],"abnormal":[],"sums":[],
             "worked":{"kind":"score","facts":[],"rows":[{"label":"D-2. Circumference at First Quarter","key":"score_bison_horn_circumference_two","a":1.0,"b":2.0,"c":1.0,"location":9.0059}],
                       "abnormal":[{"right":1.5,"left":0.0}],"sums":[],"crown":[{"right":7.874,"left":8.2677}]},"weapon":"Rifle","scope":true,"ammo":"Bullet","distanceM":60.0,"state":"Idle","bodyPart":"Body","stance":"Prone","platform":"None",
             "weightKg":130.0,"type":"Common (M)","woundTime":6.0,"integrity":100,"shotLocation":"Place (1, 2)","shots":1,"when":1700000500,"expeditionId":12,"score":195.0,"harvestValue":90.0}
            """))).SheetAsync("fox", "score", 5);
        Assert.Equal([(7.874, 8.2677)], sheet!.Crown);
        Assert.Equal(9.0059, Assert.Single(sheet.Rows).Location);
        Assert.Null((await Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"kind":"score","species":"Deer","facts":[],"rows":[],"abnormal":[],"sums":[],"weapon":"","scope":false,"ammo":"","distanceM":0,"state":"","bodyPart":"","stance":"","platform":"","weightKg":0,"type":"","woundTime":0,"integrity":0,
             "shotLocation":"","shots":0,"when":1700000500,"expeditionId":0,"score":0,"harvestValue":0}
            """))).SheetAsync("fox", "score", 5))!.Crown);
    }

    // a moose or bison sheet is an empty antler sheet with the real one in `worked`: the sheet takes the worked one
    [Fact]
    public async Task AWorkedSheetReplacesTheEmptyOneOfAnOlderLauncher()
    {
        var sheet = await Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"kind":"antler","species":"Bison","facts":[],"rows":[],"abnormal":[],"sums":[],
             "worked":{"kind":"horn","facts":[{"label":"A. Greatest Spread (not added to score)","key":"score_bison_greatest_spread","value":47.2441}],
                       "rows":[{"label":"C. Length of Horn","key":"score_bison_length","a":35.4331,"b":36.0236,"c":0.5905}],"abnormal":[],"sums":[{"label":"FINAL SCORE","key":"score_final_score","value":188.5826}]},
             "weapon":"Rifle","scope":true,"ammo":"Bullet","distanceM":60.0,"state":"Idle","bodyPart":"Body","stance":"Prone","platform":"None","weightKg":130.0,"type":"Common (M)","woundTime":6.0,"integrity":100,
             "shotLocation":"Place (1, 2)","shots":1,"when":1700000500,"expeditionId":12,"score":188.5826,"harvestValue":90.0}
            """))).SheetAsync("fox", "score", 5);
        Assert.Equal("horn", sheet!.Kind);
        Assert.Equal("C. Length of Horn", Assert.Single(sheet.Rows).Label);
        Assert.Equal(188.5826, Assert.Single(sheet.Sums).Value);
        Assert.Single(sheet.Facts);
    }

    // the keys of the labels, the rows' numbers and the texture cross the wire next to the English texts; a server that sends none leaves them null
    [Fact]
    public async Task TheSheetsLabelKeysAndTextureAreRead()
    {
        var sheet = await Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"kind":"antler","species":"Deer","facts":[{"label":"B. Tip-to-tip spread","key":"score_deer_b","value":20.0}],"rows":[{"label":"2.1 Length of Typical Tines T-1","key":"tine:1","no":"2.1","a":1.0,"b":2.0,"c":3.0}],"abnormal":[],
             "sums":[{"label":"Column 2","key":"score_column:2","value":195.0}],"weapon":"Rifle","scope":true,"ammo":"Bullet","distanceM":60.0,"state":"Idle","bodyPart":"Body (Heart)","stance":"Prone","platform":"None","weightKg":130.0,
             "type":"Common (M)","texture":"common","gender":"male","woundTime":6.0,"integrity":100,"shotLocation":"Place (1, 2)","shots":1,"when":1700000500,"expeditionId":12,"score":195.0,"harvestValue":90.0,
             "shotRows":[{"n":1,"weapon":"Rifle","scope":"","ammo":"Bullet","distanceM":60.0,"state":"Idle","bodyPart":"Body (Heart)","stance":"Prone","platform":"None",
                          "stateKey":"animal_state_idle","partKeys":["animal_body_part_body"],"organKeys":["animal_organ_heart","animal_organ_spine:3"],"stanceKey":"pose_prone","platformKey":"score_none"}]}
            """))).SheetAsync("fox", "score", 5);
        Assert.Equal(new SheetRow("2.1 Length of Typical Tines T-1", 1.0, 2.0, 3.0, "tine:1", "2.1"), Assert.Single(sheet!.Rows));
        Assert.Equal(new SheetFact("B. Tip-to-tip spread", 20.0, "score_deer_b"), Assert.Single(sheet.Facts));
        Assert.Equal("score_column:2", Assert.Single(sheet.Sums).Key);
        Assert.Equal("common", sheet.Texture);
        var shot = Assert.Single(sheet.ShotRows!);
        Assert.Equal(("animal_state_idle", "pose_prone", "score_none"), (shot.StateKey, shot.StanceKey, shot.PlatformKey));
        Assert.Equal(["animal_body_part_body"], shot.PartKeys);
        Assert.Equal(["animal_organ_heart", "animal_organ_spine:3"], shot.OrganKeys);
    }

    [Fact]
    public async Task TheSheetsHitsAreOnTheReservesMapAndItsPhotoIsTheViewersLink()
    {
        var placed = await Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"kind":"antler","species":"Deer","weapon":"","scope":false,"ammo":"","distanceM":0,"state":"","bodyPart":"","stance":"","platform":"None","weightKg":1,"type":"","woundTime":0,"integrity":1,"shotLocation":"","shots":2,
             "when":1700000500,"expeditionId":12,"score":1,"harvestValue":1,"reserve":2,"hits":[{"n":1,"x":25,"y":30.5,"animalX":50,"animalY":60},{"n":3,"x":26,"y":31,"animalX":51,"animalY":61}],"photo":"https://web.test/photos/8/display-a.jpg"}
            """))).SheetAsync("fox", "score", 5);
        Assert.Equal(2, placed!.Reserve);
        Assert.Equal([new SheetHit(1, 25, 30.5, 50, 60), new SheetHit(3, 26, 31, 51, 61)], placed.Hits);
        Assert.Equal("https://web.test/photos/8/display-a.jpg", placed.Photo);

        var bare = await Make(new Fake(_ => Json(HttpStatusCode.OK, """
            {"kind":"antler","species":"Deer","weapon":"","scope":false,"ammo":"","distanceM":0,"state":"","bodyPart":"","stance":"","platform":"None","weightKg":1,"type":"","woundTime":0,"integrity":1,"shotLocation":"","shots":0,
             "when":1700000500,"expeditionId":12,"score":1,"harvestValue":1,"reserve":null,"hits":[],"photo":null}
            """))).SheetAsync("fox", "score", 5);
        Assert.Equal((null, 0, null), (bare!.Reserve, bare.Hits!.Count, bare.Photo));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AKillWithoutASheetIsNoSheet(HttpStatusCode code, string body) => Assert.Null(await Make(new Fake(_ => Json(code, body))).SheetAsync("fox", "score", 5));

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedOrGarbledAnswerIsNoProfile(HttpStatusCode code, string body) => Assert.Null(await Make(new Fake(_ => Json(code, body))).ProfileAsync("Owl"));

    const string Skills = """{"species":[{"name":"Red Fox","image":"red_fox","spotting":2.5,"tracking":1.007}],"weapons":[{"id":7,"name":"Rifle","variation":"Blue","group":"Rifles","value":3,"finishes":["Camo","Rifle II (Gold)"]},{"name":"Bow","group":null,"value":1.14}]}""";

    [Fact]
    public async Task SpeciesSkillsAreRingsOfLevelAndPercent()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Skills));
        var skill = Assert.Single(await Make(fake).SkillsAsync("fox", "species"));
        Assert.Equal("/hunters/fox/skills", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal(("Red Fox", null, "red_fox"), (skill.Name, skill.Group, skill.Image));
        Assert.Equal([("Spotting", 2, 50), ("Tracking", 1, 0)], skill.Rings.Select(r => (r.Label, r.Level, r.Percent)));
    }

    [Fact]
    public async Task WeaponSkillsAreGroupedWithAShootingRing()
    {
        var skills = await Make(new Fake(_ => Json(HttpStatusCode.OK, Skills))).SkillsAsync("fox", "weapons");
        Assert.Equal([("Rifle", "Blue", "Rifles", 3, 0, 7L), ("Bow", null, null, 1, 14, null)], skills.Select(s => (s.Name, s.Variation, s.Group, s.Rings[0].Level, s.Rings[0].Percent, s.Id)));
        Assert.Equal(["Camo", "Rifle II (Gold)"], skills[0].Finishes);  // one row per weapon type, its other finishes with it
        Assert.Null(skills[1].Finishes);  // a weapon alone
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedSkillsAnswerIsNoSkills(HttpStatusCode code, string body) => Assert.Empty(await Make(new Fake(_ => Json(code, body))).SkillsAsync("fox", "species"));

    [Fact]
    public void TheSkillsTabHasAServerSource() => Assert.Contains("skills", ServerProfileService.Tabs);

    [Fact]
    public async Task TrophiesAreTheServersPageOfTheHandle()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"page":2,"pages":3,"total":50,"rows":[{"name":"Red Fox","date":"2026-09-13","competitionId":null,"competition":null,"image":null},{"name":"Elk Gold","date":"2026-09-14","competitionId":12,"competition":"Test Cup","image":"elk_gold"}]}"""));
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new("pt-BR");
        Page<Trophy> page;
        try { page = await Make(fake).TrophiesAsync("fox", 2); }
        finally { System.Globalization.CultureInfo.CurrentUICulture = before; }
        Assert.Equal("/hunters/fox/trophies?page=2&lang=pt-BR", Assert.Single(fake.Seen).RequestUri!.PathAndQuery);
        Assert.Equal((2, 3, 50), (page.Number, page.Pages, page.Total));
        Assert.Equal(new (string, DateOnly, long?, string?, string?)[] { ("Red Fox", new DateOnly(2026, 9, 13), null, null, null), ("Elk Gold", new DateOnly(2026, 9, 14), 12, "Test Cup", "elk_gold") },
            page.Rows.Select(t => (t.Name, t.Date, t.CompetitionId, t.Competition, t.Image)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedTrophiesAnswerIsAnEmptyPage(HttpStatusCode code, string body)
    {
        var page = await Make(new Fake(_ => Json(code, body))).TrophiesAsync("fox", 1);
        Assert.Equal((0, 1, 1), (page.Rows.Count, page.Number, page.Pages));
    }

    [Fact]
    public void TheTrophiesTabHasAServerSource() => Assert.Contains("trophies", ServerProfileService.Tabs);

    [Fact]
    public async Task PersonalBestsAreTheServersRowsOfTheHandleForTheSeason()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"rows":[{"species":"Red Fox","score":50.5,"range":60.25,"weapon":"Test Rifle","ts":1700000500,"kill":9}]}"""));
        var best = await Make(fake).BestAsync("fox", 3);
        Assert.Equal("/hunters/fox/best?season=3", Assert.Single(fake.Seen).RequestUri!.PathAndQuery);
        Assert.Equal("done", best.Status);
        Assert.Equal(new BestRow("Red Fox", 50.5, 60.25, "Test Rifle", new DateTime(2023, 11, 14, 22, 21, 40, DateTimeKind.Utc), 9), Assert.Single(best.Rows));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, """{"rows":[]}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task NoPersonalBestsOrAFailedAnswerIsEmpty(HttpStatusCode code, string body)
    {
        var best = await Make(new Fake(_ => Json(code, body))).BestAsync("fox", 0);
        Assert.Equal(("empty", 0), (best.Status, best.Rows.Count));
    }

    const string Ranks = """
        {"cap":1000,"ranks":[{"id":1,"category":"animals","name":"Red Fox","value":1500},{"id":2,"category":"animals","name":"Alpine Ibex","value":25},
                             {"id":41,"category":"weapons","name":"Rifles","value":3},{"id":38,"category":"collectables","name":"Mushrooms","value":0}],
         "milestones":[{"category":"animals","title":"Total","steps":[50,250],"value":60},{"category":"animals","title":"Red Fox","steps":[1,25,100],"value":25},
                       {"category":"exploration","title":"Distance","stepTitle":"%d km","stepText":"%d km travelled in total.","steps":[10,42],"value":12}]}
        """;

    [Fact]
    public async Task RankBarsOfAKindAreTheRowsWithTheWholeCountAndTheBarFullAtTheCap()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Ranks));
        var bars = await Make(fake).RanksAsync("fox", "animals");
        Assert.Equal("/hunters/fox/ranks", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal([("Red Fox", 1500L, 1000, 1000, 1L), ("Alpine Ibex", 25L, 25, 1000, 2L)], bars.Select(b => (b.Name, b.Level, b.Done, b.Total, b.Id)));  // the server's order (the tab sorts); the number is the whole count, the bar fills at the cap; the id of the rank's picture
    }

    [Fact]
    public async Task ARankCountAboveIntMaxValueIsShownWhole()
    {
        const string ranks = """{"cap":1000,"ranks":[{"id":1,"category":"animals","name":"Red Fox","value":3000000000}],"milestones":[]}""";
        var bar = Assert.Single(await Make(new Fake(_ => Json(HttpStatusCode.OK, ranks))).RanksAsync("fox", "animals"));
        Assert.Equal((3000000000L, 1000, 1000), (bar.Level, bar.Done, bar.Total));
    }

    [Fact]
    public async Task TheRanksOverviewIsTheScoreAndTheThreeCategories()
    {
        var bars = await Make(new Fake(_ => Json(HttpStatusCode.OK, Ranks))).RanksAsync("fox", "overview");
        Assert.Equal([("Hunter Score", 1028, 4000), ("Animals", 1025, 2000), ("Weapons", 3, 1000), ("Collectables", 0, 1000)], bars.Select(b => (b.Name, b.Done, b.Total)));
    }

    [Fact]
    public async Task MilestonesAreTheStepsReachedOfTheKind()
    {
        var animals = await Make(new Fake(_ => Json(HttpStatusCode.OK, Ranks))).MilestonesAsync("fox", "animals");
        Assert.Equal([("Total", 1, 60), ("Red Fox", 2, 25)], animals.Select(m => (m.Title, m.Done, m.Value)));
        Assert.Equal([1, 25, 100], animals[1].Steps);
        Assert.Equal([("", ""), ("", "")], animals.Select(m => (m.StepTitle, m.StepText)));  // an old server sends no texts
        var distance = Assert.Single(await Make(new Fake(_ => Json(HttpStatusCode.OK, Ranks))).MilestonesAsync("fox", "exploration"));
        Assert.Equal(("%d km", "%d km travelled in total."), (distance.StepTitle, distance.StepText));
        Assert.Equal([("Distance", 1)], (await Make(new Fake(_ => Json(HttpStatusCode.OK, Ranks))).MilestonesAsync("fox", "exploration")).Select(m => (m.Title, m.Done)));
        Assert.Empty(await Make(new Fake(_ => Json(HttpStatusCode.OK, Ranks))).MilestonesAsync("fox", "day-mission"));
    }

    [Fact]
    public void AStepsProgressIsFullWhenReachedTheShareOfTheStepWhenNextAndTheShareOfTheThresholdWhenLater()
    {
        var duration = new Milestone("Duration", 7, [1, 24, 48, 72, 168, 336, 720, 8760, 20000], 1424);
        Assert.Equal((true, 720, 720, 100), duration.Progress(6));
        Assert.Equal((false, 704, 8040, 9), duration.Progress(7));  // 1424 h after 720, towards 8760
        Assert.Equal((false, 1424, 20000, 7), duration.Progress(8));
        Assert.Equal((false, 0, 1, 0), new Milestone("Easy", 0, [1, 25], 0).Progress(0));  // the first step counts from 0
        Assert.Equal((false, 999, 1000, 99), new Milestone("Kills", 0, [1000], 999).Progress(0));  // 99.9% is not 100: only a reached step is full
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, """{"handle": "Owl"}""")]  // an answer without the lists
    public async Task AFailedRanksAnswerIsNoBarsAndNoMilestones(HttpStatusCode code, string body)
    {
        var service = Make(new Fake(_ => Json(code, body)));
        Assert.Empty(await service.RanksAsync("fox", "overview"));
        Assert.Empty(await service.MilestonesAsync("fox", "animals"));
    }

    [Fact]
    public void TheRanksTabHasAServerSource() => Assert.Contains("ranks", ServerProfileService.Tabs);

    const string Dogs = """{"dogs":[{"id":501,"name":"Rex","type":"Test Hound","variation":"Black","level":2,"percent":25,"skills":[{"skill":"LOYALTY_ONE","title":"Loyalty One","type":"loyalty","level":2}],"ribbons":3}]}""";

    [Fact]
    public async Task DogsCarryTheirItemLevelSkillsAndRibbons()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Dogs));
        var dog = Assert.Single(await Make(fake).DogsAsync("fox"));
        Assert.Equal("/hunters/fox/dogs", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal((501, "Rex", "Test Hound", "Black", 2, 25, 3), (dog.Id, dog.Name, dog.Type, dog.Variation, dog.Level, dog.Percent, dog.Ribbons));
        Assert.Equal([("LOYALTY_ONE", "Loyalty One", "loyalty", 2)], dog.Skills.Select(s => (s.Skill, s.Title, s.Type, s.Level)));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedDogsAnswerIsNoDogs(HttpStatusCode code, string body) => Assert.Empty(await Make(new Fake(_ => Json(code, body))).DogsAsync("fox"));

    const string Achievements = """{"categories":[{"name":"Animals","level":1,"done":4,"total":5}],"unlocked":4,"recent":[{"title":"25 Mule Deer","description":"25 Mule Deer harvested.","date":"2023-11-15"}]}""";

    [Fact]
    public async Task TheAchievementSummaryIsTheServers()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, Achievements));
        var summary = await Make(fake).AchievementSummaryAsync("fox");
        Assert.Equal("/hunters/fox/achievements", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal(("Animals", 1L, 4, 5), summary.Categories.Select(c => (c.Name, c.Level, c.Done, c.Total)).Single());
        Assert.Equal(4, summary.Unlocked);
        Assert.Equal(("25 Mule Deer", "25 Mule Deer harvested.", new DateOnly(2023, 11, 15)), summary.Recent.Select(a => (a.Title, a.Description, a.Date)).Single());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedAchievementsAnswerIsAnEmptySummary(HttpStatusCode code, string body)
    {
        var summary = await Make(new Fake(_ => Json(code, body))).AchievementSummaryAsync("fox");
        Assert.Empty(summary.Categories);
        Assert.Empty(summary.Recent);
        Assert.Equal(0, summary.Unlocked);
    }

    [Fact]
    public async Task TheChallengesAreTheServersListWithTheCompletedOnesAndTheirDay()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"rows":[{"id":15,"title":"Assassin","description":"Kill three animals within 5 minutes.","done":true,"date":"2024-05-16"},{"id":17,"title":"Truffle Pig","description":"Find five mushrooms in one hunt.","done":false,"date":null},{"id":25,"title":"Lucky Luke","description":"Kill an albino.","done":true,"date":null}]}"""));
        var rows = await Make(fake).ChallengesAsync("fox");
        Assert.Equal("/hunters/fox/challenges", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal([new Challenge("Assassin", "Kill three animals within 5 minutes.", new DateOnly(2024, 5, 16)), new Challenge("Truffle Pig", "Find five mushrooms in one hunt.", null, false), new Challenge("Lucky Luke", "Kill an albino.")], rows);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedChallengesAnswerIsNoChallenges(HttpStatusCode code, string body) => Assert.Empty(await Make(new Fake(_ => Json(code, body))).ChallengesAsync("fox"));

    [Fact]
    public void TheAchievementsTabHasAServerSource() => Assert.Contains("achievements", ServerProfileService.Tabs);

    [Fact]
    public void TheDogsTabHasAServerSource() => Assert.Contains("dogs", ServerProfileService.Tabs);

    [Fact]
    public async Task FriendsAreTheServersPageOfTheHandle()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"page":2,"pages":3,"total":45,"rows":[{"handle":"Birch","hunterscore":120,"avatar":"https://web.test/media/avatar/256/1000005.png"}]}"""));
        var page = await Make(fake).FriendsAsync("fox", 2);
        Assert.Equal("/hunters/fox/friends", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal("page=2", fake.Seen[0].RequestUri!.Query.TrimStart('?'));
        Assert.Equal((2, 3), (page.Number, page.Pages));
        Assert.Equal(new ProfileFriend("Birch", 120, "avatar-1000005"), Assert.Single(page.Rows));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error": "not found"}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedFriendsAnswerIsNoFriends(HttpStatusCode code, string body) => Assert.Empty((await Make(new Fake(_ => Json(code, body))).FriendsAsync("fox", 1)).Rows);

    [Fact]
    public void TheFriendsTabHasAServerSource() => Assert.Contains("friends", ServerProfileService.Tabs);

    [Fact]
    public async Task TheGalleryIsTheServersPageOfTheHandleWithEachPhotosScoreAndSmallPicture()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"page":2,"pages":3,"total":50,"rows":[{"id":7,"type":2,"animal":"Red Deer","label":"88.5","kill":1107254527,"url":"https://game.test/photos/1/7-2.jpg","thumbnail":"https://game.test/photos/1/7-2-thumb.jpg"},{"id":6,"animal":"","label":"","url":"https://game.test/photos/1/6-3.jpg","thumbnail":"https://game.test/photos/1/6-3.jpg"}]}"""));
        var old = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new("pt-BR");  // the cards of the share links are drawn in the interface's language
        Page<Photo> page;
        try { page = await Make(fake).GalleryAsync("fox", 2); }
        finally { System.Globalization.CultureInfo.CurrentUICulture = old; }
        Assert.Equal("/hunters/fox/gallery", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal("page=2&lang=pt-BR", fake.Seen[0].RequestUri!.Query.TrimStart('?'));
        Assert.Equal((2, 3), (page.Number, page.Pages));
        Assert.Equal([new Photo(7, "Red Deer", 88.5, "https://game.test/photos/1/7-2.jpg", "https://game.test/photos/1/7-2-thumb.jpg", 1107254527),
                      new Photo(6, "", 0, "https://game.test/photos/1/6-3.jpg", "https://game.test/photos/1/6-3.jpg")], page.Rows);
    }

    // the number in an imported picture's file name is not a score (#1475): whatever label a server sends, the photo has none
    [Theory]
    [InlineData("88.5")]
    [InlineData("")]
    public async Task AnImportedPictureHasNoScoreWhateverItsLabelAndKeepsReserveAndDate(string label)
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"page":1,"pages":1,"total":1,"rows":[{"id":8,"type":2,"animal":"Red Deer","label":"__","imported":true,"reserve":"Test Reserve","date":"2026-11-29 21:11","url":"https://game.test/photos/1/8-2.jpg","thumbnail":"https://game.test/photos/1/8-2.jpg"}]}""".Replace("__", label)));
        var photo = Assert.Single((await Make(fake).GalleryAsync("fox", 1)).Rows);
        Assert.Equal(new Photo(8, "Red Deer", 0, "https://game.test/photos/1/8-2.jpg", "https://game.test/photos/1/8-2.jpg", Imported: new ImportedPhoto("Test Reserve", "2026-11-29 21:11")), photo);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error": "not found"}""")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task AFailedGalleryAnswerIsNoPhotos(HttpStatusCode code, string body) => Assert.Empty((await Make(new Fake(_ => Json(code, body))).GalleryAsync("fox", 1)).Rows);

    [Fact]
    public void TheGalleryTabHasAServerSource() => Assert.Contains("gallery", ServerProfileService.Tabs);

    [Fact]
    public async Task APhotoIsDeletedByIdAsThePlayerOfTheCookie()
    {
        var form = "";
        var fake = new Fake(r => { form = r.Content!.ReadAsStringAsync().Result; return Json(HttpStatusCode.OK, """{"status":"deleted"}"""); });
        Assert.True((await Make(fake).DeleteGalleryImageAsync(7)).Ok);
        var request = Assert.Single(fake.Seen);
        Assert.Equal((HttpMethod.Post, "/account/gallery/delete", "abc"), (request.Method, request.RequestUri!.AbsolutePath, request.Headers.GetValues("Cookie").Single().Split('=')[1]));
        Assert.Equal("id=7", form);
        Assert.True(request.Headers.Contains("X-Requested-With"));
        Assert.False((await Make(new Fake(_ => Json(HttpStatusCode.NotFound, """{"status":"invalid"}"""))).DeleteGalleryImageAsync(7)).Ok);
        var unasked = new HttpClient(new Fake(_ => throw new InvalidOperationException("no request"))) { BaseAddress = new Uri("http://server.test") };
        Assert.False((await new ServerProfileService(unasked, unasked, new ServerCookie(), new Fox(), new MockProfileService(), NullLogger<ServerProfileService>.Instance).DeleteGalleryImageAsync(7)).Ok);  // signed out
    }

    [Fact]
    public async Task TheGalleryZipIsTheServersFileOfTheCookiesPlayerAndABusyServerIsSaid()
    {
        var sent = new MemoryStream([1, 2, 3]);
        var fake = new Fake(_ => new(HttpStatusCode.OK) { Content = new StreamContent(sent) });
        using var zip = (await Make(fake).GalleryZipAsync("fox")).Value!;
        Assert.Equal(0, sent.Position);  // nothing of the file is taken into memory before the caller reads it
        var taken = new MemoryStream();
        await zip.CopyToAsync(taken, TestContext.Current.CancellationToken);
        Assert.Equal([1, 2, 3], taken.ToArray());
        Assert.Equal("/account/gallery/zip", Assert.Single(fake.Seen).RequestUri!.AbsolutePath);
        Assert.Equal(Result<Stream>.Fail("Prof.GalleryFailed"), await Make(new Fake(_ => Json(HttpStatusCode.Unauthorized, "{}"))).GalleryZipAsync("fox"));
        var busy = Make(new Fake(_ => Json(HttpStatusCode.TooManyRequests, """{"status":"busy"}""")));
        Assert.Equal(Result<Stream>.Fail("Prof.GalleryBusy"), await busy.GalleryZipAsync("fox"));
        Assert.False(busy.ReadsPaused);  // a busy zip is not the server's read limit
    }

    sealed class Friends(string[] friends, string[] pending) : IFriendsService
    {
        public Task<IReadOnlyList<Friend>> FriendsAsync() => Task.FromResult<IReadOnlyList<Friend>>([.. friends.Select(h => new Friend(h, false))]);
        public Task<IReadOnlyList<Friend>?> SearchAsync(string text) => throw new NotSupportedException();
        public Task<IReadOnlyList<Friend>> RequestsAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> PendingAsync() => Task.FromResult<IReadOnlyList<string>>(pending);
        public Task<Result> SendRequestAsync(string handle) => throw new NotSupportedException();
        public Task<Result> AcceptAsync(string handle) => throw new NotSupportedException();
        public Task<Result> DeclineAsync(string handle) => throw new NotSupportedException();
        public Task<Result> RemoveAsync(string handle) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("Oak", true, false)]
    [InlineData("oak", true, false)]
    [InlineData("Ash", false, true)]
    [InlineData("Elm", false, false)]
    public async Task AHeaderSaysWhetherThePlayerIsAFriendOrHasAsked(string handle, bool friend, bool pending)
    {
        var http = new HttpClient(new Fake(_ => Json(HttpStatusCode.OK, $$"""{"handle": "{{handle}}", "hunterscore": 1, "rank": 2}"""))) { BaseAddress = new Uri("http://server.test") };
        var service = new ServerProfileService(http, http, new ServerCookie { Value = "abc" }, new Fox(), new MockProfileService(), NullLogger<ServerProfileService>.Instance, new Friends(["Oak"], ["Ash"]));
        var p = await service.ProfileAsync(handle);
        Assert.Equal((friend, pending), (p!.Friend, p.RequestPending));
    }
    [Fact]
    public async Task AnOwnHarvestCarriesItsTaxidermyOffer()
    {
        var hunt = await Make(new Fake(_ => Json(HttpStatusCode.OK, Hunt.Replace("\"sheet\":false", "\"sheet\":true,\"taxidermy\":{\"end\":\"2026-11-20T10:00:00Z\",\"ems\":10,\"gms\":2000,\"skull\":true,\"done\":null}")))).ExpeditionAsync("fox", 12);
        Assert.Equal(new TaxidermyOffer(new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc), 10, 2000, true), Assert.Single(hunt!.Kills).Taxidermy);
        Assert.Null(Assert.Single((await Make(new Fake(_ => Json(HttpStatusCode.OK, Hunt))).ExpeditionAsync("fox", 12))!.Kills).Taxidermy);  // not offered: another player's, restored
    }

    [Fact]
    public async Task ATaxidermyIsPostedForTheKillAndAnswersWithTheWallet()
    {
        var body = "";
        var fake = new Fake(r => { body = r.Content!.ReadAsStringAsync().Result; return Json(HttpStatusCode.OK, """{"done":"skull","ems":90,"gms":1000}"""); });
        var result = await Make(fake).TaxidermizeAsync(5, "skull", "ems");
        var request = Assert.Single(fake.Seen);
        Assert.Equal((HttpMethod.Post, "/account/harvests/5/taxidermize", true, "abc"), (request.Method, request.RequestUri!.AbsolutePath, request.Headers.Contains("X-Requested-With"), request.Headers.GetValues("Cookie").Single().Split('=')[1]));
        Assert.Equal("""{"product":"skull","currency":"ems"}""", body);
        Assert.Equal(new TaxidermyDone("skull", 90, 1000), result.Value);
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "gms", "Taxidermy.NotEnoughGms")]
    [InlineData(HttpStatusCode.PaymentRequired, "ems", "Taxidermy.NotEnoughEms")]
    [InlineData(HttpStatusCode.Conflict, "ems", "Taxidermy.Already")]
    [InlineData(HttpStatusCode.Gone, "ems", "Taxidermy.TooLate")]
    [InlineData(HttpStatusCode.NotFound, "ems", "Taxidermy.Failed")]
    [InlineData(HttpStatusCode.BadRequest, "ems", "Taxidermy.Failed")]
    public async Task ARefusedTaxidermyIsToldPlainly(HttpStatusCode code, string currency, string key)
    {
        var r = await Make(new Fake(_ => Json(code, "{}"))).TaxidermizeAsync(5, "taxidermy", currency);
        Assert.Equal((false, key), (r.Ok, r.Error));
    }

    [Fact]
    public async Task ATaxidermyWithoutASessionIsNotSent()
    {
        var unasked = new HttpClient(new Fake(_ => throw new InvalidOperationException("no request"))) { BaseAddress = new Uri("http://server.test") };
        Assert.Equal("Taxidermy.Failed", (await new ServerProfileService(unasked, unasked, new ServerCookie(), new Fox(), new MockProfileService(), NullLogger<ServerProfileService>.Instance)
            .TaxidermizeAsync(5, "taxidermy", "ems")).Error);
    }
}
