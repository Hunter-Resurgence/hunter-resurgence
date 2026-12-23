using Resurgence.Services;

namespace Resurgence.Ui.Modals;

/// <summary>
/// Whether a game the launcher started still runs (#1171: the page stops its endless animations meanwhile, see the launcher's <c>Routes</c>). One per launcher, outside the page's scope, so a page
/// loaded again during a hunt (a language switch, a recovered renderer, GPU or browser process) still knows; the website, which starts no game, gets one per <see cref="ModalService"/>.
/// </summary>
public sealed class RunningGame
{
    readonly object gate = new();
    int latest;

    public bool Running { get; private set; }

    /// <summary>The player closed the launcher and chose to close the game too: the game's exit is no news, and nothing may start that needs the launcher to stay open (<see cref="GameExit.LegacyCleanup"/>).</summary>
    public volatile bool LauncherClosing;

    /// <summary>The exit dialog a game's end opened and nobody has answered (<see cref="ModalService.GameEnded"/>). A page built again (#1325: the launcher replaces its page control when it lost its drawing; also a language switch or a recovered renderer) has a new <see cref="ModalService"/> and shows it again (<see cref="ModalService.Reshow"/>). A new start, or any other dialog or closing it, clears it.</summary>
    public PendingExit? PendingExit { get; set; }

    // the start panel (SteamStart: the router hint, the Steam note) is gone for one run, from one page's click or timer or from the run's end (#1325). It is tied to the run, not to a page or to an event a page heard:
    // a page built again, a start made while no page listened, or an older run's late end cannot show or hide the panel of another run
    int goneRun = -1; // no run yet has its panel gone
    string? goneKey;

    /// <summary>The number of the latest start (<see cref="Started"/>); 0 before the first.</summary>
    public int Run { get { lock (gate) return latest; } }

    /// <summary>True when the start panel with the text <paramref name="key"/> was clicked away or timed out in the latest run, or that run has ended with its exit.</summary>
    public bool NoteGone(string? key)
    {
        lock (gate) return goneRun == latest && (goneKey is null || goneKey == key);
    }

    /// <summary>The panel with the text <paramref name="key"/> of run <paramref name="run"/> was clicked away or timed out; nothing when a newer run has started since. A new text in the same run (the direct connection's note after the Steam one) shows again.</summary>
    public void DismissNote(int run, string? key)
    {
        lock (gate) { if (run == latest) (goneRun, goneKey) = (run, key); }
    }

    /// <summary>The latest run's panel goes (a game's exit shown without its watch).</summary>
    public void DismissRun() { lock (gate) (goneRun, goneKey) = (latest, null); }

    /// <summary>Raised when <see cref="Running"/> changes (any thread).</summary>
    public event Action? Changed;

    /// <summary>Raised when a game's exit is recorded as the pending one (<see cref="RecordExit"/>, any thread, under the recording service's lock: handlers only post). The page on screen hears it even when the page that watched the game has been replaced since (#1749: the launcher builds the page again during a hunt), see <see cref="ModalService.HearExit"/>.</summary>
    public event Action? ExitRecorded;

    /// <summary>Raised when the running game showed a mission message (<see cref="NoteMissions"/>, any thread): the server has stored the progress by then.</summary>
    public event Action? MissionsChanged;

    public void NoteMissions() => MissionsChanged?.Invoke();

    /// <summary>A game was started: it runs until <see cref="Ended"/> is called with the number returned here.</summary>
    public int Started()
    {
        int start;
        lock (gate) { start = ++latest; Running = true; PendingExit = null; }
        Changed?.Invoke();
        return start;
    }

    /// <summary>The watch of start <paramref name="start"/> has ended: no game runs any more, unless a newer start was made since.</summary>
    /// <param name="exited">The game exited: its start panel goes with it (a game that never appeared leaves the panel to its click and timer).</param>
    /// <returns>True when <paramref name="start"/> is the latest start: an older run's end changes nothing, and its exit dialog is not shown.</returns>
    public bool Ended(int start, bool exited = false)
    {
        lock (gate)
        {
            if (start != latest) return false;
            Running = false;
            if (exited) (goneRun, goneKey) = (start, null);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Records the exit dialog of run <paramref name="run"/> as the pending one (<see cref="PendingExit"/>), unless a newer run has started.</summary>
    public bool RecordExit(int run, PendingExit pending)
    {
        lock (gate)
        {
            if (run != latest) return false;
            PendingExit = pending;
        }
        ExitRecorded?.Invoke();
        return true;
    }
}

/// <summary>The exit dialog of the game's last end (<see cref="RunningGame.PendingExit"/>). <see cref="ReportSent"/>: the dialog already sent the problem report by itself (the player agreed to that), so a page that shows it again does not send it a second time.</summary>
public sealed record PendingExit(GameExit Exit, bool Tutorial)
{
    public bool ReportSent { get; set; }
}
