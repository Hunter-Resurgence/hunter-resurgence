using Microsoft.AspNetCore.Components;
using Resurgence.Services;

namespace Resurgence.Ui.Modals;

/// <summary>The one open modal of the shell. Backdrop kinds: "page" (dark, for full-page modals) and "alert" (light, centred panel).</summary>
/// <param name="game">The launcher's one <see cref="RunningGame"/>; without it (the website) a new one.</param>
/// <param name="legacy">The removal of the old connection setup (<see cref="GameExit.LegacyCleanup"/>); without it (a test) none runs.</param>
public sealed class ModalService : IDisposable
{
    readonly RunningGame game;
    readonly ILegacyCleanupService? legacy;
    readonly StartQuestion? question;

    public ModalService(RunningGame? game = null, ILegacyCleanupService? legacy = null, StartQuestion? question = null)
    {
        (this.game, this.legacy, this.question) = (game ?? new(), legacy, question);
        if (question is null) return;
        question.Changed += ShowQuestion;
        ShowQuestion(); // a page built again while a start waits shows it again
    }

    public void Dispose()
    {
        if (question is not null) question.Changed -= ShowQuestion;
    }

    /// <summary>Shows the question a start waits on (<see cref="StartQuestion"/>), and takes it away when it no longer waits.</summary>
    void ShowQuestion()
    {
        if (question!.Open is not { } again)
        {
            if (Type == typeof(StartAgainDialog)) Close();
        }
        else if (Type != typeof(StartAgainDialog)) Show<StartAgainDialog>(new Dictionary<string, object?> { [nameof(StartAgainDialog.Again)] = again }, "alert");
    }

    /// <summary>The report button of <see cref="StartAgainDialog"/>: there is one dialog at a time, so the question comes back when the report dialog closes while it still waits.</summary>
    public void ReportDuringQuestion()
    {
        Show<ReportModal>();
        question?.Hold(true);
        var report = Serial;
        void Back()
        {
            if (Type is not null && Serial == report) return;
            Changed -= Back;
            question?.Hold(false);
            if (Type is null) ShowQuestion();
        }
        Changed += Back;
    }
    public Type? Type { get; private set; }
    public IDictionary<string, object?>? Parameters { get; private set; }
    public string Backdrop { get; private set; } = "page";
    /// <summary>The number of the latest <see cref="Show{T}"/>: the host keys its dialog by it, so every request gets a new component (its own countdown), never an updated old one.</summary>
    public int Serial { get; private set; }
    public event Action? Changed;

    /// <summary>The start panel (<see cref="SteamStart"/>) with the text <paramref name="key"/> was clicked away, timed out or went with the game (<see cref="RunningGame.NoteGone"/>). Shared by the copy on the page and the one inside the dialog.</summary>
    public bool NoteGone(string? key) => game.NoteGone(key);

    /// <summary>The number of the latest start (<see cref="RunningGame.Run"/>).</summary>
    public int Run => game.Run;

    public void DismissNote(int run, string? key) => game.DismissNote(run, key);

    /// <summary>Raised when a run starts or ends (<see cref="RunningGame.Changed"/>, any thread): a page built again in the middle of a start redraws its start panel.</summary>
    public event Action GameChanged { add => game.Changed += value; remove => game.Changed -= value; }

    /// <summary>Raised when the running game showed a mission message (<see cref="RunningGame.MissionsChanged"/>, any thread).</summary>
    public event Action MissionsChanged { add => game.MissionsChanged += value; remove => game.MissionsChanged -= value; }

    // a click on the backdrop closes these (as in the old app); the language and alert dialogs do not (D-SHELL-5), nor the game settings.
    // The join map has a full-window layer of its own inside the dialog.
    static readonly Type[] CloseOnBackdrop = [typeof(BankModal), typeof(BuyModal), typeof(VideoModal), typeof(GameStartedModal), typeof(EventModal), typeof(ModsAtPlayDialog), typeof(FeederMapModal)];

    public bool ClosesOnBackdrop => Type is not null && CloseOnBackdrop.Contains(Type);

