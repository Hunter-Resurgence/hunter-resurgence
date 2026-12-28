using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Modals;
using Resurgence.Ui.Pages;

namespace Resurgence.Tests.WebTests;

public sealed class RestoreBackupPageTests : UiContext
{
    sealed class Fixed : IRestoreService
    {
        public RestoreStatus Status = new(null, [], []);
        public ArchiveStatus? Archive;
        public ArchiveFind? Find;

        public Task<RestoreStatus?> StatusAsync() => Task.FromResult<RestoreStatus?>(Status);
        public Task<RestoreResult> UploadAsync(Stream zip, long length, IProgress<long>? progress = null) => Task.FromResult(new RestoreResult("review", ""));
        public readonly List<string> Shots = [];
        public Func<string, string> ShotStatus = _ => "review";
        public async Task<RestoreResult> UploadShotAsync(string name, Stream picture, long length)
        {
            await picture.CopyToAsync(Stream.Null);
            Shots.Add(name);
            return new(ShotStatus(name), "");
        }
        public int Deletes;
        public bool Deleted;
        public Task<bool> DeleteAsync() { Deletes++; return Task.FromResult(Deleted); }
        public Task<ArchiveStatus?> ArchiveStatusAsync() => Task.FromResult(Archive ?? new ArchiveStatus(false, null));
        public Task<ArchiveFind> FindArchivedAsync(string name) => Task.FromResult(Find ?? new ArchiveFind("notfound"));
        public Task<RestoreResult> ClaimArchivedAsync(string oldName, bool useOldName) => Task.FromResult(new RestoreResult("restored", ""));
    }

    const long At = 1_700_000_000;  // 2023-11-14 22:13 UTC

    readonly Fixed service = new();

    public RestoreBackupPageTests() => Services.AddSingleton<IRestoreService>(service);

    /// <summary>A new page over the given server answers (one test may open several).</summary>
    IRenderedComponent<RestoreBackup> Page(RestoreStatus status, ArchiveStatus? archive = null, ArchiveFind? find = null)
    {
        (service.Status, service.Archive, service.Find) = (status, archive, find);
        return Render<RestoreBackup>();
    }

    static RestoreStatus Empty => new(null, [], []);

    /// <summary>The dialog the page opened, drawn the way the shell's modal host draws it.</summary>
    IRenderedComponent<DynamicComponent> OpenedDialog()
    {
        var modal = Services.GetRequiredService<ModalService>();
        return Render<DynamicComponent>(p => p.Add(d => d.Type, modal.Type).Add(d => d.Parameters, modal.Parameters));
    }

    [Fact]
    public void TheDeleteBoxSaysWhatOutlivesTheAccountInTheWordsOfThePrivacyPage()
    {
        var box = Page(Empty).Find("button.btn-danger").ParentElement!;
        var text = Services.GetRequiredService<IStringLocalizer<Strings>>();
        Assert.Contains(text["Data.Delete.Records"].Value, box.TextContent);
        Assert.Contains(text["Data.Delete.Records"].Value, Render<YourData>().Markup);
    }

    [Fact]
    public void DeleteOpensAWarningWhoseDeleteButtonIsDisabledForFifteenSecondsAndDeletesNothingYet()
    {
        var cut = Page(Empty);
        cut.Find("input.tick").Change(true);
        cut.Find("button.btn-danger").Click();

        var warning = OpenedDialog();
        var yes = warning.Find("button.btn-primary");
        Assert.Contains("Your account and everything you did on this server (hunts, trophies, lodges, money, photos) are deleted for good.", warning.Markup);
        Assert.True(yes.HasAttribute("disabled"));
        Assert.Contains("(15)", yes.TextContent);
        yes.Click();
        Assert.Equal(0, service.Deletes);
    }

