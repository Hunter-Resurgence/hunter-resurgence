// #2375: the game keeps a heartbeat's events until it is answered. When the server stored them and only the answer was lost, they come again, first and unchanged, before the newer ones (docs/server.md#a-heartbeat-sent-again).
// Known limits: the lost answer's other updates (a new balance, for one) are not sent again, and the toasts it carried from earlier heartbeats are gone (toasts it queued for the next one still come).
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public partial class State
{
    /// <summary>How many of the heartbeat's first events the account's heartbeat before stored: its whole list, when this one begins with exactly it and it holds an event that names an animal
    /// (`individual`), a shot (`shot_id`) or a picture (a photo request's `hash`), else 0. A list without one, like a lone item use, can be two real actions that look the same, so it is stored again. Replaces the account's mark
    /// (`heartbeat_marks`, the count and SHA-256 of the list) with this list's, so only the very next heartbeat is compared; call inside the transaction that stores the events.
    /// <paramref name="bodies"/> are the events as stored, which have no newline.
    /// Not caught, so stored twice (known): another game of the same account sends a heartbeat in between (the mark is the account's), or a first request is held up so long that the longer repeat is stored before it.</summary>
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
        if (!events.Take(repeated).Any(e => e is JsonObject o && (o.ContainsKey("individual") || o.ContainsKey("shot_id") || Is(o["event"], 4) && o.ContainsKey("hash"))))
            repeated = 0;
        con.Exec("INSERT OR REPLACE INTO heartbeat_marks (account_id, n, digest) VALUES (?, ?, ?)", con.Account, bodies.Length, hash.GetHashAndReset());
        return repeated;
    }

    /// <summary>The score (update 6) of a harvest that is already stored, from the kill's record: the answer that carried it may be lost again. Null when the account holds no kill of this very
    /// event (the shooter got it), when <paramref name="updates"/> has it already (queued by the heartbeat before) or when the kill recorded nothing. Its `css` is the whole gm$ paid, as the screen shows it.</summary>
    static JsonObject? ScoreAgain(Db con, JsonObject e, string body, JsonArray updates)
    {
        if (con.Rows("SELECT kill_id, context FROM kills WHERE account_id = $a AND individual IS ?1 AND harvest = ?2 ORDER BY kill_id DESC LIMIT 1", e["individual"], body).FirstOrDefault()
            is not { } kill || kill[1] is not string context || updates.Any(u => Is(u!["update"], 6) && Is(u["kill_id"], (long)kill[0])))
            return null;
        var recorded = JsonNode.Parse(context)!;
        var disqualified = Py.Truthy(recorded["verdict"]?["disqualified"]);
        var score = recorded["score"];
        return new JsonObject
        {
            ["individual"] = C(e["individual"]),
            ["trophy_shot"] = disqualified ? 0 : 1,
            ["score_text"] = C(score?["text"]),
            ["update"] = 6,
            ["score_type"] = C(score?["type"]),
            ["score"] = disqualified ? -1 : Py.Truthy(score?["value"]) ? C(score!["value"]) : 0,
            ["kill_id"] = (long)kill[0],
            ["css"] = C(recorded["pay"]?["due"]),
        };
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
