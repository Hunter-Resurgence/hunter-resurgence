// Per-account caps on the reads that could walk the players: profile and hunt reads (ReadAllowed), pictures (PictureAllowed: one gallery page loads
// a picture per tile, so they have their own, larger cap), the friend search (SearchAllowed) and the rename checks (RenameAllowed); and the game's photo uploads (PhotoAdmit: a count and bytes a day).
// The profile and hunt reads also alert at 60 a minute and 600 a day (alert only, #1761), may be refused past a day's count (a setting, off) and are counted per account and UTC day (FlushReadDays)
// so that the caps can be checked against real use.
namespace Resurgence.Server;

public sealed partial class State
{
    public const int ReadsPerMinute = 120, PicturesPerMinute = 600, SearchesPerHour = 30, RenamesPerHour = 60;

    /// <summary>The profile and hunt reads of an account in a minute and in a UTC day at which the review channel is alerted: nothing is refused. Measured over 72 hours the busiest account-minute was 83 (then 59) and the busiest day 511 reads;
    /// an account's reads in a day had a median of 15.5 and a 99th percentile of 215, and at 120 a minute nobody would have been refused (what to choose `read_refuse_per_day` from).</summary>
    public const int ReadAlertPerMinute = 60, ReadAlertPerDay = 600;

    /// <summary>Profile and hunt reads of an account in a UTC day past which they are refused (429 `rate_limited`) until 00:00 UTC (setting `read_refuse_per_day`); 0 is off. Set only once weeks of logging (<see cref="FlushReadDays"/>) confirm the daily maximum.</summary>
    public int ReadRefusePerDay { get; set; }

    /// <summary>The request's box that <see cref="ReadAllowed"/> sets when it refuses: the middleware of <see cref="ServerApp"/> puts one in before the route runs and rule A of the <see cref="SessionGuard"/> counts a 429 only when it is set, so a refused friend search, name check, upload or message (the website and the launcher keep sending after those) never counts.</summary>
    public static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<bool>?> ReadRefusal = new();

    bool ReadRefused(long account, string limit)
    {
        if (ReadRefusal.Value is { } box) box.Value = true;
        return Refused(account, limit);
    }

    /// <summary>Where the daily line of the read counts goes (a test swaps it).</summary>
    public Action<string> ReadLog { get; set; } = Console.WriteLine;

    /// <summary>The most messages one player sends in <see cref="MessageWindowSeconds"/> (#1545).</summary>
    public const int MessagesPerWindow = 30, MessageWindowSeconds = 600;

    /// <summary>Called with the account and the cap it hit (like `60 renames an hour`, or a game photo cap of <see cref="UploadReply"/> and <see cref="HeartbeatReply"/>: perhaps a script filling the disk) when it keeps hitting caps
    /// (at most once an hour per account, whichever cap): the server alerts the review channel.</summary>
    public Action<long, string>? ReadAlert { get; set; }

    // ponytail: in memory, so a restart forgets the counts; one queue of times per account and cap, pruned as it is read
    enum Cap { Read, Picture, Search, Rename, Shot, Message, Heartbeat, Store, Mission, Reward }  // the last four: the write routes (WriteLimit.cs), in the order of State.Write
    readonly Dictionary<(long Account, Cap Cap), Queue<double>> readTimes = [];
    readonly Dictionary<(long Account, string Kind), double> readAlerted = [];  // the last alert of each account and kind (AlertDue)
    // today's reads and busiest minute per account (UTC day `readDay`), under readTimes' lock; written to read_days at the day's end. Born: the account's created_ts (Store.BornOf), so the counts of an account
    // deleted meanwhile (here or by the command line) never pass to another account that takes its id again the same day
    Dictionary<long, (int Reads, int Peak, long Born)> readDays = [];
    long readDay = long.MinValue;
    readonly Dictionary<long, List<PhotoCharge>> photosSent = [];

    /// <summary>One counted upload (when, how many bytes): a class, so that giving it back removes this one and never another of the same size.</summary>
    sealed class PhotoCharge(double at, long bytes)
    {
        public readonly double At = at;
        public readonly long Bytes = bytes;
    }

    // the room kept for the picture of each photo whose thumbnail came first (by photo id), under readTimes' lock; a day at most
    readonly Dictionary<long, (long Account, double At)> photoRoom = [];

