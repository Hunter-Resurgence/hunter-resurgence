using System.Diagnostics;

namespace Resurgence.Server;

/// <summary>The times of a server's start in its log (docs/server.md#start-log): <see cref="Step"/> after each step prints what it took since the line before (the first one since the process started),
/// <see cref="Listening"/> the whole time until the ports are open. Only `serve` makes one, so an admin command logs none.</summary>
/// <remarks>Reading it: a step that throws prints no line, so the failed step is the one after the last `start:` line. No request is answered before `server built`; the ports answer shortly before the last line,
/// so a request's log line can come before it. The database and account steps appear only with player state; `places, NAT clients, games`, `lodge backfill` and `ownership limits` only on a community server.
/// What the slow steps wait for: `server lock` an admin command that works on its own; `database: opened, write lock taken` another process's write transaction; `database: aggregate tables` a table filled again from
/// every account's data; `competitions` a refill after a changed `competitions` block; `anti-cheat decisions` in mode `enforce` the boards brought to the stored decisions, and all aggregate tables after a change
/// of mode; `places, NAT clients, games` the location database and the games kept over a restart; `ports opened` also the start of the background services.</remarks>
public sealed class StartLog(TextWriter output)
{
    readonly TimeSpan before = DateTime.UtcNow - Process.GetCurrentProcess().StartTime.ToUniversalTime();  // the process started before this object
    readonly long made = Stopwatch.GetTimestamp();
    TimeSpan last;
    readonly TaskCompletionSource listened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Done once <see cref="Listening"/> has written its line: what logs <see cref="After"/> lines starts then.</summary>
    public Task Listened => listened.Task;

    TimeSpan Elapsed => before + Stopwatch.GetElapsedTime(made);

    public void Step(string name)
    {
        var now = Elapsed;
        output.WriteLine(FormattableString.Invariant($"start: {name}: {(now - last).TotalMilliseconds:0} ms"));
        last = now;
    }

    public void Listening()
    {
        output.WriteLine(FormattableString.Invariant($"start: listening {Elapsed.TotalMilliseconds:0} ms after the process started"));
        listened.TrySetResult();
    }

    /// <summary>A step that runs after the ports are open: beside others, so it is timed on its own, from `since` (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    public void After(string name, long since) => output.WriteLine(FormattableString.Invariant($"start: after listening: {name}: {Stopwatch.GetElapsedTime(since).TotalMilliseconds:0} ms"));
}
