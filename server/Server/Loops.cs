namespace Resurgence.Server;

/// <summary>The loops that run beside the serving (sweeps, feeds, purges): each starts when the ports have opened and ends at the stop. The stop waits for what a loop is doing at that moment, <see cref="StopWait"/> for all together: what ends in that
/// time has left the database, and a post to Discord has its row. What takes longer is cut off with the process; a trophy post cut after Discord accepted it is posted a second time after the start.</summary>
public sealed class Loops
{
    /// <summary>A moment and no more: a call to another service can take longer, and the container's stop (deploy/compose.yml, `stop_grace_period`) also waits for the anti-cheat service and for an admin command. What is cut off, the next start does.</summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    /// <summary>What the stop waits; a test that holds a loop raises it, so that no busy PC reaches the limit.</summary>
    internal TimeSpan Wait { get; set; } = StopWait;

    readonly IHostApplicationLifetime lifetime;
    readonly List<Task> running = [];

    public Loops(IHostApplicationLifetime lifetime)
    {
        this.lifetime = lifetime;
        lifetime.ApplicationStopped.Register(() => Task.WaitAll([.. running], Wait));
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