    /// <summary>The daily caps of <see cref="PhotoAdmit"/>: <see cref="PhotosPerDay"/> and <see cref="PhotoBytesPerDay"/>, and the bytes kept for the picture of a thumbnail stored before it (<see cref="PhotoMaxBytes"/>); the tests lower them.</summary>
    internal (int Uploads, long Bytes, long Picture) PhotoDayCaps { get; init; } = (PhotosPerDay, PhotoBytesPerDay, PhotoMaxBytes);

    /// <summary>Count one profile or hunt read of the account: false, nothing counted, past <see cref="ReadsPerMinute"/> in the last minute or, when set, <see cref="ReadRefusePerDay"/> today
    /// (the route answers 429 `rate_limited`, or the game's empty reply). The 60th read of a minute and the 600th of a day alert (<see cref="ReadAlert"/>) and are answered. The check and the count are one step under the lock,
    /// so parallel reads cannot all pass the day's cap; a refusal by the day's cap is not a refused read for rule A (<see cref="ReadRefusal"/>), the client cannot get past it by waiting a minute.</summary>
    public bool ReadAllowed(long account)
    {
        List<(long Account, int Reads, int Peak, long Born)>? ended;
        long endedDay;
        int inMinute = 0, reads = 0, perDay = ReadRefusePerDay;
        bool day = false, minute = false;
        lock (readTimes)
        {
            (ended, endedDay) = RollDay();
            // the first count of the day reads the account's birth; one at the day's cap reads it again: the counts of a deleted account whose id was taken again start over
            var known = readDays.TryGetValue(account, out var c);
            if (!known || perDay > 0 && c.Reads >= perDay)
            {
                var born = Store.BornOf(account) ?? -1;
                if (!known || born != c.Born) c = (0, 0, born);
            }
            var (n, peak) = (c.Reads, c.Peak);
            if (perDay > 0 && n >= perDay) day = true;
            else if (!Take(account, Cap.Read, ReadsPerMinute, 60, out inMinute)) minute = true;
            else readDays[account] = (reads = n + 1, Math.Max(peak, inMinute), c.Born);
        }
        if (ended is { Count: > 0 }) SaveReadDays(endedDay, ended, say: true);
        if (day) return Refused(account, $"{perDay} profile or hunt reads a day");
        if (minute) return ReadRefused(account, $"{ReadsPerMinute} profile or hunt reads a minute");
        if (inMinute >= ReadAlertPerMinute) Alert(account, $"{ReadAlertPerMinute} profile or hunt reads a minute (alert only)");
        else if (reads >= ReadAlertPerDay) Alert(account, $"{ReadAlertPerDay} profile or hunt reads a day (alert only)");
        return true;
    }

    /// <summary>The seconds a refused account waits (the `Retry-After` of the 429): to 00:00 UTC when today's cap is spent, else a minute.</summary>
    public int ReadRetryAfter(long account)
    {
        var (perDay, now) = (ReadRefusePerDay, (long)Clock());
        lock (readTimes) return perDay > 0 && readDay == now / 86400 && readDays.GetValueOrDefault(account).Reads >= perDay ? (int)(86400 - now % 86400) : 60;
    }

