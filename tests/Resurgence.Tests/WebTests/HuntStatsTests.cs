using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Components;

namespace Resurgence.Tests.WebTests;

/// <summary>The hunt page's blocks: every section shows with its own empty text, a kill is a block of its facts, and the start is named as the original names it.</summary>
public sealed class HuntStatsTests : UiContext
{
    static readonly DateTime Start = new(2026, 10, 22, 11, 16, 0, DateTimeKind.Utc);

    static Expedition Hunt(string lodge = "Lodge B", bool unknown = false, params Kill[] kills) => new(7, "Reserve A", lodge, Start, Start.AddMinutes(30), [], [], [], [], 0, 1800, [], kills, unknown);

    IRenderedComponent<HuntStats> Show(Expedition hunt) => Render<HuntStats>(p => p.Add(x => x.Hunt, hunt).Add(x => x.Handle, "h"));

    [Fact]
    public void ACollectableAnAchievementAndAnAntlerSectionShowEmptyWithTheirOwnText()
    {
        var text = Show(Hunt() with { CollectableTypes = [] }).Markup;
        Assert.Contains("No collectables collected during this expedition.", text);
        Assert.Contains("No achievements taken during this expedition.", text);
        Assert.Contains("No antler collectables collected during this expedition.", text);
    }

    [Fact]
    public void ACollectableTypeIsARowWithItsTotalAndBestScoreWrittenByItsCategory()
    {
        var hunt = Hunt() with { CollectableTypes = [new("Chanterelle", 2, 25.4, 14.2, "mushroom"), new("Gold Egg", 1, 3, 3, "easter_egg"), new("Fat Skull", 1, 20, 20, "skull"), new("Old Coin", 1, 1, 1, "artifact"), new("Shell", 4, 7.4, 3, ""), new("Empty Egg", 1, 0, 0, "easter_egg")] };
        var rows = Show(hunt).FindAll("table.tbl-c tbody tr").Select(r => r.QuerySelectorAll("td").Skip(1).Select(c => c.TextContent).ToArray()).ToArray();
        Assert.Equal([["Chanterelle", "2", "25g / 0.90oz", "14g / 0.50oz"], ["Empty Egg", "1", "0 points", "--"], ["Fat Skull", "1", "20 points (Rare)", "20"], ["Gold Egg", "1", "3 points", "--"], ["Old Coin", "1", "--", "1y"], ["Shell", "4", "7", "3"]], rows);
    }

    [Fact]
    public void AHuntWithNoCollectableRowsSaysSoAndOneFromAnOlderServerSaysNothing()
    {
        Assert.Contains("No collectables collected during this expedition.", Show(Hunt() with { CollectableTypes = [] }).Markup);
        Assert.DoesNotContain("Collectables", Show(Hunt() with { CollectableTypes = null }).FindAll("h4").Select(h => h.TextContent));
    }

    [Fact]
    public void TheGmOfTheHarvestsIsALineUnderMiscOnlyWhenTheServerSendsIt()
    {
        Assert.Contains("gm$ earned from harvests1,250 gm$", Show(Hunt() with { HarvestGm = 1250 }).Find("table.misc").TextContent.Replace("\n", "").Replace("  ", ""));
        Assert.DoesNotContain("gm$", Show(Hunt()).Find("table.misc").TextContent);
    }

