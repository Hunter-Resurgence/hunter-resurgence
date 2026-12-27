using System.Net.Http;
using Microsoft.Extensions.Logging;
using Resurgence.Services;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

namespace Resurgence.Launcher;

/// <summary>
/// The launcher's own update, shown on the existing patch screens: check at start, download (Downloading, Kind Launcher), then the "launcher updated" notice;
/// its OK button restarts into the new version (<see cref="ApplyAndRestart"/>). Nothing happens while the game runs, and any failure leaves the installed version.
/// Every check writes one line to launcher.log (#2041); a check that failed or was held back by a game is tried again (<see cref="RetryAsync"/>), and a start refused for an old launcher asks for one at once (<see cref="CheckLauncherAsync"/>).
/// </summary>
/// <param name="gameRunning">Whether the game runs, asked fresh before a check and before an apply.</param>
/// <param name="statusRunning">The same for the half-second status poll of the patch screens; null: <paramref name="gameRunning"/>. It may be a cached answer: only what is shown follows it, never what is done.</param>
/// <param name="log">launcher.log; null: nothing is written.</param>
/// <param name="namingWithin">How long naming the blockers may take (default 2 s): the game check just asked the same WMI service, which may hang; then the blocker stays unnamed.</param>
/// <param name="blockers">Names the game processes that block ("pid 41 (main, parent 1, running)"), for the log and the refusal dialog; asked only when <paramref name="gameRunning"/> says a game runs.</param>
public sealed class LauncherUpdater(UpdateManager manager, Func<bool> gameRunning, Func<bool>? statusRunning = null, ILogger? log = null, Func<string?>? blockers = null, TimeSpan? namingWithin = null) : IPatchService
{
    /// <summary>How long a failed or held-back check waits before the next one.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(10);

    volatile PatchStatus status = PatchStatus.Idle;
    UpdateInfo? downloaded;
    bool downloading; // only the check's own task reads and writes it
    volatile UpdateCheck last = new(UpdateOutcome.NotInstalled);
    Task<bool>? running;
    readonly object gate = new();

    /// <summary>The updater of an installed launcher, with the latest release of this repository as its feed; null when the launcher was not installed by Velopack (a dev run, the tests).</summary>
    public static LauncherUpdater? Create() =>
        VelopackLocator.IsCurrentSet && new UpdateManager(new LatestReleaseSource()) is { IsInstalled: true } m
            ? new(m, GameFiles.ClientBlocksNow, Every(TimeSpan.FromSeconds(10), GameFiles.ClientBlocksNow), LauncherLog.Default.CreateLogger(typeof(LauncherUpdater).FullName!), BlockingNow) : null;

    static string BlockingNow() => ClientCopies.Describe(ClientCopies.Read(Settings.Load().ClientExe).Where(c => !c.Stuck));

    /// <summary>The probe's last answer for <paramref name="span"/>: the patch screens ask every half second, and the probe (<see cref="GameFiles.ClientBlocks"/>) queries WMI while a game runs.</summary>
    internal static Func<bool> Every(TimeSpan span, Func<bool> probe)
    {
        var (at, last) = (DateTime.MinValue, false);
        return () =>
        {
            lock (probe)
            {
                if (DateTime.UtcNow - at >= span) (at, last) = (DateTime.UtcNow, probe());
                return last;
            }
        };
    }

    /// <summary>The new window comes to the front only after the restart of an update, and never over a running game.</summary>
    public static bool ShouldActivate(bool restartedAfterUpdate, bool gameRunning) => restartedAfterUpdate && !gameRunning;

    /// <summary>The update is found, downloaded and waiting for the restart.</summary>
    public bool Pending => downloaded is not null;

    /// <summary>A check, with its download, is running.</summary>
    public bool Checking => running is { IsCompleted: false };

    public Task<PatchStatus> StatusAsync() => Pending ? Task.Run(() => (statusRunning ?? gameRunning)() ? PatchStatus.Idle : status) : Task.FromResult(status); // off the page's thread: the probe queries WMI while a game runs

    /// <summary>
    /// Check and download once; a check that is already running is the one waited for. False when there was no update, the game runs, or something failed (the installed version stays); true when an update is downloaded.
    /// Every outcome writes its line to launcher.log and is kept for <see cref="CheckLauncherAsync"/> and <see cref="RetryAsync"/>.
    /// </summary>
    public Task<bool> CheckAsync()
    {
        lock (gate) return running ??= Run();
    }

    async Task<bool> Run()
    {
        await Task.Yield(); // the caller has the task before it can end and clear itself
        try { return await Check(); }
        finally { lock (gate) running = null; }
    }

