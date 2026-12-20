// The trophy feed (#2053, docs/server.md#trophy-feed): the notable trophy shots of the hunts, posted to a Discord channel through a webhook with the owner's harvest card on them (the share link's picture, ShareCard.cs).
// A shot is queued when its file arrives (`UploadReply`), one row per animal in `trophy_posts`; a loop posts the oldest due row, one at a time (`PostTrophiesAsync`), after judging it again as it is then.
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>settings.json `trophy_feed` (<see cref="Settings.ParseTrophyFeed"/>): the channel's webhook (a secret), the minutes a shot waits for a newer one of its animal, and the species board place that is notable.</summary>
public sealed record TrophyFeedConfig(string Webhook, int DelayMinutes, int Top);

public sealed partial class State
{
    const int TrophyTries = 5;

    volatile TrophyFeedConfig? trophyFeed;
    volatile bool trophyFeedStopped;  // the webhook answered 404: nothing is posted until the setting is another webhook
    long trophyPausedUntil;  // Unix seconds: Discord asked to wait (429)

    /// <summary>The feed's settings; null (no webhook) queues and posts nothing. Set by <see cref="Replay.Configure"/>, which the settings reload calls again.</summary>
    public TrophyFeedConfig? TrophyFeed
    {
        get => trophyFeed;
        set
        {
            if (value?.Webhook != trophyFeed?.Webhook) trophyFeedStopped = false;
            trophyFeed = value;
        }
    }

    /// <summary>Where the feed's one alert goes (the review channel); set by the server.</summary>
    public Action<string>? TrophyAlert { get; set; }

    /// <summary>The client the feed posts with: <see cref="Alerts.Shared"/> unless a test gives its own.</summary>
    public HttpClient? TrophyHttp { get; set; }

    /// <summary>How many shots were skipped, by reason, since the start (also logged at each skip).</summary>
    public ConcurrentDictionary<string, int> TrophySkips { get; } = new();

