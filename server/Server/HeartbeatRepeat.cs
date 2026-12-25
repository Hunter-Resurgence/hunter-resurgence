// #2375: the game keeps a heartbeat's events until it is answered. When the server stored them and only the answer was lost, they come again, first and unchanged, before the newer ones (docs/server.md#a-heartbeat-sent-again).
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public partial class State
{
    /// <summary>How many of the heartbeat's first events the account's heartbeat before stored: its whole list, when this one begins with exactly it and it holds an event that names an animal
    /// (`individual`) or a shot (`shot_id`), else 0. A list without one, like a lone item use, can be two real actions that look the same, so it is stored again. Replaces the account's mark
    /// (`heartbeat_marks`, the count and SHA-256 of the list) with this list's, so only the very next heartbeat is compared; call inside the transaction that stores the events.
    /// <paramref name="bodies"/> are the events as stored, which have no newline.</summary>
    static int MarkEvents(Db con, JsonArray events, string[] bodies)
    {
        if (bodies.Length == 0)
        {
            con.Exec("DELETE FROM heartbeat_marks WHERE account_id = ?", con.Account);  // the game holds nothing unanswered
            return 0;
        }
        var mark = con.Rows("SELECT n, digest FROM heartbeat_marks WHERE account_id = ?", con.Account).FirstOrDefault();
        var (before, repeated) = (mark is null ? 0 : (long)mark[0], 0);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < bodies.Length; i++)
        {
            hash.AppendData(MemoryMarshal.AsBytes(bodies[i].AsSpan()));
            hash.AppendData("\n"u8);
            if (i + 1 == before && hash.GetCurrentHash().AsSpan().SequenceEqual((byte[])mark![1]))
                repeated = i + 1;
        }
        if (!events.Take(repeated).Any(e => e is JsonObject o && (o.ContainsKey("individual") || o.ContainsKey("shot_id"))))
            repeated = 0;
        con.Exec("INSERT OR REPLACE INTO heartbeat_marks (account_id, n, digest) VALUES (?, ?, ?)", con.Account, bodies.Length, hash.GetHashAndReset());
        return repeated;
    }

    /// <summary>The answer to a photo request (event 4) that is already stored: the upload link of its row again (the game holds the picture until it has one), the account's own or
    /// the shooter's its trophy shot went to; without a row (it was past the hunt's cap) the discard.</summary>
    static JsonObject PhotoAgain(Db con, JsonObject e, Func<long, string, string> uploadUrl)
    {
        var id = con.Scalar("SELECT id FROM photos WHERE account_id = $a AND hash IS ?1 AND photo_type IS ?2 ORDER BY id DESC LIMIT 1", e["hash"], e["photo_type"])
                 ?? con.Scalar("SELECT id FROM photos WHERE taker = $a AND hash IS ?1 AND photo_type IS ?2 ORDER BY id DESC LIMIT 1", e["hash"], e["photo_type"]);
        return id is long photo ? PhotoLink(e, photo, uploadUrl) : new JsonObject { ["hash"] = C(e["hash"]), ["update"] = 12 };
    }

    /// <summary>Update 11: where the game uploads the photo of event 4 <paramref name="e"/>.</summary>
    static JsonObject PhotoLink(JsonObject e, long photoId, Func<long, string, string> uploadUrl)
    {
        var update = new JsonObject
        {
            ["url"] = uploadUrl(photoId, ""), ["photo_type"] = C(e["photo_type"]), ["hash"] = C(e["hash"]), ["update"] = 11,
        };
        if (!Is(e["photo_type"], SHOT_EVIDENCE))
            // ponytail: trophy-photo update 11 shape is a guess; thumb_url is a guess too
            update["thumb_url"] = uploadUrl(photoId, "thumb");
        return update;
    }
}
