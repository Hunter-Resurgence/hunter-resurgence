using Resurgence.Services;
using Resurgence.Ui;
using Resurgence.Ui.Modals;

namespace Resurgence.Tests.WebTests;

public class ModalServiceTests
{
    // #2781: the question shows while a start waits on it, comes back after the report, and goes once it is answered
    [Fact]
    public async Task TheStartsQuestionShowsWhileItWaits()
    {
        var question = new StartQuestion();
        var modal = new ModalService(question: question);
        var shown = new TaskCompletionSource();
        modal.Changed += () => { if (modal.Type == typeof(StartAgainDialog)) shown.TrySetResult(); };
        var asking = Task.Run(() => question.Ask(true));
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(typeof(StartAgainDialog), new ModalService(question: question).Type); // a page built again

        modal.ReportDuringQuestion();
        Assert.Equal(typeof(ReportModal), modal.Type);
        modal.Close();
        Assert.Equal(typeof(StartAgainDialog), modal.Type);

        question.Give(StartQuestion.Answer.StartAgain);
        Assert.Equal(StartQuestion.Answer.StartAgain, await asking);
        Assert.Null(modal.Type);
    }

    // #1325: the launcher builds its page again when the page lost its drawing after a hunt, and the new page has a new ModalService: the exit dialog the hunt opened must still be there
    [Fact]
    public void APageBuiltAgainShowsTheExitDialogUntilItIsAnswered()
    {
        var game = new RunningGame();
        var exit = new GameExit(16002, 45, "steam", false, null, Direct: "kit");
        new ModalService(game).GameEnded(exit);

        var again = new ModalService(game);
        Assert.Null(again.Type);
        again.Reshow();
        Assert.Equal(typeof(GameExitDialog), again.Type);
        Assert.Same(exit, again.Parameters![nameof(GameExitDialog.Exit)]);

        again.Close(); // answered
        var third = new ModalService(game);
        third.Reshow();
        Assert.Null(third.Type);
    }

    [Fact]
    public void ADoneHuntingWindowIsShownAgainAndANewStartOrAnotherDialogEndsIt()
    {
        var game = new RunningGame();
        new ModalService(game).GameEnded(new GameExit(0, 1800, "steam", false, null));
        var again = new ModalService(game);
        again.Reshow();
        Assert.Equal(typeof(GameStartedModal), again.Type);

        game.Started(); // the next game: the old exit is no news
        var next = new ModalService(game);
        next.Reshow();
        Assert.Null(next.Type);

        game.Ended(1);
        next.GameEnded(new GameExit(0, 1800, "steam", false, null));
        next.Alert("another dialog");
        var last = new ModalService(game);
        last.Reshow();
        Assert.Null(last.Type);
    }

    // #1325: the start panel (the router hint) of a game that has ended must not come back on a page built again, over the exit dialog
    [Fact]
    public void APageBuiltAgainDoesNotShowTheStartPanelOfAnEndedGame()
    {
        var game = new RunningGame();
        var before = new ModalService(game);
        before.GameStarted(Task.FromResult<GameExit?>(null));
        before.GameEnded(new GameExit(16002, 45, "steam", false, null, Direct: "kit"));
        Assert.True(new ModalService(game).NoteGone("steam"));
        game.Started(); // the next run has its own panel
        Assert.False(new ModalService(game).NoteGone("steam"));
    }

    [Fact]
    public async Task ClosingAConfirmAnswersNo()
    {
        var m = new ModalService();
        var answer = m.Confirm("sure?");
        m.Close();
        Assert.True(answer.IsCompleted);
        Assert.False(await answer);
    }

    [Fact]
    public async Task ReplacingAConfirmAnswersNo()
    {
        var m = new ModalService();
        var answer = m.Confirm("sure?");
        m.Show<AlertDialog>();
        Assert.True(answer.IsCompleted);
        Assert.False(await answer);
    }

    [Fact]
    public async Task TheFirstStartSetupGoesOnWhenThereIsNothingToSetUp()
    {
        Assert.True(await new ModalService().SetUpFirst(new Settings(first: false, error: null)));
        Assert.True(await new ModalService().SetUpFirst(new Settings(first: true, error: "GameSettings.BadFormat")));
    }

    [Fact]
    public async Task ClosingTheSetupStopsTheStart()
    {
        var m = new ModalService();
        var start = m.SetUpFirst(new Settings(first: true, error: null));
        Assert.Equal(typeof(GameSettingsModal), m.Type);
        m.Close();
        Assert.True(start.IsCompleted);
        Assert.False(await start);
    }

    [Fact]
    public void OnlySomeDialogsCloseOnTheBackdrop()
    {
        var m = new ModalService();
        Assert.False(m.ClosesOnBackdrop);
        m.Show<VideoModal>();
        Assert.True(m.ClosesOnBackdrop);
        m.Show<LanguageModal>();
        Assert.False(m.ClosesOnBackdrop);
    }

    [Theory]
    [InlineData("poll:fast", 2)]
    [InlineData("messages:incoming", 2)]
    [InlineData(null, 30)]
    [InlineData("session:out", 30)]
    public void PollIntervalIsShortOnlyForTheHooksThatWaitForSomething(string? mock, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), new HostMode { Mock = mock }.PollInterval);

    sealed class Settings(bool first, string? error) : IGameSettingsService
    {
        public Task<GameSettings> ReadAsync() => Task.FromResult(new GameSettings(new(DisplayMode.Borderless, false, new(1, 1, 1), 0, 0, 0, 0, 0, null, null, true, true, true, 100), [], 0, error));
        public Task<Result> SaveAsync(GameOptions options) => throw new NotSupportedException();
        public Task<bool> FirstStartAsync() => Task.FromResult(first);
        public Task<string> LanguageAsync() => Task.FromResult(GameLanguages.Default);
        public Task SetLanguageAsync(string code) => Task.CompletedTask;
        public Task<string?> HostLanguageAsync() => Task.FromResult<string?>(null);
        public Task SetHostLanguageAsync(string code) => Task.CompletedTask;
        public Task<LastStart?> LastStartAsync() => Task.FromResult<LastStart?>(null);
        public Task SetLastStartAsync(LastStart start) => Task.CompletedTask;
    }
}
