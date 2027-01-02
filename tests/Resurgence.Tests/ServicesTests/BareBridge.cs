using Resurgence.Services;

namespace Resurgence.Tests.ServicesTests;

/// <summary>A launcher bridge with only the members every bridge has to give, so a test sees what the interface's own defaults answer; a started game is only noted.</summary>
public sealed class BareBridge : ILauncherBridge
{
    public List<string> Started { get; } = [];
    public TimeSpan? Clock { get; set; }
    public TimeSpan? ClockOff() => Clock;
    public InstallCheck? LowDisk { get; set; }
    public InstallCheck? LowSystemDisk() => LowDisk;
    public Result OpenFolder(string kind) => Result.Success;
    public Result ShowFile(string path) => Result.Success;
    public GameInstallInfo GameInstall { get; set; } = new(null, null, []);
    public SteamGameState Steam { get; set; }
    public Task<SteamGameState> ReadSteamGameAsync() => Task.FromResult(Steam);
    public Action? Detecting { get; set; }
    public void DetectGame() => Detecting?.Invoke();
    public Result ChooseGameFolder() => Result.Success;
    public void UseAutomaticGameFolder() { }
    public Result ClearCache(string kind) => Result.Success;
    public void OpenExternal(string url) { }
    public Result StartGame(GameLaunch launch) { Started.Add(launch.Url); return Result.Success; }
    public Task<Result> CloseGameAsync() => Task.FromResult(Result.Success);
    public Task<GameExit?> WhenGameExitsAsync() => new TaskCompletionSource<GameExit?>().Task;  // the game runs on: the launcher's end-of-hunt call (#1970) waits
    public Result RunGameRuntimes() => Result.Success;
    public void ToggleDevTools() { }
    public void RestartLauncher() { }
    public GameRun? LastRun => null;
    public bool WaitingForSteam => false;
    public void StartWithoutSteam() { }
    public event Action? StartStateChanged { add { } remove { } }
    public string? LastStartMode => null;
    public Task<ProblemReport> BuildReportAsync(string trigger) => Task.FromResult(new ProblemReport("", [], [], 0, trigger));
    public Task<ReportSent> SendReportAsync(ProblemReport report) => Task.FromResult(new ReportSent(null, null));
    public string SaveReport(ProblemReport report) => "";
    public string ReportConsent { get; set; } = "unset";
    public bool ReportNoticeDue => false;
    public void AnswerReportNotice(string consent, bool withDump) { }
    public IReadOnlyList<InstallCheck> Checks { get; set; } = [];
    public Task<IReadOnlyList<InstallCheck>> CheckInstallAsync() => Task.FromResult(Checks);
    public Result FixDisplay() => Result.Success;
}
