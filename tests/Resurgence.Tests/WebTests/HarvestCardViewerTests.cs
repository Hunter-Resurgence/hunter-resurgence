using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui;
using Resurgence.Ui.Components;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

/// <summary>The harvest card of the picture viewer (#1961, docs/website.md#harvest-card): its lines, the Info switch, the editor and the download.</summary>
public sealed class HarvestCardViewerTests : UiPageContext
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    // the mock's typical sheet answers any other id: Rifle A with Ammo Type 1, 60 m, 130 kg, Place A (1000, 2000), three hits (heart, lungs, shoulder blade), a male
    const long Kill = 100000060;
    const string Link = "https://example.test/gallery/5000000.jpg";

    static MockProfileService Mock() => new(null, new MockFriendsService(), new MockWalletState());

    IStringLocalizer<Strings> Texts => Services.GetRequiredService<IStringLocalizer<Strings>>();

    // every field, in the corner, as the default was before #1994 (what most of these tests were written for)
    static HarvestCardSettings All => HarvestCardSettings.Default with { Fields = [.. HarvestCardSettings.FieldKeys], Place = "free", X = 0, Y = 1, Layout = "column", Size = 0.0195, Pad = 0.8 };

    [Fact]
    public async Task TheCardNamesTheOrgansHitAndNeverTheBodyPartInTheViewersUnits()
    {
        var sheet = (await Mock().SheetAsync("Hunter01", "score", Kill))!;
        var metric = HarvestCardLines.Lines(Texts, sheet, "Hunter02", All, imperial: false, zone: null, dateFormat: "dd/MM/yyyy").ToDictionary(l => l.Key, l => l.Value);
        var organs = new[] { "heart", "leftlung", "rightlung", "shoulder_blade" }.Select(o => T("Sheet.animal_organ_" + o));

        Assert.Equal(string.Join(", ", organs), metric["organs"]);
        Assert.DoesNotContain(metric.Values, v => v.Contains(sheet.BodyPart) || v.Contains(T("Sheet.animal_body_part_body")));
        Assert.Equal(Texts.Term(sheet.Species) + " (M)", metric["species"]);
        Assert.Equal(("195.0000", "Rifle A / Ammo Type 1", "60.0 m", "130.0 kg"), (metric["score"], metric["weapon"], metric["distance"], metric["weight"]));
        Assert.Equal(("Hunter02", "Place A", "02/10/2026"), (metric["shooter"], metric["reserve"], metric["date"]));  // the kill's hunter, the reserve without its coordinates, the day in the viewer's format

        var imperial = HarvestCardLines.Lines(Texts, sheet, "Hunter02", All, imperial: true, zone: null, dateFormat: null).ToDictionary(l => l.Key, l => l.Value);
        Assert.Equal(("65.6 yd", "286.6 lbs", "2026-10-02"), (imperial["distance"], imperial["weight"], imperial["date"]));
    }

    [Fact]
    public async Task TheCardKeepsTheOrderOfTheFieldsAndLeavesOutWhatTheKillDoesNotHave()
    {
        var sheet = (await Mock().SheetAsync("Hunter01", "score", Kill))!;
        var card = HarvestCardSettings.Default with { Fields = ["date", "organs", "distance", "species"] };
        Assert.Equal(["date", "organs", "distance", "species"], HarvestCardLines.Lines(Texts, sheet, "Hunter01", card, false, null, null).Select(l => l.Key));
        Assert.Equal(["date", "species"], HarvestCardLines.Lines(Texts, sheet with { DistanceM = 0, ShotRows = null }, "Hunter01", card, false, null, null).Select(l => l.Key));
    }

    // the default card shows five fields; these tests read all of them
    void AllFields() => Services.GetRequiredService<IAccountService>().SetHarvestCardAsync(All).GetAwaiter().GetResult();

    IRenderedComponent<ShotCard> Card(string hunter = "Hunter01") =>
        Render<ShotCard>(p => p.Add(c => c.Hunter, hunter).Add(c => c.Kill, Kill).Add(c => c.Url, Link));

    [Fact]
    public async Task TheReserveNamesTheShotsPlaceAsTheScoreSheetDoesWhenTheCardAsks()
    {
        var sheet = (await Mock().SheetAsync("Hunter01", "score", Kill))!;
        string Reserve(HarvestCardSettings card, ScoreSheet of) => HarvestCardLines.Lines(Texts, of, "Hunter01", card, false, null, null).Single(l => l.Key == "reserve").Value;

        Assert.Equal("Place A", Reserve(All, sheet));
        Assert.Equal("Place A", Reserve(All with { ReservePosition = false }, sheet));
        Assert.Equal(sheet.ShotLocation, Reserve(All with { ReservePosition = true }, sheet));
        Assert.Equal("Place A", Reserve(All with { ReservePosition = true }, sheet with { ShotLocation = "Place A (, )" }));
    }

    [Fact]
    public void ThePositionTickNeedsTheReserveAndTheDownloadCarriesThePlace()
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.Mode = JSRuntimeMode.Loose;
        var account = Services.GetRequiredService<IAccountService>();
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        Click(cut, "button[aria-controls=card-editor]");
        Assert.True(cut.Find(".editor .position input").HasAttribute("disabled"));  // the default card has no reserve
        Assert.False(cut.Find(".editor .position input").HasAttribute("checked"));

        Change(cut, ".editor .fields li:has(.position) input", true);  // the reserve joins the card
        cut.WaitForAssertion(() => Assert.False(cut.Find(".editor .position input").HasAttribute("disabled")), Wait);
        Change(cut, ".editor .position input", true);
        cut.WaitForAssertion(() => Assert.True(account.HarvestCardAsync().Result.ReservePosition), Wait);

        Click(cut, ".bar button:nth-of-type(2)");
        var rows = (IEnumerable<CardLine>)shell.Invocations["downloadCard"].Single().Arguments[3]!;
        Assert.Equal("Place A (1000, 2000)", rows.Single(l => l.Key == "reserve").Value);
    }

    [Fact]
    public void TheInfoSwitchIsOffUntilPressedAndTheCardIsReadableAsText()
    {
        AllFields();
        var cut = Card("Hunter02");
        cut.WaitForElement(".bar", Wait);

        var info = cut.Find("button[role=switch]");
        Assert.Equal(("false", T("Card.Info")), (info.GetAttribute("aria-checked"), info.TextContent.Trim()));
        Assert.True(cut.Find("canvas").HasAttribute("hidden"));
        Assert.Empty(cut.FindAll("ul.sr li"));

        Click(cut, "button[role=switch]");

        Assert.Equal("true", cut.Find("button[role=switch]").GetAttribute("aria-checked"));
        Assert.False(cut.Find("canvas").HasAttribute("hidden"));
        var text = cut.FindAll("ul.sr li").Select(li => li.TextContent).ToList();
        Assert.Contains(T("Stat.Weapon") + ": Rifle A / Ammo Type 1", text);
        Assert.Contains(T("Sheet.score_hunter").TrimEnd(':', ' ', '\u00A0') + ": Hunter02", text);

        Click(cut, "button[role=switch]");
        Assert.Equal("false", cut.Find("button[role=switch]").GetAttribute("aria-checked"));
    }

    [Fact]
    public void APictureWhoseKillHasNoScoreSheetHasNoSwitch()
    {
        var spy = ServiceSpy<IProfileService>.Wrap(Mock(), out var calls);
        calls.Replace[nameof(IProfileService.SheetAsync)] = _ => Task.FromResult<ScoreSheet?>(null);
        Services.AddSingleton(spy);
        var cut = Card();
        cut.WaitForAssertion(() => Assert.Contains(calls.Calls, c => c.StartsWith("SheetAsync")), Wait);
        Assert.Empty(cut.FindAll("button, canvas"));
    }

    [Fact]
    public void ThePictureViewerOffersTheCardOnlyOnAPictureWithAKill()
    {
        AllFields();
        // two pictures of a page: the first has no kill (a gallery-only shot), the second is another member's multiplayer kill
        var cut = Render<VideoModal>(p => p.Add(v => v.Title, "").Add(v => v.Titles, ["a", "b"]).Add(v => v.Urls, [Link, Link])
            .Add(v => v.Kills, new List<(string, long)> { ("Hunter01", 0), ("Hunter02", Kill) }));
        Assert.Empty(cut.FindAll(".bar, canvas"));

        Click(cut, "button.next");
        cut.WaitForElement(".bar", Wait);
        Assert.Empty(cut.FindAll("button.sheet"));  // only the gallery asks for it: the sheet page's own picture has none
        cut.Find("button[role=switch]").Click();
        Assert.Contains(T("Sheet.score_hunter").TrimEnd(':', ' ', '\u00A0') + ": Hunter02", cut.FindAll("ul.sr li").Select(li => li.TextContent));  // the kill's owner, not the photographer

        Click(cut, "button.prev");
        Assert.Empty(cut.FindAll(".bar, canvas"));
    }

    [Fact]
    public void ThePageWithNoUrlsOfItsOwnHasNoCard() =>
        Assert.Empty(Render<VideoModal>(p => p.Add(v => v.Title, "").Add(v => v.Titles, ["a"]).Add(v => v.Kills, new List<(string, long)> { ("Hunter01", Kill) })).FindAll(".bar"));

    [Fact]
    public async Task ChangingTheCardShowsAtOnceAndIsSavedAndResetGoesBackToTheDefault()
    {
        var account = Services.GetRequiredService<IAccountService>();
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        Assert.Empty(cut.FindAll(".editor"));

        Click(cut, "button[aria-controls=card-editor]");
        Assert.Equal("true", cut.Find("button[aria-controls=card-editor]").GetAttribute("aria-expanded"));
        Assert.False(cut.Find("canvas").HasAttribute("hidden"));  // editing shows the card whatever the switch says
        Assert.Equal((9, 5), (cut.FindAll(".editor .fields li").Count, cut.FindAll(".editor .fields input[checked]").Count));  // every field listed, the default card shows five

        Change(cut, ".editor select", "top-band");
        cut.WaitForAssertion(() => Assert.Equal("band", account.HarvestCardAsync().Result.Place), Wait);

        Click(cut, ".editor .fields li:first-child button:not(.up)");  // species down: score first
        cut.WaitForAssertion(() => Assert.Equal(["score", "species", "weapon"], account.HarvestCardAsync().Result.Fields.Take(3)), Wait);

        Change(cut, ".editor .fields li:last-child input", true);  // the weight joins the card, last
        cut.WaitForAssertion(() => Assert.Equal("weight", account.HarvestCardAsync().Result.Fields[^1]), Wait);

        Click(cut, ".editor header button");
        cut.WaitForAssertion(() => Assert.Equal((HarvestCardSettings.Default.Fields, "top-band"), (account.HarvestCardAsync().Result.Fields, account.HarvestCardAsync().Result.Preset)), Wait);

        // the next viewer, as on another PC, starts from what is kept
        await account.SetHarvestCardAsync(HarvestCardSettings.Default with { Place = "free", X = 1, Y = 0, Layout = "column" });
        var again = Card();
        again.WaitForElement(".bar", Wait);
        Click(again, "button[aria-controls=card-editor]");
        Assert.Contains(again.FindAll(".editor option"), o => o.GetAttribute("value") == "top-right" && o.HasAttribute("selected"));
    }

    [Fact]
    public void TheFreeSettingsChangeTheCardAreKeptInTheirRangesAndAMovedCardIsSaved()
    {
        AllFields();
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.Mode = JSRuntimeMode.Loose;
        var account = Services.GetRequiredService<IAccountService>();
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        Assert.Empty(cut.FindAll(".handle"));
        Click(cut, "button[aria-controls=card-editor]");
        HarvestCardSettings Saved() => account.HarvestCardAsync().Result;

        Change(cut, ".editor .size input[type=number]", "3.5");  // the text size is edited in percent of the picture's width
        cut.WaitForAssertion(() => Assert.Equal(0.035, Saved().Size), Wait);
        Change(cut, ".editor .size input[type=number]", "");  // no number: the size keeps its value, it is not saved as the smallest
        Assert.Equal(0.035, Saved().Size);
        Change(cut, ".editor .size input[type=number]", "3.6");
        cut.WaitForAssertion(() => Assert.Equal(0.036, Saved().Size), Wait);
        Change(cut, ".editor .size input[type=number]", "3.5");
        cut.WaitForAssertion(() => Assert.Equal(0.035, Saved().Size), Wait);
        Change(cut, ".editor .size input[type=number]", "9");  // past the range: the end of it
        cut.WaitForAssertion(() => Assert.Equal(HarvestCardSettings.SizeMax, Saved().Size), Wait);
        Change(cut, ".editor .size input[type=number]", "0.2");
        cut.WaitForAssertion(() => Assert.Equal(HarvestCardSettings.SizeMin, Saved().Size), Wait);

        Change(cut, ".editor select.layout", "line");
        cut.WaitForAssertion(() => Assert.Equal("line", Saved().Layout), Wait);

        Change(cut, ".editor .pills.labels label:nth-of-type(1) input", false);  // the first field with a label is the score: its value alone
        cut.WaitForAssertion(() => Assert.Equal(["score"], Saved().Bare), Wait);
        Change(cut, ".editor .pills.accents label:nth-of-type(2) input", true);  // the accent colour on the score too
        cut.WaitForAssertion(() => Assert.Equal(["species", "score"], Saved().Accented), Wait);

        Change(cut, ".editor input.shadow", true);
        cut.WaitForAssertion(() => Assert.True(Saved().Shadow), Wait);
        Assert.Empty(cut.FindAll(".editor input[type=range][disabled]"));
        Change(cut, ".editor select", "top-band");  // a band has no corners to round
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".editor input[type=range][disabled]")), Wait);

        // the card dragged or moved by the arrow keys comes back from the script as a place, kept to 4 decimals
        Change(cut, ".editor select", "bottom-right");
        cut.InvokeAsync(() => cut.Instance.CardMoved(0.123456, 0.7));
        cut.WaitForAssertion(() => Assert.Equal((0.1235, 0.7, "free"), (Saved().X, Saved().Y, Saved().Place)), Wait);
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll(".editor option"), o => o.GetAttribute("value") == "custom" && o.HasAttribute("selected")), Wait);  // not a quick start any more

        // the handle is the script's to place: the script is given it (and the .NET side to tell the new place to) only while editing
        var drawn = shell.Invocations["drawCard"].Last();
        Assert.Equal(6, drawn.Arguments.Count);
        Assert.NotNull(drawn.Arguments[4]);
        Click(cut, ".editor header button.x");
        Assert.Empty(cut.FindAll(".handle"));
    }

    [Fact]
    public async Task AnOlderKillsSheetLandingLastDoesNotReplaceTheLatestCard()
    {
        // Next twice in a row: the second kill's sheet comes first, the first kill's sheet last
        var (elk, moose) = (100000061L, 100000063L);
        var mock = Mock();
        var gates = new Dictionary<long, TaskCompletionSource> { [elk] = new(TaskCreationOptions.RunContinuationsAsynchronously), [moose] = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var spy = ServiceSpy<IProfileService>.Wrap(mock, out var calls);
        Task<ScoreSheet?>? elkLoad = null;
        calls.Replace[nameof(IProfileService.SheetAsync)] = a =>
        {
            var load = gates[(long)a[2]!].Task.ContinueWith(_ => mock.SheetAsync((string)a[0]!, (string)a[1]!, (long)a[2]!)).Unwrap();
            if ((long)a[2]! == elk) elkLoad = load;
            return load;
        };
        Services.AddSingleton(spy);
        var cut = Render<ShotCard>(p => p.Add(c => c.Hunter, "Hunter01").Add(c => c.Kill, elk).Add(c => c.Url, Link));
        cut.Render(p => p.Add(c => c.Kill, moose));

        gates[moose].SetResult();
        WaitForTheSheet(cut);
        gates[elk].SetResult();
        await elkLoad!;  // the older sheet has arrived ...
        await cut.InvokeAsync(() => { });  // ... and the component has handled it (the renderer runs its continuation before this)

        Click(cut, "button[role=switch]");
        Assert.StartsWith(Texts.Term("Moose"), cut.FindAll("ul.sr li").First().TextContent);
    }

    // the sheets of two hunters' kills with the same number (ids are per account): each says its hunter's species; a gate holds a hunter's sheet back
    ServiceSpy<IProfileService> TwoHuntersSameKill(Dictionary<string, TaskCompletionSource> gates, Dictionary<string, Task> loads)
    {
        var mock = Mock();
        Services.AddSingleton(ServiceSpy<IProfileService>.Wrap(mock, out var calls));
        calls.Replace[nameof(IProfileService.SheetAsync)] = a =>
        {
            var hunter = (string)a[0]!;
            var load = (gates.TryGetValue(hunter, out var gate) ? gate.Task : Task.CompletedTask)
                .ContinueWith(_ => mock.SheetAsync(hunter, (string)a[1]!, (long)a[2]!)).Unwrap().ContinueWith(t => (ScoreSheet?)(t.Result! with { Species = hunter == "Hunter01" ? "Alpine Ibex" : "Moose" }));
            loads[hunter] = load;
            return load;
        };
        return calls;
    }

    string Species(IRenderedComponent<ShotCard> cut) => cut.FindAll("ul.sr li").First().TextContent;

    // for a spy that answers late: the row is there, inert, while the card is still loading, so only a row that is no longer inert has the sheet drawn
    static void WaitForTheSheet(IRenderedComponent<ShotCard> cut) => cut.WaitForElement(".bar:not([inert])", Wait);

    [Fact]
    public void AnotherHuntersKillWithTheSameNumberLoadsItsOwnSheet()
    {
        TwoHuntersSameKill([], []);
        AllFields();
        var cut = Card("Hunter01");
        WaitForTheSheet(cut);
        Click(cut, "button[role=switch]");
        Assert.StartsWith(Texts.Term("Alpine Ibex"), Species(cut));

        cut.Render(p => p.Add(c => c.Hunter, "Hunter02"));  // Next: the same kill number, another hunter's
        cut.WaitForAssertion(() => Assert.StartsWith(Texts.Term("Moose"), Species(cut)), Wait);
        Assert.Contains(T("Sheet.score_hunter").TrimEnd(':', ' ', '\u00A0') + ": Hunter02", cut.FindAll("ul.sr li").Select(li => li.TextContent));
    }

    [Fact]
    public async Task TheFirstHuntersSheetLandingLastDoesNotReplaceTheSecondHuntersCard()
    {
        var gates = new Dictionary<string, TaskCompletionSource> { ["Hunter01"] = new(TaskCreationOptions.RunContinuationsAsynchronously), ["Hunter02"] = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var loads = new Dictionary<string, Task>();
        TwoHuntersSameKill(gates, loads);
        var cut = Card("Hunter01");
        cut.Render(p => p.Add(c => c.Hunter, "Hunter02"));

        gates["Hunter02"].SetResult();
        WaitForTheSheet(cut);
        gates["Hunter01"].SetResult();
        await loads["Hunter01"];
        await cut.InvokeAsync(() => { });

        Click(cut, "button[role=switch]");
        Assert.StartsWith(Texts.Term("Moose"), Species(cut));
    }

    [Fact]
    public void TheDateIsOnTheShellsZoneNotAlwaysUtc()
    {
        // 00:30 UTC on the 2nd is the evening of the 1st in New York
        var mock = Mock();
        var spy = ServiceSpy<IProfileService>.Wrap(mock, out var calls);
        calls.Replace[nameof(IProfileService.SheetAsync)] = a => mock.SheetAsync((string)a[0]!, (string)a[1]!, (long)a[2]!).ContinueWith(t => (ScoreSheet?)(t.Result! with { When = new DateTime(2026, 10, 2, 0, 30, 0, DateTimeKind.Utc) }));
        Services.AddSingleton(spy);
        string Date(IRenderedComponent<ShotCard> cut)
        {
            WaitForTheSheet(cut);
            Click(cut, "button[role=switch]");
            return cut.FindAll("ul.sr li").Select(li => li.TextContent).Single(t => t.StartsWith(T("Sheet.score_harvest_time").TrimEnd(':', ' ', '\u00A0')));
        }

        var label = T("Sheet.score_harvest_time").TrimEnd(':', ' ', '\u00A0');
        Assert.Equal(label + ": 2026-10-02", Date(Card()));
        Assert.Equal(label + ": 2026-10-01", Date(Render<ShotCard>(p => p.Add(c => c.Hunter, "Hunter01").Add(c => c.Kill, Kill).Add(c => c.Url, Link).AddCascadingValue("Zone", TimeZoneInfo.FindSystemTimeZoneById("America/New_York")))));
    }

    [Fact]
    public void TheEditorHasItsOwnCloseButtonThatKeepsTheViewerOpen()
    {
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        Click(cut, "button[aria-controls=card-editor]");
        Assert.Equal(T("Store.Close"), cut.Find(".editor header button.x").GetAttribute("aria-label"));
        Click(cut, ".editor header button.x");
        Assert.Empty(cut.FindAll(".editor"));
        Assert.NotEmpty(cut.FindAll("button[role=switch]"));
        JSInterop.VerifyFocusAsyncInvoke();
    }

    [Fact]
    public void AFailedSaveSaysSoAndEscapeClosesTheEditorAlone()
    {
        var spy = ServiceSpy<IAccountService>.Wrap(new MockAccountService(), out var calls);
        calls.Replace[nameof(IAccountService.SetHarvestCardAsync)] = _ => Task.FromResult(Result.Fail("x"));
        Services.AddSingleton(spy);
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        Click(cut, "button[aria-controls=card-editor]");

        Change(cut, ".editor select", "top-left");
        cut.WaitForAssertion(() => Assert.Equal(T("Card.Failed"), cut.Find("p.failed").TextContent), Wait);

        cut.Find(".editor").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll(".editor"));
        JSInterop.VerifyFocusAsyncInvoke();  // back on the Customize button, so that Escape and the arrows reach the viewer
    }

    /// <summary>A page whose shell.js loads when <see cref="Loaded"/> is set (bUnit hands out modules at once); records the calls into it.</summary>
    sealed class SlowShell : Microsoft.JSInterop.IJSRuntime, Microsoft.JSInterop.IJSObjectReference
    {
        public TaskCompletionSource Loaded { get; } = new();
        public int Imports;
        public System.Collections.Concurrent.ConcurrentQueue<(string Name, object?[] Args)> Calls { get; } = new();
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier != "import") { Calls.Enqueue((identifier, args ?? [])); return default!; }
            Interlocked.Increment(ref Imports);
            await Loaded.Task;
            return (TValue)(object)this;
        }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void NextWhileTheScriptLoadsStillDownloadsThePictureThatWasClicked()
    {
        var shell = new SlowShell();
        Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(shell);
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        Click(cut, ".bar button:nth-of-type(2)");  // Info is off: the first download loads the script
        Assert.True(SpinWait.SpinUntil(() => shell.Imports == 1, Wait));

        cut.Render(p => p.Add(c => c.Url, Link + "?next"));  // the viewer moved on
        shell.Loaded.SetResult();

        Assert.True(SpinWait.SpinUntil(() => shell.Calls.Any(c => c.Name == "downloadCard"), Wait));
        Assert.Equal(Link, (string)shell.Calls.Single(c => c.Name == "downloadCard").Args[0]!);
    }

    [Fact]
    public void ADownloadClickThatArrivesWhileTheNextCardIsReadDoesNothing()
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton(ServiceSpy<IProfileService>.Wrap(Mock(), out var spy));
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        spy.Replace[nameof(IProfileService.SheetAsync)] = _ => new TaskCompletionSource<ScoreSheet?>().Task;
        cut.Render(p => p.Add(c => c.Kill, Kill + 1));  // the viewer moved on

        Click(cut, ".bar button:nth-of-type(2)");

        Assert.Empty(shell.Invocations["downloadCard"]);
        Assert.Empty(cut.FindAll("p.failed"));
    }

    [Fact]
    public async Task AScriptThatFailsToLoadIsSaidOnceAndDoesNotBreakTheViewerClosing()
    {
        var shell = new SlowShell();
        Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(shell);
        var cut = Card();
        cut.WaitForElement(".bar", Wait);
        Click(cut, ".bar button:nth-of-type(2)");
        Assert.True(SpinWait.SpinUntil(() => shell.Imports == 1, Wait));

        shell.Loaded.SetException(new Microsoft.JSInterop.JSException("no script"));
        cut.WaitForAssertion(() => Assert.Equal(T("Card.Failed"), cut.Find("p.failed").TextContent), Wait);
        await DisposeComponentsAsync();  // must not rethrow the failed import
    }

    [Fact]
    public void DownloadWithInfoAsksTheBrowserForTheFullPictureWithTheCardAndSaysWhenThePictureCannotBeRead()
    {
        var shell = JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js");
        shell.Mode = JSRuntimeMode.Loose;
        var cut = Card();
        cut.WaitForElement(".bar", Wait);

        Click(cut, ".bar button:nth-of-type(2)");

        var call = shell.Invocations["downloadCard"].Single();
        Assert.Equal((Link, $"harvest-card-{Kill}.jpg"), ((string)call.Arguments[0]!, (string)call.Arguments[1]!));
        Assert.Empty(cut.FindAll("p.failed"));

        shell.SetupVoid("downloadCard", _ => true).SetException(new Microsoft.JSInterop.JSException("not found"));
        Click(cut, ".bar button:nth-of-type(2)");
        cut.WaitForAssertion(() => Assert.Equal(T("Card.Failed"), cut.Find("p.failed").TextContent), Wait);
    }
}
