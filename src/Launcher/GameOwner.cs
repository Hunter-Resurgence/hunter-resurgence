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
    readonly List<PastGame> past = [];
    readonly object gate = new();

    /// <summary>One game this launcher started: its process id and when it ran (UTC; <paramref name="End"/> null while it runs or before its end was seen). The copies of the exe whose parent is that process and that started in that time are its leftover children (its browser helpers), the only other processes the launcher may end.</summary>
    public sealed record PastGame(int Pid, DateTime Start, DateTime? End);

    /// <summary>The latest start's game becomes the launcher's own (the one before it has ended, or was disposed by the Steam retry).</summary>
    public void Set(GameProcess started)
    {
        Volatile.Write(ref game, started);
        if (started.Id == 0) return;
        lock (gate)
        {
            past.Add(new(started.Id, DateTime.UtcNow, null));
            if (past.Count > 5) past.RemoveAt(0);
        }
    }

    /// <summary>The games this launcher started since it opened, oldest first, with the end of the ones that were seen to end.</summary>
    public IReadOnlyList<PastGame> Past
    {
        get
        {
            _ = Game; // notes the end of one that has gone
            lock (gate) return [.. past];
        }
    }

    /// <summary>The own game while it runs; null when none was started or it has ended.</summary>
    public GameProcess? Game
    {
        get
        {
            if (Volatile.Read(ref game) is not { } g) return null;
            if (!g.Gone) return g;
            lock (gate)
            {
                var i = past.FindLastIndex(p => p.Pid == g.Id && p.End is null);
                if (i >= 0) past[i] = past[i] with { End = DateTime.UtcNow };
            }
            return null;
        }
    }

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
