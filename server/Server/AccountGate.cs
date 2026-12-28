namespace Resurgence.Server;

/// <summary>A lock a thread can ask about without taking it (<see cref="State.RestoreLock"/>). Reentrant, and held by one thread.</summary>
internal sealed class AccountGate
{
    readonly Lock gate = new();
    int depth;  // written by the holder only

    /// <summary>Another thread holds it.</summary>
    public bool Held => Volatile.Read(ref depth) > 0 && !gate.IsHeldByCurrentThread;

    public Hold Enter()
    {
        gate.Enter();
        return Taken();
    }

    /// <summary>Null when another thread holds it.</summary>
    public Hold? TryEnter() => gate.TryEnter() ? Taken() : null;

    Hold Taken()
    {
        depth++;
        return new Hold(this);
    }

    public readonly struct Hold(AccountGate owner) : IDisposable
    {
        public void Dispose()
        {
            owner.depth--;
            owner.gate.Exit();
        }
    }
}

/// <summary>A request met a restore or delete of its account: it is answered `429` `busy` at once.</summary>
public class AccountBusyException() : Exception(Text)
{
    public const string Text = "Your account is being restored or deleted. Try again in a few minutes.";
}
