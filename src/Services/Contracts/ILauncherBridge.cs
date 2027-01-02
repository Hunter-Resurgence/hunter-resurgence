namespace Resurgence.Services;

/// <summary>What a start's content step left for the game to mount: <paramref name="Version"/> of the permanent content package, from its files on disk, and the ids of the add-ons that are on and have everything they need in the folder.</summary>
public sealed record MountedContent(int Version, IReadOnlyList<string> Addons);

/// <summary>A report of the closed part for the server to count: <paramref name="Value"/> is <c>ran</c>, <c>missing</c> or <c>failed</c>, and <paramref name="Day"/> names the launcher version and UTC day it was taken for, so that the answer is about that day only.</summary>
public sealed record ClosedDayReport(string Value, string Day);

/// <summary>What only the launcher window can do; the website gets a stub that logs.</summary>
public interface ILauncherBridge
{
    /// <summary>The game the launcher started last has every lodge patch applied (the join, the mark and the far one): after a join the launcher says so to the server (<c>POST /auth/lodge_join</c>), which then lets the door page show this player the other players' lodges (#1311). The website never does.</summary>
    bool JoinsLodges => false;
    /// <summary>The profile's content folder holds an archive the game would find (the rule of hr_core's content folder patch): the most the launcher knows before it starts the game that it will mount the content, so a join says so (<c>species_content</c>). Whether the fixes then apply on this exe is told by the start itself (<see cref="GameLaunch.SpeciesReport"/>).</summary>
    bool HasContentFolder => false;
    /// <summary>The launcher's <c>hr_core.dll</c> accepts a signed payload (it was built with a payload key: it exports <c>payload_keyed</c>). When false a launch's payload is never fetched or handed over: the game starts with the seed and launch id only. The website's stub says false.</summary>
    bool AcceptsPayload => false;
    /// <summary>Asked after a start that succeeded: how the closed part (docs/hr-core.md) did in it, for the server to count; null once the server has counted this launcher version's UTC day or while a report of it is on its way, and always when the launcher expects no closed part. The website never has one.</summary>
    ClosedDayReport? TakeClosedReport() => null;
    /// <summary>Told once for every report <see cref="TakeClosedReport"/> gave: the server counted it (<paramref name="counted"/>), or did not, and then a later start of that day gives it again.</summary>
    void ClosedReportAnswered(ClosedDayReport report, bool counted) { }
    /// <summary>Opens a folder in Explorer; a failure is a <see cref="Result"/> whose Error is a text key (<c>Settings.NoFolder</c>).</summary>
    /// <param name="kind">game, screenshots or logs</param>
    Result OpenFolder(string kind);
    /// <summary>Shows a file in Explorer, selected in its folder (the saved problem report); a failure is a <see cref="Result"/> whose Error is a text key (<c>Report.ErrShow</c>), also when the file is gone.</summary>
    Result ShowFile(string path);
    /// <summary>The game install the launcher uses now, how it was found, and the other installs it saw; Folder null when none.</summary>
    GameInstallInfo GameInstall { get; }
    /// <summary>Opens a folder picker; the chosen folder must hold the game's exe (the folder itself or its install root); saved as the manual folder. Error: the Strings key <c>Settings.FolderNoGame</c> when the exe isn't there; a cancelled picker is not an error: Ok, nothing changes.</summary>
    Result ChooseGameFolder();
    /// <summary>Forgets the manual folder; detection goes back to Steam.</summary>
    void UseAutomaticGameFolder();
    /// <summary>Steam is installed on this PC: the "Install with Steam" button then opens Steam's install dialog, else it sends the player to Steam's download page.</summary>
    bool SteamInstalled => true;
    /// <summary>Looks for the game again, so that <see cref="GameInstall"/> and the install check see an install made meanwhile (the player installed it with Steam).</summary>
    void DetectGame() { }

