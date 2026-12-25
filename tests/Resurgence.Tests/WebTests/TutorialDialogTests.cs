using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

public sealed class TutorialDialogTests : UiPageContext
{
    sealed class Settings(GameSettings read) : IGameSettingsService
    {
        public GameOptions? Saved;
        public Result Answer = Result.Success;
        public Task<GameSettings> ReadAsync() => Task.FromResult(read);
        public Task<Result> SaveAsync(GameOptions options) { Saved = options; return Task.FromResult(Answer); }
        public Task<bool> FirstStartAsync() => Task.FromResult(false);
        public Task<string> LanguageAsync() => Task.FromResult("en_US");
        public Task SetLanguageAsync(string code) => Task.CompletedTask;
        public Task<string?> HostLanguageAsync() => Task.FromResult<string?>(null);
        public Task SetHostLanguageAsync(string code) => Task.CompletedTask;
        public Task<LastStart?> LastStartAsync() => Task.FromResult<LastStart?>(null);
        public Task SetLastStartAsync(LastStart start) => Task.CompletedTask;
    }

    static readonly Resolution[] Modes = [new(1280, 720, 60), new(1920, 1080, 60), new(1920, 1080, 144)];

    static GameOptions Options(DisplayMode display = DisplayMode.Borderless) =>
        new(display, false, new(1920, 1080, 144), 2, 1, 1, 1, 1, null, null, true, true, true, 100);

    Settings Serve(GameOptions? options = null, string? error = null)
    {
        var s = new Settings(new(options ?? Options(), Modes, 8192, error));
        Services.AddSingleton<IGameSettingsService>(s);
        return s;
    }

    [Fact]
    public void TheDialogStartsOnTheMediumPresetWithoutTheCustomFields()
    {
        Serve();
        var cut = Render<TutorialDialog>();
        Assert.Equal("1", cut.Find("#graphics-preset-select").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#msaa, #display-mode"));
    }

    [Theory]
    [InlineData("0", 0, 0, 0, 0, false)]
    [InlineData("1", 1, 1, 1, 1, true)]
    [InlineData("2", 3, 2, 2, 2, true)]
    [InlineData("3", 4, 3, 3, 2, true)]
    public void APresetFillsTheQualityValuesAndSavingWritesThem(string preset, int aniso, int msaa, int shadow, int texture, bool vsync)
    {
        var s = Serve();
        var cut = Render<TutorialDialog>();

        cut.Find("#graphics-preset-select").Change(preset);
        cut.Find("form").Submit();

        Assert.Equal((aniso, msaa, shadow, texture, vsync), (s.Saved!.Aniso, s.Saved.Msaa, s.Saved.Shadow, s.Saved.Texture, s.Saved.Vsync));
        Assert.Equal(DisplayMode.Borderless, s.Saved.Display); // a preset ticks the full screen box: Borderless unless the exclusive one was chosen
        Assert.Equal(2, s.Saved.Scene); // what the presets do not set keeps its value
        Assert.Equal(new Resolution(1920, 1080, 144), s.Saved.Resolution);
    }

    [Fact]
    public void CustomShowsEveryFieldAndSavesWhatWasChosen()
    {
        var s = Serve(Options(DisplayMode.Windowed));
        Modal.Show<TutorialDialog>();
        var cut = Render<TutorialDialog>();

        cut.Find("#graphics-preset-select").Change("4");
        Assert.Equal(3, cut.FindAll("#display-mode option").Count);
        Assert.Equal(T("GameSettings.ResolutionFormat", 1280, 720, 60), cut.FindAll("#display-mode option")[0].TextContent);
        cut.Find("#msaa").Change("3");
        cut.Find("#anisotropic-filtering-select").Change("4");
        cut.Find("#scene_complexity").Change("3");
        cut.Find("#shadow_quality").Change("0");
        cut.Find("#texture_quality").Change("2");
        cut.Find("input[name=vsync]").Change(true);
        cut.Find("#display-mode").Change("1");
        cut.Find("form").Submit();

        Assert.Equal((4, 3, 3, 0, 2, true), (s.Saved!.Aniso, s.Saved.Msaa, s.Saved.Scene, s.Saved.Shadow, s.Saved.Texture, s.Saved.Vsync));
        Assert.Equal(new Resolution(1920, 1080, 60), s.Saved.Resolution);
        Assert.Equal(DisplayMode.Windowed, s.Saved.Display);
        Assert.Null(Modal.Type); // saved: closed
    }

    [Fact]
    public void ATickedFullScreenBoxKeepsTheExclusiveFullScreenAndHidesTheResolutionListInBorderless()
    {
        var s = Serve(Options(DisplayMode.Fullscreen));
        var cut = Render<TutorialDialog>();
        cut.Find("#graphics-preset-select").Change("4");
        Assert.Single(cut.FindAll("#display-mode")); // the exclusive full screen has a resolution
        cut.Find("form").Submit();
        Assert.Equal(DisplayMode.Fullscreen, s.Saved!.Display);

    }

    [Fact]
    public void BorderlessRunsAtTheScreensSizeSoThereIsNoResolutionList()
    {
        Serve(Options(DisplayMode.Borderless));
        var cut = Render<TutorialDialog>();
        cut.Find("#graphics-preset-select").Change("4");
        Assert.Empty(cut.FindAll("#display-mode"));
        cut.Find("input[name=fullscreen]").Change(false);
        Assert.Single(cut.FindAll("#display-mode")); // windowed: the list is back
    }

    [Fact]
    public void AFailedSaveShowsItsMessageAndKeepsTheDialogOpen()
    {
        var s = Serve();
        s.Answer = Result.Fail("GameSettings.Running");
        Modal.Show<TutorialDialog>();
        var cut = Render<TutorialDialog>();

        cut.Find("form").Submit();

        Assert.Equal(T("GameSettings.Running"), cut.Find("div.su-login-error").TextContent);
        Assert.NotNull(Modal.Type);
    }

    [Fact]
    public void FilesThatCannotBeReadShowTheReasonInAnAlertAndNothingToEdit()
    {
        Serve(error: "GameSettings.NotConfigured");
        var cut = Render<TutorialDialog>();
        Assert.Equal(T("GameSettings.NotConfigured"), AlertText);
        Assert.Empty(cut.FindAll("form"));
    }

    [Fact]
    public void CancelClosesTheDialog()
    {
        Serve();
        Modal.Show<TutorialDialog>();
        var cut = Render<TutorialDialog>();
        cut.Find("button[type=button]").Click();
        Assert.Null(Modal.Type);
    }
}