    bool Done(UpdateOutcome outcome, string? detail, string line, bool ok = false)
    {
        last = new(outcome, detail);
        log?.LogInformation("Launcher update: {Line}", line);
        return ok;
    }

    async Task<bool> Check()
    {
        var shown = "?";
        downloading = false;
        try
        {
            if (!manager.IsInstalled) return Done(UpdateOutcome.NotInstalled, null, "not checked, this launcher was not installed by Velopack");
            if (await Task.Run(gameRunning)) // off the caller's thread: the start calls this synchronously
            {
                var who = await NameBlockersAsync();
                return Done(UpdateOutcome.Blocked, who, who is null ? "not checked, a game client blocks it (it could not be named)" : $"not checked, a game client blocks it: {who}");
            }
            if (downloaded is { } waiting) return Done(UpdateOutcome.Ready, null, $"{waiting.TargetFullRelease.Version} is downloaded, waiting for the restart", true);
            shown = manager.CurrentVersion?.ToString() ?? "?";
            if (await manager.CheckForUpdatesAsync() is not { } update) return Done(UpdateOutcome.UpToDate, null, $"up to date at {shown}");
            var asset = update.TargetFullRelease;
            log?.LogInformation("Launcher update: found {Version} (this is {Current}), downloading {Size} bytes", asset.Version, shown, asset.Size);
            status = new(PatchState.Downloading, DownloadKind.Launcher, 0, asset.Version.ToString(), asset.Size);
            downloading = true;
            await manager.DownloadUpdatesAsync(update, p => status = status with { Progress = p / 100.0 });
            downloaded = update;
            status = new(PatchState.Ready, Notice: LauncherNotice.LauncherReady);
            return Done(UpdateOutcome.Ready, null, $"downloaded {asset.Version}, waiting for the restart", true);
        }
        // a feed or download that fails in any way (network, checksum, a locked package folder) must not stop the launcher
        catch (Exception e)
        {
            status = PatchStatus.Idle;
            var why = Failure(e);
            last = new(downloading ? UpdateOutcome.DownloadFailed : UpdateOutcome.Failed, why);
            log?.LogWarning("Launcher update: failed at {Current}: {Why}", shown, why);
            return false;
        }
    }

    /// <summary>The blocking processes named, or null when there is no namer, it found none, or it took longer than <c>namingWithin</c> (it keeps running on its pool thread, and nothing waits for it).</summary>
    async Task<string?> NameBlockersAsync()
    {
        if (blockers is null) return null;
        var naming = Task.Run(blockers);
        if (await Task.WhenAny(naming, Task.Delay(namingWithin ?? TimeSpan.FromSeconds(2))) != naming) return null;
        try { return naming.Result is { Length: > 0 } who ? who : null; }
        catch (Exception) { return null; }
    }

    /// <summary>The failure in one line: the exception's type and message, and the HTTP status of a feed or a download that answered one.</summary>
    internal static string Failure(Exception e)
    {
        var http = Chain(e).OfType<HttpRequestException>().Select(h => h.StatusCode).FirstOrDefault(s => s is not null);
        var line = $"{e.GetType().Name}: {e.Message}".ReplaceLineEndings(" ").Trim() + (http is { } status && !e.Message.Contains(((int)status).ToString(), StringComparison.Ordinal) ? $" (HTTP {(int)status})" : "");
        return line.Length > 240 ? line[..240] + "…" : line;
    }

    static IEnumerable<Exception> Chain(Exception? e) { for (; e is not null; e = e.InnerException) yield return e; }

    /// <summary>
    /// A start was refused for an old launcher: checks now (unless an update is downloaded, or a check runs: that one is waited for) and says what came of it. The download's progress is in <see cref="StatusAsync"/> meanwhile.
    /// A game that runs holds it back as ever: nothing is applied during a hunt.
    /// </summary>
    public async Task<UpdateCheck> CheckLauncherAsync()
    {
        await CheckAsync();
        return last;
    }

    /// <summary>
    /// While the launcher stays open: a check that failed or that a game held back is made again every <paramref name="every"/> (default <see cref="RetryEvery"/>), never one that found the launcher up to date.
    /// A check while a game runs is held back, so no update is downloaded during a hunt. Runs until <paramref name="stop"/>.
    /// </summary>
    public async Task RetryAsync(TimeSpan? every = null, CancellationToken stop = default)
    {
        using var timer = new PeriodicTimer(every ?? RetryEvery);
        try { while (await timer.WaitForNextTickAsync(stop)) await RetryOnceAsync(); }
        catch (OperationCanceledException) { }
    }

