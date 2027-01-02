using System.Diagnostics;

namespace Resurgence.Services;

/// <summary>
/// The question a start waits on (docs/launcher.md#start-again): <see cref="Ask"/> holds the start's thread, the game not yet going on, while the page shows it (<see cref="Changed"/>, <see cref="Open"/>) and until it is answered.
/// Without an answer the game goes on after <see cref="Wait"/>, so no start hangs on it.
/// </summary>
public sealed class StartQuestion
{
    public enum Answer { PlayAnyway, StartAgain, Cancel }

    /// <summary>How long a question waits for an answer; the time it is held (<see cref="Hold"/>) does not count.</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The longest a question waits, held or not. hr_core ends its game after 120 s without the launcher's word, so well under that.</summary>
    public TimeSpan Longest { get; init; } = TimeSpan.FromSeconds(100);

    volatile bool held;

    public event Action? Changed;

    readonly object gate = new();
    TaskCompletionSource<Answer>? waiting;
    TaskCompletionSource? cleared;
    bool again;

    /// <summary>The question that waits for an answer: true when it is not the first start in a row that asks; null: none waits.</summary>
    public bool? Open
    {
        get { lock (gate) return waiting is { Task.IsCompleted: false } ? again : null; }
    }

    public Answer Ask(bool secondTime)
    {
        var mine = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
        held = false;
        lock (gate) (waiting, again, cleared) = (mine, secondTime, null);
        Changed?.Invoke();
        var since = Stopwatch.StartNew();
        var tick = TimeSpan.FromTicks(Math.Clamp(Wait.Ticks / 10, TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerSecond / 4));
        for (TimeSpan counted = default, last = default; !mine.Task.Wait(tick);)
        {
            var now = since.Elapsed;
            if (!held) counted += now - last;
            last = now;
            if (counted >= Wait || now >= Longest) mine.TrySetResult(Answer.PlayAnyway);
        }
        Changed?.Invoke();
        return mine.Task.Result;
    }

    /// <summary>The player is busy with something the question led to (the report form): the waiting time stands still until released.</summary>
    public void Hold(bool hold) => held = hold;

    public void Give(Answer answer)
    {
        lock (gate) waiting?.TrySetResult(answer);
    }

    /// <summary>The launcher is closing: the waiting start is given up, as if Play had not been pressed. Done once it has ended its game and told the server (<see cref="Cancelled"/>); at once when nothing waits.</summary>
    public Task CancelAsync()
    {
        lock (gate)
        {
            if (waiting?.TrySetResult(Answer.Cancel) != true) return Task.CompletedTask;
            return (cleared = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public void Cancelled()
    {
        lock (gate) cleared?.TrySetResult();
    }
}