    [Fact]
    public void CancelOnTheWarningDeletesNothing()
    {
        var cut = Page(Empty);
        cut.Find("input.tick").Change(true);
        cut.Find("button.btn-danger").Click();

        var warning = OpenedDialog();
        Assert.Equal("Cancel", warning.Find("button.btn-inverse").TextContent.Trim());
        warning.Find("button.btn-inverse").Click();

        Assert.Equal(0, service.Deletes);
        Assert.Null(Services.GetRequiredService<ModalService>().Type);
    }

    [Fact]
    public void LeavingThePageWithTheWarningOpenClosesItAndANewDialogsYesDeletesNothing()
    {
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Page(Empty);
        cut.Find("input.tick").Change(true);
        cut.Find("button.btn-danger").Click();
        var warning = (TaskCompletionSource<bool>)modal.Parameters!["Answer"]!;

        cut.Instance.Dispose();  // the router takes the page away; the modal host stays

        Assert.Null(modal.Type);
        Assert.False(warning.Task.Result);
        Assert.Equal(0, service.Deletes);
    }

    [Fact]
    public void LeavingThePageKeepsADialogOpenedSinceTheWarning()
    {
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Page(Empty);
        cut.Find("input.tick").Change(true);
        cut.Find("button.btn-danger").Click();
        var asked = modal.Confirm("another page's question");

        cut.Instance.Dispose();

        Assert.Equal(typeof(AlertDialog), modal.Type);
        Assert.False(asked.IsCompleted);
        Assert.Equal(0, service.Deletes);
    }

    [Fact]
    public void OnlyAYesOnTheWarningCallsTheDelete()
    {
        var cut = Page(Empty);
        cut.Find("input.tick").Change(true);
        cut.Find("button.btn-danger").Click();

        ((TaskCompletionSource<bool>)Services.GetRequiredService<ModalService>().Parameters!["Answer"]!).SetResult(true);

        cut.WaitForAssertion(() => Assert.Equal(1, service.Deletes));
    }

    const string Rabbit = "2026-11-29 1852 - Test Reserve - Test Rabbit (38.0).jpg", Dog = "2026-11-29 2010 - Test Reserve - Test Dog (120.5).jpg";

    static InputFileContent Picture(string name) => InputFileContent.CreateFromText("not read as a picture here", name);

