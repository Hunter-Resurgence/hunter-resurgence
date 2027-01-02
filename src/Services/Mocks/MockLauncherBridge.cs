using Microsoft.Extensions.Logging;

namespace Resurgence.Services.Mocks;

/// <param name="mock">Development states of the "Game folder" window: "folder:two" (a second install seen), "folder:manual" (chosen by the player), "folder:gone" (the chosen folder lost the game), "folder:none" (no game; a start says so),
/// "folder:refuse" (the picker refuses the folder). "licence:owned", "licence:not_owned", "licence:unknown" and "licence:downloading" (no game, what Steam's files say, and the licence the server reports), "licence:nosteam" (no game, no Steam). States of the game check (docs/website.md#the-game-check): "check:old", "check:updating", "check:newer", "check:files", "check:compat", "check:path", "check:steam",
/// "check:windows", "check:smartapp" (Smart App Control's block), "check:disk", "check:systemdisk" (the system drive is low: the warning, and a dialog with "Start anyway" at Play), "check:running", "check:dlls", "check:runtime", "check:content", "check:launcher" (a part of the launcher is missing or blocked) (one problem each) and "check:many" (an old game, a path and a disk warning). Opening Steam "fixes" the problem, as the player would in Steam.
/// "clock:behind" (61 minutes) and "clock:ahead" (3 hours): the PC's clock is off the server's, so Play asks first.
/// Steam states of a start (docs/website.md#starting-without-steam): "steam:none" (Steam is not installed: the start goes on without it at once) and "steam:wait" (Steam is not signed in: the start waits for it 20 seconds or until "Start without Steam"); "check:steam" is the first one.
/// "launch:nodirect", "launch:unknown" and "launch:refused": the starts the direct connection refuses (no name announced, a copy of the game the launcher does not know, the host patch refused).
/// States of a game that is closing (docs/website.md#the-game-check): "leftover:wait" (a start waits 10 seconds for the previous game, "Closing the previous game…", then goes on, without Steam as "steam:none"; Close the game works as slowly), and with the game running "close:slow" (Close the game
/// works 10 seconds, then the game is closed), "close:denied" (then it says the game runs with administrator rights), and "close:stuck" (then it says Windows could not end it).
/// "content:download": a start's content step (<see cref="PrepareStart"/>, before the launch) shows "Downloading game content… (12 / 85 MB)" for 10 seconds (<see cref="Pause"/>), then goes on, without Steam as "steam:none".
/// "content:background": the popup of a download while the launcher is open (<see cref="BackgroundContent"/>); a start takes it over and shows the window of "content:download". "content:paused": the popup of one that waits for the game.</param>
public sealed class MockLauncherBridge(ILogger<MockLauncherBridge> log, string? mock = null) : ILauncherBridge
{
    const string Steam = @"C:\Program Files (x86)\Steam\steamapps\common\Hunter", Chosen = @"D:\Games\Hunter";

    string? check = mock switch { { } m when m.StartsWith("check:") => m[6..], "close:slow" or "close:denied" or "close:stuck" => "running", "leftover:wait" or "content:download" or "content:background" => "steam-none", "steam:wait" => "steam", "steam:none" => "steam-none", _ => null };
    readonly ManualResetEventSlim skipWait = new();
    readonly ManualResetEventSlim downloadDone = new();
    TaskCompletionSource closingDone = new();

    public Task<IReadOnlyList<InstallCheck>> CheckInstallAsync() => Task.FromResult(Checks());

