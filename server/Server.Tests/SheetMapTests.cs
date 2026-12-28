using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The score sheet's answer places the kill: the hits as percent of the reserve's map picture (never world coordinates), and the trophy shot as its display link.</summary>
public class SheetMapTests : StateTestBase
{
    // fictional: reserve 2's map is the 4000 x 4000 square from (-10000, 4000)
    const string BoxedJson = """{"format": 1, "reserves": [{"id": 2, "name": "Test Reserve", "map": [-10000, 4000, -6000, 8000]}]}""";
    static readonly Facts Boxed = Fixtures.FactsNotJudgingAmmo(BoxedJson);
    static readonly Facts Unboxed = Facts.Parse("""{"format": 1, "reserves": [{"id": 2, "name": "Test Reserve"}]}""");

    static JsonNode Hit(string place) => O($$"""
        {"event": 1, "individual": 81, "distance_cms": 8250, "organ1": 17, "organ2": 8388610, "weapon_id": 5, "ammunition_id": 10, "scope_id": 2, "pose": 2, "animal_state": 3{{place}}}
        """);

    /// <summary>A kill of the mule deer (species 1).</summary>
    long Kill(Facts facts, params string[] hits)
    {
        var connect = CONNECT;
        state = new State(Db, Py.DumpBytes(connect), BASE, ICON, APP, LOCALE, TEXTURES, facts: facts);
        state.NoteLaunch(ME, "start=101&reserve=2&oauth_access_token=x"u8.ToArray());
        Hb([O("""{"event": 7, "individual": 81, "species": 1, "gender": 0, "weight_grams": 64350, "texture": 0}"""), .. hits.Select(Hit),
            O("""{"event": 3, "individual": 81, "extended_species": 1, "antlers_seed": 20817, "base_texture": "b.dds", "fur_texture": "", "scale": 0.9, "antlers_score_percentage": 0.25, "trophy_integrity": 91250, "harvest_value": 70250, "wound_time": 4500}""")]);
        return 1;
    }

    [Fact]
    public void TheHitsAreSentAsPercentOfTheMapPictureAndOnesThatCannotBeDrawnAreLeftOut()
    {
        var id = Kill(Boxed,
            """, "player_x": -9000, "player_z": 5000, "x": -8000, "z": 6000""",     // 25/25 to 50/50
            """, "player_x": -9000, "player_z": 5000, "x": -7000, "z": 7000""",     // 25/25 to 75/75
            """, "player_x": -11000, "player_z": 5000, "x": -8000, "z": 6000""",    // the shooter is off the picture
            """, "x": -8000, "z": 6000""",                                           // no place of the shooter
            """, "player_x": -6000, "player_z": 8000, "x": -6000, "z": 4000""");     // the picture's corners: 100/100 to 100/0, the fifth hit keeps its number
        var sheet = state.PublicSheet(ME, id)!;
        Eq("""[2, 5]""", T(sheet["reserve"], sheet["shots"]));  // every hit counts as a shot, three of them can be drawn
        Eq("""
           [{"n": 1, "x": 25, "y": 25, "animalX": 50, "animalY": 50},
            {"n": 2, "x": 25, "y": 25, "animalX": 75, "animalY": 75},
            {"n": 5, "x": 100, "y": 100, "animalX": 100, "animalY": 0}]
           """, sheet["hits"]);
        Assert.DoesNotContain("-9000", sheet.ToJsonString());  // no world coordinate leaves the server
    }

    [Fact]
    public void AKillWithNoHitThatCanBeDrawnHasNoReserveForTheMap()
    {
        var sheet = SheetOf(Boxed, """, "x": -8000, "z": 6000""");
        Assert.Null(sheet["reserve"]);
        Assert.Empty(sheet["hits"]!.AsArray());
    }

    [Fact]
    public void AReserveWhoseMapTheFactsDoNotKnowIsTheSquareRoundItsStartsSoFarHitsAreOffThePicture()
    {
        var sheet = SheetOf(Unboxed, """, "player_x": -9000, "player_z": 5000, "x": -8000, "z": 6000""");
        Assert.Null(sheet["reserve"]);
        Assert.Empty(sheet["hits"]!.AsArray());
    }

    JsonObject SheetOf(Facts facts, params string[] hits)
    {
        var id = Kill(facts, hits);  // sets the state
        return state.PublicSheet(ME, id)!;
    }

