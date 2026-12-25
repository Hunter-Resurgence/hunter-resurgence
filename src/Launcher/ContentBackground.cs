using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Resurgence.Services;

namespace Resurgence.Launcher;

/// <summary>Downloads newly published content while the launcher is open (docs/launcher.md#content-packages), slowly and after a random wait, and says what the popup shows.
/// A start stops it (<see cref="YieldAsync"/>) and goes on with what it loaded; a game stops it too.</summary>
/// <param name="startLock">The game-start lock, which the download takes around what changes the folder.</param>
/// <param name="holdBack">True while something goes first: a launcher update.</param>
/// <param name="metered">True on a line Windows calls metered: then only a start downloads, where the player has the button.</param>
/// <param name="changed">What the popup shows has changed.</param>
/// <param name="every">The time between two looks; after a failure it doubles up to six times as long.</param>
/// <param name="tick">How often the loop wakes, and how often it looks for a game during a download.</param>
public sealed class ContentBackground(ContentPackages packages, Func<bool> gameRunning, Func<IDisposable?> startLock, Func<string?> session, Action changed,
    Func<bool>? holdBack = null, ILogger? log = null, TimeSpan? every = null, TimeSpan? tick = null, Func<bool>? metered = null)
{
    readonly TimeSpan every = every ?? TimeSpan.FromMinutes(10), tick = tick ?? TimeSpan.FromSeconds(2);
    /// <summary>After a start the download waits this long: the game is not there yet, and the start is not over.</summary>
    internal TimeSpan AfterStart { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>A new list is downloaded after a random part of this, so that a publish does not send every open launcher to the server at once.</summary>
    internal TimeSpan Spread { get; init; } = TimeSpan.FromHours(1);
    /// <summary>A start waits this long, at most, for this launcher's download to stop and for another window's.</summary>
    static readonly TimeSpan StartWaits = TimeSpan.FromSeconds(15);
    /// <summary>After a file that is not what the list says, the same list is left alone this long, then longer (kept over a restart).</summary>
    static readonly TimeSpan[] BadFileWaits = [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)];

    /// <summary>What is kept over a restart, by the SHA-256 of a list: the one whose popup was closed, the one seen and when its download begins, the one that had a bad file.</summary>
    internal sealed record State(string? Closed = null, string? Seen = null, DateTime From = default, string? Bad = null, int Fails = 0, DateTime Until = default);

    readonly Lock gate = new();
    State state = Load(packages.StatePath);
    CancellationTokenSource? cancel;
    Task run = Task.CompletedTask;
    int starts, swapping, failures;
    long due = Environment.TickCount64, gameCheck;
    /// <summary>The sign-in of the last try; a refused one asks nothing until it is another.</summary>
    string? asked;
    bool signInNeeded;

    /// <summary>The list the popup is about.</summary>
    string? list;
    ContentDownload? progress;
    bool active, inGame;

    /// <summary>True while the download holds the game-start lock: a start waits for it instead of taking it for another launcher's.</summary>
    public bool Swapping => Volatile.Read(ref swapping) > 0;

    /// <summary>What the popup shows: null when nothing is downloading or waiting for the game, or the player closed it for this content.</summary>
    public (ContentDownload Download, bool Paused)? Shown
    {
        get
        {
            lock (gate) return starts == 0 && progress is { } p && (active || inGame) && list != state.Closed ? (p, !active) : null;
        }
    }

    /// <summary>The popup stays away until other content is published, also after a restart.</summary>
    public void Close()
    {
        lock (gate) Keep(state with { Closed = list });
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
        WatchGame();
        lock (gate)
        {
            if (starts > 0) return;
            // a new sign-in is asked at once
            if ((signInNeeded || failures > 0) && session() != asked) (signInNeeded, failures, due) = (false, 0, Environment.TickCount64);
            if (signInNeeded || Environment.TickCount64 < due) return;
        }
        if (Held())
        {
            lock (gate) due = Environment.TickCount64 + (long)(tick * 10).TotalMilliseconds;  // nor is Windows asked about the line every tick
            return;
        }
        if (gameRunning())
        {
            lock (gate) due = Environment.TickCount64 + (long)(tick * 10).TotalMilliseconds;  // the process list is not read every tick for a whole hunt
            return;
        }
        var (held, busy) = TryLock(packages.LockPath);
        if (held is null)
        {
            // another launcher window downloads, or the lock file cannot be made (then nothing is downloaded here: a start does it)
            if (!busy) lock (gate) due = Environment.TickCount64 + (long)every.TotalMilliseconds;
            return;
        }
        Task task;
        CancellationTokenSource mine;
        lock (gate)
        {
            if (starts > 0 || Environment.TickCount64 < due) { held.Dispose(); return; }
            mine = cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            // the lock is let go by the task itself: a start that awaits it can take it at once
            run = task = Task.Run(async () => { using (held) await Download(mine.Token); }, CancellationToken.None);
        }
        // a game, a launcher update, or a start of another launcher that waits for the download stops it: what is loaded stays
        while (await Task.WhenAny(task, Task.Delay(tick, CancellationToken.None)) != task)
            if (gameRunning() || Held() || Wanted(packages.LockPath + ".wanted")) mine.Cancel();
        await task;
    }

    bool Held() => holdBack?.Invoke() == true || metered?.Invoke() == true;

    /// <summary>The popup of a stopped download says that it is paused only while the game runs.</summary>
    void WatchGame()
    {
        lock (gate) if (starts > 0 || active || progress is null || Environment.TickCount64 < gameCheck) return;
        var game = gameRunning();
        bool news;
        lock (gate)
        {
            news = game != inGame;
            inGame = game;
            gameCheck = Environment.TickCount64 + (long)(game ? tick * 5 : tick).TotalMilliseconds;
        }
        if (news) changed();
    }

    async Task Download(CancellationToken ct)
    {
        var signIn = session();
        lock (gate) asked = signIn;
        var done = false;
        TimeSpan? wait = null;
        string? hash = null;
        try
        {
            if (await packages.PublishedIsNewAsync(session, ct) is not { } published) { done = true; return; }
            hash = Convert.ToHexString(SHA256.HashData(published));
            var now = DateTime.UtcNow;
            lock (gate)
            {
                if (state.Bad == hash && now < state.Until && state.Until - now <= BadFileWaits[^1]) { done = true; wait = state.Until - now; return; }  // a longer wait left: the PC's clock was ahead
                if (state.Seen != hash || state.From - now > Spread) Keep(state with { Seen = hash, From = now + Spread * Random.Shared.NextDouble() });
                if (now < state.From) { done = true; wait = state.From - now; return; }
                (list, active, inGame) = (hash, true, false);
            }
            var why = await packages.SyncAsync(gameRunning, (d, t) => { lock (gate) progress = new(d, t); changed(); }, cancel: ct, session: session, background: TakeLock);
            done = why is null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { log?.LogInformation("The background download of the content packages failed: {Why}", e.Message); }
        catch (OperationCanceledException) { }
        finally { Ended(done, ct.IsCancellationRequested, hash, wait); }
    }

    void Ended(bool done, bool stopped, string? hash, TimeSpan? wait)
    {
        var game = !done && stopped && gameRunning();
        lock (gate)
        {
            // stopped, not over: the figures stay for the popup, which shows them only while the game runs
            (active, inGame) = (false, game);
            if (done || !stopped) progress = null;
            if (done)
            {
                failures = 0;
                if (wait is null && hash is not null && state.Bad == hash) Keep(state with { Bad = null, Fails = 0, Until = default });
            }
            else if (!stopped)
            {
                signInNeeded = packages.NeedsSignIn;
                failures++;
                if (hash is not null && packages.Corrupt)
                {
                    var fails = state.Bad == hash ? state.Fails + 1 : 1;
                    Keep(state with { Bad = hash, Fails = fails, Until = DateTime.UtcNow + BadFileWaits[Math.Min(fails, BadFileWaits.Length) - 1] });
                }
            }
            var next = every * Math.Min(6, done ? 1 : 1 << Math.Min(Math.Max(failures, 1) - 1, 3));
            due = stopped ? 0 : Environment.TickCount64 + (long)(wait < next ? wait.Value : next).TotalMilliseconds;
        }
        changed();
    }

    IDisposable? TakeLock()
    {
        // raised first: a start that finds the lock taken must see whose it is
        Interlocked.Increment(ref swapping);
        if (startLock() is { } taken) return new Release(this, taken);
        Interlocked.Decrement(ref swapping);
        return null;
    }

    sealed class Release(ContentBackground owner, IDisposable taken) : IDisposable
    {
        public void Dispose()
        {
            taken.Dispose();
            Interlocked.Decrement(ref owner.swapping);
        }
    }

    /// <summary>Stops the download for a start of this launcher and keeps it stopped until the returned turn is disposed. It returns when this start may download: the running download has ended and no other launcher window downloads (one that does is asked to stop),
    /// or <paramref name="skip"/> was cancelled, or after <see cref="StartWaits"/>: a start is never held for good.</summary>
    public async Task<Turn> YieldAsync(CancellationToken skip)
    {
        Task running;
        lock (gate)
        {
            starts++;
            cancel?.Cancel();
            running = run;
        }
        var since = Environment.TickCount64;
        await running.WaitAsync(StartWaits, skip).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        changed();  // the start's own window shows the download now
        var (mine, busy) = TryLock(packages.LockPath);
        if (busy)
        {
            using var wanted = Want(packages.LockPath + ".wanted");
            while (busy && !skip.IsCancellationRequested && Environment.TickCount64 - since < StartWaits.TotalMilliseconds)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), skip).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                (mine, busy) = TryLock(packages.LockPath);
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
                if (Done) owner.progress = null;
                owner.starts--;
                owner.due = Environment.TickCount64 + (long)owner.AfterStart.TotalMilliseconds;
            }
            owner.Changed();
        }
    }

    /// <summary>The lock file, held: <c>Busy</c> when another holds it; neither when it cannot be made at all.</summary>
    static (FileStream? Held, bool Busy) TryLock(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return (new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose), false);
        }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33) { return (null, true); }  // a sharing or lock violation
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, false); }
    }

    static FileStream? Want(string path)
    {
        try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A start of another launcher waits: it holds the file. One that nobody holds was left by a power cut and is removed.</summary>
    static bool Wanted(string path)
    {
        if (!File.Exists(path)) return false;
        try { new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose).Dispose(); return false; }
        catch (FileNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    static State Load(string path)
    {
        try { return JsonSerializer.Deserialize<State>(File.ReadAllBytes(path)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    /// <summary>Under <see cref="gate"/>.</summary>
    void Keep(State now)
    {
        state = now;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(packages.StatePath)!);
            File.WriteAllBytes(packages.StatePath, JsonSerializer.SerializeToUtf8Bytes(now));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.LogInformation("The background download's state is not kept: {Why}", e.Message); }
    }
}
