using System.IO;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>Downloads newly published content while the launcher is open (docs/launcher.md#content-packages). It asks for the list from time to time, downloads what is new beside the content folder and swaps it in while no game runs and no start is in progress.
/// A start stops it (<see cref="YieldAsync"/>) and goes on with what it loaded; it pauses while a game runs; errors are quiet and tried again with growing pauses. One download at a time, across launcher windows (<see cref="ContentPackages.LockPath"/>).</summary>
/// <param name="holdBack">True while something goes first: a launcher update.</param>
/// <param name="changed">What the popup shows has changed.</param>
/// <param name="every">The time between two looks; after a failure it doubles up to six times this.</param>
/// <param name="tick">How often the loop wakes, and how often it looks for a game while it downloads.</param>
public sealed class ContentBackground(ContentPackages packages, Func<bool> gameRunning, Func<IDisposable?> startLock, Func<string?> session, Action changed, Func<bool>? holdBack = null, ILogger? log = null, TimeSpan? every = null, TimeSpan? tick = null)
{
    readonly TimeSpan every = every ?? TimeSpan.FromMinutes(10), tick = tick ?? TimeSpan.FromSeconds(2);
    /// <summary>After a start the download waits this long: the game is not there yet when the start's content step ends.</summary>
    internal TimeSpan AfterStart { get; init; } = TimeSpan.FromMinutes(1);

    readonly Lock gate = new();
    CancellationTokenSource? cancel;
    Task run = Task.CompletedTask;
    int starts;
    int failures;
    long due = Environment.TickCount64;
    /// <summary>The sign-in the server refused: nothing is asked until it is another.</summary>
    string? refused;
    bool signInNeeded;

    /// <summary>The list the running or stopped download is for, and the one whose popup the player closed.</summary>
    byte[]? list, closed;
    ContentDownload? progress;
    bool paused;

    /// <summary>What the popup shows: null when nothing is downloading, or the player closed it for this content.</summary>
    public (ContentDownload Download, bool Paused)? Shown
    {
        get
        {
            lock (gate) return starts == 0 && progress is { } p && !(closed is not null && list is not null && closed.AsSpan().SequenceEqual(list)) ? (p, paused) : null;
        }
    }

    /// <summary>The popup stays away until other content is published.</summary>
    public void Close()
    {
        lock (gate) closed = list;
        changed();
    }

    void Changed() => changed();

    public async Task RunAsync(CancellationToken stop = default)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(tick, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stop.IsCancellationRequested) return;
            try { await Step(stop); }
            // nothing here may end the loop or reach the player
            catch (Exception e) { log?.LogWarning(e, "The background download of the content packages failed"); }
        }
    }

    async Task Step(CancellationToken stop)
    {
        lock (gate)
        {
            if (starts > 0 || Environment.TickCount64 < due) return;
            if (signInNeeded && session() == refused) return;
            signInNeeded = false;
        }
        if (holdBack?.Invoke() == true) return;
        if (gameRunning()) return;  // paused stays paused until the game is gone
        using var turn = TryLock(packages.LockPath);
        if (turn is null) return;  // another launcher window downloads
        Task task;
        CancellationTokenSource mine;
        lock (gate)
        {
            if (starts > 0) return;
            mine = cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            run = task = Task.Run(() => Download(mine.Token), CancellationToken.None);
        }
        // the game's start, or a start of another launcher that waits for the download, stops it: what is loaded stays
        while (await Task.WhenAny(task, Task.Delay(tick, CancellationToken.None)) != task)
            if (gameRunning() || File.Exists(packages.LockPath + ".wanted")) mine.Cancel();
        await task;
    }

    async Task Download(CancellationToken ct)
    {
        var signIn = session();
        var done = false;
        try
        {
            if (await packages.PublishedIsNewAsync(session, ct) is not { } published) { done = true; return; }
            lock (gate) (list, paused) = (published, false);
            var why = await packages.SyncAsync(gameRunning, (d, t) => { lock (gate) progress = new(d, t); changed(); }, cancel: ct, session: session, background: startLock);
            done = why is null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { log?.LogInformation("The background download of the content packages failed: {Why}", e.Message); }
        catch (OperationCanceledException) { }
        finally { Ended(done, ct.IsCancellationRequested, signIn); }
    }

    void Ended(bool done, bool stopped, string? signIn)
    {
        var game = !done && stopped && gameRunning();
        lock (gate)
        {
            // stopped for a game, or for the start of one: the popup says "paused" until the download goes on
            paused = !done && stopped && (game || starts > 0) && progress is not null;
            if (!paused) progress = null;
            if (done) failures = 0;
            else if (!stopped)
            {
                if (packages.NeedsSignIn) (signInNeeded, refused) = (true, signIn);
                failures++;
            }
            due = stopped ? 0 : Environment.TickCount64 + (long)(every * Math.Min(6, done ? 1 : 1 << Math.Min(failures - 1, 3))).TotalMilliseconds;
        }
        changed();
    }

    /// <summary>Stops the download for a start of this launcher and keeps it stopped until the returned turn is disposed. It returns when this start may download: the running download has ended and no other launcher window downloads (one that does is asked to stop),
    /// or <paramref name="skip"/> was cancelled.</summary>
    public async Task<Turn> YieldAsync(CancellationToken skip)
    {
        Task running;
        lock (gate)
        {
            starts++;
            cancel?.Cancel();
            running = run;
        }
        await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        changed();  // the start's own window shows the download now
        var mine = TryLock(packages.LockPath);
        if (mine is null)
        {
            using var wanted = Want(packages.LockPath + ".wanted");
            while (mine is null && !skip.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), skip).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                mine = TryLock(packages.LockPath);
            }
        }
        return new(this, mine);
    }

    /// <summary>A start's turn at the content folder; disposing it lets the background download go on, after <see cref="AfterStart"/>. <see cref="Done"/>: the start brought the folder to the published list, so nothing is left to show.</summary>
    public sealed class Turn(ContentBackground owner, IDisposable? held) : IDisposable
    {
        public bool Done { get; set; }

        public void Dispose()
        {
            held?.Dispose();
            lock (owner.gate)
            {
                if (Done) (owner.progress, owner.paused) = (null, false);
                owner.starts--;
                owner.due = Environment.TickCount64 + (long)owner.AfterStart.TotalMilliseconds;
            }
            owner.Changed();
        }
    }

    static FileStream? TryLock(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static FileStream? Want(string path)
    {
        try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