    (List<(long Account, int Reads, int Peak, long Born)>? Ended, long Day) RollDay()
    {
        var day = (long)Clock() / 86400;
        if (day == readDay) return (null, 0);
        var (ended, endedDay) = (Rows(), readDay);
        readDay = day;
        try { readDays = Store.ReadDay(day).ToDictionary(r => r.Account, r => (r.Reads, r.Peak, r.Born)); }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException) { readDays = []; ReadLog($"read counts: today's saved counts not read: {e.Message}"); }
        return (ended, endedDay);
    }

    /// <summary>Writes the counts of the day in progress to `read_days` (kept 14 days; a later write of the day keeps the larger of each number): at shutdown and in the hourly purge, so a restart loses little. The day's end does it itself (<see cref="RollDay"/>) and then says the busiest minute and day in the log.</summary>
    public void FlushReadDays()
    {
        List<(long Account, int Reads, int Peak, long Born)> rows;
        long day;
        lock (readTimes)
        {
            day = readDay;
            rows = Rows();
        }
        if (rows.Count > 0) SaveReadDays(day, rows, say: false);
    }

    List<(long Account, int Reads, int Peak, long Born)> Rows() => [.. readDays.Select(kv => (kv.Key, kv.Value.Reads, kv.Value.Peak, kv.Value.Born))];

    /// <summary>Today's counts of an account that took another id (a restore's adoption, after its commit) go on under the new id; a count held for an id that is gone otherwise is dropped at its flush (<see cref="Store.SaveReadDay"/>), never written under the old number.
    /// What the new id holds of another account (one deleted before, whose id the restore took) is dropped.</summary>
    public void MoveReadCounts(long from, long to)
    {
        lock (readTimes)
        {
            if (!readDays.Remove(from, out var moved)) return;
            readDays[to] = readDays.TryGetValue(to, out var had) && had.Born == moved.Born ? (had.Reads + moved.Reads, Math.Max(had.Peak, moved.Peak), moved.Born) : moved;
        }
    }

    void SaveReadDays(long day, List<(long Account, int Reads, int Peak, long Born)> rows, bool say)
    {
        foreach (var (account, reads, peak, born) in rows)
            try
            {
                if (!Store.SaveReadDay(account, day, reads, peak, born))  // the account is gone (or its id is another's now): its counts go
                    lock (readTimes) if (readDay == day && readDays.TryGetValue(account, out var c) && c.Born == born) readDays.Remove(account);
            }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException) { ReadLog($"read counts: not saved for account {account}: {e.Message}"); }  // a failed row is lost, the others are kept
        if (!say) return;
        var (busiest, busiestDay) = (rows.MaxBy(r => r.Peak), rows.MaxBy(r => r.Reads));
        ReadLog($"read counts of {DateTimeOffset.FromUnixTimeSeconds(day * 86400):yyyy-MM-dd}: {rows.Count} accounts read, busiest minute {busiest.Peak} (account {busiest.Account}), most in the day {busiestDay.Reads} (account {busiestDay.Account})");
    }

    /// <summary>Count one read of another player's picture: false, nothing counted, past <see cref="PicturesPerMinute"/> in the last minute.</summary>
    public bool PictureAllowed(long account) => Take(account, Cap.Picture, PicturesPerMinute, 60) || Refused(account, $"{PicturesPerMinute} pictures a minute");

    /// <summary>Count one friend search of the account: false, nothing counted, past <see cref="SearchesPerHour"/> in the last hour.</summary>
    public bool SearchAllowed(long account) => Take(account, Cap.Search, SearchesPerHour, 3600) || Refused(account, $"{SearchesPerHour} friend searches an hour");

    /// <summary>Count one rename or check of a name of the account (`POST /account/rename`, #1268; the page checks as the player types): false, nothing counted, past <see cref="RenamesPerHour"/> in the last hour. A probe of names is what it stops.</summary>
    public bool RenameAllowed(long account) => Take(account, Cap.Rename, RenamesPerHour, 3600) || Refused(account, $"{RenamesPerHour} renames an hour");

    /// <summary>Count one message try of the account (`POST /account/messages/send`): false, nothing counted, past <see cref="MessagesPerWindow"/> in <see cref="MessageWindowSeconds"/> seconds.</summary>
    public bool MessageAllowed(long account) => Take(account, Cap.Message, MessagesPerWindow, MessageWindowSeconds) || Refused(account, $"{MessagesPerWindow} messages in {MessageWindowSeconds / 60} minutes");

    /// <summary>Whether <see cref="Take"/> would count one more now; nothing is counted.</summary>
    bool Room(long account, Cap cap, int max, double seconds)
    {
        lock (readTimes)
        {
            var now = Clock();
            if (!readTimes.TryGetValue((account, cap), out var times)) return true;
            while (times.Count > 0 && now - times.Peek() >= seconds) times.Dequeue();
            return times.Count < max;
        }
    }

    bool Take(long account, Cap cap, int max, double seconds) => Take(account, cap, max, seconds, out _);

    /// <summary>As above; <paramref name="count"/> is how many are in the window with this one.</summary>
    bool Take(long account, Cap cap, int max, double seconds, out int count)
    {
        lock (readTimes)
        {
            var now = Clock();
            if (!readTimes.TryGetValue((account, cap), out var times))
                readTimes[(account, cap)] = times = new();
            while (times.Count > 0 && now - times.Peek() >= seconds) times.Dequeue();
            count = times.Count;
            if (count >= max) return false;
            times.Enqueue(now);
            count++;
            return true;
        }
    }

    /// <summary>Admit one game photo upload of `bytes` (photo `photoId`, by the account) and count it: null, nothing counted, past <see cref="PhotoDayCaps"/> (uploads or bytes) in the last day (`capped` says so, the caller
    /// alerts) or, when the pictures are on the local disk, when the data volume would keep less than <see cref="ShotMinFreeBytes"/> free (an object store has no such gate). Every thumbnail stored before its picture holds a reservation of one upload and <see cref="PhotoDayCaps"/>'s `Picture` bytes (a picture is
    /// at most that), on the caps and on the volume, until its picture is linked (<see cref="PhotoRelease"/>) or a day passes: no upload, thumbnail or picture, is admitted into what another photo's reservation holds, so a thumbnail
    /// never displaces a picture, however thumbnails and pictures interleave. The count, the check and the reservation are one step under the lock. No alert here: the caller raises it (<see cref="Refused"/>, not a refused read for rule A).
    /// Returns how to undo this admission and only it (its own count, and the reservation only if this admission made it), null for a refusal. The callers of one account's pictures take <see cref="PhotoLock"/>, so two admissions of one photo never overlap.</summary>
    Action? PhotoAdmit(long account, long photoId, long bytes, bool thumbnailFirst, out bool capped)
    {
        capped = false;
        lock (readTimes)
        {
            var now = Clock();
            if (!photosSent.TryGetValue(account, out var sent))
                photosSent[account] = sent = [];
            sent.RemoveAll(s => now - s.At >= 86400);
            PhotoRoomExpire(now);
            var own = photoRoom.ContainsKey(photoId) ? 1 : 0;
            var held = photoRoom.Count(r => r.Value.Account == account) - (photoRoom.TryGetValue(photoId, out var mine) && mine.Account == account ? 1 : 0);  // other photos' reservations of this account
            var reserve = thumbnailFirst ? 1 : 0;
            if (sent.Count + held + reserve + 1 > PhotoDayCaps.Uploads || sent.Sum(s => s.Bytes) + (held + reserve) * PhotoDayCaps.Picture + bytes > PhotoDayCaps.Bytes)
            {
                capped = true;
                return null;
            }
            if (Photos is DiskPhotoStore && !ShotDiskRoom(bytes + (photoRoom.Count - own + reserve) * PhotoDayCaps.Picture))
                return null;
            var reserved = thumbnailFirst && photoRoom.TryAdd(photoId, (account, now));
            var charge = new PhotoCharge(now, bytes);
            sent.Add(charge);
            return () =>
            {
                lock (readTimes)
                {
                    if (reserved) photoRoom.Remove(photoId);
                    photosSent.GetValueOrDefault(account)?.Remove(charge);
                }
            };
        }
    }

    /// <summary>The room kept for the picture of photo `photoId` goes (its picture is linked); the uploads and bytes counted stay.</summary>
    void PhotoRelease(long photoId)
    {
        lock (readTimes)
            photoRoom.Remove(photoId);
    }

    /// <summary>The bytes the volume keeps for the pictures of the thumbnails stored before them (<see cref="PhotoAdmit"/>), for the writes that are not game photos.</summary>
    long PhotoReservedBytes()
    {
        lock (readTimes)
        {
            PhotoRoomExpire(Clock());
            return photoRoom.Count * PhotoDayCaps.Picture;
        }
    }

    void PhotoRoomExpire(double now)
    {
        foreach (var (id, r) in photoRoom.Where(r => now - r.Value.At >= 86400).ToList())
            photoRoom.Remove(id);
    }

    /// <summary>A refusal: raises <see cref="ReadAlert"/> for the account and the cap's `limit` at most once an hour; always false.</summary>
    bool Refused(long account, string limit)
    {
        Alert(account, limit);
        return false;
    }

    void Alert(long account, string limit)
    {
        if (AlertDue(account, "read")) ReadAlert?.Invoke(account, limit);
    }

    /// <summary>True at most once an hour for the account and kind of alert.</summary>
    internal bool AlertDue(long account, string kind)
    {
        lock (readTimes)
        {
            var now = Clock();
            if (readAlerted.TryGetValue((account, kind), out var at) && now - at < 3600) return false;
            readAlerted[(account, kind)] = now;
            return true;
        }
    }
}
