using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Bunit;
using Resurgence.Ui.Modals;
using Resurgence.Ui;

namespace Resurgence.Tests.WebTests;

public sealed class GameSettingsModalTests : UiContext
{
    // #1663: a PC whose driver has Vulkan 1.3 only is told, under the box, that its graphics driver is too old and which devices were found
    [Fact]
    public void TheRendererBoxSaysNothingWhenThePcCanRunIt() => Assert.Empty(Render<GameSettingsModal>().FindAll("#dxvk_why"));

    [Fact]
    public void TheRendererBoxSaysWhyAnOldDriverCannotRunIt()
    {
        Services.AddSingleton<IGameSettingsService>(new Resurgence.Services.Mocks.MockGameSettingsService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockGameSettingsService>.Instance, "settings:vulkan13"));
        var why = Render<GameSettingsModal>().Find("#dxvk_why");
        Assert.Contains("graphics driver is too old", why.TextContent);
        Assert.Contains("Example Graphics 630 1.3.215", why.TextContent);
        Assert.Contains("dxvk_why", why.ParentElement!.QuerySelector("#dxvk")!.GetAttribute("aria-describedby"));
    }

    // #1663: the PC check is asked while the box is ticked, not for a box that is off until the player ticks it, and never in the first-start dialog
    [Fact]
    public void ThePcIsAskedWhetherItCanRunTheRendererOnlyWhileTheBoxIsTicked()
    {
        var spy = new RendererSpy();
        Services.AddSingleton<IGameSettingsService>(spy);
        var cut = Render<GameSettingsModal>();
        Assert.Equal(0, spy.Asked);
        Assert.Empty(cut.FindAll("#dxvk_why"));
        cut.Find("#dxvk").Change(true);
        Assert.Equal(1, spy.Asked);
        cut.WaitForAssertion(() => Assert.Contains("graphics driver is too old", cut.Find("#dxvk_why").TextContent));
        cut.Find("#dxvk").Change(false);
        Assert.Empty(cut.FindAll("#dxvk_why")); // the reason shows only while the box is ticked
        cut.Find("#dxvk").Change(true);
        Assert.Equal(1, spy.Asked);
    }

    [Fact]
    public void TheFirstStartDialogNeverAsksThePcAboutTheRenderer()
    {
        var spy = new RendererSpy(true);
        Services.AddSingleton<IGameSettingsService>(spy);
        Render<GameSettingsModal>(p => p.Add(m => m.FirstStart, true));
        Assert.Equal(0, spy.Asked);
    }

    sealed class RendererSpy(bool on = false) : IGameSettingsService
    {
        public int Asked { get; private set; }
        public Task<GameSettings> ReadAsync() => Task.FromResult(new GameSettings(new(DisplayMode.Borderless, false, new(1920, 1080, 60), 2, 0, 0, 0, 0, false, false, true, true, on, 100), [new(1920, 1080, 60)], 8192));
        public Task<RendererProblem?> RendererAsync() { Asked++; return Task.FromResult<RendererProblem?>(new("no Vulkan 1.4 GPU (found: Old 1.3.215)", true)); }
        public Task<Result> SaveAsync(GameOptions options) => Task.FromResult(Result.Success);
        public Task<bool> FirstStartAsync() => Task.FromResult(false);
        public Task<string> LanguageAsync() => Task.FromResult("en_US");
        public Task SetLanguageAsync(string code) => Task.CompletedTask;
        public Task SetHostLanguageAsync(string code) => Task.CompletedTask;
        public Task<string?> HostLanguageAsync() => Task.FromResult<string?>(null);
        public Task<LastStart?> LastStartAsync() => Task.FromResult<LastStart?>(null);
        public Task SetLastStartAsync(LastStart start) => Task.CompletedTask;
    }

    // #1679: with the Performance renderer the MSAA list stops at 4x with the reason under it; a stored 8x shows as 4x, is saved as 4x while the box is ticked and comes back when the box is unticked
    [Fact]
    public void WithThePerformanceRendererTheMsaaListStopsAt4xAndAStored8xShowsAs4x()
    {
        var spy = new MsaaSpy(3, true);
        Services.AddSingleton<IGameSettingsService>(spy);
        var cut = Render<GameSettingsModal>();
        Assert.Equal(["0", "1", "2"], cut.FindAll("#msaa option").Select(o => o.GetAttribute("value")));
        Assert.Equal("2", cut.Find("#msaa").GetAttribute("value"));
        Assert.Contains("up to 4x", cut.Find("#msaa-about").TextContent);

        cut.Find("#dxvk").Change(false);
        Assert.Equal(["0", "1", "2", "3"], cut.FindAll("#msaa option").Select(o => o.GetAttribute("value")));
        Assert.Equal("3", cut.Find("#msaa").GetAttribute("value"));
        Assert.DoesNotContain("up to 4x", cut.Find("#msaa-about").TextContent);

        cut.Find("#dxvk").Change(true);
        cut.Find(".btn-primary").Click();
        Assert.Equal((2, true), (spy.Saved!.Msaa, spy.Saved.Dxvk));
    }

    // 8x stays what the player chose while the renderer is off, and a choice made under the renderer is kept
    [Fact]
    public void Msaa8xIsSavedWhileTheRendererIsOffAndAChoiceUnderItIsKept()
    {
        var spy = new MsaaSpy(3, false);
        Services.AddSingleton<IGameSettingsService>(spy);
        var cut = Render<GameSettingsModal>();
        cut.Find(".btn-primary").Click();
        Assert.Equal(3, spy.Saved!.Msaa);

        cut.Find("#dxvk").Change(true);
        cut.Find("#msaa").Change("1");
        cut.Find("#dxvk").Change(false);
        Assert.Equal("1", cut.Find("#msaa").GetAttribute("value"));
        cut.Find(".btn-primary").Click();
        Assert.Equal(1, spy.Saved.Msaa);
    }

    // #2222: one quality for scene, texture and shadow (texture has no Very High); a single list changed by hand makes it Custom, and what it does not cover keeps its value
    [Theory]
    [InlineData("0", 0, 0, 0)]
    [InlineData("1", 1, 1, 1)]
    [InlineData("2", 2, 2, 2)]
    [InlineData("3", 3, 2, 3)]
    public async Task AQualitySetsSceneTextureAndShadowAndNothingElse(string quality, int scene, int texture, int shadow)
    {
        var spy = new MsaaSpy(3, false);
        Services.AddSingleton<IGameSettingsService>(spy);
        var cut = Render<GameSettingsModal>();
        var before = (await spy.ReadAsync()).Options;
        cut.Find("#graphics_quality").Change(quality);
        Assert.Equal(quality, cut.Find("#graphics_quality").GetAttribute("value"));
        cut.Find(".btn-primary").Click();
        Assert.Equal(before with { Scene = scene, Texture = texture, Shadow = shadow }, spy.Saved);
    }

    [Fact]
    public async Task AMixedQualityIsCustomAndSavedAsItWas()
    {
        var spy = new MsaaSpy(3, false);  // scene 2, texture 0, shadow 0
        Services.AddSingleton<IGameSettingsService>(spy);
        var cut = Render<GameSettingsModal>();
        Assert.Equal("4", cut.Find("#graphics_quality").GetAttribute("value"));
        cut.Find(".btn-primary").Click();
        Assert.Equal((await spy.ReadAsync()).Options, spy.Saved);

        cut.Find("#graphics_quality").Change("1");
        Assert.Empty(cut.FindAll("#graphics_quality option[value='4']"));
        cut.Find("#shadow_quality").Change("3");
        Assert.Equal("4", cut.Find("#graphics_quality").GetAttribute("value"));
    }

    // each setting and tool has an explanation, which is also what a screen reader reads after its name
    [Fact]
    public void EveryControlHasItsExplanation()
    {
        var cut = Render<GameSettingsModal>();
        var controls = cut.FindAll(".rows select, .rows input, .rows button");
        Assert.True(controls.Count > 15);
        Assert.All(controls, c => Assert.NotEmpty(cut.Find("#" + c.GetAttribute("aria-describedby")!.Split(' ')[0]).TextContent.Trim()));
        Assert.Equal("Vertical Sync", cut.Find("#" + cut.Find("#vsync").GetAttribute("aria-labelledby")).TextContent);
    }

    // a window that takes this one's place would drop the unsaved choices
    [Theory]
    [InlineData("#game-folder")]
    [InlineData("#steam-option")]
    public void AnotherWindowOpensOnlyWithoutUnsavedChoices(string button)
    {
        var modal = Services.GetRequiredService<ModalService>();
        var cut = Render<GameSettingsModal>();
        cut.Find("#graphics_quality").Change("1");
        cut.Find(button).Click();
        Assert.Null(modal.Type);
        Assert.Contains("Save your changes first", cut.Find("p.error").TextContent);

        cut = Render<GameSettingsModal>();
        cut.Find(button).Click();
        Assert.NotNull(modal.Type);
    }

    // the dialog can be used before everything about the account is there
    [Fact]
    public async Task AChoiceMadeWhileTheRestLoadsIsUnsavedToo()
    {
        var language = new TaskCompletionSource<string>();
        Services.AddSingleton<IGameSettingsService>(new Unreadable(8192, language.Task));
        var cut = Render<GameSettingsModal>();
        cut.Render();
        cut.Find("#graphics_quality").Change("1");
        await cut.InvokeAsync(() => language.SetResult("en_US"));
        cut.Find("#steam-option").Click();
        Assert.Null(Services.GetRequiredService<ModalService>().Type);
    }

    // a damaged graphics file leaves nothing to edit, but the tools that help with it stay
    [Fact]
    public void AnUnreadableGraphicsFileSaysSoAndKeepsTheTools()
    {
        Services.AddSingleton<IGameSettingsService>(new Unreadable());
        var cut = Render<GameSettingsModal>();
        Assert.Contains("can't read a settings file", cut.Find("#read-error").TextContent);
        Assert.Equal(4, cut.FindAll(".tools button").Count);
        Assert.Empty(cut.FindAll("select, .btn-primary"));
        JSInterop.VerifyFocusAsyncInvoke();  // Cancel
        cut.Find("#steam-option").Click();
        Assert.Equal(typeof(SteamOptionModal), Services.GetRequiredService<ModalService>().Type);
    }

    // High needs up to 768 MB of video memory: said beside the choice only on a PC with less
    [Theory]
    [InlineData(512, "2", 1)]
    [InlineData(512, "1", 0)]
    [InlineData(8192, "3", 0)]
    [InlineData(0, "2", 0)]
    public void AQualityThePcHasTooLittleMemoryForSaysSo(int memory, string quality, int shown)
    {
        Services.AddSingleton<IGameSettingsService>(new Unreadable(memory));
        var cut = Render<GameSettingsModal>();
        cut.Find("#graphics_quality").Change(quality);
        Assert.Equal(shown, cut.FindAll("#quality-memory").Count);
        Assert.Equal(shown, cut.FindAll("#highQualityTextureWarning").Count);
    }

    sealed class Unreadable(int? memory = null, Task<string>? language = null) : IGameSettingsService
    {
        public Task<GameSettings> ReadAsync() => Task.FromResult(new GameSettings(new(DisplayMode.Borderless, false, new(1920, 1080, 60), 0, 0, 0, 0, 0, false, false, true, true, false, 100), [new(1920, 1080, 60)], memory ?? 0, memory is null ? "GameSettings.BadFormat" : null));
        public Task<Result> SaveAsync(GameOptions options) => Task.FromResult(Result.Success);
        public Task<bool> FirstStartAsync() => Task.FromResult(false);
        public Task<string> LanguageAsync() => language ?? Task.FromResult("en_US");
        public Task SetLanguageAsync(string code) => Task.CompletedTask;
        public Task SetHostLanguageAsync(string code) => Task.CompletedTask;
        public Task<string?> HostLanguageAsync() => Task.FromResult<string?>(null);
        public Task<LastStart?> LastStartAsync() => Task.FromResult<LastStart?>(null);
        public Task SetLastStartAsync(LastStart start) => Task.CompletedTask;
    }

    // the first-start dialog has the same basic part; the tools open windows, which would cancel the pending start
    [Fact]
    public void AdvancedIsClosedAndTheFirstStartDialogHasNoTools()
    {
        Assert.False(Render<GameSettingsModal>().Find("#advanced").HasAttribute("open"));
        var first = Render<GameSettingsModal>(p => p.Add(m => m.FirstStart, true));
        Assert.Single(first.FindAll("#graphics_quality"));
        Assert.Empty(first.FindAll(".tools"));
    }

    sealed class MsaaSpy(int msaa, bool dxvk) : IGameSettingsService
    {
        public GameOptions? Saved { get; private set; }
        public Task<GameSettings> ReadAsync() => Task.FromResult(new GameSettings(new(DisplayMode.Borderless, false, new(1920, 1080, 60), 2, 0, 0, msaa, 0, false, false, true, true, dxvk, 100), [new(1920, 1080, 60)], 8192));
        public Task<Result> SaveAsync(GameOptions options) { Saved = options; return Task.FromResult(Result.Success); }
        public Task<bool> FirstStartAsync() => Task.FromResult(false);
        public Task<string> LanguageAsync() => Task.FromResult("en_US");
        public Task SetLanguageAsync(string code) => Task.CompletedTask;
        public Task SetHostLanguageAsync(string code) => Task.CompletedTask;
        public Task<string?> HostLanguageAsync() => Task.FromResult<string?>(null);
        public Task<LastStart?> LastStartAsync() => Task.FromResult<LastStart?>(null);
        public Task SetLastStartAsync(LastStart start) => Task.CompletedTask;
    }

    // #1342: the row that undoes the dialog's "Don't ask again for these files" shows only while a set is ignored
    [Fact]
    public void TheAskAgainRowIsNotThereWithoutIgnoredFiles() => Assert.Empty(Render<GameSettingsModal>().FindAll("#mods-ignored"));

    // Ask again forgets the set at once
    [Fact]
    public void TheAskAgainRowShowsTheIgnoredFilesAndForgetsThemAtOnce()
    {
        var bridge = new Resurgence.Services.Mocks.MockLauncherBridge(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockLauncherBridge>.Instance, "mods:ignored");
        Services.AddSingleton<ILauncherBridge>(bridge);
        var cut = Render<GameSettingsModal>();
        Assert.Equal("Won't ask again about: d3d9.dll, winmm.dll, thlocal.asi, thnetlog.asi, thpatch.asi.", cut.Find("#mods-ignored small").TextContent);

        cut.Find("#mods-ask").Click();
        Assert.Empty(cut.FindAll("#mods-ignored"));
        Assert.Null(bridge.IgnoredMods);
    }

    [Fact]
    public void TheFolderButtonOpensTheGameFolderWindowAndTheSteamBoxIsChecked()
    {
        var cut = Render<GameSettingsModal>();
        Assert.True(cut.Find("#start_with_steam").HasAttribute("checked"));
        cut.Find("#game-folder").Click();
        Assert.Equal(typeof(GameFolderModal), Services.GetRequiredService<ModalService>().Type);
    }

    // #654: every start is direct, so there is no box for the old connection setup any more
    [Fact]
    public void ThereIsNoOldConnectionBox() => Assert.Empty(Render<GameSettingsModal>().FindAll("#old_connection"));

    // #1271: the box is checked by default and saved with the other settings
    [Fact]
    public async Task TheMinimizeLauncherBoxIsCheckedByDefaultAndSaved()
    {
        var cut = Render<GameSettingsModal>();
        Assert.True(cut.Find("#minimize_launcher").HasAttribute("checked"));
        cut.Find("#minimize_launcher").Change(false);
        cut.Find(".btn-primary").Click();
        Assert.False((await Services.GetRequiredService<IGameSettingsService>().ReadAsync()).Options.MinimizeLauncher);
    }

    // #1972: the size of the game's own pages is in the basic part, offers 100, 125 and 150 % and is saved with the other settings
    [Fact]
    public async Task ThePageSizeOffersThreeSizesAndIsSaved()
    {
        var cut = Render<GameSettingsModal>();
        var list = cut.Find("#page_size");
        Assert.Null(list.Closest("details"));
        Assert.Equal(["100", "125", "150"], list.QuerySelectorAll("option").Select(o => o.GetAttribute("value")));
        Assert.Equal("100", list.GetAttribute("value"));
        list.Change("125");
        cut.Find(".btn-primary").Click();
        Assert.Equal(125, (await Services.GetRequiredService<IGameSettingsService>().ReadAsync()).Options.PageSize);
    }

    // #1637: the Vulkan renderer's box (checked here: the mock starts with it on) explains itself and is saved with the other settings
    [Fact]
    public async Task TheVulkanRendererBoxIsCheckedByDefaultAndSaved()
    {
        var cut = Render<GameSettingsModal>();
        Assert.True(cut.Find("#dxvk").HasAttribute("checked"));
        Assert.Contains("more video memory", cut.Find("#dxvk").ParentElement!.TextContent);
        cut.Find("#dxvk").Change(false);
        cut.Find(".btn-primary").Click();
        Assert.False((await Services.GetRequiredService<IGameSettingsService>().ReadAsync()).Options.Dxvk);
    }

    // the tutorial's graphics dialog saves the same options: what it does not show (the launcher's boxes) stays as it was
    [Fact]
    public async Task ATutorialSaveKeepsTheLauncherBoxes()
    {
        var service = Services.GetRequiredService<IGameSettingsService>();
        await service.SaveAsync((await service.ReadAsync()).Options with { StartWithSteam = false, MinimizeLauncher = false });
        var cut = Render<TutorialDialog>();
        cut.Find("form").Submit();
        var saved = (await service.ReadAsync()).Options;
        Assert.False(saved.StartWithSteam);
        Assert.False(saved.MinimizeLauncher);
    }

    // #810: Borderless (the default) runs at the screen's size, so the resolution list shows only in the other modes
    [Fact]
    public void TheResolutionListShowsOnlyOutsideBorderless()
    {
        var cut = Render<GameSettingsModal>();
        Assert.Equal("Borderless", cut.Find("#window_mode").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#display_mode"));
        cut.Find("#window_mode").Change("Windowed");
        Assert.Single(cut.FindAll("#display_mode"));
    }

    // #825: the game's language by its own name, English by default, saved with the other settings; the units are the signed-in player's
    [Fact]
    public async Task TheGameLanguageListsTheGamesLanguagesByTheirOwnNameAndIsSaved()
    {
        var cut = Render<GameSettingsModal>();
        var options = cut.FindAll("#game_language option");
        Assert.Equal(22, options.Count);
        Assert.Contains(options, o => o.GetAttribute("value") == "fr_FR" && o.TextContent == "Français");
        Assert.Equal("en_US", cut.Find("#game_language").GetAttribute("value"));
        cut.Find("#game_language").Change("fr_FR");
        cut.Find(".btn-primary").Click();
        Assert.Equal("fr_FR", await Services.GetRequiredService<IGameSettingsService>().LanguageAsync());
    }

    // the language the player did not touch is not saved: it keeps following the launcher's language
    [Fact]
    public void AnUntouchedGameLanguageIsNotSaved()
    {
        var spy = new LanguageSpy(new Resurgence.Services.Mocks.MockGameSettingsService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockGameSettingsService>.Instance));
        Services.AddSingleton<IGameSettingsService>(spy);
        var cut = Render<GameSettingsModal>();
        cut.Find(".btn-primary").Click();
        Assert.Empty(spy.Saved);
        cut.Find("#game_language").Change("fr_FR");
        cut.Find(".btn-primary").Click();
        Assert.Equal(["fr_FR"], spy.Saved);
    }

    // #1320: the dialog says which language the game starts in, as the list stands, and that some of the game's own texts stay English
    [Fact]
    public void TheDialogNamesTheLanguageTheGameWillStartIn()
    {
        var cut = Render<GameSettingsModal>();
        Assert.Contains("English", cut.Find("#game_language-about").TextContent);
        cut.Find("#game_language").Change("fr_FR");
        Assert.Contains("Français", cut.Find("#game_language-about").TextContent);
    }

    sealed class LanguageSpy(IGameSettingsService inner) : IGameSettingsService
    {
        public List<string> Saved { get; } = [];
        public Task<GameSettings> ReadAsync() => inner.ReadAsync();
        public Task<Result> SaveAsync(GameOptions options) => inner.SaveAsync(options);
        public Task<bool> FirstStartAsync() => inner.FirstStartAsync();
        public Task<string> LanguageAsync() => inner.LanguageAsync();
        public Task SetLanguageAsync(string code) { Saved.Add(code); return inner.SetLanguageAsync(code); }
        public Task<string?> HostLanguageAsync() => inner.HostLanguageAsync();
        public Task SetHostLanguageAsync(string code) => inner.SetHostLanguageAsync(code);
        public Task<LastStart?> LastStartAsync() => inner.LastStartAsync();
        public Task SetLastStartAsync(LastStart start) => inner.SetLastStartAsync(start);
    }

    [Fact]
    public void TheUnitsAreOfferedToASignedInPlayer() =>
        Assert.Equal(["False", "True"], Render<GameSettingsModal>().FindAll("#units option").Select(o => o.GetAttribute("value")));  // the mock session is signed in

    sealed class Signed(bool imperial) : ISessionService
    {
        public Task<Session?> CurrentAsync() => Task.FromResult<Session?>(new("Hunter01", 74, Imperial: imperial));
        public event Action? Changed { add { } remove { } }
        public Task<Result> SetHandleAsync(string handle) => throw new NotSupportedException();
        public Task<StartOutcome> StartAsync() => throw new NotSupportedException();
        public Task SignOutAsync() => throw new NotSupportedException();
        public Task<bool> LicenseAcceptedAsync() => Task.FromResult(true);
        public Task AcceptLicenseAsync() => Task.CompletedTask;
    }

    sealed class Posts : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return new(System.Net.HttpStatusCode.OK);
        }
    }

    // #1886: the select's string reached the bool unconverted, so Save never sent the choice
    [Theory]
    [InlineData(false, "True", "use_imperial=1")]
    [InlineData(true, "False", "use_imperial=0")]
    [InlineData(true, "True", null)]
    [InlineData(false, "False", null)]
    public async Task TheUnitsChoiceIsSentOnSaveOnlyWhenChanged(bool stored, string chosen, string? sent)
    {
        var posts = new Posts();
        Services.AddSingleton<ISessionService>(new Signed(stored));
        Services.AddSingleton<IAccountService>(new ServerAccountService(new HttpClient(posts) { BaseAddress = new Uri("http://server.test") }, new ServerCookie { Value = "abc" }, new Resurgence.Services.Mocks.MockAccountService(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerAccountService>.Instance));
        var done = new TaskCompletionSource<bool>();
        var cut = Render<GameSettingsModal>(p => p.Add(m => m.Done, done));
        Assert.Equal(stored.ToString(), cut.Find("#units").GetAttribute("value"));  // the dialog shows the stored choice
        cut.Find("#units").Change(chosen);
        cut.Find(".btn-primary").Click();
        Assert.True(await done.Task.WaitAsync(TimeSpan.FromSeconds(10)));  // Save has finished: a post would have been sent
        Assert.Equal(sent is null ? [] : [sent], posts.Bodies);
    }

    // the time zone of the pages' times: "Automatic (browser)" then the browser's zones, saved on the account only when it was changed
    [Fact]
    public void TheTimeZoneIsAutomaticOrOneOfTheBrowsersZonesAndIsSavedOnlyWhenChanged()
    {
        JSInterop.SetupModule("./_content/Resurgence.Ui/shell.js").Setup<string[]>("timeZones").SetResult(["UTC", "Europe/Paris", "Asia/Tokyo"]);
        var account = Services.GetRequiredService<IAccountService>();
        var saved = 0;
        account.Changed += () => saved++;
        var cut = Render<GameSettingsModal>();
        Assert.Equal(["", "UTC", "Europe/Paris", "Asia/Tokyo"], cut.FindAll("#time_zone option").Select(o => o.GetAttribute("value")));
        Assert.Equal("Automatic (browser)", cut.Find("#time_zone option").TextContent);

        cut.Find(".btn-primary").Click();
        Assert.Equal(0, saved);  // nothing changed: nothing sent
        cut.Find("#time_zone").Change("Europe/Paris");
        cut.Find(".btn-primary").Click();
        Assert.Equal(1, saved);
    }

    // #1497: the labels show the date and time now in the pages' zone. 2026-12-12 14:30 UTC is 23:30 in Tokyo, the same day; on the 12th day/month and month/day read the same, so the labels carry their pattern
    sealed class Fixed(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    IRenderedComponent<GameSettingsModal> AtNoon() => Render<GameSettingsModal>(p => p.Add(m => m.Clock, new Fixed(new(2026, 12, 12, 14, 30, 0, TimeSpan.Zero))).AddCascadingValue("Zone", Tokyo));

    // three date formats, each labelled with today's date in it and its pattern (no two labels are the same), saved only when changed
    [Fact]
    public void TheDateFormatIsOneOfThreeLabelledWithTodayAndItsPatternAndIsSavedOnlyWhenChanged()
    {
        var account = Services.GetRequiredService<IAccountService>();
        var saved = 0;
        account.Changed += () => saved++;
        var cut = AtNoon();
        Assert.Equal(DisplayFormats.Dates, cut.FindAll("#date_format option").Select(o => o.GetAttribute("value")));
        var labels = cut.FindAll("#date_format option").Select(o => o.TextContent).ToList();
        Assert.Equal(["2026-12-12 (yyyy-MM-dd)", "12/12/2026 (dd/MM/yyyy)", "12/12/2026 (MM/dd/yyyy)"], labels);
        Assert.Equal(labels.Count, labels.Distinct().Count());

        cut.Find(".btn-primary").Click();
        Assert.Equal(0, saved);  // nothing changed: nothing sent
        cut.Find("#date_format").Change("dd/MM/yyyy");
        cut.Find(".btn-primary").Click();
        Assert.Equal(1, saved);
    }

    // two time formats, each labelled with the time now, saved only when changed, the row after Date format
    [Fact]
    public void TheTimeFormatIs24HoursOrTwelveInThePagesZoneAndIsSavedOnlyWhenChanged()
    {
        var account = Services.GetRequiredService<IAccountService>();
        var saved = 0;
        account.Changed += () => saved++;
        var cut = AtNoon();
        Assert.Equal(DisplayFormats.Times, cut.FindAll("#time_format option").Select(o => o.GetAttribute("value")));
        Assert.Equal(["23:30", "11:30 PM"], cut.FindAll("#time_format option").Select(o => o.TextContent));
        var rows = cut.FindAll(".row > span").Select(s => s.TextContent).ToList();
        Assert.Equal(["Time zone", "Date format", "Time format"], rows.SkipWhile(t => t != "Time zone").Take(3));

        cut.Find(".btn-primary").Click();
        Assert.Equal(0, saved);  // nothing changed: nothing sent
        cut.Find("#time_format").Change("h:mm tt");
        cut.Find(".btn-primary").Click();
        Assert.Equal(1, saved);
    }

    [Fact]
    public async Task ASignedOutPlayerHasNoUnits()
    {
        var session = new Resurgence.Services.Mocks.MockSessionService();
        await session.SignOutAsync();
        Services.AddSingleton<ISessionService>(session);
        Assert.Empty(Render<GameSettingsModal>().FindAll("#units"));
    }

    [Fact]
    public void TheExtendedAudioRowShowsWithItsNoteWhenTheFileHasTheLine()
    {
        var cut = Render<GameSettingsModal>();  // the mock has the switch
        Assert.Single(cut.FindAll("#extended_audio"));
        Assert.Contains("30 MB", cut.Find("#extended_audio-about").TextContent);
    }

    [Fact]
    public async Task TheExtendedAudioRowIsHiddenWithoutTheLine()
    {
        var inner = new Resurgence.Services.Mocks.MockGameSettingsService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Resurgence.Services.Mocks.MockGameSettingsService>.Instance);
        Services.AddSingleton<IGameSettingsService>(new NoAudio(inner, await inner.ReadAsync()));
        Assert.Empty(Render<GameSettingsModal>().FindAll("#extended_audio"));
    }

    sealed class NoAudio(IGameSettingsService inner, GameSettings read) : IGameSettingsService
    {
        public Task<GameSettings> ReadAsync() => Task.FromResult(read with { Options = read.Options with { ExtendedAudio = null } });
        public Task<Result> SaveAsync(GameOptions options) => inner.SaveAsync(options);
        public Task<bool> FirstStartAsync() => inner.FirstStartAsync();
        public Task<string> LanguageAsync() => inner.LanguageAsync();
        public Task SetLanguageAsync(string code) => inner.SetLanguageAsync(code);
        public Task<string?> HostLanguageAsync() => inner.HostLanguageAsync();
        public Task SetHostLanguageAsync(string code) => inner.SetHostLanguageAsync(code);
        public Task<LastStart?> LastStartAsync() => inner.LastStartAsync();
        public Task SetLastStartAsync(LastStart start) => inner.SetLastStartAsync(start);
    }
}