    public void Show<T>(IDictionary<string, object?>? parameters = null, string backdrop = "page") where T : IComponent
    {
        lock (gate)
        {
            Release();
            game.PendingExit = null;
            (Type, Parameters, Backdrop) = (typeof(T), parameters, backdrop);
            Serial++;
        }
        Changed?.Invoke();
    }

    public void Close()
    {
        lock (gate)
        {
            Release();
            game.PendingExit = null;
            Type = null;
        }
        Changed?.Invoke();
    }

    /// <summary>Closes the dialog of request <paramref name="serial"/> (<see cref="Serial"/>) if it is still the one shown: a dialog closing itself never takes away one that came meanwhile.</summary>
    public void Close(int serial)
    {
        lock (gate)
        {
            if (Serial != serial || Type is null) return;
            Release();
            game.PendingExit = null;
            Type = null;
        }
        Changed?.Invoke();
    }

    /// <summary>A page changed the wallet after its dialog had closed (a sale back, <c>Inventory</c>): raises <see cref="Changed"/> so the status bar reads the balances again now.</summary>
    public void BalancesChanged() => Changed?.Invoke();

    // there is one slot: a dialog that is replaced or dismissed answers "no" to whoever waits for it (Confirm, the first-start setup)
    void Release()
    {
        if (Type is null || Parameters is null) return;
        foreach (var wait in Parameters.Values.OfType<TaskCompletionSource<bool>>()) wait.TrySetResult(false);
    }

    /// <summary>Before the first game start the game is set up (the "Initial setup" dialog). False when the start must not go on.</summary>
    public async Task<bool> SetUpFirst(IGameSettingsService settings)
    {
        // without readable game files there is nothing to set up, the start goes on
        if (!await settings.FirstStartAsync() || (await settings.ReadAsync()).Error is not null) return true;
        var done = new TaskCompletionSource<bool>();
        Show<GameSettingsModal>(new Dictionary<string, object?> { [nameof(GameSettingsModal.FirstStart)] = true, [nameof(GameSettingsModal.Done)] = done });
        return await done.Task;
    }

    /// <summary>Before a game start with extra files in the game folder (#1342) the "Extra files" dialog: Move them or Start anyway start the game, closing it does not. False when the start must not go on; true at once without extra files (or with the website's mock).</summary>
    public async Task<bool> ModsFirst(ILauncherBridge bridge)
    {
        if (await Task.Run(bridge.ModsAtPlay) is not { } mods) return true; // off the UI thread: the folder is read
        var done = new TaskCompletionSource<bool>();
        Show<ModsAtPlayDialog>(new Dictionary<string, object?> { [nameof(ModsAtPlayDialog.Mods)] = mods, [nameof(ModsAtPlayDialog.Done)] = done });
        return await done.Task;
    }

    /// <summary>Before the game start that follows one whose graphics card was lost: the offer to turn the Performance renderer off, once. The game starts whatever the answer; closing the dialog keeps the renderer. Always true.</summary>
    public async Task<bool> CardLostFirst(ILauncherBridge bridge, Microsoft.Extensions.Localization.IStringLocalizer l)
    {
        if (bridge.RendererOffer() is { } text) bridge.AnswerRendererOffer(await Confirm(l[text].Value, yes: l["CardLost.TurnOff"].Value, no: l["CardLost.Keep"].Value));
        return true;
    }

    /// <summary>Before a game start with under 1 GB free on the system drive (#1707) the install check's warning in a Yes/No dialog: Start anyway starts, Cancel does not. False when the start must not go on; true at once when the drive has room.</summary>
    public async Task<bool> LowDiskFirst(ILauncherBridge bridge, Microsoft.Extensions.Localization.IStringLocalizer l) =>
        await Task.Run(bridge.LowSystemDisk) is not { } low || await Confirm(l.Text(low), yes: l["Maintenance.StartAnyway"].Value, no: l["Dialog.Cancel"].Value);