    // the achievements' day is the day of the hunt's end in the viewer's zone, like the header's time
    [Fact]
    public void AnAchievementsDayIsTheDayInTheViewersZone()
    {
        var late = Hunt() with { Start = new(2026, 10, 22, 22, 0, 0, DateTimeKind.Utc), End = new(2026, 10, 22, 23, 30, 0, DateTimeKind.Utc), Achievements = [new Achievement("Walker", "Walk 10 km", new DateOnly(2026, 10, 22))] };
        var cut = Render<HuntStats>(p => p.Add(h => h.Hunt, late).Add(h => h.Handle, "Hunter01").AddCascadingValue("Zone", TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris")));
        Assert.Equal("2026-10-23", cut.Find("table.achievements .date").TextContent);
        Assert.Contains("2026-10-23 01:30 UTC+2", cut.Find(".when").TextContent);
    }

    [Fact]
    public void AnAchievementIsARowWithItsIconTitleDescriptionDateAndValue()
    {
        var hunt = Hunt() with { Achievements = [new Achievement("Walker", "Walk 10 km", new DateOnly(2026, 10, 22), "0/7_90", 10), new Achievement("Plain", "No picture", new DateOnly(2026, 10, 22))] };
        var rows = Show(hunt).FindAll("table.achievements tr");
        Assert.Equal("ach-icon-0/7_90", rows[0].QuerySelector(".asset-slot")!.GetAttribute("aria-label"));
        Assert.Equal(["WalkerWalk 10 km", "2026-10-22", "10"], rows[0].QuerySelectorAll("td").Skip(1).Select(c => c.TextContent));
        Assert.Empty(rows[1].QuerySelectorAll(".asset-slot"));
        Assert.Equal("", rows[1].QuerySelector(".val")!.TextContent);
    }

    [Fact]
    public void AKillIsABlockWithItsScoreLinkingToTheSheetAndItsFactsInTheOriginalsOrder()
    {
        var kill = new Kill(5, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100.5, 86, Start.AddMinutes(20), HarvestValue: 63.5, Shots: 2, WeaponsUsed: ["Rifle A", "Rifle B"]);
        var block = Assert.Single(Show(Hunt(kills: kill)).FindAll("section.kill"));
        Assert.Equal("/profile/h/score/5", block.QuerySelector("header a")!.GetAttribute("href"));
        Assert.Equal("100.5000", block.QuerySelector("header a")!.TextContent);
        Assert.Equal(["Score", "Harvest value", "Weight", "Time of Harvest", "Shots Hit", "Range", "Weapons Used"], block.QuerySelectorAll("dt").Select(e => e.TextContent));
        Assert.Equal(["100.5000", "63.5000", "86.000 kg (189.6 lbs)", "2026-10-22 11:36", "2", "120.00m (393.70ft)", "Rifle A, Rifle B"], block.QuerySelectorAll("dd").Select(e => e.TextContent));
    }

    [Fact]
    public void AKillOfAnOlderServerListsItsLastWeaponAndAKillWithoutASheetHasNoLink()
    {
        var kill = new Kill(5, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100, 85, Start.AddMinutes(20), Sheet: false);
        var block = Assert.Single(Show(Hunt(kills: kill)).FindAll("section.kill"));
        Assert.Equal("Rifle A", block.QuerySelectorAll("dd").Last().TextContent);
        Assert.Empty(block.QuerySelectorAll("header a"));
    }

    [Fact]
    public void ACarcassIsShownAndSaidNotToCount()
    {
        var carcass = new Kill(5, "Elk", "Rifle A", "Ammo Type 1", 0, 0, 250, Start.AddMinutes(20), Carcass: true);
        var page = Show(Hunt(kills: carcass));
        Assert.Contains("Carcass left by wolves: does not count as a harvest.", Assert.Single(page.FindAll("section.kill")).TextContent);
        Assert.Contains("No confirmed kills during this expedition.", page.Markup);
    }

    [Fact]
    public void AKillShowsItsAnimalPictureWhichLinksToTheSheetAndNamesItsCoatAndGenderInTheHead()
    {
        var kill = new Kill(5, "Mule Deer (Typical)", "Rifle A", "Ammo Type 1", 120, 100.5, 86, Start.AddMinutes(20), Define: "mule_deer", Gender: "female", Texture: "albino", ScoreType: "T");
        var block = Assert.Single(Show(Hunt(kills: kill)).FindAll("section.kill"));
        Assert.Equal("Mule Deer (Typical) (Albino) (F)", block.QuerySelector("header .species")!.TextContent);
        Assert.Equal("100.5000 T", block.QuerySelector("header .score")!.TextContent);
        Assert.Equal("animal-mule_deer-female-albino", block.QuerySelector(".pic .asset-slot")!.GetAttribute("aria-label"));
        Assert.Equal("/profile/h/score/5", block.QuerySelector(".pic a")!.GetAttribute("href"));
    }

    [Fact]
    public void TheTaxidermyButtonSitsUnderTheKillsPictureAndAKillWithoutAPictureStillHasIt()
    {
        var offer = new TaxidermyOffer(DateTime.UtcNow.AddHours(40), 10, 2000);
        var with = new Kill(5, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100, 85, Start, offer, Define: "mule_deer", Gender: "male");
        var without = new Kill(6, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100, 85, Start, offer);
        var blocks = Show(Hunt(kills: [with, without])).FindAll("section.kill");
        Assert.Equal(["Taxidermize", "Taxidermize"], blocks.Select(b => b.QuerySelector(".pic .btn span")!.TextContent));
        Assert.NotNull(blocks[0].QuerySelector(".pic .asset-slot"));
        Assert.Null(blocks[1].QuerySelector(".pic .asset-slot"));
    }

    [Fact]
    public void AKillWithNoGenderDrawsNoPictureSlotButKeepsTheTaxidermyButton()  // a picture named animal-<define>--<texture> could never be filled
    {
        var offer = new TaxidermyOffer(DateTime.UtcNow.AddHours(40), 10, 2000);
        var block = Assert.Single(Show(Hunt(kills: new Kill(5, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100, 85, Start, offer, Define: "mule_deer"))).FindAll("section.kill"));
        Assert.Null(block.QuerySelector(".asset-slot"));
        Assert.NotNull(block.QuerySelector(".pic .btn"));
    }

    [Fact]
    public void AKillOfTheUsualCoatNamesNoCoatAndAKillWithoutADefineHasNoPicture()
    {
        var common = new Kill(5, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100, 85, Start, Define: "mule_deer", Gender: "male");
        var unknown = new Kill(6, "#999", "Rifle A", "Ammo Type 1", 120, 100, 85, Start, Sheet: false);
        var blocks = Show(Hunt(kills: [common, unknown])).FindAll("section.kill");
        Assert.Equal("Mule Deer (M)", blocks[0].QuerySelector("header .species")!.TextContent);
        Assert.Empty(blocks[1].QuerySelectorAll(".pic"));
        Assert.Equal("#999", blocks[1].QuerySelector("header .species")!.TextContent);  // an older server sends no gender: no letter
    }

    static Kill Hit(IReadOnlyList<int>? organs, int? species = 26, string gender = "female", string define = "mule_deer") =>
        new(5, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100, 85, Start, Define: define, Gender: gender, SpeciesId: species, Organs: organs);

    [Fact]
    public void AKillDrawsItsOutlineOnTheRightWithOneRedPicturePerOrganOnceAndHidesWhatTheServerLacks()
    {
        var block = Assert.Single(Show(Hunt(kills: Hit([1, 2, 2, 11]))).FindAll("section.kill"));
        Assert.Equal("dl", block.QuerySelector(".organs")!.PreviousElementSibling!.TagName.ToLowerInvariant());  // after the facts: on the right
        var outline = Assert.Single(block.QuerySelectorAll(".organs img.outline"));
        Assert.Equal("/hunters/_organs/26/female.png", outline.GetAttribute("src"));
        Assert.Equal(["/hunters/_organs/26/1.png", "/hunters/_organs/26/2.png", "/hunters/_organs/26/11.png"], block.QuerySelectorAll(".organs img.organ").Select(i => i.GetAttribute("src")));
        Assert.Equal("this.parentNode.hidden=true", outline.GetAttribute("onerror"));  // no outline: nothing, not a broken picture
        Assert.All(block.QuerySelectorAll(".organs img.organ"), i => Assert.Equal("this.hidden=true", i.GetAttribute("onerror")));  // no overlay: skipped
    }

    [Fact]
    public void AKillWithNoOrganDrawsTheOutlineAlone()
    {
        Assert.Empty(Assert.Single(Show(Hunt(kills: Hit([]))).FindAll("section.kill")).QuerySelectorAll(".organs img.organ"));
        var older = Assert.Single(Show(Hunt(kills: Hit(null, 1, "male"))).FindAll("section.kill .organs img"));  // an older server's kill has no list
        Assert.Equal("/hunters/_organs/1/male.png", older.GetAttribute("src"));
    }

    [Fact]
    public void AKillOfSpeciesZeroDrawsItsOutline()
    {
        var outline = Show(Hunt(kills: Hit([1], species: 0, define: "whitetail_deer"))).Find(".organs img.outline");
        Assert.Equal("/hunters/_organs/0/female.png", outline.GetAttribute("src"));
    }

    [Fact]
    public void AKillOfAnOlderServerOrWithNoGenderDrawsNoOutlineAndNoPicture()
    {
        Assert.Empty(Show(Hunt(kills: Hit([1], species: null))).FindAll(".organs"));
        Assert.Empty(Show(Hunt(kills: Hit([1], species: 0, define: ""))).FindAll(".organs"));  // an older server's "no species"
        Assert.Empty(Show(Hunt(kills: Hit([1], gender: ""))).FindAll(".organs"));
    }

    [Fact]
    public void TheLauncherLoadsTheOrganPicturesFromTheServerAndTheWebsiteFromItsOwnHost()
    {
        Services.AddSingleton(new AssetImages(new Dictionary<string, string>(), "https://server.example"));
        var outline = Show(Hunt(kills: Hit([1]))).Find(".organs img.outline");
        Assert.Equal("https://server.example/hunters/_organs/26/female.png", outline.GetAttribute("src"));
    }

    [Fact]
    public void AShedAntlerIsAPictureWithItsSpeciesTypeScoreAndTimeOldestFirst()
    {
        var later = new ShedAntler("Mule Deer", true, 40.5, "mule_deer", Start.AddMinutes(25));
        var earlier = new ShedAntler("Fallow Deer", false, 33.25, "fallow_deer", Start.AddMinutes(5));
        var blocks = Show(Hunt() with { Antlers = [later, earlier] }).FindAll("section.antler");
        Assert.Equal(["animal-fallow_deer-male-common", "animal-mule_deer-male-common"], blocks.Select(b => b.QuerySelector(".pic .asset-slot")!.GetAttribute("aria-label")));
        Assert.Equal(["Fallow Deer", "Single Antler", "33.2500", "2026-10-22 11:21"], blocks[0].QuerySelectorAll("dd").Select(e => e.TextContent));
    }

    // a shed antler with an id opens its sheet from its picture; one without (an older server, a backup that gave none) is a plain picture
    [Fact]
    public void AShedAntlerPictureLinksToItsSheetOnlyWhenItHasAnId()
    {
        var blocks = Show(Hunt() with { Antlers = [new("Mule Deer", true, 40.5, "mule_deer", Start.AddMinutes(25), 9), new("Fallow Deer", false, 33.25, "fallow_deer", Start.AddMinutes(5))] }).FindAll("section.antler");
        Assert.Equal("/profile/h/antler/9", blocks[1].QuerySelector(".pic a")!.GetAttribute("href"));
        Assert.Null(blocks[0].QuerySelector(".pic a"));
    }

    [Theory]
    [InlineData("Lodge B", false, "Reserve A - Lodge B")]
    [InlineData("", false, "Reserve A - Tent")]
    [InlineData("", true, "Reserve A - Unknown")]
    public void ALodgeIsItsNameTentWithoutOneAndUnknownForAPlaceTheServerDoesNotList(string lodge, bool unknown, string header) =>
        Assert.Equal(header, Show(Hunt(lodge, unknown)).Find(".where").TextContent);

    [Fact]
    public void AKillOfAnOlderServerHasNoHarvestValueNorShotsRow()
    {
        var kill = new Kill(5, "Mule Deer", "Rifle A", "Ammo Type 1", 120, 100, 85, Start);
        Assert.Equal(["Score", "Weight", "Time of Harvest", "Range", "Weapons Used"], Show(Hunt(kills: kill)).FindAll("section.kill dt").Select(e => e.TextContent));
    }
}