    static InstallCheck SystemDisk => new("disk", "warn", "Check.Disk.System", new Dictionary<string, string> { ["drive"] = @"C:\", ["free"] = "228 MB" });
    // "cardlost:offer" asks at Play about the renderer, "cardlost:froze" after a game the launcher did not close
    public string? RendererOffer() => mock switch { "cardlost:offer" => "CardLost.Offer", "cardlost:froze" => "CardLost.OfferFroze", _ => null };

    public InstallCheck? LowSystemDisk() => check == "systemdisk" ? SystemDisk : null;
    public TimeSpan? ClockOff() => mock switch { "clock:behind" => TimeSpan.FromMinutes(-61), "clock:ahead" or "start:part:clock" => TimeSpan.FromHours(3), _ => null };

    IReadOnlyList<InstallCheck> Checks()
    {
        InstallCheck Ok(string id) => new(id, "ok", "Check.Ok");
        InstallCheck Problem(string id, string level, string text, string? fix = null, params (string, string)[] args) => new(id, level, text, args.ToDictionary(a => a.Item1, a => a.Item2), fix);
        var steam = Problem("steam", "warn", "Check.Steam.Fallback", "open-steam"); // a warning: the game starts without Steam
        var noSteam = Problem("steam", "warn", "Check.Steam.NotInstalled"); // not installed: nothing to open
        var old = Problem("version", "block", "Check.Version.Old", "open-steam");
        var path = Problem("path", "warn", "Check.Path.NonAscii", "choose-folder", ("path", @"C:\Users\Zoë\Games\Hunter"));
        var disk = check == "systemdisk" ? SystemDisk : Problem("disk", "warn", "Check.Disk.Low", null, ("drive", "C:"), ("free", "600 MB"));
        IReadOnlyList<InstallCheck> all =
        [
            GameInstall.Folder is null ? Problem("game", "block", "Check.Game.NotFound", "choose-folder") : Ok("game"),
            check switch
            {
                "old" or "many" => old,
                "updating" => Problem("version", "block", "Check.Version.Updating", "open-steam"),
                "newer" => Problem("version", "warn", "Check.Version.Newer"),
                _ => Ok("version"),
            },
            check == "files" ? Problem("files", "block", "Check.Files.Missing", "verify-files", ("file", "pc3.arc")) : Ok("files"),
            check == "exe" ? Problem("exe", "block", "Check.Exe.Other", "open-steam", ("version", "1.0.0.0")) : Ok("exe"),
            check == "compat" ? Problem("compat", "warn", "Check.Compat.On", "open-folder", ("file", "TheGame.exe"), ("settings", "RUNASADMIN")) : Ok("compat"),
            check is "path" or "many" ? path : Ok("path"),
            check == "steam" ? steam : check == "steam-none" ? noSteam : Ok("steam"),
            check is "windows" or "smartapp" ? Problem("windows", "warn", check == "smartapp" ? "Check.Windows.SmartApp" : "Check.Windows.Blocked", null, ("file", "crashreport.dll")) : Ok("windows"),
            check is "disk" or "systemdisk" or "many" ? disk : Ok("disk"),
            check == "display" ? Problem("display", "warn", "Check.Display.Mode", "fix-display", ("mode", "1366x768 60 Hz")) : check == "virtual" ? Problem("display", "warn", "Check.Display.Virtual", null, ("adapter", "Remote Display Adapter")) : Ok("display"),
            check == "running" ? Problem("running", "block", "Check.Running") : Ok("running"),
            check == "dlls" ? Problem("dlls", "warn", "Check.Dlls.Extra", "open-folder", ("files", "d3d9.dll")) : Ok("dlls"),
            check == "runtime" ? Problem("runtime", "warn", "Check.Runtime.Missing", "install-runtimes", ("components", "Microsoft Visual C++ 2010 Redistributable (x86)"), ("files", "msvcr100.dll")) : Ok("runtime"),
            check == "content" ? Problem("content", "warn", "Check.Content.UserName") : Ok("content"),
            check == "launcher" ? Problem("launcher", "warn", "Check.Launcher.Part") : Ok("launcher"),
        ];
        return all;
    }

    bool installed;
    public void DetectGame() { if (installed) GameInstall = new(Steam, "steam-library", []); }
    public Task<SteamGameState> ReadSteamGameAsync() => Task.FromResult(mock switch { "licence:downloading" => SteamGameState.Downloading, "licence:owned" => SteamGameState.Owned, "licence:not_owned" => SteamGameState.NotOwned, _ => SteamGameState.Unknown });
    public bool SteamInstalled => mock is not ("steam:none" or "licence:nosteam");
    public GameInstallInfo GameInstall { get; private set; } = mock switch
    {
        "folder:two" => new(Steam, "steam-library", [@"E:\SteamLibrary\steamapps\common\Hunter"]),
        "folder:manual" => new(Chosen, "manual", []),
        "folder:gone" => new(Steam, "steam-library", [], @"D:\Games\Old"),
        "folder:none" or "licence:owned" or "licence:not_owned" or "licence:unknown" or "licence:downloading" or "licence:nosteam" => new(null, null, []),
        _ => new(Steam, "steam-library", []),
    };
    public Result ChooseGameFolder()
    {
        if (mock == "folder:refuse") return Result.Fail("Settings.FolderNoGame");
        GameInstall = new(Chosen, "manual", []);
        return Result.Success;
    }
    public void UseAutomaticGameFolder() => GameInstall = new(Steam, "steam-library", []);
    public Result OpenFolder(string kind) { log.LogInformation("open folder {Kind}", kind); return Result.Success; }
    public Result ShowFile(string path) { log.LogInformation("show file {Path}", path); return Result.Success; }
    public Result ClearCache(string kind) { log.LogInformation("clear {Kind} cache", kind); return Result.Success; }
    public void OpenExternal(string url)
    {
        log.LogInformation("open {Url}", url);
        if (url.StartsWith("steam://")) check = null; // the player fixes it in Steam
        if (url.StartsWith("steam://install/") && mock == "licence:owned") installed = true; // Steam installs the game; the next look for it finds it
    }
    public bool HasContentFolder { get; set; }
    /// <summary>The content packages step of a start, before the launch (as the launcher's): "content:download" shows the download notice for <see cref="Pause"/>.</summary>
    public MountedContent? PrepareStart(IReadOnlyList<string> addons)
    {
        if (mock is not ("content:download" or "content:check" or "content:background")) return null;
        if (mock == "content:background") BackgroundContent = null; // the start has it now
        ContentDownload = mock == "content:check" ? new(0, 0) : new(12 << 20, 85 << 20);
        StartStateChanged?.Invoke();
        downloadDone.Wait(Pause); // ends early with FinishDownload
        ContentDownload = null;
        StartStateChanged?.Invoke();
        return null;
    }
    public Result StartGame(GameLaunch launch)
    {
        log.LogInformation("start game {Url}", launch.Url);
        if (mock == "start:elevation") return Result.Fail("Launch.StartElevation"); // Windows refused the start with error 740
        if (mock?.StartsWith("tooold:") == true) return new(false, "Launch.TooOld", "/download"); // the server's minimum is above this launcher; the update the dialog shows is the patch service's (MockPatchService)
        // as the launcher: the game and the running game keep their older keys, version, files and exe say the check's text
        if (Checks().FirstOrDefault(c => c.Level == "block") is { } blocked)
            return Result.Fail(blocked.Id switch { "game" => "Launch.NoGame", "running" => "Launch.AlreadyRunning", _ => blocked.Text });
        // the starts the direct connection refuses: no name announced, a copy of the game the launcher does not know, the host patch refused
        if (mock switch { "launch:nodirect" => "Launch.NoDirect", "launch:unknown" => "Launch.UnknownGame", "launch:refused" => "Launch.Unsupported", _ => null } is { } refused) return Result.Fail(refused);
        if (mock == "leftover:wait") Closing("Launch.ClosingPrevious").GetAwaiter().GetResult(); // off the UI thread, like the real wait
        LastStartMode = null; // as the launcher: this start has no mode yet
        StartStateChanged?.Invoke();
        if (mock == "steam:wait" && check == "steam")
        {
            skipWait.Reset();
            WaitingForSteam = true;
            StartStateChanged?.Invoke();
            skipWait.Wait(SteamWait);
            WaitingForSteam = false;
        }
        LastStartMode = check is "steam" or "steam-none" ? "nosteam" : "steam";
        StartStateChanged?.Invoke();
        return Result.Success;
    }
    public async Task<Result> CloseGameAsync()
    {
        log.LogInformation("close game");
        if (mock is "leftover:wait" or "close:slow" or "close:denied" or "close:stuck") await Closing("Launch.Closing");
        if (mock == "close:denied") return Result.Fail("Launch.CloseDenied");
        if (mock == "close:stuck") return Result.Fail("Launch.CloseFailed");
        if (check == "running") check = null;
        return Result.Success;
    }
    public string? ClosingGame { get; private set; }
    public ContentDownload? ContentDownload { get; private set; }
    public ContentDownload? BackgroundContent { get; private set; } = mock is "content:background" or "content:paused" ? new(12 << 20, 85 << 20) : null;
    public bool BackgroundContentPaused => mock == "content:paused";
    public void CloseBackgroundContent()
    {
        BackgroundContent = null;
        StartStateChanged?.Invoke();
    }
    /// <summary>The game "closes" for <see cref="Pause"/> or until <see cref="FinishClosing"/>, then the state is gone again.</summary>
    async Task Closing(string text)
    {
        var done = closingDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ClosingGame = text;
        StartStateChanged?.Invoke();
        await Task.WhenAny(done.Task, Task.Delay(Pause));
        ClosingGame = null;
        StartStateChanged?.Invoke();
    }
    /// <summary>How long the closing states last: long enough to look at the progress text.</summary>
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>How long "steam:wait" waits for Steam unless the button ends it: the launcher's longest wait.</summary>
    public TimeSpan SteamWait { get; set; } = TimeSpan.FromSeconds(20);
    public bool WaitingForSteam { get; private set; }
    public void StartWithoutSteam() => skipWait.Set();
    /// <summary>Ends the content download of <see cref="PrepareStart"/> now (a test looks at the notice for as long as it needs).</summary>
    public void FinishDownload() => downloadDone.Set();
    public void SkipContentDownload() => downloadDone.Set();
    /// <summary>The closing game is gone now (a test looks at the text for as long as it needs).</summary>
    public void FinishClosing() => closingDone.TrySetResult();
    public event Action? StartStateChanged;
    public string? LastStartMode { get; private set; }
    /// <summary>No game runs here: after the old five seconds a normal hunt ("legacy" and "legacy:refused": one that proved the direct connection, so the removal of the old connection setup follows); "exit:steam|blocked|blockedchanged|denied|deniedfile|deniedmod|deniedsystem|runtime|noruntime|dll|dllfile|closed|clock|display|router|cut|timeout|crash|session|connect|launch|running|settings|graphics|mods|modsone|modslocked" ends the start within seconds for that cause instead ("noruntime": the runtimes button fails, as with no runtimes in the game folder; "dllfile": a refused start of a game with a changed steam_api.dll; "blockedchanged": app control with a changed steam_api.dll; "denied", "deniedfile", "deniedmod", "deniedsystem": access denied with no file found, a refused game file, a mod's file, one outside the game folder; "display": a closed-right-away exit after a start where the display check warned; "mods": an abort with a mod's five files in the game folder, "modsone": with d3d9.dll alone, "modslocked": the five, and their move is refused for a file in use).</summary>
    public async Task<GameExit?> WhenGameExitsAsync()
    {
        var cause = mock is { } m && m.StartsWith("exit:") ? m[5..] : null;
        // the launcher closed the game for a lost graphics card: "exit:cardlost" and, in full screen, "exit:cardlostfull"
        if (cause is "cardlost" or "cardlostfull")
        {
            LastRun = new(DateTimeOffset.Now.AddMinutes(-9), TimeSpan.FromMinutes(9), 1, true);
            return new(1, 540, LastStartMode ?? "steam", false, "cardlost", Fullscreen: cause == "cardlostfull");
        }
        if (cause is "online" or "offline" or "timeout")
        {
            await Task.Delay(1500);
            LastRun = new(DateTimeOffset.Now.AddSeconds(-45), TimeSpan.FromSeconds(45), 16002, true, LastStartMode ?? "steam", Connection: "direct", HostPatch: "applied");
            return new(16002, 45, LastStartMode ?? "steam", false, null, Direct: cause);
        }
        if (cause is null)
        {
            await Task.Delay(5000);
            LastRun = new(DateTimeOffset.Now.AddSeconds(-5), TimeSpan.FromSeconds(5), 0, true);
            return new(0, 5, LastStartMode ?? "steam", false, null, LegacyCleanup: mock is "legacy" or "legacy:refused");
        }
        await Task.Delay(1500);
        var code = cause switch { "steam" => 16010, "blocked" => unchecked((int)3236495362), "runtime" or "noruntime" => unchecked((int)3221225781), "closed" or "clock" or "display" or "router" => 0, "dll" => unchecked((int)3221225785), "dllfile" => unchecked((int)3221225781), "blockedchanged" => unchecked((int)3236495362), "session" => 16001, "denied" or "deniedfile" or "deniedmod" or "deniedsystem" => unchecked((int)3221225506), "connect" => 16002, "launch" => 16004, "running" => 16007, "settings" => 16008, "graphics" => 16009, _ => unchecked((int)3221226505) };
        LastRun = new(DateTimeOffset.Now.AddSeconds(-4), TimeSpan.FromSeconds(4), code, cause != "steam", LastStartMode ?? "steam");
        return new(code, 4, LastStartMode ?? "steam", cause != "cut", cause == "noruntime" ? "runtime" : cause is "clock" or "display" or "router" ? "closed" : cause is "modslocked" or "modsone" ? "mods" : cause == "dllfile" ? "dll" : cause.StartsWith("denied") ? "denied" : cause == "blockedchanged" ? "blocked" : cause == "cut" ? null : cause, cause == "clock" ? TimeSpan.FromHours(3) : null,
            cause == "display" ? new InstallCheck("display", "warn", "Check.Display.Mode", new Dictionary<string, string> { ["mode"] = "1366x768 60 Hz" }, "fix-display") : null, Direct: cause == "cut" ? "cut" : null, Router: cause == "router",
            Mods: cause is "mods" or "modslocked" or "modsone" ? new(ModFilesHere, []) : null,
            File: cause switch { "dllfile" or "blockedchanged" => "steam_api.dll", "deniedfile" => @"C:\Games\Hunter\PhysXLoader.dll", "deniedmod" => @"C:\Games\Hunter\d3d9.dll", "deniedsystem" => @"C:\Windows\SysWOW64\msvcr100.dll", _ => null }, Refused: cause == "dllfile", FileKind: cause switch { "deniedmod" => RefusedFileKind.Mod, "deniedsystem" => RefusedFileKind.Outside, _ => RefusedFileKind.Game });
    }
    public event Action? RuntimesInstalled;
    public Result RunGameRuntimes()
    {
        log.LogInformation("run game runtimes");
        if (mock == "exit:noruntime") return Result.Fail("Launch.NoRuntimes");
        if (check == "runtime") check = null; // installed: the check is ok again
        RuntimesInstalled?.Invoke();
        return Result.Success;
    }

    // files moved out of the game folder (#1253): "exit:mods" moves the mod's five files, "mods:moved" starts with them moved (Settings offers them back)
    static readonly string[] ModPack = ["d3d9.dll", "winmm.dll", "thlocal.asi", "thnetlog.asi", "thpatch.asi"];
    string[] ModFilesHere => mock is "exit:modsone" or "mods:playone" ? ["d3d9.dll"] : ModPack;
    public MovedFiles? MovedFiles { get; private set; } = mock == "mods:moved" ? new(new DateTimeOffset(2026, 12, 1, 18, 4, 0, TimeSpan.Zero), @"C:\Users\Hunter\AppData\Roaming\hunter-resurgence\moved-files\2026-12-01_18-04-00", ModPack) : null;
    // #1342: "mods:play" asks at Play about the mod's five files, "mods:playone" about d3d9.dll alone, "mods:playlocked" about the five with a file in use; "mods:ignored" starts with them chosen "Don't ask again" for
    IReadOnlyList<string>? ignored = mock == "mods:ignored" ? ModPack : null;
    string[]? AtPlay => mock is "mods:play" or "mods:playlocked" ? ModPack : mock == "mods:playone" ? ["d3d9.dll"] : null;
    public ModFiles? ModsAtPlay() => ignored is null && AtPlay is { } files ? new(files, []) : null;
    public void ModsAnswered(bool moved, bool dontAsk)
    {
        log.LogInformation("extra files at play: {Answer}", moved ? "moved" : dontAsk ? "start anyway, don't ask again" : "start anyway");
        if (!moved && dontAsk) ignored = AtPlay;
    }
    public void ModsClosed() => log.LogInformation("extra files at play: closed");
    public IReadOnlyList<string>? IgnoredMods => ignored;
    public void AskModsAgain() => ignored = null;
    public FileMove MoveModFiles()
    {
        log.LogInformation("move mod files");
        if (mock is "exit:modslocked" or "mods:playlocked") return new(false, "Mods.Locked", "d3d9.dll");
        MovedFiles = new(DateTimeOffset.Now, @$"C:\Users\Hunter\AppData\Roaming\hunter-resurgence\moved-files\{DateTimeOffset.Now:yyyy-MM-dd_HH-mm-ss}", ModFilesHere);
        return new(true, Moved: MovedFiles);
    }
    public FileMove RestoreModFiles()
    {
        log.LogInformation("restore mod files");
        var back = MovedFiles;
        MovedFiles = null;
        return new(true, Moved: back);
    }
    public void ToggleDevTools() => log.LogInformation("toggle dev tools");
    public void RestartLauncher() => log.LogInformation("restart launcher");
    public bool RestartForUpdate() { RestartLauncher(); return mock != "restart:held"; } // "restart:held": a game started since the download
    public Result FixDisplay() { log.LogInformation("fix display"); check = null; return Result.Success; }

    // problem reports: nothing is collected here; a start that "ran" five seconds counts as a short one
    public GameRun? LastRun { get; private set; }
    public string ReportConsent { get; set; } = mock == "report:notice" ? "auto" : "unset";
    bool noticed;
    public bool ReportNoticeDue => mock == "report:notice" && !noticed;
    public void AnswerReportNotice(string consent, bool withDump) => (noticed, ReportConsent) = (true, consent);
    public Task<ProblemReport> BuildReportAsync(string trigger) =>
        Task.FromResult(new ProblemReport(Path.Combine(Path.GetTempPath(), "problem-report.zip"), ["debug.log", "settings.json", "events.txt", "starts.json", "system.txt"], ["cef.log"], 48_213, trigger));
    public Task<ReportSent> SendReportAsync(ProblemReport report) { log.LogInformation("send report {Trigger}", report.Trigger); return Task.FromResult(new ReportSent("p1-0a1b2c3d", null)); }
    public string SaveReport(ProblemReport report) => @"C:\Users\Hunter\Downloads\problem-report.zip";
}