    /// <summary>What Steam's files say about a game that was not found (docs/launcher.md#install-with-steam).</summary>
    Task<SteamGameState> ReadSteamGameAsync() => Task.FromResult(SteamGameState.Unknown);
    /// <summary>Clears a cache; a failure is a <see cref="Result"/> whose Error is a text key (<c>Settings.NoFolder</c>, <c>Settings.CacheGameRunning</c>, <c>Settings.CacheFailed</c>).</summary>
    /// <param name="kind">launcher or game</param>
    Result ClearCache(string kind);
    void OpenExternal(string url);
    /// <summary>Asked before the server's launch endpoint (#1832): the failure <see cref="StartGame"/> would give at once for a start that needs no server answer to be refused (another game runs, another start holds the lock, this launcher is already starting); null when none. A refused Play leaves no trace on the server.</summary>
    Result? RefuseStart() => null;
    /// <summary>Called after <see cref="RefuseStart"/> let a start go on and before the server's launch endpoint: the launcher brings its content packages to the server's signed list (docs/launcher.md#content-packages). <paramref name="addons"/> are the ids of the add-ons the player has on now (<see cref="IAddonsService"/>); the package of one that is off is not mounted. Returns what the game is to mount, for the join and the start's report; null when the version of the content is not known. Never fails; nothing by default.</summary>
    MountedContent? PrepareStart(IReadOnlyList<string> addons) => null;
    /// <summary>Starts the game client; a failure is a <see cref="Result"/> whose Error is a text key.</summary>
    Result StartGame(GameLaunch launch);
    /// <summary>Closes the game this launcher started like its window's × and stops it when it does not (also an error-reporting window that holds it); a game found running that this launcher did not start (another launcher's, Steam's) is never touched and fails with <c>Launch.OtherGame</c>. Starts nothing: the player starts again from the page. Fails when the game is still there: with <c>Launch.CloseDenied</c> when Windows refused to end it (it runs with administrator rights or for another user), else <c>Launch.CloseFailed</c>. An automatic repeat of the refused link would open the hunt in another reserve: the first game's end closes the hunt the second start had already opened.</summary>
    Task<Result> CloseGameAsync();
    /// <summary>Completes when the game the launcher started LAST has closed (after a 16010 fallback: the retry's process, never an exited one). Null when this launcher started none: a game found by its exe name is never watched.</summary>
    Task<GameExit?> WhenGameExitsAsync();
    /// <summary>Installs what Steam's first-time setup would, from the redistributables found in the game folder (<c>_CommonRedist</c> or the install's redist folder) or Steam's shared ones: Visual C++ 2010 and 2005 (x86) and DirectX June 2010, one after the other; Windows asks for the rights of each. A failure is a <see cref="Result"/> whose Error is a text key (<c>Launch.NoRuntimes</c> when there are none).</summary>
    Result RunGameRuntimes();
    /// <summary>The installers <see cref="RunGameRuntimes"/> started have ended, installed or not: the install check is worth running again.</summary>
    event Action? RuntimesInstalled { add { } remove { } }
    /// <summary>"Move them aside" (#1253): moves the extra <c>.dll</c> and the <c>.asi</c> files directly in the game folder (<see cref="ModFiles.Extra"/>, judged again now) to a new backup in the launcher's data folder, never a changed game DLL;
    /// refused with nothing moved when one is in use (<c>Mods.Locked</c>, its name). Error keys: <c>Mods.None</c>, <c>Mods.Locked</c>, <c>Mods.Exists</c>, <c>Mods.Failed</c>.</summary>
    FileMove MoveModFiles() => new(false, "Mods.Failed");
    /// <summary>"Put them back": moves the files of the newest backup (<see cref="MovedFiles"/>) back into the game folder byte for byte; refused with nothing moved when one of them is there now (<c>Mods.Exists</c>), or in use.</summary>
    FileMove RestoreModFiles() => new(false, "Mods.Failed");
    /// <summary>The newest backup of files moved out of the game folder that was not put back; null when none.</summary>
    MovedFiles? MovedFiles => null;
    /// <summary>Before a start (#1707): the install check's `disk` warning when the system drive has under 1 GB free (the game is likely to crash at start; the "Start anyway" dialog shows it); null otherwise.</summary>
    InstallCheck? LowSystemDisk() => null;
    /// <summary>Before a start: the text key of the offer to turn the Performance renderer off, when an earlier game's graphics card was lost on it, the renderer is still on and the player has not answered; null otherwise and on the website.</summary>
    string? RendererOffer() => null;
    /// <summary>The player's answer to that offer, which is then not made again: <paramref name="off"/> turns the Performance renderer off.</summary>
    void AnswerRendererOffer(bool off) { }
    /// <summary>Before a start (#1342): the extra files of the game folder the "Extra files" dialog names (<see cref="ModFiles.Extra"/>, as <see cref="MoveModFiles"/> judges them); null when there are none, or the player chose "Don't ask again" for exactly these (same names and sizes).</summary>
    ModFiles? ModsAtPlay() => null;
    /// <summary>The player's answer to the "Extra files" dialog: <paramref name="moved"/> (they were moved, then the game starts) or started anyway, then <paramref name="dontAsk"/> for these files. Logged in launcher.log and named in the problem report.</summary>
    void ModsAnswered(bool moved, bool dontAsk) { }
    /// <summary>The player closed the "Extra files" dialog (Escape, a click beside it, its help link) without an answer: nothing was started or moved. Logged and named in the problem report like an answer.</summary>
    void ModsClosed() { }