    [Fact]
    public void TheTrophyShotsPanelSendsEachPickedFileOnceTheThumbnailsLeftOutAndListsWhatBecameOfEach()
    {
        service.ShotStatus = name => name switch { Dog => "has_picture", "holiday.jpg" => "invalid", _ => "review" };
        var cut = Page(Empty);
        Assert.Equal("Add your trophy shots", cut.Find(".shots h3").TextContent);
        Assert.Contains("A picture with no kill of yours that fits can still go to your gallery without a score once an operator has looked at it", cut.Find(".shots p").TextContent);  // the gallery option is said
        Assert.Empty(cut.FindAll(".shots button"));  // a website: the player picks the files

        cut.FindComponent<InputFile>().UploadFiles(Picture(Rabbit), Picture(Rabbit.Replace(".jpg", "_croppedthumbnail.jpg")), Picture(Dog), Picture("holiday.jpg"));

        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".shot-results tr").Count));
        Assert.Equal([Rabbit, Dog, "holiday.jpg"], service.Shots);
        Assert.Equal(["Sent for review: it shows once an operator approves it", "That kill already has a picture", "Not a trophy shot picture of the game"], cut.FindAll(".shot-results tr td:nth-child(2)").Select(td => td.TextContent));
        Assert.Equal("1 of 3 pictures sent for review.", cut.Find(".shots .note").TextContent);
    }

    [Fact]
    public void ADaysLimitEndsTheSendingAndTheRestIsNotSent()
    {
        service.ShotStatus = name => name == Dog ? "limit" : "review";
        var cut = Page(Empty);

        cut.FindComponent<InputFile>().UploadFiles(Picture(Dog), Picture(Rabbit));

        cut.WaitForAssertion(() => Assert.Contains("Too many files today", cut.Find(".shot-results").TextContent));
        Assert.Equal([Dog], service.Shots);
        Assert.Single(cut.FindAll(".shot-results tr"));
    }

    [Theory]
    [InlineData("full", "Too many files wait for the operator already")]
    [InlineData("paused", "The server has no room now: try again later")]
    public void AFullWaitingListOrAServerShortOfRoomEndsTheSendingToo(string status, string text)
    {
        service.ShotStatus = name => name == Dog ? status : "review";
        var cut = Page(Empty);

        cut.FindComponent<InputFile>().UploadFiles(Picture(Dog), Picture(Rabbit));

        cut.WaitForAssertion(() => Assert.Contains(text, cut.Find(".shot-results").TextContent));
        Assert.Equal([Dog], service.Shots);
    }

    sealed class Folder(params LocalShotFile[] files) : ILocalShots
    {
        public IReadOnlyList<LocalShotFile> Find() => files;
    }

    [Fact]
    public void WhereTheProgramCanLookItOffersToFindTheShotsAndSendsWhatItFinds()
    {
        Services.AddSingleton<ILocalShots>(new Folder(new(Rabbit, 3, () => new MemoryStream([1, 2, 3])), new(Dog, 3, () => new MemoryStream([1, 2, 3]))));
        var cut = Page(Empty);

        cut.Find(".shots button").Click();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".shot-results tr").Count));
        Assert.Equal([Rabbit, Dog], service.Shots);
    }

    // a full page load by a call that takes a closed page for what it is (#450), not NavigateTo(forceLoad), which the framework logs as an unhandled error
    [Fact]
    public void ADeletedAccountSaysSoAndThenLoadsThePublicSite()
    {
        service.Deleted = true;
        var cut = Page(Empty);
        cut.Find("input.tick").Change(true);
        cut.Find("button.btn-danger").Click();

        ((TaskCompletionSource<bool>)Services.GetRequiredService<ModalService>().Parameters!["Answer"]!).SetResult(true);

        cut.WaitForAssertion(() => Assert.Contains("Your account is closed", cut.Find(".deleted").TextContent));
        Assert.Empty(cut.FindAll("button.btn-danger"));
        // the page is shown from its top: the button that deleted was far down
        cut.WaitForAssertion(() => Assert.Equal([0, 0], Assert.Single(JSInterop.Invocations, i => i.Identifier == "window.scrollTo").Arguments));
        Assert.DoesNotContain(JSInterop.Invocations, i => i.Identifier == "location.assign");
        cut.Find(".deleted button").Click();
        cut.WaitForAssertion(() => Assert.Equal("/feed", Assert.Single(JSInterop.Invocations, i => i.Identifier == "location.assign").Arguments[0]));
    }

    [Fact]
    public async Task InTheLauncherTheOkOfADeletedAccountSignsOutAndGoesToTheSignInScreen()
    {
        Services.GetRequiredService<HostMode>().Launcher = true;
        var sessions = Services.GetRequiredService<ISessionService>();
        service.Deleted = true;
        var cut = Page(Empty);
        cut.Find("input.tick").Change(true);
        cut.Find("button.btn-danger").Click();
        ((TaskCompletionSource<bool>)Services.GetRequiredService<ModalService>().Parameters!["Answer"]!).SetResult(true);

        cut.WaitForElement(".deleted button").Click();

        var nav = Services.GetRequiredService<NavigationManager>();
        cut.WaitForAssertion(() => Assert.EndsWith("/signup/start", nav.Uri));
        Assert.Null(await sessions.CurrentAsync());
        Assert.DoesNotContain(JSInterop.Invocations, i => i.Identifier == "location.assign");
    }

    [Fact]
    public void ANewPlayerLandsOnStepOneAndAPlayerWithAResultOnStepThree()
    {
        var one = Page(Empty);
        Assert.Contains("What do you have?", one.Find(".stage h3").TextContent);
        Assert.Empty(one.FindAll(".now"));
        Assert.Equal(3, one.FindAll("ol.steps li").Count);
        Assert.Single(one.FindAll("button.choice"));  // the archive is off: no "no backup" choice
    }

    [Fact]
    public void AWaitingZipLandsOnStepThreeWithItsCardANextLineAndItsRow()
    {
        var cut = Page(new(null, [new KeptZip(At, "waiting for the operator")], []));
        var now = cut.Find(".now");
        Assert.Equal("wait", now.GetAttribute("data-tone"));
        Assert.Contains("Received: an operator will check it", now.TextContent);
        Assert.Contains("Next:", now.TextContent);
        var row = Assert.Single(cut.FindAll("tbody tr"));
        Assert.Contains("2023-11-14 22:13 UTC", row.TextContent);
        Assert.Contains("Waiting for review", row.TextContent);
        Assert.Contains("Made with our backup tool", row.TextContent);
    }

    [Fact]
    public void AZipFromAnotherToolIsToldApart()
    {
        var cut = Page(new(null, [new KeptZip(At, "waiting for the operator", "other")], []));
        Assert.Contains("a backup from another tool", cut.Find(".now").TextContent);
        Assert.Contains("Made with another tool", cut.Find("tbody tr").TextContent);
    }

    [Fact]
    public void SeveralWaitingZipsAreCounted()
    {
        var cut = Page(new(null, [new KeptZip(At, "waiting for the operator"), new KeptZip(At + 60, "The operator could not approve it: this backup has a user id this server does not accept.")], []));
        Assert.Contains("2", cut.Find(".now .t").TextContent);
        var rows = cut.FindAll("tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Contains("could not approve it", rows[0].TextContent);  // the newest first
    }

    [Fact]
    public void ARestoreShowsItsCardAndARejectIsToldApartFromAnUnreadableZip()
    {
        var ok = Page(new(1001, [], [new RestoreDecision(At, "restored", 1001, "sample", HandleKept: false, "")]));
        Assert.Equal("ok", ok.Find(".now").GetAttribute("data-tone"));
        Assert.Contains("1001", ok.Find(".now").TextContent);
        Assert.Contains("Next:", ok.Find(".now").TextContent);
        Assert.Contains("User id 1001, name sample", ok.Find("tbody tr").TextContent);

        var rejected = Page(new(null, [], [new RestoreDecision(At, "rejected", 7, null, HandleKept: false, "This is not your backup.")]));
        Assert.Equal("bad", rejected.Find(".now").GetAttribute("data-tone"));
        Assert.Contains("Rejected by the operator on 2023-11-14 22:13 UTC", rejected.Find(".now").TextContent);
        Assert.Contains("This is not your backup.", rejected.Find(".now").TextContent);
        Assert.Contains("Next:", rejected.Find(".now").TextContent);
    }

    [Fact]
    public void AnUnreadableZipSaysCouldNotBeReadWithTheServersReasonNotRejectedByTheOperator()
    {
        const string why = "This zip holds a program, not a backup: upload the file the program made (it ends in _PRIVATE.zip)";
        var cut = Page(new(null, [], [new RestoreDecision(At, "refused", null, null, HandleKept: false, why)]));
        Assert.Contains("could not be read", cut.Find(".now").TextContent);
        Assert.Contains(why, cut.Find(".now").TextContent);
        Assert.Contains("Next:", cut.Find(".now").TextContent);
        var row = cut.Find("tbody tr");
        Assert.Contains("Could not be read", row.TextContent);
        Assert.Contains(why, row.TextContent);
        Assert.DoesNotContain("Rejected by the operator", cut.Markup);
    }

    [Fact]
    public void AClaimIsACardAndARow()
    {
        var found = Page(Empty, new ArchiveStatus(true, new("waiting", "SampleHunter", At)));
        Assert.Equal("wait", found.Find(".now").GetAttribute("data-tone"));
        Assert.Contains("SampleHunter", found.Find(".now").TextContent);
        Assert.Contains("Old profile", found.Find("tbody tr").TextContent);
        Assert.Equal("ok", Page(Empty, new ArchiveStatus(true, new("restored", "SampleHunter", At))).Find(".now").GetAttribute("data-tone"));
        Assert.Equal("bad", Page(Empty, new ArchiveStatus(true, new("rejected", "SampleHunter", At))).Find(".now").GetAttribute("data-tone"));
    }

    [Fact]
    public void TheTableListsEveryDecisionAndTheCurrentOneToo()
    {
        var cut = Page(new(null, [new KeptZip(At + 300, "waiting for the operator")],
        [
            new RestoreDecision(At, "rejected", 7, null, false, "No."),
            new RestoreDecision(At + 60, "refused", null, null, false, "Not a backup."),
            new RestoreDecision(At + 120, "restored", 1001, "sample", false, ""),
        ]), new ArchiveStatus(true, new("rejected", "SampleHunter", At + 200)));
        Assert.Equal(5, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public void WithoutRoomThePageSaysWhyInsteadOfOfferingAnotherUpload()
    {
        Assert.Contains("Upload another backup", Page(new(null, [new KeptZip(At, "waiting for the operator")], [])).Markup);
        var full = Page(new(null, [new KeptZip(At, "waiting for the operator")], [], Room: false));
        Assert.DoesNotContain("Upload another backup", full.Markup);
        Assert.Contains("cannot upload another backup now", full.Markup);
    }

    [Fact]
    public void UploadAnotherGoesBackToStepOneAndTheUploadStepHasItsChecks()
    {
        var cut = Page(new(null, [new KeptZip(At, "waiting for the operator")], []));
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Upload another backup").Click();
        Assert.Contains("What do you have?", cut.Find(".stage h3").TextContent);
        cut.Find("button.choice").Click();
        Assert.Equal(3, cut.FindAll(".rules li").Count);
        Assert.Contains("All the rules", cut.Find("details summary").TextContent);
        Assert.NotNull(cut.Find("#zip"));
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Back").Click();
        Assert.Contains("What do you have?", cut.Find(".stage h3").TextContent);
    }

    [Fact]
    public void AFoundOldNameShowsItsCard()
    {
        var found = new ArchiveFind("found", new("SampleHunter", 1234, 40, 12, 3, true, true, false, true));
        var cut = Page(Empty, new ArchiveStatus(true, null), found);
        Assert.Equal(2, cut.FindAll("button.choice").Count);
        cut.FindAll("button.choice")[1].Click();
        cut.Find("#oldname").Input("samplehunter");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Find").Click();
        Assert.Contains("SampleHunter", cut.Markup);
        Assert.Contains("1234", cut.Markup);
    }

    [Fact]
    public void AClaimMovesOnToWhatHappensNext()
    {
        var found = new ArchiveFind("found", new("SampleHunter", 1234, 40, 12, 3, true, true, false, true));
        var cut = Page(Empty, new ArchiveStatus(true, null), found);
        cut.FindAll("button.choice")[1].Click();
        cut.Find("#oldname").Input("samplehunter");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Find").Click();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Claim this profile").Click();
        Assert.Contains("What happens next", cut.Find(".stage h3").TextContent);
    }

    [Fact]
    public void ADisabledArchiveOrAClaimedOneHidesTheClaimChoice()
    {
        Assert.Single(Page(Empty).FindAll("button.choice"));
        var claimed = Page(Empty, new ArchiveStatus(true, new("waiting", "SampleHunter", At)));
        Assert.Empty(claimed.FindAll("button.choice"));  // lands on step 3, where the claim is shown
        claimed.FindAll("button").First(b => b.TextContent.Trim() == "Upload another backup").Click();
        Assert.Single(claimed.FindAll("button.choice"));
    }
}