    /// <summary>One tick of <see cref="RetryAsync"/>: checks again when the last check failed or was held back, else nothing.</summary>
    internal async Task RetryOnceAsync()
    {
        if (last.Outcome is not (UpdateOutcome.Failed or UpdateOutcome.DownloadFailed or UpdateOutcome.Blocked)) return;
        log?.LogInformation("Launcher update: the last check {Outcome}, checking again", last.Outcome == UpdateOutcome.Blocked ? "was held back by a game" : "failed");
        await CheckAsync();
    }

    /// <summary>Applies the downloaded update and starts the new launcher; false (nothing done) when none is waiting or the game runs.</summary>
    public bool ApplyAndRestart()
    {
        if (downloaded is null) return false;
        if (gameRunning())
        {
            log?.LogInformation("Launcher update: the restart waits, a game client runs");
            return false;
        }
        // the updater waits for this process to end; it ends through the window's clean close and Program's TerminateProcess (#1256), not through Velopack's Environment.Exit, which would run the DLL clean-up that crashes on Windows 10.
        // The log says that this stop is planned, not a crash
        LauncherLog.Default.Write(Microsoft.Extensions.Logging.LogLevel.Information, $"The launcher restarts to install version {downloaded.TargetFullRelease.Version}");
        manager.WaitExitThenApplyUpdates(downloaded.TargetFullRelease, false, true, WebViewStart.ForwardedArgs(Environment.GetCommandLineArgs().Skip(1))); // the restart keeps the arguments (Steam's %command%), but not the stale --wait-for of an earlier restart
        MainWindow.CloseForUpdate();
        return true;
    }
}

/// <summary>
/// The launcher's update feed: the files of the release GitHub marks Latest, which is never a draft or a pre-release. No call to GitHub's API, whose limit of 60 an hour is shared by everybody behind one address (#2598).
/// Nothing falls back to the API: it names the same files on the same host.
/// The release's releases.win.json holds one delta, made against the full package listed before it. Velopack would lay it over any older package too, where a file the delta calls unchanged stays old:
/// the delta is offered only over the version it was made from, and from further behind the full package is downloaded.
/// </summary>
/// <param name="quiet">How long a package download may bring nothing, once the server has answered, before it is given up (default 10 minutes).</param>
internal sealed class LatestReleaseSource(string url = LatestReleaseSource.Releases, IFileDownloader? downloader = null, TimeSpan? quiet = null)
    : SimpleWebSource(url, downloader ?? new GivesUpWhenQuiet(quiet ?? TimeSpan.FromMinutes(10)))
{
    internal const string Releases = "https://github.com/hunter-resurgence/hunter-resurgence/releases/latest/download/";

    public override async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        var feed = await base.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);
        var before = feed.Assets.Where(a => a.Type == VelopackAssetType.Full).Select(a => a.Version).OrderDescending().ElementAtOrDefault(1);
        if (before is null || before != latestLocalRelease?.Version) feed.Assets = [.. feed.Assets.Where(a => a.Type != VelopackAssetType.Delta)];
        return feed;
    }

    // Velopack's time limit ends a package request only until the server answers: a body that stopped arriving was waited for without end, and the next check with it.
    // Here every piece that arrives starts the wait anew, so a slow download has no limit. The wait is long on purpose: a proxy or virus scanner that reads the whole file
    // before it passes any of it on is silent meanwhile, and a launcher that always gave up there would never update again.
    sealed class GivesUpWhenQuiet(TimeSpan quiet) : HttpClientFileDownloader
    {
        protected override async Task DownloadToStreamInternal(HttpClient client, string requestUri, Stream destination, Action<int>? progress = null, CancellationToken cancelToken = default)
        {
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
            try
            {
                using var response = await client.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, silence.Token); // the wait for the answer keeps Velopack's limit
                response.EnsureSuccessStatusCode();
                silence.CancelAfter(quiet);
                using var body = await response.Content.ReadAsStreamAsync(silence.Token);
                var (size, done, buffer) = (response.Content.Headers.ContentLength ?? 0, 0L, new byte[81920]);
                for (int read; (read = await body.ReadAsync(buffer, silence.Token)) > 0;)
                {
                    silence.CancelAfter(quiet);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancelToken);
                    done += read;
                    if (size > 0) progress?.Invoke((int)(100 * done / size));
                }
            }
            catch (OperationCanceledException e) when (silence.IsCancellationRequested && !cancelToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The download stopped: nothing arrived for {quiet.TotalSeconds:0} seconds.", e);
            }
        }
    }
}
