// The limits of the picture store's reads that a player waits for (#2107, docs/server.md#picture-read-limits): a short wait and few tries, a cap on how many run at once, and a breaker that stops asking a store that keeps
// failing. Every other use of the store (uploads, deletes, restores, moves, backups, the admin commands and the background jobs) keeps R2Client's own limits and never passes through here.
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>The settings' `photo_reads` block: how long one try of a read may take and how often it is tried, how many reads run at once, and after how many failures in a row the store is left alone, and for how long.</summary>
public sealed record PhotoReadLimits(TimeSpan Timeout, int Tries, int BreakerFailures, TimeSpan Pause, int AtOnce)
{
    public static readonly PhotoReadLimits Default = new(TimeSpan.FromSeconds(5), 2, 5, TimeSpan.FromSeconds(30), 32);

    /// <summary>How long a read past <see cref="AtOnce"/> waits for its turn before it fails.</summary>
    public TimeSpan SlotWait { get; init; } = TimeSpan.FromSeconds(1);

    static readonly string[] Keys = ["timeout_seconds", "tries", "breaker_failures", "pause_seconds", "at_once"];

    /// <summary>The block, each key optional (<see cref="Default"/>'s value without it); InvalidDataException names the key that is wrong.</summary>
    public static PhotoReadLimits Parse(JsonNode? node)
    {
        if (node is null) return Default;
        if (node is not JsonObject block) throw new InvalidDataException($"photo_reads: an object with {string.Join(", ", Keys)}");
        foreach (var (key, _) in block)
            if (!Keys.Contains(key)) throw new InvalidDataException($"photo_reads.{key}: unknown key");
        int Number(string key, int fallback, int max) => block[key] switch
        {
            null => fallback,
            JsonValue n when n.TryGetValue<int>(out var v) && v >= 1 && v <= max => v,
            _ => throw new InvalidDataException($"photo_reads.{key}: a whole number, 1 to {max}"),
        };
        return new(TimeSpan.FromSeconds(Number("timeout_seconds", (int)Default.Timeout.TotalSeconds, 30)),  // 30: the store's own HttpClient gives up there
            Number("tries", Default.Tries, 3), Number("breaker_failures", Default.BreakerFailures, 1000),
            TimeSpan.FromSeconds(Number("pause_seconds", (int)Default.Pause.TotalSeconds, 3600)), Number("at_once", Default.AtOnce, 1000));
    }
}

public static class PictureReads
{
    /// <summary>Set for the length of a request a player waits for and that only shows pictures (ServerApp): its reads of the bucket are limited. Everything else leaves it false.</summary>
    public static readonly AsyncLocal<bool> PlayerWaits = new();

    /// <summary>How long this request's reads wait for their turn, however many others wait, when not the usual second: the gallery's zip has up to <see cref="State.ZipReadsAhead"/> reads under way, and one refused read fails it whole.</summary>
    public static readonly AsyncLocal<TimeSpan?> TurnWait = new();

    /// <summary>A read blocks its thread while the store answers, and up to a second while it waits for its turn: the pool is given that many threads at once, so the requests that need no picture are not queued behind them.</summary>
    public static void RaiseThreadMinimum(int atOnce)
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        if (workers < 4 * atOnce) ThreadPool.SetMinThreads(4 * atOnce, io);
    }
}

/// <summary>A read that was not sent to the store: the breaker is open, or too many reads or requests are ahead of it. It is a failed read of the store to every caller; the server answers it without an error report (ServerApp).</summary>
public sealed class PictureReadRefused(string why) : R2Exception("R2 read: not asked, " + why);

/// <summary>One line for the refused requests: the first at once, the rest of a burst counted and written when its `window` (a minute) ends.</summary>
sealed class RefusalLog
{
    readonly object sync = new();
    readonly Action<string> log;
    readonly TimeSpan window;
    readonly Timer timer;
    bool counting;
    int count;
    string last = "";

    public RefusalLog(Action<string> log, TimeSpan? window = null)
    {
        (this.log, this.window) = (log, window ?? TimeSpan.FromMinutes(1));
        timer = new Timer(_ => End());
    }

