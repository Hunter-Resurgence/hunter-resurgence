namespace Resurgence.Services;

/// <summary>
/// A start that Windows blocked being tried again (docs/launcher.md#tried-again): what the launch panel shows, and its Cancel, which ends the pause before the next try.
/// </summary>
public sealed class StartRetry
{
    /// <summary>The tries of one start in all, the first included.</summary>
    public const int Tries = 5;

    TaskCompletionSource? cancel;

    public event Action? Changed;

    /// <summary>From the first pause until the start has ended: the panel says that the launcher tries again.</summary>
    public bool Active { get; private set; }

    /// <summary>A pause runs: Cancel gives the start up. A try that runs is not stopped.</summary>
    public bool CanCancel => cancel is not null;

    /// <summary>Waits for <paramref name="pause"/>; false when the player cancelled.</summary>
    public async Task<bool> PauseAsync(Task pause)
    {
        if (Closing) return false;
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (Active, cancel) = (true, mine);
        Changed?.Invoke();
        await Task.WhenAny(pause, mine.Task);
        cancel = null;
        Changed?.Invoke();
        return !mine.Task.IsCompleted;
    }

    public void Cancel() => cancel?.TrySetResult();

    /// <summary>The launcher is closing: no start is tried again any more.</summary>
    public bool Closing { get; private set; }

    public void Close()
    {
        Closing = true;
        Cancel();
    }

    /// <summary>The start has ended, however it ended.</summary>
    public void End()
    {
        if (!Active) return;
        Active = false;
        Changed?.Invoke();
    }
}