    /// <summary>Before a game start with the PC's clock more than a few minutes off the server's (#1748): what goes wrong and how to set the clock, in a Yes/No dialog: Start anyway starts, Cancel does not. False when the start must not go on; true at once with the clock in step or not measured.</summary>
    public async Task<bool> ClockFirst(ILauncherBridge bridge, Microsoft.Extensions.Localization.IStringLocalizer l) =>
        bridge.ClockOff() is not { } off || await Confirm(l[off < TimeSpan.Zero ? "Clock.Behind" : "Clock.Ahead", l.HoursMinutes((int)Math.Round(off.Duration().TotalMinutes))].Value,
            yes: l["Maintenance.StartAnyway"].Value, no: l["Dialog.Cancel"].Value);

    /// <summary>Before a hunt starts (docs/server.md#planned-downtime): in the last <see cref="PlannedMaintenance.Soon"/> before an announced downtime the player is asked to start anyway or wait. False when the start must not go on; true at once
    /// when no downtime is that near or the server does not answer.</summary>
    public async Task<bool> MaintenanceFirst(IMaintenanceService service, Microsoft.Extensions.Localization.IStringLocalizer l)
    {
        var now = DateTimeOffset.UtcNow;
        if (await service.GetAsync() is not { } plan || !plan.IsSoon(now)) return true;
        return await Confirm(l["Maintenance.Soon", Math.Max(1, (int)Math.Ceiling((plan.At - now).TotalMinutes))].Value, yes: l["Maintenance.StartAnyway"].Value, no: l["Maintenance.Wait"].Value);
    }

    /// <summary>Steam's Play button opens the launcher: the dialog opens when the launch option is not set (at most once a day, never after "don't ask again").</summary>
    async Task OfferSteamAsync(ISteamOptionService steam)
    {
        if (Type is null && await steam.DueAsync()) Show<SteamOptionModal>(); // not over another dialog: it comes at the next start
    }

    /// <summary>At the launcher's start: on the first start after the install, what an older setup left, if any (the "Older setup found" dialog), then Steam's dialog as <see cref="OfferSteamAsync"/>. The dialog answers by itself; the start does not wait for it.</summary>
    public async Task OfferCleanupAsync(ICleanupService cleanup, ISteamOptionService steam)
    {
        if (await cleanup.FindAsync() is not { } found) { await OfferSteamAsync(steam); return; }
        var done = new TaskCompletionSource(); // not a TaskCompletionSource<bool>: Close must not answer it, the dialog sets it after it has closed
        Show<OldSetupModal>(new Dictionary<string, object?> { [nameof(OldSetupModal.Found)] = found, [nameof(OldSetupModal.Done)] = done });
        _ = done.Task.ContinueWith(_ => OfferSteamAsync(steam), TaskScheduler.Default); // Steam's dialog opens only after this one is closed
    }

    /// <summary>After a sign-in: the one-time Discord invitation (the "Join the Discord" dialog) the first time the account is asked, never over another dialog (the launcher's first-start dialogs come first).</summary>
    // Another dialog opening while the server answers drops the invitation for good, the server having stored that the account was invited: accepted.
    // With a dialog already open the server is not asked, and the invitation comes at the next page load.
    public async Task OfferDiscordAsync(IDiscordInviteService invite)
    {
        if (Type is null && await invite.FirstAsync() && Type is null) Show<DiscordInviteModal>();
    }

    /// <summary>After the Discord invitation is closed, or at once when there is none: the one-time "Do you have a backup of your profile?" dialog, never over another dialog.</summary>
    // the restore offer is probably dropped the same way when a dialog opens while the server answers
    public async Task OfferRestoreAsync(IRestoreOfferService offer)
    {
        if (Type == typeof(DiscordInviteModal)) await WhenClosedAsync(() => Type != typeof(DiscordInviteModal));
        if (Type is null && await offer.FirstAsync() && Type is null) Show<RestoreOfferModal>();
    }

