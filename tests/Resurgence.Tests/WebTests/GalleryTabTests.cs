using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Components;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

public sealed class GalleryTabTests : UiPageContext
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    ServiceSpy<IProfileService>? spy;

    // the own gallery of the mock's "profile:photos" state: 30 pictures, 24 to a page; the second is another member's trophy shot
    void Profile() => Services.AddSingleton(ServiceSpy<IProfileService>.Wrap(new MockProfileService("profile:photos", new MockFriendsService(), new MockWalletState()), out spy));

    void Answer(bool yes) => Modal.Parameters!.Values.OfType<TaskCompletionSource<bool>>().Single().SetResult(yes);

    [Fact]
    public void YourGalleryShowsAPageOfPicturesWithDownloadShareAndDelete()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        var tiles = cut.FindAll("ul.grid > li");
        Assert.Equal(24, tiles.Count);
        Assert.Equal("/profile/Hunter01/gallery/download", cut.Find("p.dl a").GetAttribute("href"));
        Assert.Equal(23, cut.FindAll("button.share").Count); // the other member's trophy shot is his: nobody shares it but him
        Assert.Equal(23, cut.FindAll("button.del").Count);
        Assert.Empty(tiles[1].QuerySelectorAll("button"));
        Assert.Equal("/profile/Hunter02/score/1107254527", tiles[1].QuerySelector("span a")!.GetAttribute("href"));
        Assert.Equal(T("Prof.GalleryKillBy", "Hunter02"), tiles[1].QuerySelector("small.by")!.TextContent);
        Assert.Equal("/profile/Hunter01/gallery/2", cut.Find("nav.pager a[aria-label]").GetAttribute("href"));
    }

    [Fact]
    public void AnotherPlayersGalleryHasNoDownloadShareOrDelete()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter02"));
        Assert.Equal(24, cut.FindAll("ul.grid > li").Count);
        Assert.Empty(cut.FindAll("p.dl, button.share, button.del"));
    }

    [Fact]
    public void AnEmptyGallerySaysSoAndOffersNoDownload()
    {
        Services.AddSingleton<IProfileService>(sp => new MockProfileService(null, sp.GetRequiredService<IFriendsService>(), sp.GetRequiredService<MockWalletState>()));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));
        Assert.Equal(T("Prof.GalleryEmpty"), cut.Find("p.empty").TextContent);
        Assert.Empty(cut.FindAll("p.dl"));
    }

    [Fact]
    public void ThePictureOpensTheLightboxWithTheCaptionsOfThePage()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        cut.FindAll("ul.grid > li > a")[2].Click();

        Assert.Equal(typeof(VideoModal), Modal.Type);
        Assert.Equal(2, Modal.Parameters!["Index"]);
        Assert.Equal(24, ((List<string>)Modal.Parameters["Titles"]!).Count);
        Assert.Equal("photo-5000002", ((List<string>)Modal.Parameters["Slots"]!)[2]);
        Assert.Empty((List<string>)Modal.Parameters["Urls"]!); // no thumbnails: the slots stand in
    }

    [Fact]
    public void TheLightboxKnowsTheKillOfEachPictureAndItsOwnersHandle()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        cut.FindAll("ul.grid > li > a")[0].Click();

        var kills = (List<(string, long)>)Modal.Parameters!["Kills"]!;
        Assert.Equal(24, kills.Count);
        Assert.Equal(("Hunter01", 0), kills[0]);  // a gallery-only picture: no kill, no card
        Assert.Equal(("Hunter02", 1107254527), kills[1]);  // another member's kill that this player photographed: the card names its hunter
    }

    [Fact]
    public void APictureShowsOnlyTheTimeAndPositionTheServerSent()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        var tiles = cut.FindAll("ul.grid > li");
        Assert.Equal(["2026-12-01 14:03", T("Prof.GalleryPosition", 1238, 5678)], tiles[4].QuerySelectorAll("small.by").Select(s => s.TextContent));
        Assert.Equal(["2026-12-01 14:03"], tiles[0].QuerySelectorAll("small.by").Select(s => s.TextContent));  // no position stored
        Assert.Empty(tiles[2].QuerySelectorAll("small.by"));
    }

    [Fact]
    public void TheViewerLinksTheScoreSheetOfTheHarvestAPictureShows()
    {
        var viewer = Viewer("Hunter01", true, 4);

        var link = viewer.Find(".extra a");
        Assert.Equal("/profile/Hunter01/score/1107254527", link.GetAttribute("href"));
        viewer.FindAll("button.nav.next")[0].Click();  // the next picture shows no harvest
        Assert.Empty(viewer.FindAll(".extra a"));
    }

    [Fact]
    public void TheArrowKeysKeepTheFocusInTheViewerAndAPictureWithNothingToSayHasNoLine()
    {
        var viewer = Viewer("Hunter01", true, 4);
        var focused = JSInterop.Invocations.Count(i => i.Identifier.EndsWith(".focus", StringComparison.Ordinal));

        viewer.Find(".video").KeyDown("ArrowRight");

        Assert.Equal(focused + 1, JSInterop.Invocations.Count(i => i.Identifier.EndsWith(".focus", StringComparison.Ordinal)));
        Assert.Empty(viewer.FindAll("p.extra"));
        Assert.Single(viewer.FindAll("div.extra"));  // its room is kept
    }

    [Fact]
    public void TheSwitchOfThePhotoDetailsIsSavedAndOnlyOnTheOwnGallery()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));
        Assert.False(cut.Find(".share-details input").HasAttribute("checked"));

        cut.Find(".share-details input").Change(true);

        cut.WaitForAssertion(() => Assert.True(cut.Find(".share-details input").HasAttribute("checked")), Wait);
        Assert.Empty(Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter02")).FindAll(".share-details"));
    }

    [Fact]
    public void ASwitchThatCannotBeSavedGoesBackToWhatIsStored()
    {
        Profile();
        var save = new TaskCompletionSource<Result>();
        spy!.Replace[nameof(IProfileService.SetPhotoDetailsAsync)] = _ => save.Task;
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        cut.Find(".share-details input").Change(true);
        Assert.True(cut.Find(".share-details input").HasAttribute("checked"));  // rendered as clicked, so that going back changes the page too
        Assert.True(cut.Find(".share-details input").HasAttribute("disabled"));  // no second click while the first is saved

        cut.InvokeAsync(() => save.SetResult(Result.Fail("Mis.Failed")));

        cut.WaitForAssertion(() => Assert.False(cut.Find(".share-details input").HasAttribute("checked")), Wait);
        Assert.False(cut.Find(".share-details input").HasAttribute("disabled"));
        Assert.NotNull(Modal.Type);
    }

    [Fact]
    public void ASaveThatFailsAfterAPageWasReadShowsWhatThatReadSaid()
    {
        Profile();
        var save = new TaskCompletionSource<Result>();
        spy!.Replace[nameof(IProfileService.SetPhotoDetailsAsync)] = _ => save.Task;
        spy.Replace[nameof(IProfileService.GalleryAsync)] = a => Task.FromResult(new Page<Photo>([new(8, "Test Deer", 0, "https://example.test/full8.jpg", "https://example.test/thumb8.jpg", DetailsShared: true)], (int)a[1]!, 2, 2));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        cut.Find(".share-details input").Change(false);
        cut.Render(p => p.Add(g => g.Sub, "2"));  // the page turned while the save is on its way: the server still says "on"
        cut.InvokeAsync(() => save.SetResult(Result.Fail("Mis.Failed")));

        cut.WaitForAssertion(() => Assert.False(cut.Find(".share-details input").HasAttribute("disabled")), Wait);
        Assert.True(cut.Find(".share-details input").HasAttribute("checked"));
    }

    [Fact]
    public void ASaveWhoseAnswerIsLostShowsWhatTheNextReadSays()
    {
        Profile();
        var stored = false;
        spy!.Replace[nameof(IProfileService.SetPhotoDetailsAsync)] = a => { stored = (bool)a[0]!; return Task.FromResult(Result.Fail("Mis.Failed")); };
        spy.Replace[nameof(IProfileService.GalleryAsync)] = _ => Task.FromResult(new Page<Photo>([new(8, "Test Deer", 0, "https://example.test/full8.jpg", "https://example.test/thumb8.jpg", DetailsShared: stored)], 1, 1, 1));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        cut.Find(".share-details input").Change(true);  // the server stores it, the answer does not arrive

        cut.WaitForAssertion(() => Assert.False(cut.Find(".share-details input").HasAttribute("disabled")), Wait);
        Assert.True(cut.Find(".share-details input").HasAttribute("checked"));
        Assert.NotNull(Modal.Type);
    }

    [Fact]
    public void ALateReplyOfAnOlderPageReadIsDropped()
    {
        Profile();
        Page<Photo> Of(string animal, int page) => new([new(8, animal, 0, "https://example.test/full8.jpg", "https://example.test/thumb8.jpg")], page, 2, 2);
        var second = new TaskCompletionSource<Page<Photo>>();
        spy!.Replace[nameof(IProfileService.GalleryAsync)] = a => (int)a[1]! == 2 ? second.Task : Task.FromResult(Of("Test Deer", 1));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        cut.Render(p => p.Add(g => g.Sub, "2"));
        cut.Render(p => p.Add(g => g.Sub, "1"));  // turned back before page 2 came
        cut.InvokeAsync(() => second.SetResult(Of("Test Fox", 2)));

        Assert.Equal("Test Deer", cut.Find("li > span").TextContent.Trim());
    }

    [Fact]
    public void ShareOpensTheShareDialogWithThePicturesLink()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        cut.FindAll("button.share")[0].Click();

        Assert.Equal(typeof(ShareImageModal), Modal.Type);
        Assert.Equal("https://example.test/gallery/5000000.jpg", Modal.Parameters![nameof(ShareImageModal.Url)]);
        Assert.Equal("https://example.test/gallery/card-5000000.jpg", Modal.Parameters[nameof(ShareImageModal.CardUrl)]);  // a picture with a kill also has its card's link
    }

    // the viewer opened from the tile at `at`, on pictures with addresses; the first also has a kill, so it has a harvest card
    IRenderedComponent<DynamicComponent> Viewer(string handle, bool own, int at, Action? before = null)
    {
        Profile();
        var mock = new MockProfileService("profile:photos", new MockFriendsService(), new MockWalletState());
        spy!.Replace[nameof(IProfileService.GalleryAsync)] = a => mock.GalleryAsync((string)a[0]!, (int)a[1]!)
            .ContinueWith(t => t.Result with { Rows = [.. t.Result.Rows.Select(r => r with { Thumbnail = r.Url, Kill = r.Id == 5000000 ? 100000060 : r.Kill })] });
        before?.Invoke();
        var tab = Render<GalleryTab>(p => p.Add(g => g.Handle, handle).Add(g => g.Own, own));
        tab.WaitForElement("ul.grid > li > a", Wait);
        tab.FindAll("ul.grid > li > a")[at].Click();
        tab.WaitForAssertion(() => Assert.Equal(typeof(VideoModal), Modal.Type), Wait);
        return Render<DynamicComponent>(p => p.Add(c => c.Type, Modal.Type!).Add(c => c.Parameters, Modal.Parameters!));
    }

    [Fact]
    public void TheViewerSharesTheOwnPictureBetweenInfoAndDownloadWithItsCardLink()
    {
        var cut = Viewer("Hunter01", true, 0);
        cut.WaitForElement("button[role=switch]", Wait);

        var buttons = cut.FindAll(".bar button");
        Assert.Equal([T("Card.Info"), T("Prof.Share"), T("Card.Download")], buttons.Take(3).Select(b => b.TextContent.Trim()));

        buttons[1].Click();
        cut.WaitForAssertion(() => Assert.Equal(typeof(ShareImageModal), Modal.Type), Wait);
        Assert.Equal("https://example.test/gallery/card-5000000.jpg", Modal.Parameters![nameof(ShareImageModal.CardUrl)]);
    }

    [Fact]
    public void ShareWaitsForTheCardSoThatNoButtonMovesUnderTheClick()
    {
        var sheet = new TaskCompletionSource<ScoreSheet?>();
        var cut = Viewer("Hunter01", true, 0, () => spy!.Replace[nameof(IProfileService.SheetAsync)] = _ => sheet.Task);
        Assert.True(cut.Find(".bar").HasAttribute("inert"));  // the row keeps its room, and takes no click

        cut.InvokeAsync(() => sheet.SetResult(null));  // no sheet: the row has Share alone

        cut.WaitForAssertion(() => Assert.Equal([T("Prof.Share")], cut.FindAll(".bar button").Select(b => b.TextContent.Trim())), Wait);
        Assert.False(cut.Find(".bar").HasAttribute("inert"));
    }

    [Fact]
    public void TheShareDialogPutsTheFocusOnItsCloseButton()
    {
        var cut = Render<ShareImageModal>(p => p.Add(s => s.Url, "https://example.test/gallery/1.jpg"));

        Assert.True(cut.Find(".buttons button").HasAttribute("autofocus"));
    }

    [Fact]
    public void TheViewerSharesAnOwnPictureThatHasNoCard()
    {
        var cut = Viewer("Hunter01", true, 2);

        Assert.Equal([T("Prof.Share")], cut.FindAll(".bar button").Select(b => b.TextContent.Trim()));
    }

    [Theory]
    [InlineData("Hunter01", true, 1)]   // another member's multiplayer harvest in the own gallery
    [InlineData("Hunter02", false, 0)]  // someone else's profile
    public void TheViewerHasNoShareButtonOnAPictureThatIsNotTheReaders(string handle, bool own, int at)
    {
        var cut = Viewer(handle, own, at);
        cut.WaitForElement("button[role=switch]", Wait);

        Assert.DoesNotContain(T("Prof.Share"), cut.FindAll(".bar button").Select(b => b.TextContent.Trim()));
    }

    [Fact]
    public void ShareGivesTheCardLinkThePageHasNowNotTheOneItWasReadWith()
    {
        // the card's settings changed in the lightbox since the page was read: the card's link names its settings, so the old one would show the old card
        Profile();
        var mock = new MockProfileService("profile:photos", new MockFriendsService(), new MockWalletState());
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));
        spy!.Replace[nameof(IProfileService.GalleryAsync)] = a => mock.GalleryAsync((string)a[0]!, (int)a[1]!)
            .ContinueWith(t => t.Result with { Rows = [.. t.Result.Rows.Select(r => r.CardShare is null ? r : r with { CardShare = r.CardShare + "?after-edit" })] });

        cut.FindAll("button.share")[0].Click();

        cut.WaitForAssertion(() => Assert.Equal("https://example.test/gallery/card-5000000.jpg?after-edit", Modal.Parameters![nameof(ShareImageModal.CardUrl)]), Wait);
    }

    [Fact]
    public void DeletingAsksFirstThenRemovesThePictureAndReadsThePageAgain()
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        Click(cut, "button.del");
        Assert.Equal(T("Prof.GalleryDelete"), AlertText);
        Answer(false);

        Click(cut, "button.del");
        Answer(true);

        cut.WaitForAssertion(() => Assert.Contains("DeleteGalleryImageAsync(5000000)", spy!.Calls), Wait);
        cut.WaitForAssertion(() => Assert.DoesNotContain("photo-5000000", cut.Find("ul.grid").InnerHtml), Wait);
        Assert.Equal(24, cut.FindAll("ul.grid > li").Count); // the next picture moved up from page 2
        Assert.Single(spy!.Calls, c => c.StartsWith("DeleteGalleryImageAsync")); // the first answer, No, deleted nothing
    }

    [Fact]
    public void AFailedDeleteOpensAnAlert()
    {
        Profile();
        spy!.Replace[nameof(IProfileService.DeleteGalleryImageAsync)] = _ => Task.FromResult(Result.Fail("x"));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));
        Click(cut, "button.del");
        Answer(true);
        cut.WaitForAssertion(() => Assert.Equal(T("Mis.Failed"), AlertText), Wait);
    }

    [Fact]
    public void DeletingTheLastPictureOfALaterPageGoesBackToThePageBefore()
    {
        Profile();
        // page 2 holds the last six pictures: delete them one by one
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Sub, "2"));
        Assert.Equal(6, cut.FindAll("ul.grid > li").Count);
        for (var left = 5; left >= 1; left--)
        {
            Click(cut, "button.del");
            Answer(true);
            cut.WaitForAssertion(() => Assert.Equal(left, cut.FindAll("ul.grid > li").Count), Wait);
        }
        Assert.DoesNotContain("/gallery", Nav.Uri); // still here: nobody sent the page anywhere

        Click(cut, "button.del");
        Answer(true);

        // the service answers page 2 with the last page it has: the one before
        cut.WaitForAssertion(() => Assert.EndsWith("/profile/Hunter01/gallery/1", Nav.Uri), Wait);
    }

    [Fact]
    public void TheDownloadTabCountsUpThenOffersTheFile()
    {
        Profile();
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.Setup<string>("receive", _ => true).SetResult("blob:gallery");
        shell.SetupVoid("save", _ => true).SetVoidResult();

        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Sub, "download"));

        Assert.Contains(T("Prof.GalleryGenerating"), cut.Find("div.empty p").TextContent);
        Assert.Equal(T("Prof.GalleryKeepOpen"), cut.Find("p.small").TextContent);
        cut.WaitForAssertion(() => Assert.Equal(T("Prof.GalleryReady"), cut.Find("div.empty p").TextContent), Wait);

        Click(cut, "div.empty button");

        cut.WaitForAssertion(() => Assert.Equal(["blob:gallery", "Hunter01-gallery.zip"], shell.VerifyInvoke("save").Arguments), Wait);
        Assert.Contains("GalleryZipAsync(Hunter01)", spy!.Calls);
    }

    [Fact]
    public void WhileTheFileIsMadeThePageSaysSoAndASecondPressAsksNothing()
    {
        Profile();
        var made = new TaskCompletionSource<Result<Stream>>();
        spy!.Replace[nameof(IProfileService.GalleryZipAsync)] = _ => made.Task;
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Sub, "download"));
        cut.WaitForElement("div.empty button", Wait);

        Click(cut, "div.empty button");
        cut.WaitForAssertion(() => Assert.True(cut.Find("div.empty button").HasAttribute("disabled")), Wait);
        Assert.Equal(T("Prof.GalleryGenerating"), cut.Find("div.empty p").TextContent);
        Assert.Equal(T("Prof.GalleryKeepOpen"), cut.Find("p.small").TextContent);
        Click(cut, "div.empty button");  // a press that was on its way before the button was locked
        made.SetResult(Result<Stream>.Fail("Mis.Failed"));

        cut.WaitForAssertion(() => Assert.False(cut.Find("div.empty button").HasAttribute("disabled")), Wait);
        Assert.Equal(T("Mis.Failed"), AlertText);
        Assert.Equal(T("Prof.GalleryReady"), cut.Find("div.empty p").TextContent);
        Assert.Single(spy.Calls, c => c.StartsWith(nameof(IProfileService.GalleryZipAsync)));
    }

    // a stream that throws would close the website's connection to the page, and the page could say nothing
    [Fact]
    public async Task AFileThatStopsArrivingEndsItsStreamAndSavesNothing()
    {
        Profile();
        spy!.Replace[nameof(IProfileService.GalleryZipAsync)] = _ => Task.FromResult(Result<Stream>.Success(new Dropped()));
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        var receive = shell.Setup<string>("receive", _ => true);
        shell.SetupVoid("save", _ => true).SetVoidResult();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Sub, "download"));
        cut.WaitForElement("div.empty button", Wait);
        Click(cut, "div.empty button");
        cut.WaitForAssertion(() => Assert.Single(receive.Invocations), Wait);

        var sent = (DotNetStreamReference)receive.Invocations.Single().Arguments[0]!;
        Assert.Equal(0, await sent.Stream.ReadAsync(new byte[16], Xunit.TestContext.Current.CancellationToken));
        receive.SetResult("blob:part");

        cut.WaitForAssertion(() => Assert.Equal(["blob:part", null], shell.VerifyInvoke("save").Arguments), Wait);
        Assert.Equal(T("Mis.Failed"), AlertText);
    }

    /// <summary>A file whose server drops the connection: every read fails.</summary>
    sealed class Dropped : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) => throw new IOException("The response ended prematurely.");
    }

    [Fact]
    public void ABrowserThatCannotTakeTheFileGetsTheErrorAndTheButtonAgain()
    {
        Profile();
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.Setup<string>("receive", _ => true).SetException(new JSException("out of memory"));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Sub, "download"));
        cut.WaitForElement("div.empty button", Wait);
        Click(cut, "div.empty button");
        cut.WaitForAssertion(() => Assert.Equal(T("Mis.Failed"), AlertText), Wait);
        cut.WaitForAssertion(() => Assert.False(cut.Find("div.empty button").HasAttribute("disabled")), Wait);
    }

    [Theory]
    [InlineData("Mis.Failed")]
    [InlineData("Prof.GalleryBusy")]
    public void AZipThatFailsOpensItsAlertAndSavesNothing(string error)
    {
        Profile();
        spy!.Replace[nameof(IProfileService.GalleryZipAsync)] = _ => Task.FromResult(Result<Stream>.Fail(error));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Sub, "download"));
        cut.WaitForElement("div.empty button", Wait);
        Click(cut, "div.empty button");
        cut.WaitForAssertion(() => Assert.Equal(T(error), AlertText), Wait);
    }

    [Fact]
    public void SomeoneElsesDownloadAddressGoesBackToTheGallery()
    {
        Profile();
        Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter02").Add(g => g.Sub, "download"));
        Assert.EndsWith("/profile/Hunter02/gallery", Nav.Uri);
    }

    [Fact]
    public void AnImportedPictureShowsTheAnimalAloneAndLinksNoKill()  // its score is 0: the number in its file's name is not one (#1475)
    {
        Profile();
        spy!.Replace[nameof(IProfileService.GalleryAsync)] = _ => Task.FromResult(new Page<Photo>([new(8, "Test Deer", 0, "https://example.test/full8.jpg", "https://example.test/thumb8.jpg", Imported: new ImportedPhoto("Test Reserve", "2026-11-29 21:11"))], 1, 1));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        Assert.Equal("Test Deer", cut.Find("li > span").TextContent.Trim());
        Assert.Empty(cut.FindAll("li > span a"));  // no kill sheet to link
        Assert.Equal("Test Deer (Test Reserve, 2026-11-29 21:11)", cut.Find("li > a").GetAttribute("title"));  // the reserve and the date stay in the title
        cut.Find("li > a").Click();
        Assert.Equal(["Test Deer"], (List<string>)Modal.Parameters!["Titles"]!);
    }

    [Fact]
    public void PicturesWithThumbnailsAreDrawnFromThem()
    {
        Profile();
        spy!.Replace[nameof(IProfileService.GalleryAsync)] = _ => Task.FromResult(new Page<Photo>([new(7, "Test Deer", 12.5, "https://example.test/full7.jpg", "https://example.test/thumb7.jpg")], 1, 1));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));

        Assert.Equal("https://example.test/thumb7.jpg", cut.Find("li img").GetAttribute("src"));
        cut.Find("li > a").Click();
        Assert.Equal(["https://example.test/full7.jpg"], (List<string>)Modal.Parameters!["Urls"]!);
    }
}
