// What is recorded of the pictures the game uploads: what arrived, noted beside the serving, and an upload that did not complete. Nothing is refused or changed.
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SkiaSharp;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The pictures that arrived and wait for <see cref="CheckArrivedPictures"/>. Bounded, as each holds its bytes: a picture past it gets no record and is counted (<see cref="dropped"/>).</summary>
    readonly Channel<(long Account, long Photo, byte[] Data)> arrivals = Channel.CreateBounded<(long, long, byte[])>(32);
    int dropped;  // pictures the full queue did not take, not logged yet
    double droppedNext;  // no line about them before this time: one an hour

    /// <summary>The loop that checks the pictures as they arrive, until the server stops.</summary>
    public async Task CheckPicturesAsync(CancellationToken stop)
    {
        try
        {
            while (await arrivals.Reader.WaitToReadAsync(stop))
                CheckArrivedPictures();
        }
        catch (OperationCanceledException) { }  // the server stops: what waits gets no record
    }

    /// <summary>Records of every waiting picture: `size` (bytes), `sha256`, `black` (1 when every pixel is, NULL for one that does not decode) and `repeat_of`, the id of the picture the same game sent before when its bytes are the same.
    /// A picture already recorded (an upload sent again) stays as it is. Then, at most once an hour, one log line says how many pictures the full queue did not take.</summary>
    internal void CheckArrivedPictures()
    {
        while (arrivals.Reader.TryRead(out var arrived))
        {
            try { RecordPicture(arrived.Account, arrived.Photo, arrived.Data); }
            catch (Exception e)  // the loop goes on; the type only
            {
                Console.WriteLine($"picture record: failed: {e.GetType().Name}");
                ErrorReports.Capture($"picture record: failed: {e.GetType().Name}", "picture record");
            }
        }
        if (Volatile.Read(ref dropped) > 0 && Clock() is var now && now >= droppedNext)
        {
            droppedNext = now + 3600;
            Console.WriteLine($"picture record: the queue was full, no record of {Interlocked.Exchange(ref dropped, 0)} picture(s)");
        }
    }

    void RecordPicture(long account, long photoId, byte[] data)
    {
        var black = IsBlack(data);
        var hash = Convert.ToHexStringLower(SHA256.HashData(data));
        using var con = Con(account);
        if (con.Rows("SELECT taker FROM photos WHERE account_id = $a AND id = ? AND sha256 IS NULL", photoId).FirstOrDefault() is not { } row)
            return;
        // the game that sent it: a trophy shot of another member's kill is that member's row (`taker`)
        var game = con.Sharing(row[0] is long taker ? taker : account);
        var before = game.Rows("SELECT id, sha256 FROM photos WHERE account_id = $a AND taker IS NULL AND id < ? AND sha256 IS NOT NULL ORDER BY id DESC LIMIT 1", photoId)
            .Concat(game.Rows("SELECT id, sha256 FROM photos WHERE taker = $a AND id < ? AND sha256 IS NOT NULL ORDER BY id DESC LIMIT 1", photoId))
            .MaxBy(r => (long)r[0]);
        con.Exec("UPDATE photos SET size = ?, sha256 = ?, black = ?, repeat_of = ? WHERE account_id = $a AND id = ?",
                 data.Length, hash, black, before is not null && (string)before[1] == hash ? before[0] : null, photoId);
    }

    /// <summary>Whether every pixel of the JPEG is black; null when it does not decode whole. Decoded at an eighth of its size first, which is enough to say no; a block's average rounds faint pixels away, so a picture black there is decoded again at full size.</summary>
    static bool? IsBlack(byte[] jpeg)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(jpeg));
        if (codec is null) return null;
        var small = IsBlackAt(codec, codec.GetScaledDimensions(0.125f));
        return small == true ? IsBlackAt(codec, codec.Info.Size) : small;
    }

    static bool? IsBlackAt(SKCodec codec, SKSizeI size)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) return null;
        foreach (var pixel in MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan()))
            if (pixel << 8 != 0) return false;  // the top byte is alpha
        return true;
    }

    /// <summary>Heartbeat event 32 (`hash`, `photo_type`): the game is done with an upload, whether it worked or not. A picture whose file did not come is marked `upload_failed`; a file that comes after clears it (<see cref="SavePhoto"/>).
    /// The photo is the newest of that `hash` and type this game asked for: the account's own, or a trophy shot it took of another member's kill.</summary>
    static void NoteUploadDone(Db con, JsonObject e)
    {
        var photo = con.Rows("SELECT account_id, id, file FROM photos WHERE account_id = $a AND taker IS NULL AND hash IS ?1 AND photo_type IS ?2 ORDER BY id DESC LIMIT 1", e["hash"], e["photo_type"])
            .Concat(con.Rows("SELECT account_id, id, file FROM photos WHERE taker = $a AND hash IS ?1 AND photo_type IS ?2 ORDER BY id DESC LIMIT 1", e["hash"], e["photo_type"]))
            .MaxBy(r => (long)r[1]);
        if (photo is not null && photo[2] is DBNull)
            con.Sharing((long)photo[0]).Exec("UPDATE photos SET upload_failed = 1 WHERE account_id = $a AND id = ?", photo[1]);
    }
}
