using System.Diagnostics;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Resurgence.Services.Mocks;
using Resurgence.Ui.Modals;

namespace Resurgence.Launcher;

/// <summary>The launcher's bridge: StartGame, the install check, the folder buttons and the cache buttons are real, the rest is still the mock's.</summary>
/// <param name="appData">%APPDATA%; the game's cache is under its product folder.</param>
/// <param name="pictures">The Pictures folder; the game's screenshots are under its product folder.</param>
/// <param name="clearBrowser">Clears the launcher's own browser cache.</param>
/// <param name="start">Starts the client without the direct connection (a test's start, when <paramref name="direct"/> is null); null when it does not start.</param>
/// <param name="steam">What a start asks of Steam (docs/launcher.md, "Starting the game").</param>
/// <param name="poll">The step of every wait: for the game to appear, for Steam to sign in, for the client to quit.</param>
/// <param name="steamWait">How long a start waits for a Steam that is installed but has nobody signed in (20 s).</param>
/// <param name="quitWithin">How long a start with Steam is watched for the client to quit at once (5 s).</param>
/// <param name="earlyWithin">A game that ends within this long of its start closed right away (20 s).</param>
/// <param name="routerWithin">A game that ends within this long of its start can have been closed during the router search (<see cref="GameExit.Router"/>, 60 s).</param>
/// <param name="runInstaller">Runs one redistributable with its switches and completes when it is done (Windows asks for its rights); null: the mock's.</param>
/// <param name="clock">The PC's clock against the server's; an early exit 0 names the clock only when it is off (<see cref="GameExit.ClockAhead"/>), and a direct start hands the server's time to hr_core (<see cref="HrCore"/>). Null: never, and no time.</param>
/// <param name="processes">The client's processes with their main windows; null: none is known to have a window.</param>
/// <param name="bringToFront">Shows a client window over the others.</param>
/// <param name="stopClient">Closes the game this launcher started and stops it when it stays (<see cref="GameFiles.StopGameAsync"/>); true: Windows refused to end it (access denied). Null: nothing is closed.</param>
/// <param name="startWithSteam">The Game settings' box "Start the game using Steam"; false: every start goes without Steam. Null: checked.</param>
/// <param name="memoryEvery">How often the watch logs the running game's memory (<see cref="GameMemory"/>); 30 s when null.</param>
/// <param name="display">Before a start (<c>/steam</c> or not): writes the graphics file for the display mode (<see cref="GameSettingsService.PrepareStart"/>); true when the game's window is to be made borderless.</param>
/// <param name="direct">Decides at each start where the game is pointed, or that it cannot start (docs/launcher.md#direct-connection); null: every start is <paramref name="start"/>.</param>
/// <param name="startDirect">Starts the known exe directly, pointed at the given name, with the start's <see cref="GameLaunch"/> and the server's time in seconds since 1970 (0: not known) (<see cref="GameProcess.StartDirect"/>); null: no direct start.</param>
/// <param name="leftOverWithin">How long a start waits for a client without a window to exit before it is a left-over copy (20 s; <see cref="WaitForPrevious"/>).</param>
/// <param name="noWindowWithin">A game started without Steam that shows no window this long after its start is ended by the watch (<see cref="NoWindowWithin"/>, 60 s); the game's window is normally there within seconds.</param>
/// <param name="connectEvery">The wait between two reads of a direct start's game for its connect result; null: <see cref="GameConnect"/>'s own (50 ms for the first 15 s, then 250 ms).</param>
/// <param name="winHttp">The PC's WinHTTP setup, recorded for a direct session that did not connect (<see cref="WinHttpSetup.Describe"/>); null: not recorded.</param>
/// <param name="availableMemory">The physical memory Windows has available now, in bytes (<see cref="GameMemory.AvailablePhysical"/>); null when unknown or not asked. Below <see cref="GameMemory.StartNeeds"/> a start is refused (<c>Launch.LowMemory</c>): the game quits by itself at once.</param>
/// <param name="movedFiles">The folder of the backups of files moved out of the game folder (<see cref="GameFolderMods.RootNextTo"/>); null: the mock's.</param>
/// <param name="blocks">Whether the running game refuses this (Play, clearing the game cache): <see cref="GameFiles.ClientBlocks"/> ends a client of this launcher's that Windows' error-reporting window holds (a crashed game, #1325, #1551) and then says whether one still runs. Null: <paramref name="isRunning"/>.</param>
/// <param name="modsWithin">An abort (exit code 3221226505) within this long of the start, with files in the game folder a clean install does not have, is cause <c>mods</c> (<see cref="ModsWithin"/>, 60 s).</param>
/// <param name="prefs">The launcher's choices: the answer to the "Extra files" dialog and the files it is not asked again for (<see cref="Prefs.ModsAnswer"/>, <see cref="Prefs.ModsIgnored"/>); null: the mock's.</param>
/// <param name="savePrefs">Writes <paramref name="prefs"/> to launcher.json.</param>
/// <param name="dpiAware">Whether Windows treats the exe as DPI-aware (<see cref="DpiCompat.Aware"/>); false: a Borderless start does not use the frameless start patch hr_core applies (docs/hr-core.md). Null: it does.</param>
/// <param name="legacyDue">After a session of a game this launcher started (its connection, how long it ran): whether the removal of the old connection setup runs now (<see cref="LegacyCleanup.Due"/>, <see cref="GameExit.LegacyCleanup"/>); null: never.</param>
/// <param name="dxvk">The Vulkan renderer (docs/launcher.md#vulkan-renderer-dxvk, <see cref="Launcher.Dxvk"/>): decided and put in the game folder before each start; a game that closes while it starts on DXVK turns it off for this PC (<see cref="GameExit.DxvkOff"/>). Null: never.</param>
/// <param name="lostCardAfter">How long the window of a game on DXVK whose log says the graphics card was lost (<see cref="Launcher.Dxvk.CardLost"/>) has not responded before the game is closed (cause <c>cardlost</c>); default <see cref="HangWatch.NotResponding"/>.</param>
/// <param name="scanWithin">The hard limit of the process list read once the game has exited (verifying its leftover helpers); default <see cref="ScanWithin"/>.</param>
/// <param name="blocksReadOnly">The same question for <see cref="RefuseStart"/>, which ends nothing (#1832): no error-reporting window or held game is cleaned up before the server has answered. Null: <paramref name="isRunning"/>.</param>
/// <param name="owner">The game this launcher started (<see cref="GameOwner"/>): the only one it closes, ends, watches or brings forward; a game it did not start only blocks a start (<c>Launch.OtherGame</c>). Null: a bridge of its own.</param>
/// <param name="copies">Every process of the exe with its parent and start (<see cref="ClientCopies.Read"/>): what tells the leftover children of a game this launcher started (its browser helpers, after the game quit or crashed) from another launcher's game. Null: none is known to be the launcher's.</param>
/// <param name="stopCopies">Ends those leftover copies, true when Windows refused (<see cref="GameFiles.StopCopiesAsync"/>). Null: none is ended.</param>
/// <param name="steamGame">What Steam's files say about a game that was not found (<see cref="SteamGameFiles"/>); null: <paramref name="rest"/>'s answer.</param>
/// <param name="startLock">Takes the game-start lock (<see cref="GameStartLock.TryTake"/>), held through a whole start and a move of the game folder's files; null from it: another start holds it and this one is refused (<c>Launch.OtherGame</c>). Null function: no lock.</param>
public sealed class LauncherBridge(Func<GameInstall?> install, ILauncherBridge rest, Func<string, bool> isRunning, Func<ProcessStartInfo, GameProcess?> start, SteamProbes steam, string? steamAppId, Func<bool>? restart = null, TimeSpan? poll = null,
    RunHistory? history = null, ProblemReporter? reports = null, Action<string>? openFolder = null, Action<string>? showFile = null, string? appData = null, string? pictures = null, Func<Task>? clearBrowser = null,
    Func<GameInstallInfo>? gameInstall = null, Func<Result>? chooseFolder = null, Action? useAutomatic = null, InstallChecks? checks = null, TimeSpan? steamWait = null, TimeSpan? quitWithin = null,
    Settings? settings = null, ILogger? log = null, TimeSpan? earlyWithin = null, Func<string, string, Task>? runInstaller = null, ServerClock? clock = null,
    Func<string, IReadOnlyList<ClientProcess>>? processes = null, Action<nint>? bringToFront = null, Func<GameProcess, TimeSpan, Task<bool>>? stopClient = null, Func<bool, (bool Borderless, string? Error)>? display = null, Func<bool>? startWithSteam = null, TimeSpan? memoryEvery = null, Action? detectGame = null,
    DirectMode? direct = null, Func<ProcessStartInfo, string, GameLaunch, long, GameStart>? startDirect = null, TimeSpan? connectEvery = null, Func<string>? winHttp = null, TimeSpan? leftOverWithin = null, TimeSpan? noWindowWithin = null, TimeSpan? routerWithin = null, Func<long?>? availableMemory = null,
    string? movedFiles = null, TimeSpan? modsWithin = null, Func<string, bool>? blocks = null, Func<string, bool>? blocksReadOnly = null, TimeSpan? scanWithin = null, Prefs? prefs = null, Action? savePrefs = null, Func<string?, TimeSpan, bool>? legacyDue = null, Dxvk? dxvk = null, Func<string, bool>? dpiAware = null,
    GameOwner? owner = null, Func<SteamGameState>? steamGame = null, Func<IDisposable?>? startLock = null, Func<string, IReadOnlyList<ClientCopy>>? copies = null, Func<IReadOnlyList<ClientCopy>, TimeSpan, Task<bool>>? stopCopies = null, ContentPackages? content = null,
    Func<int, int, Func<bool>, TimeSpan, bool, Task>? gamma = null, Func<int>? gammaRun = null, Action? missionsChanged = null, TimeSpan? contentNoticeAfter = null, Func<string?>? session = null, ClosedPart? closed = null, TimeSpan? lostCardAfter = null) : ILauncherBridge
{
    readonly GameOwner owner = owner ?? new();

    /// <param name="cookie">The community server's session; registered only with <c>server_url</c>.</param>
    public LauncherBridge(LauncherEnv env, ILogger<MockLauncherBridge> log, ILogger<LauncherBridge> bridgeLog, LauncherUpdater? updater = null, ServerCookie? cookie = null, RunningGame? running = null) : this(() => env.Install, new MockLauncherBridge(log),
        GameFiles.ClientRunning, info => GameProcess.Start(info, bridgeLog), SteamProbes.Real, env.Settings.SteamAppId, updater is null ? null : updater.ApplyAndRestart,
        history: new RunHistory(RunHistory.PathNextTo(env.PrefsPath), bridgeLog), reports: Reporter(env, cookie), openFolder: LauncherEnv.OpenFolder, showFile: LauncherEnv.ShowFile, appData: GameFiles.AppData,
        pictures: Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), clearBrowser: MainWindow.ClearBrowserCache,
        gameInstall: () => env.GameInstallInfo, chooseFolder: () => env.ChooseGameFolder(env.PickFolder), useAutomatic: env.UseAutomaticGameFolder, checks: env.Checks, settings: env.Settings, log: bridgeLog, runInstaller: RunInstaller, clock: env.Clock,
        processes: GameFiles.ClientProcesses, bringToFront: GameProcess.BringToFront, stopClient: (game, grace) => GameFiles.StopGameAsync(game, grace, bridgeLog),
        display: new GameSettingsService(env.Settings, env.Prefs, GameFiles.AppData, env.Save, clientExe: () => env.Install?.ClientExe, compat: Microsoft.Win32.Registry.CurrentUser, machineCompat: Microsoft.Win32.Registry.LocalMachine, log: bridgeLog, dxvkOn: () => env.Dxvk.Last is { RunsOnDxvk: true }).PrepareStart, startWithSteam: () => env.Prefs.StartWithSteam, detectGame: env.Detect,
        steamGame: SteamGame(env),
        direct: env.Direct, startDirect: (info, host, launch, now) => GameProcess.StartDirect(info, env.Settings.GameWebHost!, host, env.Prefs.Compression, launch, now, bridgeLog), winHttp: WinHttpSetup.Describe, availableMemory: GameMemory.AvailablePhysical,
        movedFiles: GameFolderMods.RootNextTo(env.PrefsPath), blocks: exe => GameFiles.ClientBlocks(exe, bridgeLog, own: GameOwner.Launcher.Ids), blocksReadOnly: exe => GameFiles.ClientBlocks(exe, bridgeLog), prefs: env.Prefs, savePrefs: env.Save, legacyDue: env.Legacy.Due, dxvk: env.Dxvk,
        dpiAware: exe => DpiCompat.Aware(Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine, exe), owner: GameOwner.Launcher, startLock: () => GameStartLock.TryTake(),
        copies: exe => ClientCopies.Read(exe), stopCopies: (left, grace) => GameFiles.StopCopiesAsync(left, grace, bridgeLog), content: env.Content,
        gamma: (run, pid, running, step, windowed) => Gamma.KeepAsync(Borderless.Win32, env.Gamma, () => Gamma.Read(env.Settings.OptionsFile is { } f ? Path.Combine(GameFiles.AppData, f) : null), pid, running, step, run: run, windowed: windowed), gammaRun: env.Gamma.Begin,
        missionsChanged: running is null ? null : running.NoteMissions, session: () => cookie?.Value, closed: env.Closed) =>
        // a launcher update goes first
        StartBackgroundContent(updater is null ? null : () => updater.Pending || updater.Checking, metered: MeteredNetwork.Now);

    static Func<SteamGameState> SteamGame(LauncherEnv env)
    {
        var files = new SteamGameFiles();
        return () => files.Read(env.SteamPath, env.Settings.SteamAppId, Steam.ActiveAccount());
    }

    static ProblemReporter Reporter(LauncherEnv env, ServerCookie? cookie)
    {
        var history = new RunHistory(RunHistory.PathNextTo(env.PrefsPath), env.Log);
        // the graphics file the Game settings dialog edits (GameSettingsService) and the options file the game writes
        var settings = new[] { env.Settings.GraphicsFile, env.Settings.GraphicsFileNoSteam, env.Settings.OptionsFile }.OfType<string>().Select(f => Path.Combine(GameFiles.AppData, f)).ToList();
        var http = env.Settings.ServerUrl is { } server ? LauncherServices.ServerClient(server, TimeSpan.FromMinutes(2)) : null;
        // Build runs off the UI thread (ProblemReporter.BuildAsync), so waiting for the checks is fine here
        return new(new Diagnostics(() => env.Install, settings, env.Version, history.Load, installChecks: () => env.Checks.RunAsync(false).GetAwaiter().GetResult(), launcherLog: LauncherLog.Default.FilePath,
            connection: () => env.Install is { } g ? env.Direct.Describe(g.ClientExe) : null, clockOffset: () => env.Clock.Offset,
            movedFiles: () => GameFolderMods.Newest(GameFolderMods.RootNextTo(env.PrefsPath), env.Install is { } g ? Path.GetDirectoryName(g.ClientExe) : null),
            webView2: () => Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString(), clientCopies: exe => ClientCopies.Read(exe, true), renderer: env.Dxvk.Describe, dxvkLogs: env.Dxvk.Logs, launcherSettings: () => Prefs.Read(env.PrefsPath) is { } saved ? env.Prefs.WithSkipPatchesOf(saved) : null, contentFolder: ContentPackages.DefaultFolder, closedPart: () => env.Closed.Summary), env.Prefs, env.Save, http, cookie);
    }

    /// <summary>The last game start this watcher saw; null before any.</summary>
    public GameRun? LastRun { get; private set; }

    /// <summary>
    /// The client's arguments: the switch that turns the game's crash reporter off (<see cref="NoCrashReports"/>: no hosts block sends its reports, with the player's id, to the original third-party service any more; the start patches the
    /// reporter's call to send them to the community server instead, a fix hr_core applies: docs/hr-core.md), the switches for the game's browser (<see cref="BrowserSwitches"/>; the game's own parser reads only the tokens that start with <c>/</c>, its browser
    /// the ones that start with <c>--</c>), with a bigger page size the switches for it (<see cref="PageSizeSwitches"/>), the server, a random number with bit 128 clear, and <c>/steam</c> when the game starts with Steam.
    /// </summary>
    public static string Arguments(string url, int param, bool steam, int pageSize = 100) => $"{NoCrashReports} {BrowserSwitches}{PageSizeSwitches(pageSize)} /connect:{url} /param:{param & int.MaxValue & ~128}{(steam ? " /steam" : "")}";

    /// <summary>The browser switches for in-game pages drawn at <paramref name="percent"/> (Game settings, #1972), with a leading space; "" at 100 and for any value the dialog does not offer, so that start is as without the setting.
    /// It turns on the browser's handling of a page's viewport tag and sets its default size of fixed-width text to a number that stands for the size (14: 125, 15: 150), which the served <c>/client</c> reads back: a private signal between
    /// launcher and page, the only one that reaches it (docs/server.md), so a server that does not know it serves the page as before. No spaces: the game reads the same command line.</summary>
    static string PageSizeSwitches(int percent) => GameOptions.PageSizeOr100(percent) switch { 125 => 14, 150 => 15, _ => 0 } is var mark && mark == 0 ? ""
        : $" --blink-settings=viewportEnabled=true,viewportMetaEnabled=true,defaultFixedFontSize={mark}";

    /// <summary>The command-line switch the game's crash reporter checks: with it the reporter never starts.</summary>
    public const string NoCrashReports = "-nosentry";

    /// <summary>Chromium switches for the game's embedded browser: four that ask it not to run its background services and <c>--no-pings</c> (issue #1132; whether its requests to Google stop was not shown), and <c>--disable-quic</c> (issue #1324):
    /// the in-game pages come through the server's CDN, which offers HTTP/3 (QUIC, over UDP); with it a path that drops or delays UDP is suspected of holding a page's load for seconds (the black screen) and ending it as failed (the game's "Error!" page). Not proven; without QUIC the browser uses TCP. <c>--disable-features=DnsOverHttps</c> is not among them: the game's browser drops it.</summary>
    public const string BrowserSwitches = "--disable-background-networking --disable-component-update --disable-sync --disable-client-side-phishing-detection --no-pings --disable-quic";

    public bool JoinsLodges => lodges;
    public bool HasContentFolder => HrCore.HasContent(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LauncherProfile.Current);
    public bool AcceptsPayload => HrCore.AcceptsPayload();

    string? startPart; // of the start under way; only the StartGame that holds `starting` touches it
    public ClosedDayReport? TakeClosedReport() => closed?.TakeReport(DateTimeOffset.UtcNow);
    public void ClosedReportAnswered(ClosedDayReport report, bool counted) => closed?.ReportAnswered(report, counted);
    volatile bool lodges;

    public GameInstallInfo GameInstall => gameInstall?.Invoke() ?? rest.GameInstall;
    public bool SteamInstalled => steam.Installed();
    public void DetectGame() => detectGame?.Invoke();
    // off the caller's (the screen's) thread: it reads files
    public Task<SteamGameState> ReadSteamGameAsync() => steamGame is null ? rest.ReadSteamGameAsync() : Task.Run(steamGame);
    bool opened;
    /// <summary>All fourteen checks; the game-running check only on the first call (the launcher's own start is what runs the game afterwards).</summary>
    public Task<IReadOnlyList<InstallCheck>> CheckInstallAsync()
    {
        if (checks is null) return rest.CheckInstallAsync();
        var opening = !opened;
        opened = true;
        return checks.RunAsync(opening);
    }
    public InstallCheck? LowSystemDisk() => checks is null ? rest.LowSystemDisk() : checks.LowSystemDisk();
    public TimeSpan? ClockOff() => clock?.Ahead;
    public Result FixDisplay() => checks?.FixDisplay() ?? rest.FixDisplay();

    public Result ChooseGameFolder() => chooseFolder?.Invoke() ?? rest.ChooseGameFolder();
    public void UseAutomaticGameFolder() { if (useAutomatic is null) rest.UseAutomaticGameFolder(); else useAutomatic(); }
    /// <summary>
    /// game: the game folder; logs: the client's folder, where the game writes its logs (the exe's own folder); screenshots: <c>Pictures\&lt;product&gt;\Screenshots</c>, or when the game
    /// has made none yet, the nearest folder above it that exists. A folder that does not exist (and no game found) is <c>Settings.NoFolder</c>.
    /// </summary>
    public Result OpenFolder(string kind)
    {
        if (install() is not { } g || openFolder is null || pictures is null) return Result.Fail("Settings.NoFolder");
        var shots = Path.Combine(pictures, Product(g));
        var dir = kind switch
        {
            "game" => g.Folder,
            "logs" => Path.GetDirectoryName(g.ClientExe),
            "screenshots" => new[] { Path.Combine(shots, "Screenshots"), shots, Path.GetDirectoryName(shots) }.FirstOrDefault(Directory.Exists),
            _ => null,
        };
        if (dir is null || !Directory.Exists(dir)) return Result.Fail("Settings.NoFolder");
        openFolder(dir);
        return Result.Success;
    }

    /// <summary>Shows a file in Explorer; <c>Report.ErrShow</c> when it is gone or Windows refuses.</summary>
    public Result ShowFile(string path)
    {
        if (showFile is null) return rest.ShowFile(path);
        if (!File.Exists(path)) return Result.Fail("Report.ErrShow");
        try { showFile(path); return Result.Success; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return Result.Fail("Report.ErrShow"); }
    }

    /// <summary>The game's per-user folder in %APPDATA% and Pictures is named like its exe without the extension.</summary>
    static string Product(GameInstall g) => Path.GetFileNameWithoutExtension(g.ClientExe);

    // the client's browser keeps its profile in cache\ (or cache_local, cache_dev, cache_beta by the server it connects to); in it, the cache folders hold files only the browser can rebuild.
    // Cookies, local storage and settings live in other folders of the profile and stay.
    static readonly string[] CacheRoots = ["cache", "cache_local", "cache_dev", "cache_beta"];
    static readonly string[] CacheFolders = ["Cache", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "ShaderCache", "GraphiteDawnCache"];

    /// <summary>
    /// game: deletes the cache folders of the game's browser (never cookies, local storage or settings); refused while the game runs (<c>Settings.CacheGameRunning</c>), and
    /// <c>Settings.CacheFailed</c> when a folder could not be deleted (the rest is still cleared). launcher: the launcher's own browser clears its disk and cache storage while running (cookies and
    /// local storage stay); ponytail: not awaited (the bridge is synchronous and runs on the UI thread), so a failure there is not reported.
    /// </summary>
    public Result ClearCache(string kind)
    {
        if (kind == "launcher")
        {
            if (clearBrowser is null) return Result.Fail("Settings.CacheFailed");
            _ = ClearBrowser(clearBrowser);
            return Result.Success;
        }
        if (kind != "game" || appData is null) return Result.Fail("Settings.CacheFailed");
        if (install() is not { } g) return Result.Fail("Settings.NoFolder");
        if (Blocks(g.ClientExe)) return Result.Fail("Settings.CacheGameRunning");
        var failed = false;
        foreach (var root in CacheRoots)
            foreach (var profile in new[] { "", "Default" })
                foreach (var name in CacheFolders)
                {
                    var dir = Path.Combine(appData, Product(g), root, profile, name);
                    try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
                }
        return failed ? Result.Fail("Settings.CacheFailed") : Result.Success;
    }

    static async Task ClearBrowser(Func<Task> clear)
    {
        try { await clear(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    /// <summary>
    /// Opens an <c>https://</c> or <c>steam://</c> address with Windows (the browser, Steam), or exactly <c>windowsdefender://appbrowser</c> (Windows Security's app control page); any other address is ignored, and so is a failure to open. The text <c>{steam_app_id}</c> in the address is replaced by
    /// <c>steam_app_id</c> of settings.json (an address that names it without one is ignored): the id is configuration, not code.
    /// </summary>
    public void OpenExternal(string url)
    {
        if (openFolder is null) { rest.OpenExternal(url); return; }
        const string Id = "{steam_app_id}";
        if (url.Contains(Id, StringComparison.Ordinal)) url = steamAppId is null ? "" : url.Replace(Id, steamAppId, StringComparison.Ordinal);
        Uri? u = null;
        if (url != AppControl && (!Uri.TryCreate(url, UriKind.Absolute, out u) || u.Scheme is not ("https" or "steam"))) return;
        try { openFolder(u?.AbsoluteUri ?? url); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    /// <summary>The game folder the files are moved out of and back into: the folder of the game's exe.</summary>
    string? GameDir => install() is { } g ? Path.GetDirectoryName(g.ClientExe) : null;

    // only a folder of the clean list's build (GameFolderMods.Judges): another build's own DLLs are never moved
    public FileMove MoveModFiles() => movedFiles is null ? rest.MoveModFiles()
        : install() is { } g && GameFolderMods.Judges(g.ClientExe, startBuild) ? Guard(() => Locked(() => GameFolderMods.Move(Path.GetDirectoryName(g.ClientExe)!, movedFiles, DateTimeOffset.Now, log))) : new(false, "Mods.None");
    public FileMove RestoreModFiles() => movedFiles is null ? rest.RestoreModFiles() : GameDir is { } dir ? Guard(() => Locked(() => GameFolderMods.Restore(dir, movedFiles, log))) : new(false, "Settings.NoFolder");

    // #1812: the game folder is written by one launcher at a time: a move of its files waits for no start, it is refused while another launcher is starting its game
    FileMove Locked(Func<FileMove> move)
    {
        using var held = TakeStartLock();
        if (startLock is not null && held is null)
        {
            log?.LogWarning("The files were not moved: another launcher is starting the game");
            return new(false, "Mods.Failed");
        }
        return move();
    }
    public MovedFiles? MovedFiles => movedFiles is null ? rest.MovedFiles : GameFolderMods.Newest(movedFiles, GameDir);

    // #1342: what ModsAtPlay offered, kept for the answer: the files' key (names and sizes) and names
    (string Key, IReadOnlyList<string> Names)? offered;

    public string? RendererOffer() => prefs is null ? rest.RendererOffer() : prefs is { Dxvk: true, CardLost: { } how } ? how == "closed" ? "CardLost.Offer" : "CardLost.OfferFroze" : null;

    public void AnswerRendererOffer(bool off)
    {
        if (prefs is null) { rest.AnswerRendererOffer(off); return; }
        prefs.CardLost = null;
        if (off) prefs.Dxvk = false;
        savePrefs?.Invoke();
        log?.LogInformation("After a lost graphics card the player {Answer} the Performance renderer", off ? "turned off" : "kept");
    }

    public ModFiles? ModsAtPlay()
    {
        if (movedFiles is null || prefs is null) return rest.ModsAtPlay();
        offered = null;
        if (install() is not { } g || FindMods(g) is not { Extra.Count: > 0 } mods) return null;
        string key;
        try { key = GameFolderMods.Key(Path.GetDirectoryName(g.ClientExe)!, mods.Extra); }
        catch (IOException) { return null; } // a file went between the listing and its size: the start goes on
        if (key == prefs.ModsIgnored)
        {
            log?.LogInformation("Play with extra files in the game folder ({Files}): not asked, the player chose not to be asked again for these files", string.Join(", ", mods.Extra));
            return null;
        }
        offered = (key, mods.Extra);
        return new(mods.Extra, []); // a changed game DLL is not moved and does not ask (Steam's verify puts it right)
    }

    public void ModsAnswered(bool moved, bool dontAsk)
    {
        if (movedFiles is null || prefs is null) { rest.ModsAnswered(moved, dontAsk); return; }
        Record(moved ? "moved them out of the game folder" : dontAsk ? "started anyway, not asking again for these files" : "started anyway", !moved && dontAsk);
    }

    public void ModsClosed()
    {
        if (movedFiles is null || prefs is null) { rest.ModsClosed(); return; }
        Record("closed the dialog, the game did not start", false);
    }

    // the answer of the last offer: launcher.log, the report's line and, for "Don't ask again", the set
    void Record(string answer, bool ignore)
    {
        if (offered is not var (key, names)) return;
        var files = string.Join(", ", names);
        log?.LogInformation("Play with extra files in the game folder ({Files}): the player {Answer}", files, answer);
        prefs!.ModsAnswer = $"{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm zzz", System.Globalization.CultureInfo.InvariantCulture)}: {answer}: {files}";
        if (ignore) prefs.ModsIgnored = key;
        savePrefs?.Invoke();
    }

    public IReadOnlyList<string>? IgnoredMods => prefs is null ? rest.IgnoredMods : prefs.ModsIgnored is { } k ? [.. k.Split('|').Select(f => f[..f.LastIndexOf(':')])] : null;
    public void AskModsAgain()
    {
        if (prefs is null) { rest.AskModsAgain(); return; }
        prefs.ModsIgnored = null;
        savePrefs?.Invoke();
    }

    // a folder that cannot be listed or a backup folder that cannot be made: nothing was moved
    static FileMove Guard(Func<FileMove> move)
    {
        try { return move(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, "Mods.Failed"); }
    }

    /// <summary>The files of the game folder a clean install does not have, for the exit dialog; null when there are none, the folder cannot be read or the game is not of the clean list's build (<see cref="GameFolderMods.Judges"/>).</summary>
    ModFiles? FindMods(GameInstall g)
    {
        if (!GameFolderMods.Judges(g.ClientExe, startBuild)) return null;
        try { return GameFolderMods.Find(Path.GetDirectoryName(g.ClientExe)!); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    const string AppControl = "windowsdefender://appbrowser";

    /// <summary>
    /// Runs the installers <see cref="Runtimes"/> picks one after the other, off the calling thread (a rejected rights prompt ends the rest). <c>Launch.NoRuntimes</c> when there are none.
    /// </summary>
    public Result RunGameRuntimes()
    {
        if (runInstaller is null) return rest.RunGameRuntimes();
        IReadOnlyList<(string File, string Args)> files;
        try { files = install() is { } g ? Runtimes(g.Folder) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return Result.Fail("Launch.NoRuntimes"); }
        if (files.Count == 0) return Result.Fail("Launch.NoRuntimes");
        // a second press while the installers run starts no second chain
        if (Interlocked.Exchange(ref installing, 1) == 1) return Result.Success;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var (file, args) in files)
                    try { await runInstaller(file, args); }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { log?.LogWarning("A game component was not installed: {Error}", e.Message); return; }
            }
            finally
            {
                Interlocked.Exchange(ref installing, 0);
                RuntimesInstalled?.Invoke();
            }
        });
        return Result.Success;
    }

    int installing;
    public event Action? RuntimesInstalled;

    /// <summary>
    /// What Steam's first-time setup installs for the 32-bit game, from the first redist folder that has any (<c>_CommonRedist</c> or <c>redist</c> in the game folder, else Steam's shared <c>_CommonRedist</c> beside the
    /// game's library folder), in this order and only the ones present: Visual C++ 2010 and 2005 (<c>vcredist/&lt;year&gt;/vcredist_x86.exe</c>), then DirectX's <c>DirectX/*/DXSETUP.exe</c>. Never the x64, 2012 or 2022 ones
    /// (the game ships the 2015-2022 DLLs). <c>/passive</c> (progress, no questions) is the 2010 installer's documented switch, <c>/silent</c> DXSETUP's; the 2005 installer has no switch that keeps its progress.
    /// Offered because the launcher starts the exe itself, so Steam's first-time setup never runs for a new install. The 32-bit exe imports Visual C++ 2010 and DirectX June 2010, the game's python DLL Visual C++ 2005.
    /// </summary>
    internal static IReadOnlyList<(string File, string Args)> Runtimes(string folder)
    {
        foreach (var root in new[] { "_CommonRedist", "redist", Path.Combine("..", "Steamworks Shared", "_CommonRedist") }.Select(r => Path.GetFullPath(Path.Combine(folder, r))).Where(Directory.Exists))
        {
            var found = new List<(string, string)>();
            foreach (var (year, args) in new[] { ("2010", "/passive /norestart"), ("2005", "") })
                if (Path.Combine(root, "vcredist", year, "vcredist_x86.exe") is var vc && File.Exists(vc)) found.Add((vc, args));
            if (Path.Combine(root, "DirectX") is var dx && Directory.Exists(dx))
                found.AddRange(Directory.EnumerateFiles(dx, "DXSETUP.exe", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).Select(f => (f, "/silent")));
            if (found.Count > 0) return found;
        }
        return [];
    }

    static async Task RunInstaller(string path, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(path, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) });
        if (p is not null) await p.WaitForExitAsync();
    }
    public void ToggleDevTools() => rest.ToggleDevTools();
    /// <summary>The launcher has updated itself: apply the downloaded update and start the new one (never while the game runs).</summary>
    public void RestartLauncher() { if (restart?.Invoke() != true) rest.RestartLauncher(); }
    public bool RestartForUpdate()
    {
        if (restart is null) { rest.RestartLauncher(); return true; }
        return restart();
    }

    int starting;

    public Result StartGame(GameLaunch launch)
    {
        // a second press while this launcher is still starting (a double click while it waits for Steam) is no other launcher's start
        if (Interlocked.Exchange(ref starting, 1) == 1) return Result.Fail("Launch.AlreadyStarting");
        try
        {
            startPart = null;
            var result = StartOne(launch);
            return result with { Part = startPart };
        }
        finally { Volatile.Write(ref starting, 0); }
    }

    /// <summary>
    /// The refusals of <see cref="StartGame"/> that need no server answer (#1832), decided without waiting and without taking the start lock for good: this launcher is already starting, another launcher holds the start lock, a game that is not this launcher's runs,
    /// or this launcher's own game runs. Read-only: it ends nothing and starts nothing (the clean-up of a game that an error-reporting window holds stays in the locked start). Null: no refusal now (<see cref="StartGame"/> decides again, and still waits for a game of ours that is closing).
    /// </summary>
    public Result? RefuseStart()
    {
        if (Volatile.Read(ref starting) == 1) return Result.Fail("Launch.AlreadyStarting");
        if (install() is not { } g || !File.Exists(g.ClientExe)) return null;
        if (startLock is not null)
        {
            using var probe = startLock();
            // this launcher's own download swapping the folder is no other launcher: the content step waits for it
            if (probe is null && background?.Swapping != true)
            {
                log?.LogWarning("The game is not started: another launcher is starting it");
                return Result.Fail("Launch.OtherGame");
            }
        }
        return isRunning(g.ClientExe) ? WaitForPrevious(g.ClientExe, peek: true) : null;
    }

    /// <summary>The game-start lock, after the moment this launcher's own content download holds it for a swap.</summary>
    IDisposable? TakeStartLock()
    {
        var held = startLock?.Invoke();
        for (var since = Environment.TickCount64; startLock is not null && held is null && background?.Swapping == true && Environment.TickCount64 - since < 10_000; held = startLock())
            Thread.Sleep(50);
        return held;
    }

    Result StartOne(GameLaunch launch)
    {
        var url = launch.Url;
        if (launch.ClockAhead is { } ahead) clock?.Assume(ahead);
        if (install() is not { } g || !File.Exists(g.ClientExe)) return Result.Fail("Launch.NoGame");
        if (url.Any(c => char.IsWhiteSpace(c) || c == '"')) return Result.Fail("Launch.Failed");
        // #1812: one start at a time on this PC, whichever launcher it is: held from the check of the running game to the end of the start (the Steam retry included), so two launchers never both pass that check
        using var starting = TakeStartLock();
        if (startLock is not null && starting is null)
        {
            log?.LogWarning("The game is not started: another launcher is starting it");
            return Result.Fail("Launch.OtherGame");
        }
        if (isRunning(g.ClientExe) && WaitForPrevious(g.ClientExe) is { } refused) return refused;
        // the game's own start code quits with exit code 0 (after a box) when Windows has under 512 MB available: start it only when it will run (#1247)
        if (availableMemory?.Invoke() is { } free && free < GameMemory.StartNeeds)
        {
            log?.LogWarning("The game is not started: Windows has {Free} MB of physical memory available, the game quits at once with less than {Needed} MB", free / (1024 * 1024), GameMemory.StartNeeds / (1024 * 1024));
            return Result.Fail("Launch.LowMemory");
        }
        // the connection (docs/launcher.md#direct-connection): the server's switch is read once, now, and the decision holds for this whole start
        var plan = direct is null || startDirect is null ? null : direct.PlanAsync(g.ClientExe).GetAwaiter().GetResult();
        // version, files and exe block a start with the dashboard's text; display is probed too: when the game then closes right away, its warning is named (WhenGameExitsAsync); ponytail: the first start after a cold cache waits for the server's answer (5 s at most) on this thread
        var results = checks?.RunAsync(false, true).GetAwaiter().GetResult();
        if (results?.FirstOrDefault(r => r.Level == "block" && r.Id is "version" or "files" or "exe") is { } blocked) return Result.Fail(blocked.Text);
        // no name for this launcher, or a copy of the game the host patch does not know: nothing is started (the operator hears of an unknown copy)
        if (plan is { Host: null, Error: { } error })
        {
            log?.LogWarning("The game cannot start: {Why}", plan.Why);
            if (error == "Launch.UnknownGame") SendReport("patch", plan.Why);
            return Result.Fail(error);
        }
        displayWarning = results?.FirstOrDefault(r => r is { Id: "display", Level: "warn" });
        startBuild = results?.FirstOrDefault(r => r.Id == "version")?.Args?.GetValueOrDefault("build");
        string? failed = null;
        GameExit? exit = null; // a refused start whose game ended with a code that names its cause
        var param = Random.Shared.Next();
        preflight = plan?.Preflight;
        // this start has no mode yet: the last one's must not show while it waits for Steam or if it fails
        lastStartMode = null;
        StartStateChanged?.Invoke();
        // #1637: the game folder gets DXVK's files, or loses them, for this start; the decision holds for the whole start (the retry without Steam too). Before the graphics file is written: it holds at most 4x MSAA when the start runs on DXVK (#1679)
        dxvkPlan = dxvk?.Prepare(Path.GetDirectoryName(g.ClientExe)!);
        // a DLL of the launcher's that nobody checked and that cannot be removed: the game does not start on it, the player tries again
        if (dxvkPlan is { Blocked: true }) return Result.Fail("Launch.DxvkRetry");
        var withSteam = SteamUp();
        CarryGraphics(withSteam);

        // one start of the game (the first, or the retry without Steam): a refused host patch fails the start with Launch.Unsupported, a tampered one with the text of a copy the launcher does not know
        Started? Go(bool steam)
        {
            var why = plan?.Why ?? "this launcher has no direct connection";
            var game = Launch(g, launch, param, steam, plan?.Host, why, true, out var refused, out var tampered, out var ended);
            // the closed part crashed or hung the game, which was ended before its own code ran: once more without it, with the same launch answer
            // a game Windows blocked says nothing of the closed part, and the whole start is tried again
            if (GameProcess.Closed is { State: HrCore.ClosedState.Crashed or HrCore.ClosedState.Hung } && ended.Code != GameExit.WindowsBlocked)
            {
                history?.Add(new(DateTimeOffset.Now - ended.Ran, ended.Ran, ended.Code, false, steam ? "steam" : "nosteam", null, plan?.Host is null ? null : "direct", plan?.Host is null ? null : "applied", Preflight: preflight));
                log?.LogInformation("The game starts again without the closed fixes part");
                game = Launch(g, launch, param, steam, plan?.Host, why, false, out refused, out tampered, out ended);
            }
            if (tampered)
            {
                // that game was ended while it started; nothing is reported
                log?.LogWarning("The direct start was ended while the game started, the start fails");
                history?.Add(new(DateTimeOffset.Now, TimeSpan.Zero, null, false, steam ? "steam" : "nosteam", null, "direct", "tampered", Preflight: preflight));
                failed = "Launch.UnknownGame";
                return null;
            }
            if (refused is null) return game;
            if (refused == HrCore.Declined)
            {
                failed = Result.Declined;
                return null;
            }
            if (refused is HrCore.SpeciesRefused or HrCore.SpeciesUnconfirmed)
            {
                // the game was ended before it ran: the content's species cannot be had here, or the server did not take the report and would refuse the join at its connect; not a patch problem, nothing is reported
                log?.LogWarning("The game was ended before it ran, the start fails: {Why}", refused);
                history?.Add(new(DateTimeOffset.Now, TimeSpan.Zero, null, false, steam ? "steam" : "nosteam", null, "direct", "refused: " + refused, Preflight: preflight));
                // the species come with the closed part: when that does not work here, trying again does not help and the text says what does
                var part = closed is { } c && (c.Last?.State is HrCore.ClosedState.Crashed or HrCore.ClosedState.Hung or HrCore.ClosedState.LeftOut || c.Broken());
                failed = refused == HrCore.SpeciesUnconfirmed ? "Launch.SpeciesUnconfirmed" : part ? "Launch.SpeciesPart" : "Launch.SpeciesFixes";
                return null;
            }
            // the host patch refused: that game was ended, never resumed
            log?.LogWarning("The direct start was refused, the start fails: {Why}", refused);
            history?.Add(new(DateTimeOffset.Now - ended.Ran, ended.Ran, ended.Code, false, steam ? "steam" : "nosteam", null, "direct", "refused: " + refused, Preflight: preflight));
            SendReport("patch", $"{refused} {ended.Code}"); // the one refusal text covers several causes: one report per text and exit code
            failed = "Launch.Unsupported";
            exit = ended.Code is { } code ? RefusedExit(g, code, ended.Ran, steam ? "steam" : "nosteam") : null;
            return null;
        }

        closedByLauncher = false;
        // every start, in any mode, begins a gamma run before the game is launched: the previous run's retries stop at once (an exclusive game's own ramp is not ours to restore, also while Steam is still starting it)
        var run = gammaRun?.Invoke() ?? 0;
        // a run without a game (the start failed) only puts right what the previous run left outstanding
        Result Failed(string error)
        {
            if (gamma is not null) _ = Task.Run(() => gamma(run, 0, () => false, poll ?? TimeSpan.FromSeconds(1), false));
            return Result.Fail(error) with { Exit = exit };
        }
        var game = Go(withSteam);
        if (game is null) return Failed(failed ?? StartFailure(GameProcess.StartError));
        var quit = QuitEarly(game.Game, out var shown);
        // the client quit at once because Steam is not there: once more without Steam, and never again
        if (withSteam && quit == SteamMissing)
        {
            log?.LogInformation("The game quit with {Code} after {Seconds} s when started with Steam; starting it again without Steam", SteamMissing, (int)game.Ran.Elapsed.TotalSeconds);
            game.Game.Dispose();
            CarryGraphics(false);
            game = Go(false) is { } retry ? retry with { Retried = true } : null;
            if (game is null) return Failed(failed ?? StartFailure(GameProcess.StartError));
            withSteam = false;
            quit = QuitEarly(game.Game, out shown);
        }
        // Windows can also block a file right after the game has gone on: that start failed too, and is tried again as one blocked while hr_core ran
        // (a game that has shown a window had started: its end is the watch's to tell)
        if (quit == GameExit.WindowsBlocked && !shown && !game.Game.WindowVisible())
        {
            var ran = game.Ran.Elapsed;
            var mode = withSteam ? "steam" : "nosteam";
            log?.LogWarning("Windows blocked the game {Seconds} s after its start", (int)ran.TotalSeconds);
            history?.Add(new(game.At, ran, quit, false, mode, null, game.Connection, game.Patch, Preflight: preflight));
            game.Game.Dispose();
            SendReport("patch", $"blocked {quit}"); // as for a start blocked while hr_core ran: the dialog counts on it where the player agreed
            exit = RefusedExit(g, quit.Value, ran, mode);
            return Failed("Launch.Failed");
        }
        // the graphics file of the start decides whether the run keeps the ramp (below) and is told as full screen
        var windowed = settings is not null && appData is not null && GameFiles.StartsWindowed(settings, appData, withSteam);
        // the process of the last start is the one watched (a process the watch never took is let go)
        lock (watchGate) watch = null;
        Interlocked.Exchange(ref started, game with { Fullscreen = settings is not null && appData is not null && !windowed, WindowShown = shown })?.Game.Dispose();
        if (borderless) _ = Task.Run(() => KeepBorderless(game.Game));
        // the graphics file of the start decides whether the run keeps the ramp, not the saved choice: a Borderless file that could not be written, or a Windowed choice over a file that says fullscreen, runs in the game's exclusive mode,
        // where the run only watches for the game's end and then puts right what is outstanding (the monitor may be back)
        if (gamma is not null) _ = Task.Run(() => gamma(run, game.Game.Id, () => Alive(game.Game), poll ?? TimeSpan.FromSeconds(1), windowed));
        // the mode is told only now, once the game has really started: a start that failed says nothing of Steam
        lastStartMode = withSteam ? "steam" : "nosteam";
        StartStateChanged?.Invoke();
        return Result.Success;
    }

    /// <summary>
    /// The client runs. #1812: only the game this launcher started is ever shown, waited for or ended. With a window: shown, and the start is refused (<c>Launch.AlreadyRunning</c>). Without one it is a game still closing (Alt+F4, leaving a room, a slow exit): a crashed game
    /// that Windows' error-reporting window holds is ended at once (<see cref="Blocks"/>, #1325), the rest is waited for up to <c>leftOverWithin</c> (20 s, <see cref="ClosingGame"/> says so) and the start goes on when it exits (null); one still there then is <c>Launch.LeftOver</c>.
    /// <paramref name="peek"/>: only the first look, never a wait (<see cref="RefuseStart"/>): null for a game of this launcher's that is closing.
    /// A game that is not this launcher's (another launcher's, Steam's, started by hand) with a window, or a blocking copy that is not a leftover child of a game this launcher started (<see cref="OwnLeftovers"/>), is <c>Launch.OtherGame</c> at once: nothing is shown, waited for or ended.
    /// </summary>
    Result? WaitForPrevious(string exe, bool peek = false)
    {
        var (limit, step, waited) = (leftOverWithin ?? TimeSpan.FromSeconds(20), poll ?? TimeSpan.FromSeconds(1), Stopwatch.StartNew());
        try
        {
            var known = new HashSet<int>();
            var foreign = false;
            for (var first = true; ; first = false)
            {
                var seen = processes?.Invoke(exe) ?? [];
                var changed = !known.SetEquals(seen.Select(p => p.Id)); // a process that went (the main one closing) is a reason to decide again: stuck copies keep the exe "running"
                known = [.. seen.Select(p => p.Id)];
                var shown = seen.FirstOrDefault(p => p.Window != 0 && owner.Owns(p.Id)).Window;
                if (first) log?.LogInformation("The client runs before the start: {Processes}", Describe(seen));
                if (shown != 0)
                {
                    bringToFront?.Invoke(shown);
                    log?.LogInformation("The client has a window ({Window}) after {Seconds:0.0} s: the game is already running", shown, waited.Elapsed.TotalSeconds);
                    return Result.Fail("Launch.AlreadyRunning");
                }
                if (seen.Any(p => p.Window != 0))
                {
                    log?.LogInformation("The client has a window after {Seconds:0.0} s, and this launcher did not start it: left alone, the start is refused", waited.Elapsed.TotalSeconds);
                    return Result.Fail("Launch.OtherGame");
                }
                if (!isRunning(exe))
                {
                    log?.LogInformation("The client without a window exited after {Seconds:0.0} s: the start goes on", waited.Elapsed.TotalSeconds);
                    return null;
                }
                var limited = waited.Elapsed >= limit;
                if ((first || changed || limited) && !Blocks(exe, peek))
                {
                    log?.LogInformation("The client without a window no longer blocks the start (after {Seconds:0.0} s): the start goes on", waited.Elapsed.TotalSeconds);
                    return null;
                }
                // a copy winding down after a game of this launcher's (its browser helpers, children of that game's process) is waited for as before; any other blocking copy is another's
                // also beside this launcher's own game that is closing (#1829): a stranger's windowless game is another's whatever else runs
                if (first || changed) foreign = ForeignBlocks(exe);
                if (foreign)
                {
                    log?.LogInformation("The client without a window blocks the start, and it is not left over from a game this launcher started: left alone, the start is refused ({Processes})", Describe(seen));
                    return Result.Fail("Launch.OtherGame");
                }
                if (peek) return null; // a game of ours that is closing: the start itself waits for it
                if (limited)
                {
                    log?.LogWarning("The client without a window still runs after {Seconds:0.0} s: a left-over copy, {Processes}", waited.Elapsed.TotalSeconds, Describe(seen));
                    return Result.Fail("Launch.LeftOver");
                }
                if (first) SetClosing("Launch.ClosingPrevious");
                Thread.Sleep(step);
            }
        }
        finally { if (!peek) SetClosing(null); }
    }

    static readonly TimeSpan ScanWithin = TimeSpan.FromSeconds(5);

    bool Blocks(string exe, bool peek = false) => (peek ? blocksReadOnly ?? isRunning : blocks ?? isRunning)(exe);

    /// <summary>
    /// The copies of the exe among <paramref name="all"/> that are leftovers of a game this launcher started (#1812, #1829): ownership this launcher process saw while it held the game's handle (<see cref="GameOwner.OwnLeftovers"/>). What an earlier run of the launcher left (runs.json
    /// names a process id and wall times only) is never one: after a restart, or once a game's handle is closed without its helpers having been verified, a copy is another's. Direct children only.
    /// </summary>
    IReadOnlyList<ClientCopy> OwnLeftovers(IReadOnlyList<ClientCopy> all) => owner.OwnLeftovers(all);

    /// <summary>Whether a copy blocks that is not a leftover of this launcher's own game; true too when the copies cannot be listed and this launcher's own game does not run (nothing is then known to be the launcher's). The own game that runs, the helpers verified as its leftovers and an own game that is still exiting (#2426: it has its exit code, Windows has not finished ending it) never count.</summary>
    bool ForeignBlocks(string exe)
    {
        if (copies is null) return !owner.Running;
        var all = copies(exe);
        var own = OwnLeftovers(all).Select(c => c.Id).ToHashSet();
        return all.Any(c => !c.Stuck && !own.Contains(c.Id) && !owner.Owns(c.Id) && !(c.Exiting && owner.Holds(c.Id)));
    }

    /// <summary>"pid 41 (no window), pid 42 (window 777)"</summary>
    static string Describe(IReadOnlyList<ClientProcess> seen) => seen.Count == 0 ? "none seen" : string.Join(", ", seen.Select(p => $"pid {p.Id} ({(p.Window == 0 ? "no window" : "window " + p.Window)})"));

    public async Task<Result> CloseGameAsync()
    {
        if (install() is not { } g) return Result.Success;
        log?.LogInformation("Close the game: asked, the client runs as {Processes}", Describe(processes?.Invoke(g.ClientExe) ?? []));
        // #1812: only the game this launcher started is closed, by its handle; a client found by name is another launcher's or the player's own
        if (owner.Game is not { } own)
        {
            if (!isRunning(g.ClientExe))
            {
                log?.LogInformation("Close the game: the client is closed");
                return Result.Success;
            }
            // the game this launcher started has gone and left children behind (its browser helpers): those are its own to end, by parent and start time; nothing else
            // the process list is a WMI query and the past games may come from runs.json: not on the window's thread
            var left = copies is null ? [] : await Task.Run(() => OwnLeftovers(copies(g.ClientExe)).Where(c => !c.Exiting).ToArray());
            if (left.Length == 0 || stopCopies is null)
            {
                log?.LogWarning("Close the game: the client that runs was not started by this launcher, it is left alone");
                return Result.Fail("Launch.OtherGame");
            }
            log?.LogInformation("Close the game: ending what the game this launcher started left behind: {Copies}", ClientCopies.Describe(left));
            var refused = false;
            SetClosing("Launch.Closing");
            try { refused = await stopCopies(left, TimeSpan.FromSeconds(10)); }
            finally { SetClosing(null); }
            if (!await Task.Run(() => Blocks(g.ClientExe)))
            {
                log?.LogInformation("Close the game: the client is closed");
                return Result.Success;
            }
            var more = await Task.Run(() => OwnLeftovers(copies!(g.ClientExe)).Any(c => !c.Exiting));
            log?.LogWarning("Close the game: a client still runs ({Why})", more ? refused ? "access denied" : "not ended" : "not left by this launcher's game");
            return Result.Fail(!more ? "Launch.OtherGame" : refused ? "Launch.CloseDenied" : "Launch.CloseFailed");
        }
        closedByLauncher = true; // an exit that follows is the player's own: it is no start-up failure of the renderer
        var denied = false;
        if (stopClient is not null)
        {
            SetClosing("Launch.Closing");
            try { denied = await stopClient(own, TimeSpan.FromSeconds(10)); }
            finally { SetClosing(null); }
        }
        if (own.Gone)
        {
            log?.LogInformation("Close the game: the client is closed");
            return Result.Success;
        }
        log?.LogWarning("Close the game: the client still runs ({Why})", denied ? "access denied" : "not ended");
        return Result.Fail(denied ? "Launch.CloseDenied" : "Launch.CloseFailed");
    }

    /// <summary>The content download of this start for the status line; null when none runs.</summary>
    public ContentDownload? ContentDownload => download?.Value;
    volatile System.Runtime.CompilerServices.StrongBox<ContentDownload>? download;
    /// <summary>Ends the content step of the start that runs now.</summary>
    volatile CancellationTokenSource? skip;
    public void SkipContentDownload() => skip?.Cancel();

    /// <summary>The download of newly published content while the launcher is open; null until <see cref="StartBackgroundContent"/>.</summary>
    ContentBackground? background;
    public ContentDownload? BackgroundContent => background?.Shown?.Download;
    public bool BackgroundContentPaused => background?.Shown is { Paused: true };
    public void CloseBackgroundContent() => background?.Close();

    /// <summary>Lets the content download itself while the launcher is open (<see cref="ContentBackground"/>); nothing without content packages.</summary>
    /// <param name="holdBack">True while something goes first: a launcher update.</param>
    internal void StartBackgroundContent(Func<bool>? holdBack = null, TimeSpan? every = null, TimeSpan? tick = null, Func<bool>? metered = null, TimeSpan? spread = null)
    {
        if (content is null || background is not null) return;
        background = new(content, () => install() is { } g && isRunning(g.ClientExe), startLock ?? (() => Stream.Null), () => session?.Invoke(), () => StartStateChanged?.Invoke(), holdBack, log, every, tick, metered) { Spread = spread ?? TimeSpan.FromHours(1) };
        _ = background.RunAsync();
    }

    /// <summary>
    /// The content packages follow the server's signed list while no game runs (docs/launcher.md#content-packages). Asked before the server's launch endpoint, so that the server's grace for a multiplayer start and the launch's access token do not age while a download holds the start, and
    /// so that everything the launch looks at (the join flag, the species report) sees the final folder. Holds the game-start lock (another start on this PC leaves the folder alone) and never fails: whatever the content step throws is logged and the start goes on with the files there are.
    /// </summary>
    public MountedContent? PrepareStart(IReadOnlyList<string> addons)
    {
        if (content is null || install() is not { } g || !File.Exists(g.ClientExe)) return null;
        // this launcher is starting while it downloads: a second Play says "already starting" (RefuseStart, StartGame)
        if (Interlocked.Exchange(ref starting, 1) == 1) return null;
        // a sync that takes a while shows its line, with the button, also before there is a figure (the list, the block lists, the wait for the background download)
        var slow = new Timer(_ => { if (Interlocked.CompareExchange(ref download, new(new(0, 0)), null) is null) StartStateChanged?.Invoke(); }, null, contentNoticeAfter ?? TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        try
        {
            var cancel = skip = new();  // never disposed: a press that comes late then does nothing
            // the background download ends first, its swap included: this start shows the window and goes on with what was loaded
            using var turn = background is null ? null : Task.Run(() => background.YieldAsync(cancel.Token)).GetAwaiter().GetResult();
            // taken and released on this thread (a mutex), after the background download let it go
            using var held = startLock?.Invoke();
            if (startLock is not null && held is null) { log?.LogInformation("The content packages are not checked: another launcher is starting the game"); return null; }
            var why = Task.Run(() => content.SyncAsync(() => isRunning(g.ClientExe), (done, total) => { download = new(new(done, total)); StartStateChanged?.Invoke(); }, addons.Contains(ContentPackages.FlocksAddon), cancel.Token, session)).GetAwaiter().GetResult();
            if (turn is not null) turn.Done = why is null;
            var (version, flocks) = content.Mounted;
            // every add-on is in the permanent package; the ducks also need their flocks' package
            return version > 0 ? new(version, [.. addons.Where(a => flocks || a != ContentPackages.FlocksAddon)]) : null;
        }
        // the content step never fails a start, whatever it throws
        catch (Exception e)
        {
            log?.LogWarning(e, "The content packages were not updated, the game starts anyway");
            return null;
        }
        finally
        {
            slow.DisposeAsync().AsTask().GetAwaiter().GetResult();  // gone, with its callback done, before the line is taken away
            if (Interlocked.Exchange(ref download, null) is not null) StartStateChanged?.Invoke();
            skip = null;
            Volatile.Write(ref starting, 0);
        }
    }

    /// <summary>A text key while a start waits for the previous game or "Close the game" works; null otherwise.</summary>
    public string? ClosingGame => closingGame;
    volatile string? closingGame;
    void SetClosing(string? text) { if (closingGame == text) return; closingGame = text; StartStateChanged?.Invoke(); }

    /// <summary>The graphics settings follow the start's mode (<see cref="GameFiles.CarryGraphics"/>), then the display mode's file is written (<c>display</c>); a failure is logged and never blocks the start.</summary>
    void CarryGraphics(bool withSteam)
    {
        if (settings is not null && appData is not null && GameFiles.CarryGraphics(settings, appData, withSteam) is { } error) log?.LogWarning("The graphics settings could not be copied for the start: {Error}", error);
        if (display?.Invoke(withSteam) is not var (keep, failed)) return;
        borderless = keep;
        if (failed is not null) log?.LogWarning("The graphics file could not be written for the borderless display mode: {Error}", failed);
    }

    /// <summary>The display mode of the coming start is Borderless (<c>display</c>).</summary>
    bool borderless;

    /// <summary>Keeps the started game's window borderless until the process has exited (<see cref="Borderless.KeepAsync"/>, every <c>poll</c>).</summary>
    async Task KeepBorderless(GameProcess game) => await Borderless.KeepAsync(Borderless.Win32, game.Id, () => Alive(game), poll ?? TimeSpan.FromSeconds(1));

    /// <summary>The process has not exited and was not disposed (the watch disposes it once it has: <see cref="GameProcess.Gone"/>).</summary>
    static bool Alive(GameProcess game) => !game.Gone;

    readonly object watchGate = new();
    Task<GameExit?>? watch;

    /// <summary>The one watch of the game started last, shared: the first caller starts it, later callers of the same start get the same task (the UI's dialogs and the end of the hunt on the server, #1970); a new start drops it.</summary>
    public Task<GameExit?> WhenGameExitsAsync()
    {
        lock (watchGate) return watch ??= WatchAsync();
    }

    /// <summary>
    /// Completes when the process the last <see cref="StartGame"/> started (the retry after a 16010) has ended, and records the run (<see cref="LastRun"/>): its mode, exit code and whether a window showed. Without such a
    /// process (#1812: a game started by something else is never looked up by its exe) null at once. Early: it ended within <c>earlyWithin</c> (20 s)
    /// of its start, with a known exit code. A game started without Steam that showed no window (<see cref="NoWindowWithin"/>) is ended: cause <c>nowindow</c>. ponytail: polls every <c>poll</c> (1 s), so <see cref="GameExit.Seconds"/> may be a poll late.
    /// </summary>
    async Task<GameExit?> WatchAsync()
    {
        if (install() is not { } g) return null;
        var step = poll ?? TimeSpan.FromSeconds(1);
        var dir = Path.GetDirectoryName(g.ClientExe);
        if (Interlocked.Exchange(ref started, null) is not { } held) return null;
        // the run: when it started, how long it ran, its exit code and whether it ever showed a window
        var (at, ran, mode, retried) = (held.At, held.Ran, held.Mode, held.Retried);
        var game = held.Game;
        var (window, windowless, stopTried) = (false, false, false);
        // on DXVK: a window that stays not responding AND a log of this start that says the card is gone end the game, once; either alone never does
        var hang = held.Renderer is { On: true } && dxvk is not null && stopClient is not null ? new HangTimer(lostCardAfter ?? HangWatch.NotResponding) : null;
        var cardLost = false;
        var sinceMemory = Stopwatch.StartNew();
        var messages = missionsChanged is null || dir is null ? null : new GameLog.Messages(dir, held.Asked);
        try
        {
            do
            {
                if (!window && (held.WindowShown || game.WindowVisible()))
                {
                    window = true;
                    log?.LogInformation("The game's first window showed {Seconds:0.0} s after its start", ran.Elapsed.TotalSeconds);
                }
                // a game of ours started without Steam that still has no window: ended here, or it stays behind as a left-over copy (the next start would find it and refuse). It was never judged as connected or not
                if (!window && !stopTried && mode == "nosteam" && stopClient is not null && ran.Elapsed >= (noWindowWithin ?? NoWindowWithin) && game.ExitCode() is null)
                {
                    stopTried = true;
                    log?.LogWarning("The game started without Steam has no window after {Seconds} s: ending it ({Processes})", (int)ran.Elapsed.TotalSeconds, Describe(processes?.Invoke(g.ClientExe) ?? []));
                    // Windows refused (access denied): the game still runs and is watched as before, once; it is not told to the player as ended
                    if (await stopClient(game, TimeSpan.FromSeconds(3)) && game.ExitCode() is null)
                    {
                        log?.LogWarning("The game without a window could not be ended: Windows refused (access denied)");
                        continue;
                    }
                    windowless = true;
                    log?.LogInformation("The game without a window was ended");
                    break;
                }
                // not while the hang record is being written: its dump is of the game
                if (hang is not null && hang.Look(game.WindowHung(), ran.Elapsed) && game.Record.IsCompleted && dxvk!.CardLost(g.ClientExe, held.Asked))
                {
                    hang = null;
                    log?.LogWarning("The graphics card was lost (DXVK's log) and the game's window does not respond: the launcher closes the game");
                    if (await stopClient!(game, TimeSpan.FromSeconds(3)) && game.ExitCode() is null)
                        log?.LogWarning("The game could not be closed: Windows refused (access denied)");
                    else
                    {
                        cardLost = true;
                    }
                }
                if (messages?.Arrived() == true) missionsChanged!();
                if (sinceMemory.Elapsed >= (memoryEvery ?? MemoryEvery))
                {
                    sinceMemory.Restart();
                    LogMemory(game, false);
                }
                // the run ends when the process held has exited
            } while (game.ExitCode() is null && await Delay(step));
            LogMemory(game, true);
            // the next start offers to turn the renderer off; also for a player who ended the frozen game himself: the log of this start is read once more
            if (prefs is { Dxvk: true } && (cardLost || held.Renderer is { On: true } && dxvk is not null && dxvk.CardLost(g.ClientExe, held.Asked)))
            {
                prefs.CardLost = cardLost ? "closed" : "froze";
                savePrefs?.Invoke();
            }
            // the exit code and the run's time are taken before anything else: nothing below may move a 19 s exit past the early limit
            var (code, elapsed) = (game.ExitCode(), ran.Elapsed);
            // #1829: the game's handle is still open, so its id is nobody else's: its direct children are verified as its own now, the only ones Close the game may end later. A WMI query (its connecting is not covered by its own timeout):
            // it has a hard limit, and one that does not answer in time verifies nothing
            if (copies is not null)
            {
                var scan = Task.Run(() => copies(g.ClientExe));
                if (await Task.WhenAny(scan, Task.Delay(scanWithin ?? ScanWithin)) == scan) owner.Verify(game, await scan);
                else log?.LogWarning("The process list was not answered in time after the game exited: its leftover helpers are not verified, Close the game will not end them");
            }
            // a short run that quit normally (the log shows a hunt, then WM_CLOSE or the game's own exit) is not a failure
            var quit = code == 0 && window && elapsed < TimeSpan.FromSeconds(60) && dir is not null ? GameLog.QuitCleanly(dir, at) : null;
            // a direct session: did it connect (the game's connect result read from its memory, then its connect request in this start's netlog, then the exit code and the time)? The read has stopped at the exit
            // no verdict for a game that never showed a window and was ended by the launcher, nor for the fallback start without Steam that quit without one: it never got as far as the connection
            var skipVerdict = windowless || retried && !window;
            var read = held.Connect is { } reading && !skipVerdict ? await reading : null;
            var verdict = held.Connection == "direct" && !skipVerdict ? DirectMode.Verdict(dir is null ? null : GameLog.Connect(dir, at), code, elapsed, read, dir is not null && GameLog.ReplyCut(dir, at), read is null && dir is not null && GameLog.ConnectTimedOut(dir, at), code == 0 && dir is not null && GameLog.HeartbeatLost(dir, at)) : null;
            // what decides between the usual causes, once, for a direct session that did not connect: never a proxy's name
            var setup = verdict?.Connected == false ? winHttp?.Invoke() : null;
            var run = LastRun = new GameRun(at, elapsed, code, window, mode, quit, held.Connection, held.Patch, verdict?.Text, verdict?.Evidence, held.Preflight, read?.Status, read?.ErrorText, setup, held.CrashRedirected, held.Renderer?.Text, game.Id is 0 ? null : game.Id);
            history?.Add(run);
            log?.LogInformation("Game exited: code {Code}, {Seconds} s, window seen {Window}", code?.ToString() ?? "unknown", (int)elapsed.TotalSeconds, window);
            if (verdict is not null) log?.LogInformation("The direct session connected: {Connected} ({Evidence})", verdict.Text, verdict.Evidence);
            if (setup is not null) log?.LogInformation("The PC's WinHTTP setup: {Setup}", setup);
            // a game closed for a lost card is explained by that alone: its exit code is the launcher's doing
            var early = !windowless && !cardLost && code is not null && elapsed < (earlyWithin ?? TimeSpan.FromSeconds(20));
            var cause = cardLost ? "cardlost" : windowless ? "nowindow" : code is { } exit ? early ? Cause(exit, retried) : OwnCause(exit) : null;
            string? file = null;
            var kind = default(RefusedFileKind);
            if (cause is "blocked" or "denied" or "runtime" or "dll") (cause, file, kind) = Look(g, cause);
            // #1253: an abort within a minute with files in the game folder that a clean install does not have (a mod's old copy of d3d9.dll aborts as the game creates its Direct3D device): they are named, whatever else is told
            var mods = !windowless && code == StackBufferOverrun && elapsed < (modsWithin ?? ModsWithin) ? FindMods(g) : null;
            if (mods is not null)
            {
                cause = "mods";
                log?.LogWarning("The game aborted after {Seconds} s with files in its folder that are not the game's: {Files}", (int)elapsed.TotalSeconds, string.Join(", ", mods.Extra.Concat(mods.Changed)));
            }
            // the game closed while it looked for the router (#1217): the netlog is the evidence, so it wins over the clock and the display warning. Only the exits of a frozen window the player or Windows ended: 0 (closed), 1 (Task Manager's End task),
            // -805306369 (Windows ending the window that does not respond); a real crash keeps its crash advice, and a game the watch ended (no window) never is a router close
            var router = !windowless && !cardLost && code is 0 or 1 or HungWindow && elapsed < (routerWithin ?? TimeSpan.FromSeconds(60)) && dir is not null && GameLog.InNetworkStartup(dir, at) == true;
            // #1725: every read of the netlog is done: its file goes into logs\ (the run's own is too fresh now: the pass a minute later takes it)
            if (dir is not null) _ = GameLog.TidyLater(dir, log);
            var ahead = early && code == 0 && !router ? clock?.Ahead : null;
            // a direct session that did not connect, early or not: the player is told whether the server answers the launcher or not. A hunt the network ended (#1662) is told as a connect that timed out,
            // but only when the server answers the launcher: a server that hangs ends every hunt the same way. It is asked only after the game exited, so a server that hung and answers again by then still gives the network advice.
            // A connect time-out gets that advice without asking: the launcher goes through the same CDN, so a network that blocks it stops both, and a server that is down refuses or answers 5xx
            var directOutcome = cardLost ? null : verdict?.Lost == true ? await direct!.ReachAsync() ? "timeout" : "offline"
                : verdict?.Connected != false ? null : verdict.Cut ? "cut" : verdict.TimedOut ? "timeout" : await direct!.ReachAsync() ? "online" : "offline";
            if (!cardLost && verdict?.Lost == true) log?.LogWarning("The hunt ended on the game's heartbeat failure ({Seconds} s): {Outcome}", (int)elapsed.TotalSeconds,
                directOutcome == "timeout" ? "the server answers the launcher, the player is told to use a full-tunnel VPN or WARP" : "the server does not answer the launcher either");
            else if (directOutcome is not null) log?.LogWarning("The direct start could not connect (exit {Code}, {Seconds} s): {Outcome}", code, (int)elapsed.TotalSeconds, directOutcome switch
            {
                "cut" => "the server answered but its reply did not reach the game: the network cuts large transfers to the server's CDN, the player is told to use a full-tunnel VPN or WARP",
                "timeout" => "the game's connect timed out, the player is told to use a full-tunnel VPN or WARP",
                "online" => "the server answers the launcher",
                _ => "the server does not answer the launcher either",
            });
            // the display warning is named where the generic text would show: not for a cause of its own (Steam, app control, a DLL) nor an off clock; the graphics codes keep it (a main adapter with no screen is what fails 16011)
            var warned = Interlocked.Exchange(ref displayWarning, null);
            // a direct session that connected and lasted proves the direct connection on this PC: the old connection setup goes now (docs/launcher.md#removing-the-old-connection-setup)
            var legacy = verdict?.Connected == true && legacyDue?.Invoke(held.Connection, elapsed) == true;
            // #1637: a game that closed (or never showed a window) within its start while it ran on DXVK: DXVK is turned off for this PC and the player is told once. Not an exit 0, the player's own close, nor one of the other causes (Steam, app control, a missing DLL, the connection)
            var dxvkOff = false;
            if (!cardLost && held.Renderer is { On: true } && dxvk is not null && dir is not null && StartUpFailure(windowless, early, cause, code, router, closedByLauncher))
            {
                await Task.Run(() => dxvk.Fallback(windowless ? $"the game showed no window within {(int)elapsed.TotalSeconds} s and was ended" : $"the game closed {(int)elapsed.TotalSeconds} s after its start (exit code {(uint)code!.Value}, {cause})"));
                dxvkOff = true;
            }
            return new GameExit(code ?? 0, (int)elapsed.TotalSeconds, mode ?? "", early, cause, ahead, early && cause is "closed" or "crash" or "graphics" && ahead is null && !router ? warned : null, mods is null ? directOutcome : null, router, mods, legacy, dxvkOff, file, FileKind: kind, Fullscreen: cardLost && held.Fullscreen);
        }
        finally { game.Dispose(); }
    }

    /// <summary>
    /// The exit dialog of a refused start whose game ended by itself with a code that names its cause (#1930: Windows' app control, access denied, a DLL that is missing or changed); null for any other code, the start then fails with the refusal's own
    /// text. The refusal itself stays one text, so refusals group by it.
    /// </summary>
    GameExit? RefusedExit(GameInstall g, int code, TimeSpan ran, string mode)
    {
        var cause = Cause(code, false);
        if (cause is not ("blocked" or "denied" or "runtime" or "dll")) return null;
        (cause, var file, var kind) = Look(g, cause);
        return new(code, (int)ran.TotalSeconds, mode, true, cause, File: file, Refused: true, FileKind: kind);
    }

    /// <summary>What the game folder adds to a start-up cause: access denied names the refused file (<see cref="RefusedFile"/>). A changed or absent game DLL there (#1930: a replaced steam_api.dll; #2192; not an absent one the game does not use, <see cref="CleanDlls.Harmless"/>) is named, and Steam's verify puts it right: it is
    /// the cause of a DLL not found, of the wrong bitness or without a function (<c>dll</c>), and it comes first in an app control block.</summary>
    (string Cause, string? File, RefusedFileKind Kind) Look(GameInstall g, string cause)
    {
        if (cause == "denied") { var (file, kind) = RefusedFile(g); return (cause, file, kind); }
        var broken = Broken(g);
        // an absent DLL blocks nothing for app control: it is the cause of the others
        var absent = cause == "blocked" ? [] : broken.Where(f => f.State == CleanDlls.State.Missing && !CleanDlls.Harmless(f)).Select(f => f.File.Name).ToList();
        if (absent.Count > 0) return ("dll", string.Join(", ", absent), RefusedFileKind.Missing);
        var changed = broken.Where(f => f.State == CleanDlls.State.Changed).Select(f => f.File.Name).ToList();
        return changed.Count > 0 ? (cause == "blocked" ? cause : "dll", string.Join(", ", changed), default) : (cause, null, default);
    }

    /// <summary>The DLLs of a clean install, which a start failure is judged by; a test's own set.</summary>
    internal IReadOnlyDictionary<string, (long Size, string Sha256)> CleanFiles { get; init; } = CleanDlls.Files;

    /// <summary>The game folder's DLLs against the clean list; none when the folder cannot be listed or the game is not of that list's build (<see cref="GameFolderMods.Judges"/>).</summary>
    List<(FileInfo File, CleanDlls.State State)> Broken(GameInstall g)
    {
        if (!GameFolderMods.Judges(g.ClientExe, startBuild)) return [];
        try { return CleanDlls.Foreign(Path.GetDirectoryName(g.ClientExe)!, CleanFiles); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    // #1466: access denied at the start is Windows' loader refusing the game a file before any of its code ran: it is named by its full path (a file of the same name may lie in a Windows folder), with where it lies, which
    // decides what to do with it; none found: something refuses the game itself. Whatever goes wrong here must not keep the dialog from showing
    (string? File, RefusedFileKind Kind) RefusedFile(GameInstall g)
    {
        try
        {
            var file = StartFiles.Refused(g.ClientExe);
            log?.LogWarning("Windows refused the game access at its start: {File}", file ?? "every start file opened; the refusal comes from elsewhere (a security program or policy?)");
            if (file is null) return default;
            var folder = Path.GetDirectoryName(g.ClientExe)! + Path.DirectorySeparatorChar;
            if (!file.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return (file, RefusedFileKind.Outside);
            // a file the clean install of this build does not have is a mod's: Steam's verify does not bring it back
            var mod = GameFolderMods.Judges(g.ClientExe, startBuild) && !CleanDlls.Files.ContainsKey(file[folder.Length..]);
            return (file, mod ? RefusedFileKind.Mod : RefusedFileKind.Game);
        }
        catch (Exception e)
        {
            log?.LogWarning(e, "The files of the game's start could not be checked");
            return default;
        }
    }

    /// <summary>
    /// How long a game started without Steam may show no window before the watch ends it. The window is there within seconds of the start (problem reports: the game's connect result, which comes after it, is read 2 to 7 s after
    /// the start, 28 s at the slowest), so a minute leaves a slow disk or PC room and still ends a game that will never show one (a graphics driver that hangs) well before the player starts it again.
    /// </summary>
    internal static readonly TimeSpan NoWindowWithin = TimeSpan.FromSeconds(60);

    /// <summary>The exit code of a game Windows ended because its window did not respond.</summary>
    const int HungWindow = -805306369;

    /// <summary>How often the watch logs the running game's memory.</summary>
    internal static readonly TimeSpan MemoryEvery = TimeSpan.FromSeconds(30);

    /// <summary>One line of the game's memory (<see cref="GameMemory.Line"/>); nothing when the process is gone for good or Windows does not tell. Never throws: the watch must outlive a process that has just ended.</summary>
    void LogMemory(GameProcess game, bool exited)
    {
        try { if (game.Memory?.Invoke() is { } m) log?.LogInformation("{Line}", m.Line(exited)); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
    }

    /// <summary>The key of the text for a start that failed with this Windows error (0: none known): 740 (<c>ERROR_ELEVATION_REQUIRED</c>) is the exe's compatibility setting "Run this program as an administrator". Only the launcher meets it: Steam starts the game through the Windows shell, which asks for the rights.</summary>
    internal static string StartFailure(int windowsError) => windowsError == ElevationRequired ? "Launch.StartElevation" : "Launch.StartFailed";

    internal const int ElevationRequired = 740;

    /// <summary>The cause of a game that closed right away: steam (16010 of the no-Steam retry after a start with Steam that quit with 16010 too: both were tried), blocked (app control), denied (access denied), runtime (a DLL not found, or of the wrong bitness), dll (a function a game file imports is missing: a file replaced), closed (exit 0), crash (anything else); and the game's own codes of <see cref="OwnCause"/> at any run time.</summary>
    internal static string Cause(int code, bool retried) => code switch
    {
        SteamMissing when retried => "steam",
        Blocked => "blocked",
        AccessDenied => "denied",
        DllNotFound or BadImage or InvalidImage => "runtime",
        EntryPointNotFound => "dll",
        0 => "closed",
        _ => OwnCause(code) ?? "crash",
    };

    /// <summary>
    /// Whether a game that ran on the Vulkan renderer failed in its start-up with no other known cause (#1637), so that the renderer is turned off for this PC: the launcher ended a game that showed no window, or the game crashed or gave a graphics code within the early
    /// window. Not: the player's or the launcher's own close (<paramref name="closedByLauncher"/>, exit 1 of Task Manager's End task, Windows ending a window that does not respond), Steam missing (16010) or
    /// the close in the network start-up (<paramref name="router"/>, #1217); the game's other own codes and the causes of their own (blocked, denied, runtime, dll, mods) are not <c>crash</c> or <c>graphics</c> either.
    /// </summary>
    internal static bool StartUpFailure(bool windowless, bool early, string? cause, int? code, bool router, bool closedByLauncher) =>
        !closedByLauncher && !router && (windowless || early && cause is "crash" or "graphics" && code is not (1 or HungWindow or SteamMissing));

    /// <summary>The cause of one of the game's own start-up exit codes (docs/launcher.md, "The game's own exit codes"), judged whatever the run time; null for any other code (16003 and 16010 included). 16001: a connect reply with an empty account handle. 16002: any other failed connect (HTTP status outside 200 to 399, a reply that is not JSON, a non-zero <c>err</c>). 16003: the game's Windows version check. 16004: started without launch arguments, or a <c>connect</c> URL whose host is not one of the game's own (started by hand, or the host patch not in place). 16009: no Direct3D 9 query; 16011: no Direct3D 9 device on the first adapter. The game never uses 16005, 16006, 16012 and above; a JSON value of the wrong type in a server reply has no code (an unhandled error, a crash).</summary>
    internal static string? OwnCause(int code) => code switch
    {
        16001 => "session",
        16002 => "connect",
        16004 => "launch",
        16007 => "running",
        16008 => "settings",
        16009 or 16011 => "graphics",
        _ => null,
    };

    static async Task<bool> Delay(TimeSpan step)
    {
        await Task.Delay(step);
        return true;
    }

    public Task<ProblemReport> BuildReportAsync(string trigger) => reports is null ? rest.BuildReportAsync(trigger) : reports.BuildAsync(trigger);
    public Task<ReportSent> SendReportAsync(ProblemReport report) => reports is null ? rest.SendReportAsync(report) : reports.SendAsync(report);
    public string SaveReport(ProblemReport report) => reports is null ? rest.SaveReport(report) : reports.Save(report);
    public bool ReportNoticeDue => reports?.NoticeDue ?? rest.ReportNoticeDue;
    public void AnswerReportNotice(string consent, bool withDump) { if (reports is null) rest.AnswerReportNotice(consent, withDump); else reports.AnswerNotice(consent, withDump); }
    public string ReportConsent
    {
        get => reports?.Consent ?? rest.ReportConsent;
        set { if (reports is null) rest.ReportConsent = value; else reports.Consent = value; }
    }

    /// <summary>The reasons whose report went out since the launcher started, or is on its way (#2078).</summary>
    readonly HashSet<string> reported = [];

    /// <summary>
    /// Builds and sends a problem report by itself, off the calling thread, when the player agreed to that (<c>report_consent</c> auto); the outcome is logged. One per <paramref name="reason"/> (the refusal's text, with the game's exit code where it ended) and session: the same
    /// refusal again sends nothing, so that a player who keeps pressing Play does not use up the account's reports of the day (#2078). A report that was not sent does not count.
    /// </summary>
    void SendReport(string trigger, string reason)
    {
        if (reports is not { Consent: "auto" } r) return;
        lock (reported)
            if (!reported.Add(reason))
            {
                log?.LogInformation("Problem report ({Trigger}) not sent again: one for this reason went out since the launcher started", trigger);
                return;
            }
        _ = Task.Run(async () =>
        {
            var sent = await r.SendAsync(await r.BuildAsync(trigger));
            if (sent.Reference is null) lock (reported) reported.Remove(reason);
            log?.LogInformation("Problem report ({Trigger}) sent by itself: {Result}", trigger, sent.Reference ?? sent.Error);
        });
    }

    // ponytail: one start at a time (the UI disables its button while one runs)
    readonly ManualResetEventSlim skipSteam = new();
    volatile bool waitingForSteam;
    string? lastStartMode;
    /// <summary>The pre-flight of the last start (<see cref="DirectPlan.Preflight"/>), recorded with its runs.</summary>
    string? preflight;
    /// <summary>What <see cref="Launcher.Dxvk.Prepare"/> decided for the last start, recorded with its run and told to the watch (a game that closes while it started on DXVK).</summary>
    DxvkPlan? dxvkPlan;
    /// <summary>"Close the game" was pressed since the last start: the game's exit is the launcher's own doing (<see cref="StartUpFailure"/>).</summary>
    volatile bool closedByLauncher;
    /// <summary>The process of the last start, kept for the watch; the watch takes it.</summary>
    Started? started;
    /// <summary>The <c>display</c> warning of the last start's install check, until the watch takes it.</summary>
    InstallCheck? displayWarning;
    /// <summary>The game's Steam build of the last start's install check (its <c>version</c> result); null when unknown: the folder's files are judged against the clean list (<see cref="CleanDlls.Judges"/>).</summary>
    string? startBuild;

    /// <param name="Retried">a start with Steam quit with 16010 and this process is the start without Steam that followed it</param>
    /// <param name="Connection">"direct", or null for a start without the direct connection (<see cref="GameRun.Connection"/>)</param>
    /// <param name="Patch">the host patch's result (<see cref="GameRun.HostPatch"/>)</param>
    /// <param name="Preflight">the start's pre-flight (<see cref="GameRun.Preflight"/>)</param>
    /// <param name="CrashRedirected">the crash reporter was off on the command line: whether the patch retargeted its call at the launcher's routine (written and read back; <see cref="GameRun.CrashRedirected"/>); null when it was not off</param>
    /// <param name="Connect">a direct start: the read of the game's connect result (<see cref="GameConnect"/>), which ends at the latest when the game exits</param>
    sealed record Started(GameProcess Game, string Mode, DateTimeOffset At, DateTimeOffset Asked, Stopwatch Ran, bool Retried = false, string? Connection = null, string? Patch = null, string Url = "", int Param = 0,
        string? Preflight = null, Task<ConnectResult?>? Connect = null, bool? CrashRedirected = null, DxvkPlan? Renderer = null, bool Fullscreen = false, bool WindowShown = false);

    public bool WaitingForSteam => waitingForSteam;
    public string? LastStartMode => lastStartMode;
    public event Action? StartStateChanged;
    public void StartWithoutSteam() { if (waitingForSteam) skipSteam.Set(); }

    /// <summary>The exit code of a client that quit with Steam missing.</summary>
    internal const int SteamMissing = 16010;
    // as the signed exit codes of Process: 3236495362 (blocked by Windows app control), 3221225781 (DLL not found) and 3221225785 (STATUS_ENTRYPOINT_NOT_FOUND)
    internal const int Blocked = GameExit.WindowsBlocked, DllNotFound = unchecked((int)3221225781u), EntryPointNotFound = unchecked((int)3221225785u);
    /// <summary>STATUS_INVALID_IMAGE_FORMAT (3221225595: a DLL of the wrong bitness, as a broken or 64-bit runtime) as Process's signed exit code.</summary>
    internal const int BadImage = unchecked((int)3221225595u);
    internal const int InvalidImage = unchecked((int)3221225775u); // not a valid image at all, as a DLL of zeros (#2192)
    /// <summary>STATUS_STACK_BUFFER_OVERRUN, also the C runtime's <c>abort</c> (a fast fail), as Process's signed exit code.</summary>
    internal const int StackBufferOverrun = unchecked((int)3221226505u);
    /// <summary>STATUS_ACCESS_DENIED as Process's signed exit code.</summary>
    internal const int AccessDenied = unchecked((int)3221225506u);
    /// <summary>How long after its start an abort is judged for files in the game folder (#1253): the affected players' aborts came 4 to 150 s after the start, median 11 s.</summary>
    internal static readonly TimeSpan ModsWithin = TimeSpan.FromSeconds(60);

    /// <summary>
    /// True: start with <c>/steam</c>. The box "Start the game using Steam" unchecked or Steam not installed: false at once. Signed in: true. Installed with nobody signed in: Steam is started minimized and waited for (<see cref="WaitingForSteam"/>) at most
    /// <c>steamWait</c> (20 s) or until <see cref="StartWithoutSteam"/>; false when it is late, so a Steam that updates itself does not hold the start, and the next start tries it again. Only the player's press
    /// of Start without Steam leaves Steam closed: the Steam this start launched, still without anybody signed in, is asked to exit (<see cref="SteamProbes.StopStarted"/>; never one that ran before). When the 20 s
    /// run out Steam is left alone, the player may be typing a sign-in code. Every way to false says why in the log.
    /// </summary>
    bool SteamUp()
    {
        if (startWithSteam?.Invoke() == false) return Without("the box \"Start the game using Steam\" is unchecked");
        if (!steam.Installed()) return Without("Steam is not installed");
        if (steam.SignedIn()) return true;
        if (!steam.Start()) return Without("nobody is signed in to Steam and Steam did not start");
        skipSteam.Reset();
        waitingForSteam = true;
        StartStateChanged?.Invoke();
        try
        {
            var (step, limit) = (poll ?? TimeSpan.FromSeconds(1), steamWait ?? TimeSpan.FromSeconds(20));
            for (var waited = Stopwatch.StartNew(); waited.Elapsed < limit;)
            {
                if (skipSteam.Wait(step))
                {
                    if (!steam.SignedIn()) steam.StopStarted?.Invoke();
                    return Without("the player pressed Start without Steam");
                }
                if (steam.SignedIn()) return true;
            }
            return Without($"nobody signed in to Steam within {limit.TotalSeconds:0} s");
        }
        finally
        {
            waitingForSteam = false;
            StartStateChanged?.Invoke();
        }
    }

    bool Without(string why)
    {
        log?.LogInformation("The game starts without Steam: {Why}", why);
        return false;
    }

    /// <summary>
    /// Starts the client in the exe's own folder (it finds its data and writes its logs relative to the working folder); null when it does not start. With <paramref name="host"/> the start is direct (<c>startDirect</c>, with <paramref name="launch"/>
    /// and the server's time): <paramref name="refused"/> is then why the host patch refused, <paramref name="tampered"/> whether the payload ended the start (that game was ended either way). One line in the log per start: the mode,
    /// the connection and why, the host patch's result.
    /// </summary>
    Started? Launch(GameInstall g, GameLaunch launch, int param, bool withSteam, string? host, string why, bool withClosed, out string? refused, out bool tampered, out (int? Code, TimeSpan Ran) ended)
    {
        var (url, asked) = (launch.Url, DateTimeOffset.Now);
        var info = new ProcessStartInfo(g.ClientExe, Arguments(url, param, withSteam, prefs?.PageSize ?? 100)) { WorkingDirectory = Path.GetDirectoryName(g.ClientExe) };
        // with the app id set the client does not ask Steam to start it again (that would run Steam's launch option), in either mode
        if (steamAppId is not null) info.Environment["SteamAppId"] = info.Environment["SteamGameId"] = steamAppId;
        // DXVK writes its log and its state cache to the launcher's data folder, not into the game folder
        if (dxvkPlan is { On: true } && dxvk is not null) foreach (var (name, value) in dxvk.Env) info.Environment[name] = value;
        var mode = withSteam ? "steam" : "nosteam";
        var connection = host is null ? null : "direct";
        string? patch = null;
        GameProcess? game;
        refused = null;
        tampered = false;
        ended = default;
        GameProcess.StartError = 0;
        GameProcess.LodgePatches = false;  // a start that is not patched must not inherit the last one's answer
        var redirected = false;
        // a Borderless start creates the game's window without a frame (hr_core's frameless start patch) when Windows treats the exe as DPI-aware (a game that is not is scaled by Windows at a display scaling above 100%, so a
        // window created at the monitor's size is not guaranteed there); the flag is cleared again so no other start on this thread inherits it
        var frameless = borderless && (dpiAware?.Invoke(g.ClientExe) ?? true);
        if (borderless && !frameless) log?.LogInformation("The frameless start patch is not used: Windows does not treat the game as DPI-aware (a scaling choice of the player's on the exe, or the launcher's flag could not be written)");
        GameProcess.Frameless = frameless;
        // the closed part's file is checked here and held open until the game has loaded it
        using var part = withClosed ? closed?.Open() : null;
        GameProcess.LoadClosed = part is not null;
        (GameProcess.Closed, GameProcess.Part) = (null, null);
        try
        {
            if (host is null) game = start(info);
            else
            {
                // the server's time, from this PC's clock and its offset; 0: not measured
                var now = clock?.Offset is { } offset ? (DateTimeOffset.UtcNow - offset).ToUnixTimeSeconds() : 0;
                var s = startDirect!(info, host, launch, now);
                (game, refused, tampered, ended) = (s.Game, s.Refused, s.Tampered, (s.ExitCode, s.Ran));
                redirected = s.CrashRedirected == true && game is not null;
                // a game that did not start or could not be resumed was ended: whatever was written, nothing of it runs
                // a game the closed part ended is no refusal of the host patch, which held
                var byClosed = GameProcess.Closed is { State: HrCore.ClosedState.Crashed or HrCore.ClosedState.Hung };
                patch = tampered ? "tampered" : byClosed ? "applied" : refused is not null ? "refused: " + refused : game is null ? "none: the game did not start" : "applied";
            }
        }
        finally { GameProcess.Frameless = GameProcess.LoadClosed = false; }
        // a start that is tried again (without Steam, without the closed part) keeps the last answer hr_core gave
        if (GameProcess.Part is { } ran) startPart = ran;
        if (ended.Code == GameExit.WindowsBlocked) part?.Blocked();
        else part?.Ended(GameProcess.Closed);
        // off: -nosentry in the arguments; redirected: the call that starts the reporter was retargeted at the launcher's routine as well
        var reporter = redirected ? "redirected" : "off";
        if (game is null) log?.LogWarning("The game did not start, mode {Mode}, connection {Connection} ({Why}), host patch {Patch}, crash reporter {Reporter}{Skipped}", mode, connection ?? "none", why, patch ?? "none", reporter, GameProcess.SkipNote ?? "");
        else log?.LogInformation("Game process started, mode {Mode}, connection {Connection} ({Why}), host patch {Patch}, crash reporter {Reporter}{Skipped}", mode, connection ?? "none", why, patch ?? "none", reporter, GameProcess.SkipNote ?? "");
        lodges = game is not null && GameProcess.LodgePatches;
        if (game is not null) owner.Set(game); // from now on this launcher's own (#1812): the only game it closes, ends, watches or brings forward
        return game is null ? null : new(game, mode, DateTimeOffset.Now, asked, Stopwatch.StartNew(), Connection: connection, Patch: patch, Url: url, Param: param, Preflight: preflight, Renderer: dxvkPlan,
            Connect: host is null ? null : ReadConnect(game), CrashRedirected: redirected);
    }

    /// <summary>Reads a direct start's game for its connect result from its start (<see cref="GameConnect.WatchAsync"/>) and logs it at once; off the start's thread. Ends when the game's object is disposed. Never throws.</summary>
    Task<ConnectResult?> ReadConnect(GameProcess game)
    {
        // the known exe only: any other has no reader, and nothing is read
        if (game.Read is null) return Task.FromResult<ConnectResult?>(null);
        var since = Stopwatch.StartNew();
        return Task.Run(async () =>
        {
            // a disposed game (the Steam retry's first process, a start the watch never took) ends the wait at once, and the next look sees it gone
            var read = await GameConnect.Known.WatchAsync(game, () => since.Elapsed, every => Task.Delay(connectEvery ?? every, game.Disposed).ContinueWith(_ => { }, TaskScheduler.Default));
            if (read is not null) log?.LogInformation("The game's connect: {Result}", read.Text);
            else log?.LogInformation("The game's connect result was not read (not there before the game exited or within {Seconds} s)", (int)GameConnect.Within.TotalSeconds);
            return read;
        });
    }

    /// <summary>Watches a client started with Steam for <c>quitWithin</c> (5 s) or until its window shows: its exit code when it quit, else null. With <c>/steam</c> the client quits (16010) before it opens a window when Steam does not come up, so a window or the time passed proves it did not refuse.</summary>
    int? QuitEarly(GameProcess game, out bool shown)
    {
        shown = false;
        var step = poll ?? TimeSpan.FromSeconds(1);
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < (quitWithin ?? TimeSpan.FromSeconds(5));)
        {
            if (game.ExitCode() is { } code) return code;
            if (game.WindowVisible())
            {
                shown = true;
                return null;
            }
            Thread.Sleep(step);
        }
        return game.ExitCode();
    }
}
