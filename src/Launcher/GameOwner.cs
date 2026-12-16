namespace Resurgence.Launcher;

/// <summary>
/// The game this launcher started (#1812): the only one it ever closes, ends, watches or brings forward. Another launcher's game, a game started from Steam or by hand, runs under the same exe name and is never touched;
/// it only blocks a start. A process is the launcher's own while the handle the launcher holds from its start is open and the process has not exited, so a process id that Windows gives to another program later is never taken for it.
/// </summary>
public sealed class GameOwner
{
    /// <summary>The launcher's one: what the window, the start and the checks of this process ask.</summary>
    public static GameOwner Launcher { get; } = new();

    GameProcess? game;
    readonly List<GameProcess> entries = [];
    readonly List<(int Id, DateTime Started)> verified = [];
    readonly object gate = new();

    /// <summary>One game this launcher holds a handle to: its process id and when it ran (UTC, from the process's own creation and exit times; <paramref name="End"/> null while it runs). While the handle is open the id cannot go to another process, so the copies of the exe
    /// whose parent is that process and that started in that time are its leftover children (its browser helpers), the only other processes the launcher may end: a child cannot start before its parent exists nor after it has exited.</summary>
    public sealed record PastGame(int Pid, DateTime Start, DateTime? End);

    /// <summary>The latest start's game becomes the launcher's own (the one before it has ended, or was disposed by the Steam retry).</summary>
    public void Set(GameProcess started)
    {
        Volatile.Write(ref game, started);
        if (started.Id == 0) return;
        lock (gate)
        {
            entries.Add(started);
            if (entries.Count > 5) entries.RemoveAt(0);
        }
    }

    /// <summary>
    /// The games this launcher started since it opened whose handle it still holds, oldest first, each with the creation and exit times the process itself says (read from its handle). Only these name a process: once the handle is closed the id may go to another program
    /// (and a clock that was set back cannot be told from that by times), so a disposed game, one whose creation time is unknown and one that ended without a readable exit time are not listed (#1829): no wall-clock time stands in for the process's own.
    /// </summary>
    public IReadOnlyList<PastGame> Past
    {
        get
        {
            lock (gate)
            {
                var past = new List<PastGame>();
                foreach (var p in entries)
                {
                    if (p.Disposed.IsCancellationRequested || p.Created is not { } created) continue;
                    if (!p.Gone) past.Add(new(p.Id, created, null));
                    else if (p.Exited is { } exited) past.Add(new(p.Id, created, exited));
                }
                return past;
            }
        }
    }

    /// <summary>
    /// Records the leftover helpers of <paramref name="game"/> among <paramref name="all"/> as this launcher's own, while its handle is still open (call it before disposing): they stay own after the handle is closed, each by its id and exact creation time. Nothing that
    /// was not seen this way (a game of an earlier launcher run known only from runs.json, a process that got the id later) is ever ended.
    /// </summary>
    public void Verify(GameProcess game, IReadOnlyList<ClientCopy> all)
    {
        if (game.Disposed.IsCancellationRequested || game.Created is not { } created || game.Gone && game.Exited is null) return;
        var found = Leftovers([new(game.Id, created, game.Gone ? game.Exited : null)], all);
        lock (gate)
        {
            foreach (var c in found)
                if (!IsVerified(c)) verified.Add((c.Id, c.Started!.Value));
            if (verified.Count > 50) verified.RemoveRange(0, verified.Count - 50);
        }
    }

    bool IsVerified(ClientCopy c)
    {
        lock (gate) return verified.Any(v => v.Id == c.Id && ClientCopies.SameCreation(c.Started, v.Started));
    }

    /// <summary>
    /// The copies of the exe among <paramref name="all"/> that are leftovers of a game this launcher started (#1812, #1829): the helpers (<c>--type=</c>, no window) of a game whose handle is held (<see cref="Past"/>) by parent and time, and what such a helper started in turn
    /// (after it), and the ones <see cref="Verify"/> recorded. A copy whose WMI row was taken by id alone (<see cref="ClientCopy.ByIdOnly"/>) is never one.
    /// </summary>
    public IReadOnlyList<ClientCopy> OwnLeftovers(IReadOnlyList<ClientCopy> all)
    {
        var held = Leftovers(Past, all);
        return [.. held.Concat(all.Where(c => Usable(c) && !held.Contains(c) && IsVerified(c)))];
    }

    static bool Usable(ClientCopy c) => c.Type is not null && !c.HasWindow && c.Started is not null && !c.ByIdOnly;

    static IReadOnlyList<ClientCopy> Leftovers(IReadOnlyList<PastGame> past, IReadOnlyList<ClientCopy> all)
    {
        if (past.Count == 0) return [];
        var now = DateTime.UtcNow;
        var found = new List<(ClientCopy Copy, PastGame Run)>();
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var c in all)
            {
                if (!Usable(c) || found.Any(f => f.Copy.Id == c.Id)) continue;
                var s = c.Started!.Value;
                bool Inside(PastGame p) => s >= p.Start && s <= (p.End ?? now);
                var run = past.FirstOrDefault(p => c.Parent == p.Pid && Inside(p));
                if (run is null && found.FirstOrDefault(f => f.Copy.Id == c.Parent && s >= f.Copy.Started && Inside(f.Run)) is { Copy: not null } parent) run = parent.Run;
                if (run is null) continue;
                found.Add((c, run));
                grew = true;
            }
        }
        return [.. found.Select(f => f.Copy)];
    }

    /// <summary>The own game while it runs; null when none was started or it has ended.</summary>
    public GameProcess? Game => Volatile.Read(ref game) is { Gone: false } g ? g : null;

    public bool Running => Game is not null;

    /// <summary>Whether <paramref name="id"/> is the process of the own game that runs.</summary>
    public bool Owns(int id) => Game is { } g && g.Id != 0 && g.Id == id;

    /// <summary>The ids of the own game that runs: the ones the crash clean-up (<see cref="GameFiles.ClientBlocks"/>) may end.</summary>
    public IReadOnlyCollection<int> Ids => Game is { Id: not 0 } g ? [g.Id] : [];
}

/// <summary>
/// The game-start lock (#1812): one named mutex with a fixed name, the same for every profile of the launcher on this PC (the real one and the staging one). A start holds it from the check of the running game through the game folder's
/// preparation, the process's creation and the Steam retry, so two launchers never pass the running-game check before either has started its game; the one that comes second is refused. Taken and released on the same thread, as a mutex is:
/// <c>StartGame</c> is synchronous.
/// </summary>
public sealed class GameStartLock : IDisposable
{
    public const string Name = "hunter-resurgence-game-start";

    readonly Mutex mutex;

    GameStartLock(Mutex taken) => mutex = taken;

    /// <summary>The lock, or null when another start (of this launcher or another) holds it.</summary>
    public static IDisposable? TryTake(string name = Name)
    {
        Mutex m;
        try { m = new Mutex(false, name); }
        catch (UnauthorizedAccessException) { return null; } // an elevated launcher's mutex, which this one may not open: another launcher is starting
        try
        {
            if (!m.WaitOne(0))
            {
                m.Dispose();
                return null;
            }
        }
        catch (AbandonedMutexException) { } // the launcher that held it ended without releasing it: ours now
        return new GameStartLock(m);
    }

    public void Dispose()
    {
        mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