    /// <summary>After the other first-sign-in dialogs: the one-time "Send problem reports?" dialog (launcher only) while the player has not chosen yet, or its notice for a player who allowed automatic reports under an older text. It waits for the open dialog and for the game to close, and never replaces one.</summary>
    public async Task OfferReportConsentAsync(ILauncherBridge bridge)
    {
        bool Due() => bridge.ReportConsent == "unset" || bridge.ReportNoticeDue;
        if (!Due()) return;
        // never over another dialog or a running hunt
        while (Type is not null || GameRunning) await WhenClosedAsync(() => Type is null && !GameRunning);
        if (Due()) Show<ReportConsentModal>(); // he may have answered meanwhile, with "Report a problem"'s box
    }

    Task WhenClosedAsync(Func<bool> closed)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Watch() { if (closed()) { Changed -= Watch; done.TrySetResult(); } }
        Changed += Watch;
        return done.Task;
    }

    public void Alert(string text) => Show<AlertDialog>(new Dictionary<string, object?> { ["Text"] = text }, "alert");

    /// <summary>A refused game start: the text of its error key and, when the install check that refused it has a fix, that fix's button (<see cref="StartFailedDialog"/>); one whose game ended with a code that names its cause
    /// (<see cref="Result.Exit"/>, #1930) opens that cause's <see cref="GameExitDialog"/>.</summary>
    public void StartFailed(Result r)
    {
        if (r.Error == Result.Declined) return;
        if (r.Exit is { } exit) Show<GameExitDialog>(new Dictionary<string, object?> { [nameof(GameExitDialog.Exit)] = exit }, "alert");
        else Show<StartFailedDialog>(new Dictionary<string, object?> { [nameof(StartFailedDialog.Error)] = r.Error ?? "Launch.Failed", [nameof(StartFailedDialog.Link)] = r.Link }, "alert");
    }

    bool closingGame;
    volatile bool gameClosedByPlayer; // the close button ends the watched game: its exit is no news, the next start's is
    // also the one slot (Show, Close) with its pending exit: the exit's watch changes them from the thread pool, the pages from the renderer, so a dialog and the exit it stands for change together.
    // Nothing under it may wait for the UI thread (Dispatcher.Invoke, .Wait(), .Result): the UI thread takes it in Show, so that would deadlock. Changed's handlers may run under it (a Show inside ShowExit or the watch's lock), so they only post.
    readonly object gate = new();
    int watch; // the start whose exit is the news: an older start's watcher, finishing late, says nothing

    /// <summary>The button of an install check (<see cref="InstallCheck.Fix"/>): the "Game folder" window, Steam, closing the running game
    /// (<paramref name="closed"/> runs once it is closed: a refused start's dialog tells so; the player starts again from the page), the game's components installed, or the display's current mode written into the graphics file (a failure is shown like a refused start).</summary>
    public async Task FixAsync(string fix, ILauncherBridge bridge, Action? closed = null)
    {
        switch (fix)
        {
            case "choose-folder": Show<GameFolderModal>(); break;
            case "open-folder": bridge.OpenFolder("logs"); break; // the exe's folder, where the DLLs of the dlls check are
            case "open-steam": bridge.OpenExternal("steam://open/main"); break;
            // the launcher puts its steam_app_id (settings.json) in place of the placeholder
            case "verify-files": bridge.OpenExternal("steam://nav/games/details/{steam_app_id}"); break;
            case "install-runtimes": if (bridge.RunGameRuntimes() is { Ok: false } none) StartFailed(none); break;
            case "fix-display": if (bridge.FixDisplay() is { Ok: false } failed) StartFailed(failed); break;
            case "close-game" when !closingGame: // a second click while it closes would stop it twice
                closingGame = gameClosedByPlayer = true;
                if (Type == typeof(StartFailedDialog)) Close(); // its text and buttons would sit under the "Closing the game…" panel; the outcome opens its own dialog
                try
                {
                    var result = await bridge.CloseGameAsync();
                    if (!result.Ok) { gameClosedByPlayer = false; StartFailed(result); }
                    else closed?.Invoke();
                }
                finally { closingGame = false; }
                break;
        }
    }

    /// <summary>"Done hunting for now?" once the started game has closed (<see cref="ILauncherBridge.WhenGameExitsAsync"/>), whatever else is open then; none when the game never appeared.
    /// The old app opened it five seconds after the start: its texts then read like an error while the game loads, and players started it again.</summary>
    /// <param name="tutorial">A tutorial's start: watched for the failure dialogs, but a normal exit opens nothing, as before.</param>
    public void GameStarted(ILauncherBridge bridge, bool tutorial = false) => GameStarted(bridge.WhenGameExitsAsync(), tutorial);

    /// <summary>True from a start until its game has closed (the watch of the latest start has ended; <see cref="RunningGame"/>, which outlives this page).</summary>
    public bool GameRunning => game.Running;

    /// <summary>Raised when <see cref="GameRunning"/> changes (any thread).</summary>
    public event Action? GameRunningChanged { add => game.Changed += value; remove => game.Changed -= value; }

    /// <summary><see cref="GameStarted(ILauncherBridge, bool)"/> for the given watch of the start's game; the start and the dialog of an exit are serialized, so an older start's exit never shows after a newer start.</summary>
    public void GameStarted(Task<GameExit?> exits, bool tutorial = false)
    {
        int mine;
        var start = game.Started();
        Changed?.Invoke(); // a new run brings its start panel back
        lock (gate) { gameClosedByPlayer = false; mine = ++watch; }
        _ = exits.ContinueWith(ran =>
        {
            // also when the watch failed, and from a page that has been loaded again since; the panel goes with this start's game only (a newer start's keeps its own)
            var latest = game.Ended(start, ran.IsCompletedSuccessfully && ran.Result is not null);
            // an older run's exit never opens its dialog over a newer run
            if (!ran.IsCompletedSuccessfully || !latest) return;
            lock (gate) { if (mine == watch) ShowEnd(ran.Result, tutorial, start); }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>The game the launcher started has closed: after a real hunt "Done hunting for now?" (not after a <paramref name="tutorial"/>), within seconds of its start "The game closed right away" with the cause's one action (<see cref="GameExitDialog"/>),
    /// and the same dialog for an exit with one of the game's own codes (<see cref="GameExit.Cause"/>) or a direct start that could not connect, however long it took (it says what comes next); nothing when it never appeared (null).</summary>
    public void GameEnded(GameExit? exit, bool tutorial = false)
    {
        if (exit is null) return;
        game.DismissRun(); // not from a watch: the latest run
        ShowEnd(exit, tutorial, game.Run);
    }

    /// <summary>The automatic removal of the old connection setup (<see cref="GameExit.LegacyCleanup"/>) when Windows will ask: the launcher comes to the front with a popup that says so (<see cref="LegacyNoticeModal"/>); OK, × or Escape start the removal
    /// (once, by itself: <see cref="ILegacyCleanupService.RemoveAsync"/> writes its marker), then the dialog of the game's end opens as usual. The game's end is recorded as the pending exit first, so a page built again, another dialog that replaces the popup
    /// or the popup's close never loses the exit dialog or its automatic problem report; a replaced popup removes nothing and writes no marker (nor does the launcher closing): the next session that qualifies asks again.</summary>
    async Task ExplainThenRemoveAsync(ILegacyCleanupService cleanup, PendingExit pending, int run)
    {
        var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) // a dialog shown meanwhile comes before the popup and its pending exit or after both, never between them
        {
            Show<LegacyNoticeModal>(new Dictionary<string, object?> { [nameof(LegacyNoticeModal.Done)] = answered }, "alert");
            handled = pending; // this page owns the popup and the exit that follows it: HearExit leaves it alone
            game.RecordExit(run, pending);
        }
        cleanup.BringLauncherToFront();
        var removing = await answered.Task;
        if (removing) _ = cleanup.RemoveAsync();
        lock (gate) // a dialog that replaces the popup answers it before it is in place itself: wait for it, so the pending exit read below is its
        {
            if (removing) Close();
            else if (game.PendingExit is not null) return; // the exit dialog is open already (a page built again showed it)
            if (run == game.Run) ShowExit(pending, run); // not when a newer start has begun while the popup was open: its own end opens its own dialog
        }
    }

    void ShowEnd(GameExit? exit, bool tutorial, int run)
    {
        if (exit is null) return;
        Changed?.Invoke(); // the start panel (the router hint, the Steam note) is gone with the game (RunningGame.Ended): it must not stay over the dialog or on the page
        if (gameClosedByPlayer) return;
        if (exit.LegacyCleanup && !game.LauncherClosing && legacy is { Found.Count: > 0 })
        {
            // a session that connected directly: the old connection setup goes by itself and once. With the hosts block or the authority Windows asks, so a popup explains it first; the key and folder alone ask nothing
            if (legacy.Found.Any(part => part is "hosts" or "ca")) { _ = ExplainThenRemoveAsync(legacy, new(exit, tutorial), run); return; }
            _ = legacy.RemoveAsync();
        }
        ShowExit(new(exit, tutorial), run);
    }

    void ShowExit(PendingExit pending, int run)
    {
        var (exit, tutorial) = (pending.Exit, pending.Tutorial);
        lock (gate) // the dialog and its pending exit together, as the popup's
        {
            if (exit.Early || exit.Router || exit.Direct is not null || exit.Cause is not null) Show<GameExitDialog>(new Dictionary<string, object?> { [nameof(GameExitDialog.Exit)] = exit }, "alert");
            else if (!tutorial) Show<GameStartedModal>();
            else return;
            handled = pending;
            game.RecordExit(run, pending); // after Show, which clears it: a page built again shows the dialog that was not answered; not for an older run
        }
    }

    PendingExit? handled; // the pending exit this service has shown (or its popup holds), under gate

    /// <summary>#1749: the page that watched a game may be replaced during the hunt (the launcher builds the page again when it is shown with its drawing lost), so the exit is shown by the service of a page that is gone. The root component of the page on screen
    /// calls this when <see cref="RunningGame.ExitRecorded"/> is raised: it shows a pending exit this service has not shown yet; one it shows or holds itself (the popup, an answered dialog that replaced it) is left alone.</summary>
    public void HearExit()
    {
        PendingExit? pending;
        lock (gate) pending = ReferenceEquals(game.PendingExit, handled) ? null : game.PendingExit;
        if (pending is not null) ShowExit(pending, game.Run);
    }

    /// <summary>A page built again while the exit dialog of the last game was open (<see cref="RunningGame.PendingExit"/>) shows it again; the launcher's root component calls it once.</summary>
    public void Reshow()
    {
        if (game.PendingExit is { } pending) ShowExit(pending, game.Run);
    }

    /// <summary>The exit dialog asks before it sends the problem report by itself: true once per game end, however often the page is built again and the dialog shown again. A dialog that is not the pending exit may always send.</summary>
    public bool ClaimReportSend()
    {
        if (game.PendingExit is not { } pending) return true;
        if (pending.ReportSent) return false;
        pending.ReportSent = true;
        return true;
    }

    /// <summary>Yes/No dialog; true for Yes. With <paramref name="wait"/> seconds, Yes stays disabled with the seconds left on it until they have passed (the focus is on No); <paramref name="yes"/> and <paramref name="no"/> replace the buttons' texts. <paramref name="safe"/> is for a question whose Yes takes something away: the focus is on No and Escape answers No.</summary>
    public Task<bool> Confirm(string text, int wait = 0, string? yes = null, string? no = null, bool safe = false)
    {
        // never inline: the dialog closes itself after SetResult, which would close the next question the waiting code opens (#1748)
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Show<AlertDialog>(new Dictionary<string, object?> { ["Text"] = text, ["Answer"] = answer, [nameof(AlertDialog.Wait)] = wait, [nameof(AlertDialog.YesLabel)] = yes, [nameof(AlertDialog.NoLabel)] = no, [nameof(AlertDialog.Safe)] = safe }, "alert");
        return answer.Task;
    }
}
