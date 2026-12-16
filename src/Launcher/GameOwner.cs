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
    readonly List<Entry> entries = [];
    readonly object gate = new();

    sealed class Entry(GameProcess process)
    {
        public readonly GameProcess Process = process;
        public readonly int Pid = process.Id;
    }

    /// <summary>One game this launcher started: its process id and when it ran (UTC, from the process's own creation and exit times; <paramref name="End"/> null only while the launcher still holds it running). The copies of the exe whose parent is that process and that started in that time are its leftover children (its browser helpers), the only other processes the launcher may end: a child cannot start before its parent exists nor after it has exited, so a process that gets the same id later is outside the time.</summary>
    public sealed record PastGame(int Pid, DateTime Start, DateTime? End);

    /// <summary>The latest start's game becomes the launcher's own (the one before it has ended, or was disposed by the Steam retry).</summary>
    public void Set(GameProcess started)
    {
        Volatile.Write(ref game, started);
        if (started.Id == 0) return;
        lock (gate)
        {
            entries.Add(new(started));
            if (entries.Count > 5) entries.RemoveAt(0);
        }
    }

    /// <summary>The games this launcher started since it opened, oldest first, each with the creation and exit times the process itself says (read from its handle before the handle was closed). A game whose creation time is unknown, or that has ended without a readable exit time, is not listed (#1829): no wall-clock time stands in for the process's own, so nothing is taken for its leftover.</summary>
    public IReadOnlyList<PastGame> Past
    {
        get
        {
            lock (gate)
            {
                var past = new List<PastGame>();
                foreach (var e in entries)
                {
                    if (e.Process.Created is not { } created) continue;
                    if (!e.Process.Gone) past.Add(new(e.Pid, created, null));
                    else if (e.Process.Exited is { } exited) past.Add(new(e.Pid, created, exited));
                }
                return past;
            }
        }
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
