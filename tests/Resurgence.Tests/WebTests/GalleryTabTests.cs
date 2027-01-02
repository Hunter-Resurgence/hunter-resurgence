using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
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
        Assert.Empty(cut.FindAll("input"));  // no switch of any kind on the page
        Assert.Equal(T("Prof.GalleryAll", "30"), cut.Find("section.zip .more").TextContent.Trim());  // all the pictures, not the page's
        Assert.Equal(T("Prof.DownloadGallery"), cut.Find("section.zip button").TextContent);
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
        Assert.Empty(cut.FindAll("section.zip, button.share, button.del"));
    }

    [Fact]
    public void AnEmptyGallerySaysSoAndOffersNoDownload()
    {
        Services.AddSingleton<IProfileService>(sp => new MockProfileService(null, sp.GetRequiredService<IFriendsService>(), sp.GetRequiredService<MockWalletState>()));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));
        Assert.Equal(T("Prof.GalleryEmpty"), cut.Find("p.empty").TextContent);
        Assert.Empty(cut.FindAll("section.zip"));
    }

    [Fact]
    public void AGalleryOfOnePictureCountsItAsOne()
    {
        Profile();
        spy!.Replace[nameof(IProfileService.GalleryAsync)] = _ => Task.FromResult(new Page<Photo>([new(7, "Test Deer", 12.5, "https://example.test/full7.jpg")], 1, 1, 1));
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));
        Assert.Equal(T("Prof.GalleryOne"), cut.Find("section.zip .more").TextContent.Trim());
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

    [Theory]
    [InlineData("Hunter01", true)]
    [InlineData("Hunter02", false)]
    public void TheViewerHasAButtonToTheScoreSheetOfTheHarvestThePictureShows(string handle, bool own)
    {
        var cut = Viewer(handle, own, 0);
        cut.WaitForElement("button.sheet", Wait);
        Assert.Equal(T("Prof.GalleryScoreSheet"), cut.Find(".bar button.sheet").TextContent);

        cut.Find("button.sheet").Click();
        Assert.EndsWith($"/profile/{handle}/score/100000060", Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Null(Modal.Type);
    }

    [Fact]
    public void APictureWhoseHarvestHasNoSheetHasNoScoreSheetButton()
    {
        var cut = Viewer("Hunter01", true, 0, () => spy!.Replace[nameof(IProfileService.SheetAsync)] = _ => Task.FromResult<ScoreSheet?>(null));
        cut.WaitForAssertion(() => Assert.Equal([T("Prof.Share")], cut.FindAll(".bar button").Select(b => b.TextContent.Trim())), Wait);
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

    // the shell's two calls: `receive` takes the file and stays pending until the test answers it, `save` is recorded
    BunitJSModuleInterop Shell(out JSRuntimeInvocationHandler<string> receive)
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        receive = shell.Setup<string>("receive", _ => true);
        shell.SetupVoid("save", _ => true).SetVoidResult();
        return shell;
    }

    // what the real runtime does and bUnit's does not: a call whose token is cancelled ends (as soon as the pending one is there)
    void EndsWhenCancelled(IRenderedComponent<GalleryTab> cut, JSRuntimeInvocationHandler<string> receive)
    {
        cut.WaitForAssertion(() => Assert.Single(receive.Invocations), Wait);
        receive.Invocations.Single().CancellationToken!.Value.Register(() => receive.SetCanceled());
    }

    IRenderedComponent<GalleryTab> Pressed()
    {
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true));
        Click(cut, "section.zip button");
        return cut;
    }

    void Answers(Func<Result<Stream>> zip) => spy!.Replace[nameof(IProfileService.GalleryZipAsync)] = _ => Task.FromResult(zip());

    static async Task<int> BrowserReads(JSRuntimeInvocationHandler<string> receive, int bytes) =>
        await ((DotNetStreamReference)receive.Invocations.Single().Arguments[0]!).Stream.ReadAsync(new byte[bytes], Xunit.TestContext.Current.CancellationToken);

    [Fact]
    public void WhileTheFileIsMadeTheBlockSaysSoAndOffersNoSecondPressThenItNamesTheSavedFile()
    {
        Profile();
        var made = new TaskCompletionSource<Result<Stream>>();
        spy!.Replace[nameof(IProfileService.GalleryZipAsync)] = _ => made.Task;
        var shell = Shell(out var receive);
        receive.SetResult("blob:gallery");

        var cut = Pressed();

        Assert.Equal(T("Prof.GalleryGenerating"), cut.Find(".zip .what").TextContent);
        Assert.Contains(T("Prof.GalleryWait"), cut.Find(".zip .more").TextContent);
        Assert.Matches("^" + T("Prof.GallerySoFar", @"0:0\d") + "$", cut.Find(".zip .act .amount").TextContent);  // how long so far: nothing has arrived
        Assert.Empty(cut.FindAll(".zip button"));

        made.SetResult(Result<Stream>.Success(new MemoryStream()));

        cut.WaitForAssertion(() => Assert.Equal(T("Prof.GallerySaved"), cut.Find(".zip .what").TextContent), Wait);
        Assert.Equal(["blob:gallery", "Hunter01-gallery.zip"], shell.VerifyInvoke("save").Arguments);
        Assert.Equal(["Hunter01-gallery.zip", T("Fmt.Bytes", 0), T("Prof.GalleryInDownloads")], cut.FindAll(".zip .more .name, .zip .more .size, .zip .more .where").Select(e => e.TextContent));
        Assert.Equal(T("Prof.GalleryAgain"), cut.Find(".zip button").TextContent);
        Assert.Equal(24, cut.FindAll("ul.grid > li").Count); // the pictures stay on the page
    }

    [Fact]
    public async Task OnceTheFileArrivesTheBlockShowsHowMuchOfItThereIs()
    {
        Profile();
        Answers(() => Result<Stream>.Success(new MemoryStream(new byte[4 << 20])));
        Shell(out var receive);
        var cut = Pressed();
        cut.WaitForAssertion(() => Assert.Single(receive.Invocations), Wait);

        Assert.Equal(2 << 20, await BrowserReads(receive, 2 << 20));

        cut.WaitForAssertion(() => Assert.Equal(T("Prof.GallerySoFar", T("Fmt.Mb", 2)), cut.Find(".zip .act .amount").TextContent), Wait);
        Assert.Equal(T("Prof.GalleryDownloading"), cut.Find(".zip .what").TextContent);
        Assert.Equal(T("Prof.GalleryWait"), cut.Find(".zip .more").TextContent.Trim());
        receive.SetResult("blob:gallery");
    }

    // a stream that throws would close the website's connection to the page, and the page could say nothing
    [Fact]
    public async Task AFileThatStopsArrivingEndsItsStreamAndSavesNothing()
    {
        Profile();
        Answers(() => Result<Stream>.Success(new Dropped()));
        var shell = Shell(out var receive);
        var cut = Pressed();
        cut.WaitForAssertion(() => Assert.Single(receive.Invocations), Wait);

        Assert.Equal(0, await BrowserReads(receive, 16));
        receive.SetResult("blob:part");

        cut.WaitForAssertion(() => Assert.Equal(T("Board.Retry"), cut.Find(".zip button").TextContent), Wait);
        Assert.Equal(T("Prof.GalleryFailed"), cut.Find(".zip .what").TextContent);
        Assert.Equal(T("Prof.GalleryNotSaved"), cut.Find(".zip .more").TextContent.Trim());
        Assert.Equal(["blob:part", null], shell.VerifyInvoke("save").Arguments);
    }

    [Fact]
    public async Task ASlowFileIsTakenWholeAndOneThatStopsComingIsGivenUp()
    {
        var idle = TimeSpan.FromSeconds(60);
        var clock = new Clock();
        var source = new Slow();
        await using var file = new EndsOnErrorStream(source, idle, clock);
        var buffer = new byte[16];
        for (var i = 0; i < 3; i++)
        {
            var read = file.ReadAsync(buffer, Xunit.TestContext.Current.CancellationToken).AsTask();
            clock.Advance(TimeSpan.FromSeconds(40));
            source.Arrive(buffer.Length);
            Assert.Equal(buffer.Length, await read);
        }
        Assert.Equal((false, 3L * 16, false), (file.Failed, file.Bytes, file.Unread.IsCancellationRequested));  // 2 min in all: only a pause counts

        var stuck = file.ReadAsync(buffer, Xunit.TestContext.Current.CancellationToken).AsTask();
        clock.Advance(idle);
        Assert.Equal(0, await stuck);
        Assert.True(file.Failed);
        clock.Advance(idle);  // nor does anybody read on: the wait for the browser ends as well
        Assert.True(file.Unread.IsCancellationRequested);
    }

    // a page that lost its connection or was closed reads no further, and its answer to `receive` may never come
    [Fact]
    public void ABrowserThatNeitherReadsNorAnswersIsGivenUpAfterAMinute()
    {
        Profile();
        Answers(() => Result<Stream>.Success(new MemoryStream()));
        Shell(out var receive);
        var clock = new Clock();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Clock, clock));
        Click(cut, "section.zip button");
        EndsWhenCancelled(cut, receive);

        clock.Advance(TimeSpan.FromSeconds(60));

        cut.WaitForAssertion(() => Assert.Equal(T("Prof.GalleryFailed"), cut.Find(".zip .what").TextContent), Wait);
        Assert.Equal(T("Board.Retry"), cut.Find(".zip button").TextContent);
    }

    // after a reconnect: the browser's reading failed with the connection, and only asking tells
    [Fact]
    public void ABrowserThatSaysItGaveTheFileUpIsNotWaitedFor()
    {
        Profile();
        Answers(() => Result<Stream>.Success(new MemoryStream()));
        var shell = Shell(out _);
        shell.Setup<string?>("received", _ => true).SetResult("");

        var cut = Pressed();

        cut.WaitForAssertion(() => Assert.Equal(T("Prof.GalleryFailed"), cut.Find(".zip .what").TextContent), Wait);
        Assert.Equal(T("Board.Retry"), cut.Find(".zip button").TextContent);
    }

    // the connection drops after the last read, while the browser builds the file: the stream is closed and the answer lost
    [Theory]
    [InlineData("blob:gallery", "Prof.GallerySaved")]
    [InlineData("", "Prof.GalleryFailed")]
    public async Task AnOutcomeWhoseAnswerWasLostIsAskedForOnceTheStreamIsClosed(string outcome, string title)
    {
        Profile();
        Answers(() => Result<Stream>.Success(new MemoryStream(new byte[16])));
        var shell = Shell(out var receive);
        var asked = shell.Setup<string?>("received", _ => true);  // no answer yet
        var cut = Pressed();
        cut.WaitForAssertion(() => Assert.Single(receive.Invocations), Wait);
        await ReadToTheEndAndClose(receive);

        asked.SetResult(outcome);

        cut.WaitForAssertion(() => Assert.Equal(T(title), cut.Find(".zip .what").TextContent), Wait);
        Assert.Equal(receive.Invocations.Single().Arguments[1], asked.Invocations.First().Arguments[0]);  // this download's outcome, not an earlier one's
        if (outcome == "") Assert.Empty(shell.Invocations["save"]);
        else Assert.Equal([outcome, "Hunter01-gallery.zip"], shell.VerifyInvoke("save").Arguments);
    }

    // the launcher after a language change: the page that was asked is gone and nothing answers, not even with the stream closed and its watch off
    [Fact]
    public async Task APageThatIsGoneAndStaysSilentIsGivenUpAfterAMinute()
    {
        Profile();
        Answers(() => Result<Stream>.Success(new MemoryStream(new byte[16])));
        var shell = Shell(out var receive);
        var asked = shell.Setup<string?>("received", _ => true);
        asked.SetException(new TaskCanceledException());
        var clock = new Clock();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Clock, clock));
        Click(cut, "section.zip button");
        cut.WaitForAssertion(() => Assert.Single(receive.Invocations), Wait);
        await ReadToTheEndAndClose(receive);
        cut.Instance.Dispose();
        await AskedAgain(clock, asked);

        clock.Advance(TimeSpan.FromSeconds(61));

        await Until(() => AlertText is not null);
    }

    // on a slow line a question waits behind the file's bytes and times out, while the file still moves
    [Fact]
    public async Task APlayerWhoLeftTheTabKeepsADownloadThatMovesThoughNoQuestionIsAnswered()
    {
        Profile();
        Answers(() => Result<Stream>.Success(new MemoryStream(new byte[48])));
        var shell = Shell(out var receive);
        var asked = shell.Setup<string?>("received", _ => true);
        asked.SetException(new TaskCanceledException());
        var clock = new Clock();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, true).Add(g => g.Clock, clock));
        Click(cut, "section.zip button");
        cut.WaitForAssertion(() => Assert.Single(receive.Invocations), Wait);
        cut.Instance.Dispose();
        var stream = ((DotNetStreamReference)receive.Invocations.Single().Arguments[0]!).Stream;
        var buffer = new byte[16];

        for (var i = 0; i < 3; i++)  // 2 minutes in all
        {
            Assert.Equal(buffer.Length, await stream.ReadAsync(buffer, Xunit.TestContext.Current.CancellationToken));
            await AskedAgain(clock, asked);
            clock.Advance(TimeSpan.FromSeconds(40));
            await AskedAgain(clock, asked);
        }
        await ReadToTheEndAndClose(receive);
        receive.SetResult("blob:gallery");

        await Until(() => shell.Invocations["save"].Count > 0);
        Assert.Equal(["blob:gallery", "Hunter01-gallery.zip"], shell.VerifyInvoke("save").Arguments);
        Assert.Null(AlertText);
    }

    // two questions more, answered or not, so that the component has looked at the clock and the file since; its waits between them are the test clock's
    // (bUnit fails a call left pending for a second, so no test can wait for them in real time)
    static async Task AskedAgain(Clock clock, JSRuntimeInvocationHandler<string?> asked)
    {
        var before = asked.Invocations.Count;
        await Until(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(500));
            return asked.Invocations.Count > before + 1;
        });
    }

    // a component that is gone renders no more, which is all that bUnit's own waiting looks at
    static async Task Until(Func<bool> done)
    {
        var since = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(since.Elapsed < Wait, "not in time");
            await Task.Delay(20, Xunit.TestContext.Current.CancellationToken);
        }
    }

    // as the framework does with the stream it sends to the browser
    static async Task ReadToTheEndAndClose(JSRuntimeInvocationHandler<string> receive)
    {
        var stream = ((DotNetStreamReference)receive.Invocations.Single().Arguments[0]!).Stream;
        var buffer = new byte[64];
        while (await stream.ReadAsync(buffer, Xunit.TestContext.Current.CancellationToken) > 0) { }
        await stream.DisposeAsync();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]  // someone else's gallery
    public void TheOldDownloadAddressShowsTheGalleryItself(bool own, int blocks)
    {
        Profile();
        var cut = Render<GalleryTab>(p => p.Add(g => g.Handle, "Hunter01").Add(g => g.Own, own).Add(g => g.Sub, "download"));

        Assert.Equal(24, cut.FindAll("ul.grid > li").Count);
        Assert.Equal(blocks, cut.FindAll("section.zip").Count);
    }

    /// <summary>A file of which each read waits until the test lets its bytes arrive.</summary>
    sealed class Slow : MemoryStream
    {
        TaskCompletionSource<int> next = new();
        public void Arrive(int bytes) => next.SetResult(bytes);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            var bytes = await next.Task.WaitAsync(cancel);
            next = new();
            return bytes;
        }
    }

    /// <summary>A clock that moves only when the test moves it.</summary>
    sealed class Clock : TimeProvider
    {
        readonly List<Due> timers = [];
        TimeSpan now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Due(this, () => callback(state));
            timer.Change(dueTime, period);
            lock (timers) timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            now += by;
            Due[] set;
            lock (timers) set = [.. timers];
            foreach (var timer in set) timer.Fire();
        }

        sealed class Due(Clock clock, Action fire) : ITimer
        {
            TimeSpan? at;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                at = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                return true;
            }
            public void Fire()
            {
                if (at is null || at > clock.now) return;
                at = null;
                fire();
            }
            public void Dispose() => at = null;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    /// <summary>A file whose server drops the connection: every read fails.</summary>
    sealed class Dropped : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) => throw new IOException("The response ended prematurely.");
    }

    [Fact]
    public void ABrowserThatCannotTakeTheFileGetsTheErrorAndARetry()
    {
        Profile();
        Shell(out var receive);
        receive.SetException(new JSException("out of memory"));

        var cut = Pressed();

        cut.WaitForAssertion(() => Assert.Equal(T("Prof.GalleryFailed"), cut.Find(".zip .what").TextContent), Wait);
        Assert.Equal(T("Board.Retry"), cut.Find(".zip button").TextContent);
    }

    [Theory]
    [InlineData("Prof.GalleryFailed", "Prof.GalleryFailed", "Prof.GalleryNotSaved")]
    [InlineData("Prof.GalleryBusy", "Prof.GalleryNotReady", "Prof.GalleryBusy")]  // a busy server is no failure
    public void AZipThatIsNotGivenIsSaidInTheBlockNotInAnAlertAndRetryAsksAgain(string error, string title, string line)
    {
        Profile();
        Answers(() => Result<Stream>.Fail(error));

        var cut = Pressed();

        cut.WaitForAssertion(() => Assert.Equal(T(title), cut.Find(".zip .what").TextContent), Wait);
        Assert.Equal(T(line), cut.Find(".zip .more").TextContent.Trim());
        Assert.Null(Modal.Type);
        Click(cut, ".zip button");
        cut.WaitForAssertion(() => Assert.Equal(2, spy!.Calls.Count(c => c.StartsWith(nameof(IProfileService.GalleryZipAsync)))), Wait);
    }

    [Theory]
    [InlineData("Prof.GalleryFailed", "Prof.GalleryFailed", "Prof.GalleryNotSaved")]
    [InlineData("Prof.GalleryBusy", "Prof.GalleryNotReady", "Prof.GalleryBusy")]
    public async Task APlayerWhoLeftTheTabIsToldByAnAlert(string error, string title, string line)
    {
        Profile();
        var made = new TaskCompletionSource<Result<Stream>>();
        spy!.Replace[nameof(IProfileService.GalleryZipAsync)] = _ => made.Task;
        var cut = Pressed();

        await DisposeComponentsAsync();
        made.SetResult(Result<Stream>.Fail(error));

        cut.WaitForState(() => AlertText == $"{T(title)}. {T(line)}", Wait);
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
