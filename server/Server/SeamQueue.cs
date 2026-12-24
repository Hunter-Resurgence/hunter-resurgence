// What waits for the next `sync` call (docs/server.md#anti-cheat-service): the heartbeats' facts, a queue per player, and the notes of what was dropped, sent and missed. All in memory, all bounded.
using System.Globalization;

namespace Resurgence.Server;

/// <summary>One `sync`'s share of the queue. More: entries stay behind, so the next call follows at once.</summary>
public sealed record SeamBatch(List<SeamEntry> Entries, List<((string? Run, string Player, string Life, string? Hunt) Of, long Beats, long WithEvents)> Lost, List<string> Sent, List<string> Missed, long Busy, bool More);

/// <summary>One heartbeat's facts as they are sent (<see cref="Json"/>), with what the queue drops and counts it by.</summary>
public sealed record SeamEntry(string Player, string Life, string? Run, string? Hunt, bool NoEvents, byte[] Json);

public sealed class SeamQueue
{
    sealed class PlayerQueue
    {
        public readonly LinkedList<SeamEntry> Entries = new();
        public required LinkedListNode<string> Turn;
    }

    readonly Lock gate = new();
    readonly Dictionary<string, PlayerQueue> players = [];
    /// <summary>The players with entries, in the order a call takes them: one entry each in turn.</summary>
    readonly LinkedList<string> turns = new();
    /// <summary>The latest `at` of each player: no two of his entries get the same one. Those before now can give none away and are forgotten.</summary>
    readonly Dictionary<string, long> lastAt = [];
    readonly OrderedDictionary<(string? Run, string Player, string Life, string? Hunt), (long Beats, long WithEvents)> lost = [];
    readonly List<string> sent = [], missed = [];
    long bytes, busy;

    /// <summary>The players whose latest `at` is kept.</summary>
    internal int Stamps
    {
        get { lock (gate) return lastAt.Count; }
    }

    public bool Waiting
    {
        get { lock (gate) return turns.Count > 0 || lost.Count > 0 || sent.Count > 0 || missed.Count > 0 || busy > 0; }
    }

    /// <summary>Entries waiting.</summary>
    public int Count
    {
        get { lock (gate) return players.Values.Sum(p => p.Entries.Count); }
    }

    /// <summary>Adds one entry of a player, who may hold <paramref name="perPlayer"/>; <paramref name="json"/> is told the entry's time (Unix milliseconds).</summary>
    public void Add(string player, string life, string? run, string? hunt, bool noEvents, long now, Func<long, byte[]> json, int perPlayer)
    {
        lock (gate)
        {
            var at = lastAt.TryGetValue(player, out var last) && now <= last ? last + 1 : now;
            if (lastAt.Count >= SeamLimits.Notes)
                foreach (var (other, time) in lastAt)
                    if (time < now)
                        lastAt.Remove(other);
            lastAt[player] = at;
            var entry = new SeamEntry(player, life, run, hunt, noEvents, json(at));
            var queue = Of(player, first: false);
            queue.Entries.AddLast(entry);
            bytes += entry.Json.Length;
            Bound(queue, perPlayer);
        }
    }

    PlayerQueue Of(string player, bool first)
    {
        if (players.TryGetValue(player, out var queue))
        {
            if (first)
            {
                turns.Remove(queue.Turn);
                turns.AddFirst(queue.Turn);
            }
            return queue;
        }
        return players[player] = new() { Turn = first ? turns.AddFirst(player) : turns.AddLast(player) };
    }

    void Bound(PlayerQueue queue, int perPlayer)
    {
        while (queue.Entries.Count > perPlayer)
            Drop(queue);
        while (bytes > SeamLimits.QueueBytes)
            Drop(players.Values.MaxBy(p => p.Entries.Count)!);
    }

    /// <summary>Drops the oldest entry without events, else the oldest, and counts it.</summary>
    void Drop(PlayerQueue queue)
    {
        var node = queue.Entries.First!;
        while (node is not null && !node.Value.NoEvents)
            node = node.Next;
        node ??= queue.Entries.First!;
        queue.Entries.Remove(node);
        bytes -= node.Value.Json.Length;
        Lose(node.Value);
        if (queue.Entries.Count == 0)
            Remove(node.Value.Player, queue);
    }

    void Remove(string player, PlayerQueue queue)
    {
        turns.Remove(queue.Turn);
        players.Remove(player);
    }

    /// <summary>Counts an entry that left the queue undelivered.</summary>
    public void Lose(SeamEntry entry)
    {
        lock (gate)
            Note((entry.Run, entry.Player, entry.Life, entry.Hunt), 1, entry.NoEvents ? 0 : 1);
    }

    void Note((string?, string, string, string?) of, long beats, long withEvents)
    {
        var (b, w) = lost.GetValueOrDefault(of);
        lost[of] = (b + beats, w + withEvents);
        if (lost.Count > SeamLimits.Notes)
            lost.RemoveAt(0);
    }

    public void Sent(string run) { lock (gate) Keep(sent, run); }

    public void Missed(string path) { lock (gate) Keep(missed, path); }

    public void Busy() { lock (gate) busy++; }

    static void Keep(List<string> list, string value)
    {
        list.Add(value);
        if (list.Count > SeamLimits.Notes)
            list.RemoveAt(0);
    }

    /// <summary>Takes at most <paramref name="limit"/> entries and <see cref="SeamLimits.BatchBytes"/>, the players in turn, with every note.</summary>
    public SeamBatch Take(int limit)
    {
        lock (gate)
        {
            var entries = new List<SeamEntry>();
            long size = 0;
            while (entries.Count < limit && turns.First is { } turn)
            {
                var queue = players[turn.Value];
                var entry = queue.Entries.First!.Value;
                if (entries.Count > 0 && size + entry.Json.Length > SeamLimits.BatchBytes)
                    break;
                queue.Entries.RemoveFirst();
                turns.RemoveFirst();
                if (queue.Entries.Count > 0) turns.AddLast(turn);
                else players.Remove(turn.Value);
                entries.Add(entry);
                size += entry.Json.Length;
            }
            bytes -= size;
            var batch = new SeamBatch(entries, [.. lost.Select(l => (l.Key, l.Value.Beats, l.Value.WithEvents))], [.. sent], [.. missed], busy, turns.Count > 0);
            lost.Clear();
            sent.Clear();
            missed.Clear();
            busy = 0;
            return batch;
        }
    }

    /// <summary>Puts a failed call's batch back where it was, in front of what came since; <paramref name="without"/>: its entries are not put back (the caller counted them).</summary>
    public void Restore(SeamBatch batch, int perPlayer, bool without = false)
    {
        lock (gate)
        {
            if (!without)
            {
                for (var i = batch.Entries.Count - 1; i >= 0; i--)
                {
                    var entry = batch.Entries[i];
                    Of(entry.Player, first: true).Entries.AddFirst(entry);
                    bytes += entry.Json.Length;
                }
                foreach (var player in batch.Entries.Select(e => e.Player).Distinct())
                    if (players.TryGetValue(player, out var queue))
                        Bound(queue, perPlayer);
            }
            foreach (var (of, beats, withEvents) in batch.Lost)
                Note(of, beats, withEvents);
            sent.InsertRange(0, batch.Sent);
            missed.InsertRange(0, batch.Missed);
            sent.RemoveRange(0, Math.Max(0, sent.Count - SeamLimits.Notes));
            missed.RemoveRange(0, Math.Max(0, missed.Count - SeamLimits.Notes));
            busy += batch.Busy;
        }
    }
}