    public void Add(string why)
    {
        lock (sync)
        {
            (last, count) = (why, count + 1);
            if (counting) return;
            Write();
            counting = true;
            timer.Change(window, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The window's end, and the server's stop.</summary>
    public void End()
    {
        lock (sync)
        {
            counting = count > 0;
            if (!counting) return;
            Write();
            timer.Change(window, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Under `sync`.</summary>
    void Write()
    {
        log($"picture store: {count} requests refused since the last such line ({last})");
        count = 0;
    }
}

/// <summary>The cap and the breaker of one store's limited reads. A read refused here throws <see cref="PictureReadRefused"/>, an <see cref="R2Exception"/> as a failing store throws, so it is never read as "there is no such picture".
/// The breaker counts failures in a row: no answer, 5xx, 408 and 429; any other answer, a 404 among them, is the store working. Open, every read fails at once; after the pause one read is tried (the probe), and only its success closes it.
/// `ticks` is a clock in milliseconds.</summary>
sealed class PictureReadGate(PhotoReadLimits limits, Func<long> ticks, Action<string> log)
{
    readonly SemaphoreSlim slots = new(limits.AtOnce);
    readonly object sync = new();
    bool open, probing;
    int failures, refused, waiting;
    long openedAt, pausedUntil;

    /// <summary>`read` may call its argument as soon as the store has answered a part of it: a probe then closes the breaker without waiting for the rest.</summary>
    public T Read<T>(Func<Action, T> read)
    {
        lock (sync)
            if (open && (probing || ticks() < pausedUntil)) throw Refusal();  // at once, without waiting for a turn
        if (!Turn()) throw new PictureReadRefused($"{limits.AtOnce} picture reads are running");
        try
        {
            var probe = false;
            lock (sync)
                if (open)  // it may have opened, or another read may have taken the probe, while this one waited
                {
                    if (probing || ticks() < pausedUntil) throw Refusal();
                    probe = probing = true;
                }
            try
            {
                var result = read(() =>
                {
                    if (!probe) return;
                    Answered(true);
                    lock (sync)
                        probing = false;
                    probe = false;  // the rest of this read counts as any read's
                });
                Answered(probe);
                return result;
            }
            catch (R2Exception e)
            {
                if (e.Stalled) { }  // a large picture or a full line, not a silent store: it neither adds to the run of failures nor ends it
                else if (e.Status is 0 or 408 or 429 or >= 500) Failed(probe, e);
                else Answered(probe);
                throw;
            }
            finally
            {
                if (probe)
                    lock (sync)
                        probing = false;
            }
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>A waiting read blocks a pool thread, and the running ones need free threads as their bodies arrive: at most twice <see cref="PhotoReadLimits.AtOnce"/> wait, and a read beyond that is refused at once.
    /// The gallery's zip (<see cref="PictureReads.TurnWait"/>) is not held to that and not counted: it is at most <see cref="State.ZipReadsAhead"/> threads for each of <see cref="State.ZipsAtOnce"/> downloads, and a single refusal fails a zip whole.</summary>
    bool Turn()
    {
        if (slots.Wait(0)) return true;
        if (PictureReads.TurnWait.Value is { } longer) return slots.Wait(longer);
        try
        {
            if (Interlocked.Increment(ref waiting) > 2 * limits.AtOnce) throw new PictureReadRefused($"{2 * limits.AtOnce} picture reads are waiting already");
            return slots.Wait(limits.SlotWait);
        }
        finally
        {
            Interlocked.Decrement(ref waiting);
        }
    }

    /// <summary>Under `sync`.</summary>
    PictureReadRefused Refusal()
    {
        refused++;
        return new PictureReadRefused("the picture store keeps failing");
    }

    void Answered(bool probe)
    {
        lock (sync)
        {
            if (open && !probe) return;  // a read that began before the breaker opened: the probe alone closes it
            failures = 0;
            if (!open) return;
            open = false;
            log($"picture store: reads are asked again after {(ticks() - openedAt) / 1000} s ({refused} refused meanwhile)");
        }
    }

    void Failed(bool probe, R2Exception last)
    {
        lock (sync)
        {
            if (open)
            {
                if (probe) pausedUntil = ticks() + (long)limits.Pause.TotalMilliseconds;
                return;
            }
            if (++failures < limits.BreakerFailures) return;
            (open, refused, openedAt) = (true, 0, ticks());
            pausedUntil = openedAt + (long)limits.Pause.TotalMilliseconds;
            log($"picture store: {failures} reads failed in a row ({last.Message}): reads fail at once, one is tried every {(int)limits.Pause.TotalSeconds} s until the store answers");
        }
    }
}