    // each shot row has the keys of its labels next to the English texts (the website translates the keys, an older launcher shows the texts); the texture has its name
    [Fact]
    public void AShotRowCarriesTheKeysOfItsLabelsAndTheSheetTheTextureName()
    {
        var sheet = SheetOf(Boxed, """, "x": -8000, "z": 6000""");
        var row = Assert.Single(sheet["shotRows"]!.AsArray())!;
        Eq("""["Idle", "Neck (Right Lung, Shoulder Blade)", "Prone", "None"]""", T(row["state"], row["bodyPart"], row["stance"], row["platform"]));
        Eq("""["animal_state_idle", ["animal_body_part_neck"], ["animal_organ_rightlung", "animal_organ_shoulder_blade"], "pose_prone", "score_none"]""",
           T(row["stateKey"], row["partKeys"], row["organKeys"], row["stanceKey"], row["platformKey"]));
        Eq("""["common", "Common (M)"]""", T(sheet["texture"], sheet["type"]));
    }

    // the shots table has a row for every hit, also one that cannot be drawn; the sponsors are of the weapons and ammunition used, an item once
    [Fact]
    public void EveryHitIsARowOfTheShotsTableAndASponsoredItemIsListedOnce()
    {
        var sheet = SheetOf(Boxed, """, "player_x": -9000, "player_z": 5000, "x": -8000, "z": 6000""", """, "x": -8000, "z": 6000""");
        var rows = sheet["shotRows"]!.AsArray();
        Eq("""[[1, "Test Rifle", "Test Bullet", 82.5, "None"], [2, "Test Rifle", "Test Bullet", 82.5, "None"]]""",
           new JsonArray([.. rows.Select(r => (JsonNode?)new JsonArray(r!["n"]!.DeepClone(), r["weapon"]!.DeepClone(), r["ammo"]!.DeepClone(), r["distanceM"]!.DeepClone(), r["platform"]!.DeepClone()))]));
        Assert.Single(sheet["hits"]!.AsArray());  // one hit can be drawn: the table has a row more than the map
        Eq("""[{"item": 10, "name": "Test Bullet", "image": "testbrand_logo.jpg"}]""", sheet["sponsors"]);
        Eq("""[true, false, 91.25]""", T(sheet["ethical"], sheet["hasScore"], sheet["integrityExact"]));  // this kill has no score
    }

    // a kill shot with ammunition (10) the animal's rule does not permit is disqualified and has no score; one the rule permits is not
    [Theory]
    [InlineData(10, true)]
    [InlineData(99, false)]
    public void AKillShotWithAmmunitionTheRuleDoesNotPermitIsDisqualifiedWithNoScore(int permitted, bool ethical)
    {
        var id = Kill(FactsWithLists(new JsonObject { ["ethical"] = new JsonArray(new JsonArray(), new JsonArray(permitted)) }, BoxedJson), """, "player_x": -9000, "player_z": 5000, "x": -8000, "z": 6000""");
        var sheet = state.PublicSheet(ME, id)!;
        Assert.Equal(ethical, (bool)sheet["ethical"]!);
        Assert.False((bool)sheet["hasScore"]!);  // this fixture has no trophy to score; the restored kill's test has a score
    }

    [Fact]
    public void TheTrophyShotIsTheViewersKeyedLinkAndAKillWithoutOneHasNone()
    {
        var id = Kill(Boxed, """, "player_x": -9000, "player_z": 5000, "x": -8000, "z": 6000""");
        Assert.Null(state.PublicSheet(ME, id)!["photo"]);  // no trophy shot yet
        using (var con = state.Store.Open(ME))
        {
            con.Begin();
            con.Exec("INSERT INTO photos (account_id, hash, photo_type, file, kill_id) VALUES ($a, 1, 2, 'shot.jpg', ?)", id);
            con.Exec("INSERT INTO photos (account_id, hash, photo_type, file, kill_id) VALUES ($a, 2, 14, 'screen.jpg', ?)", id);  // the shots' screenshots are no trophy shot
            con.Commit();
        }
        const string site = "https://web.test";
        var link = (string)state.PublicSheet(ME, id, 7, site)!["photo"]!;
        Assert.Matches(@"\Ahttps://web\.test/photos/" + ME + @"/display-[0-9a-f]{32}\.jpg\z", link);
        Assert.Equal(link, (string)state.PublicSheet(ME, id, 8, site)!["photo"]!);  // the same link for every viewer
        Assert.Null(state.PublicSheet(ME, id)!["photo"]);  // no viewer: no link
        Assert.Equal(link, (string)state.PublicHunt(ME, null, false, 7, site)!["kills"]![0]!["photo"]!);  // the hunt page's link of the same kill
    }
}