    /// <summary>This PC's clock minus the server's when it is more than 5 minutes off (#1748; positive: ahead, negative: behind); null in step, when the server's time is not known, and on the website.</summary>
    TimeSpan? ClockOff() => null;
    /// <summary>The names of the files the player chose "Don't ask again" for; null when none (Game settings offers <see cref="AskModsAgain"/>).</summary>
    IReadOnlyList<string>? IgnoredMods => null;
    /// <summary>Forgets <see cref="IgnoredMods"/>: the next Play with these files asks again.</summary>
    void AskModsAgain() { }
    /// <summary>Ctrl+D in the launcher window.</summary>
    void ToggleDevTools();
    /// <summary>The launcher has updated itself: start the new one.</summary>
    void RestartLauncher();
    /// <summary>The restart of an update the player asked for (#2041): false when it did not happen because a game runs now (the dialog says so). A bridge without a launcher always restarts.</summary>
    bool RestartForUpdate() { RestartLauncher(); return true; }
    /// <summary>The last game start the launcher watched; null before any.</summary>
    GameRun? LastRun { get; }
    /// <summary>True while a start waits for Steam to sign in (at most 20 s); the UI shows "Starting Steam…" and a Start without Steam button.</summary>
    bool WaitingForSteam { get; }
    /// <summary>Ends the wait at once: this start goes on without Steam.</summary>
    void StartWithoutSteam();
    /// <summary>Raised when <see cref="WaitingForSteam"/>, <see cref="ClosingGame"/>, <see cref="ContentDownload"/>, or <see cref="LastStartMode"/> changes (any thread).</summary>
    event Action? StartStateChanged;
    /// <summary>The text key of what the launcher is closing now: <c>Launch.ClosingPrevious</c> while a start waits for a game without a window to exit, <c>Launch.Closing</c> while <see cref="CloseGameAsync"/> works; null otherwise. Raises <see cref="StartStateChanged"/>.</summary>
    string? ClosingGame => null;
    /// <summary>How far the content download of the start that runs now is (bytes done of bytes to download, <c>Launch.ContentDownload</c>); null when none runs; 0 of 0 while the content step takes a while and has nothing to count yet (<c>Launch.ContentCheck</c>). Raises <see cref="StartStateChanged"/> when it changes.</summary>
    ContentDownload? ContentDownload => null;
    /// <summary>Ends that download: the start goes on with the content that is there, and what was loaded stays for the next time.</summary>
    void SkipContentDownload() { }
    /// <summary>The download of newly published content while the launcher is open, for its popup: bytes done of bytes to download; null when there is nothing to show (nothing to download, closed by the player, or a start has it). Raises <see cref="StartStateChanged"/> when it changes.</summary>
    ContentDownload? BackgroundContent => null;
    /// <summary>That download waits while the game runs.</summary>
    bool BackgroundContentPaused => false;
    /// <summary>The player closed the popup: it stays away until other content is published.</summary>
    void CloseBackgroundContent() { }
    /// <summary>"steam" or "nosteam" for the last start, null before any. A start that quit with 16010 (Steam missing) and was tried again reads "nosteam".</summary>
    string? LastStartMode { get; }
    /// <summary>Builds the problem report zip (never throws; a missing file is listed as missing).</summary>
    Task<ProblemReport> BuildReportAsync(string trigger);
    /// <summary>Sends a built report to the community server.</summary>
    Task<ReportSent> SendReportAsync(ProblemReport report);
    /// <summary>Copies the zip to the user's Downloads folder; returns the full path.</summary>
    string SaveReport(ProblemReport report);
    /// <summary>"unset" (never asked), "auto" (send after a failed start), "ask" (offer only). Stored in the launcher's prefs.</summary>
    string ReportConsent { get; set; }
    /// <summary>"auto" was chosen before the consent text named the dump of a hung game: the player is told before an automatic report takes one.</summary>
    bool ReportNoticeDue { get; }
    /// <summary>The player's answer to that notice.</summary>
    void AnswerReportNotice(string consent, bool withDump);
    /// <summary>Runs every install check (#631) and returns one result per check, in the order of the Id list; never throws.</summary>
    Task<IReadOnlyList<InstallCheck>> CheckInstallAsync();
    /// <summary>The fix of the <c>display</c> check (<c>fix-display</c>): writes the display's current mode into the graphics file that is full screen at a mode the display does not offer. A failure is a <see cref="Result"/> whose Error is a text key (<c>GameSettings.*</c>).</summary>
    Result FixDisplay();
}

/// <summary>A content download: the bytes done of the bytes to download.</summary>
public readonly record struct ContentDownload(long Done, long Total);
