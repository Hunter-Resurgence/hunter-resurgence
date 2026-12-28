namespace Resurgence.Server;

/// <summary>The loops that run beside the serving (sweeps, feeds, purges): each starts when the ports have opened and ends at the stop. The stop waits for what a loop is doing at that moment, so none is still in the database, or between a post to Discord and
/// the row that says it was posted, when the server counts as stopped.</summary>
public sealed class Loops
{
    /// <summary>A moment and no more: a call to another service can take longer, and the container's stop (deploy/compose.yml, `stop_grace_period`) also waits for the anti-cheat service and for an admin command. What is cut off, the next start does.</summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    readonly IHostApplicationLifetime lifetime;
    readonly List<Task> running = [];

    public Loops(IHostApplicationLifetime lifetime)
    {
        this.lifetime = lifetime;
        lifetime.ApplicationStopped.Register(() => Task.WaitAll([.. running], StopWait));
    }

    /// <summary>Every loop has ended, also what the stop did not wait for.</summary>
    internal Task Ended => Task.WhenAll(running);

    /// <summary>Runs `loop` from the start on; its token is cancelled when the stop begins.</summary>
    public void Start(Func<CancellationToken, Task> loop) =>
        lifetime.ApplicationStarted.Register(() => running.Add(Task.Run(() => loop(lifetime.ApplicationStopping))));

    /// <summary>The Cloudflare mirror's loop. It is started on the caller's thread: the first request finds its queue open.</summary>
    public void Start(IpBans mirror) =>
        lifetime.ApplicationStarted.Register(() => running.Add(mirror.StartLoop(lifetime.ApplicationStopping)));
}