    /// <summary>Queue the trophy shot `photoId` of `owner` (its file has just arrived): one row per animal, the newest shot replaces the older and pushes the post back; a posted animal stays posted. Only a shot the heartbeat's event 4 made
    /// (an `individual`, not a picture a restore unpacked: `saved`).</summary>
    void QueueTrophy(long owner, long photoId, TrophyFeedConfig feed)
    {
        using var con = Con(owner);
        con.Begin();
        con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state) SELECT account_id, individual, id, ?, 'waiting' FROM photos"
                 + $" WHERE account_id = $a AND id = ? AND photo_type = {TrophyShot} AND individual IS NOT NULL AND saved IS NULL"
                 + " ON CONFLICT (account_id, individual) DO UPDATE SET photo_id = excluded.photo_id, due_ts = excluded.due_ts, state = 'waiting', tries = 0 WHERE trophy_posts.state <> 'posted'",
                 (long)Clock() + feed.DelayMinutes * 60L, photoId);
        con.Commit();
    }

    /// <summary>The owner deleted the picture: the Discord post of it (if it was posted) goes too, on a background task; a failure is logged.</summary>
    void DeleteTrophyPost(long account, long photoId)
    {
        if (TrophyFeed is not { } feed) return;
        string? message;
        using (var con = Store.Open())
        {
            message = con.Scalar("SELECT message_id FROM trophy_posts WHERE account_id = ? AND photo_id = ? AND state = 'posted'", account, photoId) as string;
            if (message is null) return;
            con.Exec("UPDATE trophy_posts SET message_id = NULL WHERE account_id = ? AND photo_id = ?", account, photoId);
        }
        var http = TrophyHttp ?? Alerts.Shared;  // the client of now, as Alerts.Send takes it
        _ = Task.Run(async () =>
        {
            try
            {
                using var reply = await http.DeleteAsync($"{feed.Webhook.TrimEnd('/')}/messages/{message}");
                if (!reply.IsSuccessStatusCode && reply.StatusCode != HttpStatusCode.NotFound) Console.Error.WriteLine($"trophy feed: the post was not deleted: {(int)reply.StatusCode}");
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                Console.Error.WriteLine($"trophy feed: the post was not deleted: {e.GetType().Name}");
            }
        });
    }

    internal sealed record TrophyPost(string Content, string? Discord, string CardName);

    /// <summary>Rules 1 and 7 for the shot as it is now: why not (a reason), else the post. The card is not drawn here.</summary>
    internal (string? Skip, TrophyPost? Post) JudgeTrophy(long account, long photoId, TrophyFeedConfig feed)
    {
        string? file;
        using (var con = Con(account))
            file = con.Scalar($"SELECT file FROM photos WHERE account_id = $a AND id = ? AND photo_type = {TrophyShot} AND file IS NOT NULL", photoId) as string;
        if (file is null) return ("deleted", null);
        if (!Store.TrophyFeedOn(account)) return ("opted out", null);
        if (Store.Hidden(account)) return ("hidden or banned", null);
        if (Store.AccountHeld(account)) return ("held", null);
        if (OwnRows(account, null, kills: true, thumbnails: false, only: photoId).FirstOrDefault().Row?["kill"] is not JsonValue killNode) return ("no kill", null);
        var kill = (long)killNode;
        using var db = Con(account);
        var seasons = Store.SeasonsOf(db);
        if (HarvestCand(db, seasons, kill) is not { } cand || PublicSheet(account, kill) is not { } sheet || sheet["ethical"]?.GetValue<bool>() == false) return ("disqualified", null);
        var species = (string?)sheet["species"] ?? "";
        var why = new List<string>();
        if (facts.IsRareCoat(cand.Species, (long)Num(cand.Rec["texture"]))) why.Add($"Rare coat: {TrophyCoat((long)Num(cand.Rec["texture"]))}");
        if (Boards.Place(false, seasons[^1].No, cand.Species, account) is { } place && place.Kill == kill && place.Rank <= feed.Top) why.Add($"#{place.Rank} on the {species} board");
        var earlier = Candidates(db, seasons).Where(o => o.Species == cand.Species && o.Kill != kill && (o.Ts < cand.Ts || o.Ts == cand.Ts && o.Kill < kill)).ToList();
        if (earlier.Count > 0 && cand.Score > earlier.Max(o => o.Score)) why.Add("Personal best");  // a first harvest of a species is none
        if (why.Count == 0) return ("not notable", null);
        var discord = Store.DiscordIdOf(account) is { Length: > 0 } id && id.All(char.IsAsciiDigit) ? id : null;
        var reserve = System.Text.RegularExpressions.Regex.Replace((string?)sheet["shotLocation"] ?? "", @"\s*\([^()]*\)\s*$", "");
        var content = $"{(discord is null ? Alerts.Handle(Store.HandleOf(account) ?? "") : $"<@{discord}>")}: {string.Join("; ", why)} \u2014 {species}, score {Num(sheet["score"]).ToString("0.0000", CultureInfo.InvariantCulture)}, {reserve}";
        var lang = CardLanguage(PageLanguageOf(account));
        var name = CardLinkName(photoId, CardMac(account, file), lang, CardKey(CardInputsOf(account), lang));
        return (null, new(content, discord, name));
    }

    string TrophyCoat(long coat) => textures.TryGetValue(coat, out var n) && n.Length > 0 ? char.ToUpperInvariant(n[0]) + n[1..].Replace('_', ' ') : $"#{coat}";

    void SetTrophyState(long account, long individual, long photoId, string state, long? tries = null, long? due = null, string? message = null, long? posted = null)
    {
        using var con = Store.Open();
        con.Exec("UPDATE trophy_posts SET state = ?, tries = COALESCE(?, tries), due_ts = COALESCE(?, due_ts), message_id = COALESCE(?, message_id), posted_ts = COALESCE(?, posted_ts)"
                 + " WHERE account_id = ? AND individual = ? AND photo_id = ?", state, tries, due, message, posted, account, individual, photoId);  // ponytail: a newer shot that arrives while this posts keeps its row waiting, and this one's post stays
    }

    /// <summary>Post the oldest due shot, if any: judged again as it is now, drawn with the owner's card, sent as a multipart webhook post. Returns whether it worked on a row. One row a call (the loop calls it every 5 s, under Discord's 30 posts a minute).
    /// 429 waits the `retry_after` (every row); 5xx and network errors retry with a growing delay, five times; 404 stops the feed with one alert.</summary>
    public async Task<bool> PostTrophiesAsync()
    {
        if (TrophyFeed is not { } feed || trophyFeedStopped) return false;
        var now = (long)Clock();
        if (now < Interlocked.Read(ref trophyPausedUntil)) return false;
        object[]? row;
        using (var con = Store.Open())
            row = con.Rows("SELECT account_id, individual, photo_id, tries FROM trophy_posts WHERE state = 'waiting' AND due_ts <= ? ORDER BY due_ts, account_id LIMIT 1", now).FirstOrDefault();
        if (row is null) return false;
        var (account, individual, photo, tries) = ((long)row[0], (long)row[1], (long)row[2], (long)row[3]);
        var (skip, post) = JudgeTrophy(account, photo, feed);
        if (skip is not null)
        {
            SetTrophyState(account, individual, photo, "skipped");
            Console.WriteLine($"trophy feed: skipped, {skip} ({TrophySkips.AddOrUpdate(skip, 1, (_, n) => n + 1)} so far)");
            return true;
        }
        var card = await CardPictureAsync(account, post!.CardName);
        if (card.Status != 200 || card.Body is null)
        {
            Fail(account, individual, photo, tries, now, $"the card was not drawn ({card.Status})");
            return true;
        }
        var payload = new JsonObject
        {
            ["content"] = post.Content,
            ["allowed_mentions"] = post.Discord is { } id ? new JsonObject { ["users"] = new JsonArray(id) } : new JsonObject { ["parse"] = new JsonArray() },
            ["attachments"] = new JsonArray(new JsonObject { ["id"] = 0, ["filename"] = "trophy.jpg" }),
        };
        using var form = new MultipartFormDataContent { { new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), "payload_json" } };
        var file = new ByteArrayContent(card.Body);
        file.Headers.ContentType = new("image/jpeg");
        form.Add(file, "files[0]", "trophy.jpg");
        try
        {
            using var reply = await (TrophyHttp ?? Alerts.Shared).PostAsync($"{feed.Webhook}{(feed.Webhook.Contains('?') ? '&' : '?')}wait=true", form);
            var body = await reply.Content.ReadAsStringAsync();
            var code = (int)reply.StatusCode;
            if (reply.IsSuccessStatusCode)
            {
                var message = JsonNode.Parse(body)?["id"]?.ToString();
                SetTrophyState(account, individual, photo, "posted", message: message, posted: now);
            }
            else if (code == 429)
            {
                var wait = JsonNode.Parse(body)?["retry_after"] is { } after ? Math.Ceiling((double)after) : reply.Headers.RetryAfter?.Delta?.TotalSeconds ?? 5;
                Interlocked.Exchange(ref trophyPausedUntil, now + (long)wait);
                Console.WriteLine($"trophy feed: rate limited, waiting {wait} s");
            }
            else if (code == 404)
            {
                trophyFeedStopped = true;
                Console.Error.WriteLine("trophy feed: the webhook answered 404 (deleted?): nothing is posted until the setting changes");
                TrophyAlert?.Invoke(Alerts.Text("\U0001F3C6", "Trophy feed stopped", null, ("reason", "the webhook answered 404 (deleted?): create it again and set trophy_feed.webhook")));
            }
            else if (code >= 500) Fail(account, individual, photo, tries, now, $"Discord answered {code}");
            else
            {
                SetTrophyState(account, individual, photo, "failed");
                Console.Error.WriteLine($"trophy feed: Discord refused the post ({code})");
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Fail(account, individual, photo, tries, now, e.GetType().Name);
        }
        return true;
    }

    /// <summary>A failed attempt: another try later (10, 20, 40, 80 s), the fifth one leaves the row `failed` and logs once. Never the webhook's URL.</summary>
    void Fail(long account, long individual, long photo, long tries, long now, string why)
    {
        if (++tries >= TrophyTries)
        {
            SetTrophyState(account, individual, photo, "failed", tries);
            Console.Error.WriteLine($"trophy feed: a post failed {TrophyTries} times, given up: {why}");
        }
        else SetTrophyState(account, individual, photo, "waiting", tries, now + 10L * (1L << (int)(tries - 1)));
    }
}
