// The trophy feed (#2053, docs/server.md#trophy-feed): the notable trophy shots of the hunts, posted to a Discord channel through a webhook with the owner's harvest card on them (the share link's picture, ShareCard.cs).
// A shot is queued when its file arrives (`UploadReply`), one row per animal in `trophy_posts`; a loop posts the oldest due row, one at a time (`PostTrophiesAsync`), after judging it again as it is then.
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

/// <summary>settings.json `trophy_feed` (<see cref="Settings.ParseTrophyFeed"/>): the channel's webhook (a secret), the minutes a shot waits for a newer one of its animal, the species board place that is notable (0: none) and whether a rare coat is.</summary>
public sealed record TrophyFeedConfig(string Webhook, int DelayMinutes, int Top, bool Rare = true);

public sealed partial class State
{
    const int TrophyTries = 5;

    /// <summary>The first of the spare keys of <see cref="KeyTrophyPosts"/>: above every 32-bit number, so no animal number of the game's (which a server from before #2167 keys its rows by) and no kill's key meets one.</summary>
    const long FirstSpareTrophyKey = 1L << 40;

    volatile TrophyFeedConfig? trophyFeed;
    volatile bool trophyFeedStopped;  // the webhook answered 401, 403 or 404: nothing is posted until the setting is another webhook
    long trophyPausedUntil;  // Unix seconds: Discord asked to wait (429)

    /// <summary>The feed's settings; null (no webhook) queues and posts nothing. Set by <see cref="Replay.Configure"/>, which the settings reload calls again.</summary>
    public TrophyFeedConfig? TrophyFeed
    {
        get => trophyFeed;
        set
        {
            if (value?.Webhook != trophyFeed?.Webhook) { trophyFeedStopped = false; trophyFeed = value; if (TrophyAlert is not null) ListStrayTrophyPosts(); }  // before the alert is wired (the start) the server lists them once it is
            else trophyFeed = value;
        }
    }

    /// <summary>Where the feed's one alert goes (the review channel); set by the server.</summary>
    public Action<string>? TrophyAlert { get; set; }

    /// <summary>The client the feed posts with: <see cref="Alerts.Shared"/> unless a test gives its own.</summary>
    public HttpClient? TrophyHttp { get; set; }

    /// <summary>The server's 5 s loop (ServerApp) posts nothing while this is set: a test that calls <see cref="PostTrophiesAsync"/> itself, on its own clock, must be the only caller.</summary>
    internal bool TrophyLoopOff { get; set; }

    /// <summary>How many shots were skipped, by reason, since the start (also logged at each skip).</summary>
    public ConcurrentDictionary<string, int> TrophySkips { get; } = new();

    /// <summary>Queue the trophy shot `photoId` of `owner` (its file has just arrived): one row per animal, the newest shot replaces the older and pushes the post back; a posted animal stays posted. Only a shot the heartbeat's event 4 made
    /// (an `individual`, not a picture a restore unpacked: `saved`). The animal is the kill the shot shows (<see cref="ShotKillSql"/>): `trophy_posts.individual` holds minus its id, because the game's animal numbers are used again by later hunts.</summary>
    void QueueTrophy(long owner, long photoId, TrophyFeedConfig feed)
    {
        using var con = Con(owner);
        con.Begin();
        var row = con.Rows($"SELECT {ShotKillSql} FROM photos p WHERE p.account_id = $a AND p.id = ? AND p.photo_type = {TrophyShot} AND p.individual IS NOT NULL AND p.saved IS NULL", photoId).FirstOrDefault();
        if (row?[0] is long kill)
            con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state) VALUES ($a, ?, ?, ?, 'waiting')"
                     + " ON CONFLICT (account_id, individual) DO UPDATE SET photo_id = excluded.photo_id, due_ts = excluded.due_ts, state = 'waiting', tries = 0 WHERE trophy_posts.state NOT IN ('posted', 'deleting', 'deleted')",
                     -kill, photoId, (long)Clock() + feed.DelayMinutes * 60L);
        else if (row is not null) SkipTrophy("no kill");
        con.Commit();
    }

    /// <summary>Every start (<see cref="Store"/>): each row is keyed by the kill its shot shows (<see cref="ShotKillSql"/>): a row still keyed by the game's animal number (a database from before #2167, or an older server's after a rollback)
    /// and a row an earlier server keyed by a newer kill of the animal (#2226). A row whose shot or kill is gone keeps its key. Where the kill has a row already, one row stands for it: the posted (or `deleting`) one, else the `deleted` one,
    /// else the waiting one (of two waiting, the one whose picture still exists, then the newer shot's), else the one there; the other is dropped, unless it has a message too: it then stays, under a number no kill's key meets.
    /// No row's state changes, so nothing is posted again; a second run changes nothing. A start that changed a row logs one line with the counts.</summary>
    internal static void KeyTrophyPosts(Db con)
    {
        var (rekeyed, dropped, spared) = (0, 0, 0);
        foreach (var account in con.Rows("SELECT DISTINCT account_id FROM trophy_posts").Select(r => (long)r[0]))
        {
            var own = con.Sharing(account);
            HashSet<long> keyed = [], aside = [];  // the kill keys a row moved to, and the spare numbers a row is left on
            var wrong = own.Rows($"SELECT individual, state, kill_key, photo_id FROM (SELECT t.individual, t.state, t.photo_id, -(SELECT {ShotKillSql} FROM photos p WHERE p.account_id = $a AND p.id = t.photo_id) AS kill_key"
                                 + " FROM trophy_posts t WHERE t.account_id = $a) WHERE kill_key <> individual");
            // first every row under another kill's key leaves it, for a number no kill's key meets: then no row is in another's way only because it has not moved yet
            foreach (var r in wrong.Where(r => (long)r[0] < 0))
            {
                var free = (long)own.Scalar("SELECT MAX(COALESCE(MAX(individual), 0), ? - 1) + 1 FROM trophy_posts WHERE account_id = $a", FirstSpareTrophyKey)!;
                own.Exec("UPDATE trophy_posts SET individual = ? WHERE account_id = $a AND individual = ?", free, r[0]);
                r[0] = free;
                aside.Add(free);
            }
            foreach (var r in wrong)
            {
                var rank = TrophyRank(r[1]);
                // the row on the key, its photo 0 when the picture is gone: photo ids only grow, so the higher is the picture that exists, then the newer shot
                var there = own.Rows("SELECT state, COALESCE((SELECT id FROM photos WHERE account_id = $a AND id = t.photo_id), 0) FROM trophy_posts t WHERE t.account_id = $a AND t.individual = ?", r[2]).FirstOrDefault();
                var held = there is null ? -1 : TrophyRank(there[0]);
                if (rank > held || rank == held && (string)r[1] == "waiting" && (long)r[3] > (long)there![1])
                {
                    dropped += own.Exec("DELETE FROM trophy_posts WHERE account_id = $a AND individual = ?", r[2]);
                    own.Exec("UPDATE trophy_posts SET individual = ? WHERE account_id = $a AND individual = ?", r[2], r[0]);
                    aside.Remove((long)r[0]);
                    keyed.Add((long)r[2]);
                }
                else if (rank < TrophyRank("posted"))
                {
                    dropped += own.Exec("DELETE FROM trophy_posts WHERE account_id = $a AND individual = ?", r[0]);
                    aside.Remove((long)r[0]);
                }
            }
            (rekeyed, spared) = (rekeyed + keyed.Count, spared + aside.Count);
        }
        if (rekeyed + dropped + spared > 0)
            Console.WriteLine($"trophy feed start step: {rekeyed} rows re-keyed, {dropped} dropped, {spared} moved to a spare key");
    }

    /// <summary>Which of two rows of one kill stands for it (<see cref="KeyTrophyPosts"/>): the higher; only the highest has a message.</summary>
    static int TrophyRank(object state) => state switch { "posted" or "deleting" => 3, "deleted" => 2, "waiting" => 1, _ => 0 };

    void SkipTrophy(string reason) => Console.WriteLine($"trophy feed: skipped, {reason} ({TrophySkips.AddOrUpdate(reason, 1, (_, n) => n + 1)} so far)");

    /// <summary>The upload must not fail for the feed: an error while queuing is logged.</summary>
    void QueueTrophySafely(long owner, long photoId, TrophyFeedConfig feed)
    {
        try { QueueTrophy(owner, photoId, feed); }
        catch (Exception e) { Console.Error.WriteLine($"trophy feed: a shot was not queued: {e.GetType().Name}: {e.Message}"); }
    }

    /// <summary>The owner deleted the picture: its Discord post (if it was posted) is marked `deleting`; the feed's loop deletes the message (`DropTrophyMessageAsync`), retries a failure and, without a webhook, waits for one.</summary>
    void DeleteTrophyPost(long account, long photoId)
    {
        using var con = Store.Open();
        con.Exec("UPDATE trophy_posts SET state = 'deleting', due_ts = 0, tries = 0 WHERE account_id = ? AND photo_id = ? AND state = 'posted'", account, photoId);
    }

    /// <summary>`Discord`: the owner's linked Discord id, put in by an edit after the post (<see cref="MentionAsync"/>); null without a link.</summary>
    internal sealed record TrophyPost(string Content, string CardName, string? Discord = null);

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
        if (OwnRows(account, null, kills: true, details: false, only: [photoId]).FirstOrDefault().Row?["kill"] is not JsonValue killNode) return ("no kill", null);
        var kill = (long)killNode;
        using var db = Con(account);
        var seasons = Store.SeasonsOf(db);
        if (HarvestCand(db, seasons, kill) is not { } cand || PublicSheet(account, kill) is not { } sheet || sheet["ethical"]?.GetValue<bool>() == false) return ("disqualified", null);
        if (db.Filtering && db.Scalar("SELECT 1 FROM harvests h JOIN expeditions x ON x.account_id = $a AND x.id = json_extract(h.body, '$.expedition_id') WHERE h.account_id = $a AND h.kill_id = ? AND x.shadowed = 2", kill) is not null)
            return (HuntHeld, null);
        var species = (string?)sheet["species"] ?? "";
        // A personal best alone is not notable (the maintainer's decision, 2026-12-20): only a rare coat or a place in the top of the species' season board is.
        var why = new List<string>();
        if (feed.Rare && facts.IsRareCoat(cand.Species, (long)Num(cand.Rec["texture"]))) why.Add($"Rare coat: {TrophyCoat((long)Num(cand.Rec["texture"]))}");
        if (feed.Top > 0 && Boards.Place(false, seasons[^1].No, cand.Species, account) is { } place && place.Kill == kill && place.Rank <= feed.Top) why.Add($"#{place.Rank} on the {species} board");
        if (why.Count == 0) return ("not notable", null);
        var reserve = System.Text.RegularExpressions.Regex.Replace((string?)sheet["shotLocation"] ?? "", @"\s*\([^()]*\)\s*$", "");
        // the handle; a linked owner's mention replaces it by an edit after the post (MentionAsync): a post with a mention that may not ping shows "@unknown-user"
        var content = $"{Alerts.Handle(Store.HandleOf(account) ?? "")}: {string.Join("; ", why)} \u2014 {species}, score {Num(sheet["score"]).ToString("0.0000", CultureInfo.InvariantCulture)}{(reserve.Length > 0 ? ", " + reserve : "")}";
        var lang = CardLanguage(PageLanguageOf(account));
        var name = CardLinkName(photoId, CardMac(account, file), lang, CardKey(CardInputsOf(account), lang));
        var discord = Store.DiscordIdOf(account) is { Length: > 0 } id && id.All(char.IsAsciiDigit) ? id : null;
        return (null, new(content, name, discord));
    }

    string TrophyCoat(long coat) => textures.TryGetValue(coat, out var n) && n.Length > 0 ? ScorePage.Loc(locale, "animal_texture_" + n, char.ToUpperInvariant(n[0]) + n[1..].Replace('_', ' ')) : "Possessed";  // the coats without a texture name are Halloween's possessed ones (77 to 82)

    void SetTrophyState(long account, long individual, long photoId, string state, long? tries = null, long? due = null)
    {
        using var con = Store.Open();
        con.Exec("UPDATE trophy_posts SET state = ?, tries = COALESCE(?, tries), due_ts = COALESCE(?, due_ts) WHERE account_id = ? AND individual = ? AND photo_id = ?", state, tries, due, account, individual, photoId);  // ponytail: by the shot too: a newer shot that arrives while this one is tried keeps its row waiting
    }

    /// <summary>The post went through: by the animal, not by the shot (a newer shot that arrived meanwhile is not posted, one post an animal), so the message id is never lost; a picture or account that went meanwhile has its post deleted at once.</summary>
    void SetTrophyPosted(long account, long individual, long photoId, string? message, string? channel, string webhook, long now)
    {
        using var con = Store.Open();
        con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state, message_id, posted_ts, webhook_id, channel_id) VALUES (?, ?, ?, 0, 'posted', ?, ?, ?, ?)"
                 + " ON CONFLICT (account_id, individual) DO UPDATE SET photo_id = excluded.photo_id, state = 'posted', tries = 0, message_id = excluded.message_id, posted_ts = excluded.posted_ts, webhook_id = excluded.webhook_id, channel_id = excluded.channel_id", account, individual, photoId, message, now, WebhookId(webhook), channel);
        using var own = Con(account);
        if (own.Scalar("SELECT 1 FROM photos WHERE account_id = $a AND id = ?", photoId) is null)
            con.Exec("UPDATE trophy_posts SET state = 'deleting', due_ts = 0, tries = 0 WHERE account_id = ? AND individual = ?", account, individual);
        if (own.Filtering) Decisions.Withdraw(own);  // a decision that arrived while the post was on its way
    }

    const string HuntHeld = "hunt held";

    void PauseTrophies(HttpResponseMessage reply, string body, long now)
    {
        var wait = TryParseRetry(body) ?? reply.Headers.RetryAfter?.Delta?.TotalSeconds ?? 5;
        Interlocked.Exchange(ref trophyPausedUntil, now + (long)Math.Ceiling(wait));
        Console.WriteLine($"trophy feed: rate limited, waiting {wait} s");
    }

    static double? TryParseRetry(string body)
    {
        try { return JsonNode.Parse(body)?["retry_after"] is { } after ? (double)after : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The webhook's id, the first number of its URL's path (`/api/webhooks/<id>/<token>`): a message can be deleted only through the webhook that posted it. Never the token.</summary>
    static string WebhookId(string url) => new Uri(url).Segments.SkipWhile(x => x != "webhooks/").Skip(1).FirstOrDefault()?.Trim('/') ?? "";

    /// <summary>The posts of an older webhook that are waiting to be deleted stay on Discord until the operator deletes them by hand: one log line each (channel and message id; never the webhook), when the webhook changes and at the start.</summary>
    internal void ListStrayTrophyPosts()
    {
        if (trophyFeed is not { } feed) return;
        using var con = Store.Open();
        var rows = con.Rows("SELECT channel_id, message_id FROM trophy_posts WHERE state = 'deleting' AND message_id IS NOT NULL AND webhook_id IS NOT ?", WebhookId(feed.Webhook));
        foreach (var r in rows)
            Console.Error.WriteLine($"trophy feed: a post of an older webhook must be deleted by hand: channel {r[0]}, message {r[1]}");
        if (rows.Count > 0)
            TrophyAlert?.Invoke(Alerts.Text("\U0001F3C6", "Trophy feed: posts to delete by hand", null, ("posts", rows.Count.ToString(CultureInfo.InvariantCulture)), ("how", "the server log lists channel and message ids; after deleting them in Discord, clear the rows (docs/server.md#trophy-feed)")));
    }

    void StopTrophies(int code)
    {
        trophyFeedStopped = true;
        Console.Error.WriteLine($"trophy feed: the webhook answered {code}: nothing is posted until the setting changes");
        TrophyAlert?.Invoke(Alerts.Text("\U0001F3C6", "Trophy feed stopped", null, ("reason", $"the webhook answered {code} (deleted or refused?): create it again and set trophy_feed.webhook")));
    }

    /// <summary>Delete the Discord message of one `deleting` row of the current webhook (a deleted picture or account): done on 2xx or Discord's code 10008 (Unknown Message: it is gone); 10015 (Unknown Webhook), 401 and 403 keep the row and stop the feed with one alert; anything else is logged and tried again after 10 s, 20 s, ... up to an hour, never given up. A row without an id has nothing to delete. Rows of another webhook wait for the operator (<see cref="ListStrayTrophyPosts"/>); without a webhook the loop does not come here.</summary>
    async Task<bool> DropTrophyMessageAsync(TrophyFeedConfig feed, long now)
    {
        object[]? row;
        using (var con = Store.Open())
            row = con.Rows("SELECT account_id, individual, message_id, tries FROM trophy_posts WHERE state = 'deleting' AND due_ts <= ? AND (message_id IS NULL OR webhook_id IS ?) ORDER BY due_ts, account_id LIMIT 1", now, WebhookId(feed.Webhook)).FirstOrDefault();
        if (row is null) return false;
        var (account, individual, message, tries) = ((long)row[0], (long)row[1], row[2] as string, (long)row[3]);
        var gone = message is null;
        if (!gone)
        {
            try
            {
                using var reply = await (TrophyHttp ?? Alerts.Shared).DeleteAsync(MessageUrl(feed.Webhook, message));
                var code = (int)reply.StatusCode;
                var body = reply.IsSuccessStatusCode ? "" : await reply.Content.ReadAsStringAsync();
                var discord = body.Length == 0 ? null : TryParseCode(body);
                gone = reply.IsSuccessStatusCode || discord == 10008;
                if (code == 429) PauseTrophies(reply, body, now);
                else if (discord == 10015 || code is 401 or 403) { StopTrophies(code); return true; }
                else if (!gone) Console.Error.WriteLine($"trophy feed: a post was not deleted ({code}), tried again later");
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                Console.Error.WriteLine($"trophy feed: a post was not deleted ({e.GetType().Name}), tried again later");
            }
        }
        using var db = Store.Open();
        if (!gone) db.Exec("UPDATE trophy_posts SET tries = tries + 1, due_ts = ? WHERE account_id = ? AND individual = ? AND state = 'deleting'", now + Math.Min(3600L, 10L << (int)Math.Min(tries, 9)), account, individual);
        else if (db.Scalar("SELECT 1 FROM accounts WHERE id = ?", account) is null) db.Exec("DELETE FROM trophy_posts WHERE account_id = ? AND individual = ? AND state = 'deleting'", account, individual);
        else db.Exec("UPDATE trophy_posts SET state = 'deleted', message_id = NULL WHERE account_id = ? AND individual = ? AND state = 'deleting'", account, individual);
        return true;
    }

    static int? TryParseCode(string body)
    {
        try { return JsonNode.Parse(body)?["code"] is { } c ? (int)c : null; }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>Post the oldest due shot, if any: judged again as it is now, drawn with the owner's card, sent as a multipart webhook post. Returns whether it worked on a row. One row a call (the loop calls it every 5 s, under Discord's 30 posts a minute).
    /// 429 waits the `retry_after` (every row); 5xx and network errors retry with a growing delay, five times; 401, 403 and 404 stop the feed with one alert. A `deleting` row (a deleted picture or account) goes first.</summary>
    public async Task<bool> PostTrophiesAsync()
    {
        if (TrophyFeed is not { } feed || trophyFeedStopped) return false;
        var now = (long)Clock();
        if (now < Interlocked.Read(ref trophyPausedUntil)) return false;
        if (await DropTrophyMessageAsync(feed, now)) return true;
        object[]? row;
        using (var con = Store.Open())
            row = con.Rows("SELECT account_id, individual, photo_id, tries FROM trophy_posts WHERE state = 'waiting' AND due_ts <= ? ORDER BY due_ts, account_id LIMIT 1", now).FirstOrDefault();
        if (row is null) return false;
        var (account, individual, photo, tries) = ((long)row[0], (long)row[1], (long)row[2], (long)row[3]);
        var (skip, post) = JudgeTrophy(account, photo, feed);
        if (skip == HuntHeld)  // looked at again until the hunt is shown or left out (docs/server.md#anti-cheat-service)
        {
            SetTrophyState(account, individual, photo, "waiting", due: now + 600);
            return true;
        }
        if (skip is not null)
        {
            SetTrophyState(account, individual, photo, "skipped");
            SkipTrophy(skip);
            return true;
        }
        var card = await CardPictureAsync(account, post!.CardName);
        if (card.Status == 503)  // the card painter is busy: not Discord's failure, so the tries are not spent
        {
            SetTrophyState(account, individual, photo, "waiting", due: now + 30);
            return true;
        }
        if (card.Status != 200 || card.Body is null)
        {
            Fail(account, individual, photo, tries, now, $"the card was not drawn ({card.Status})");
            return true;
        }
        var payload = new JsonObject
        {
            ["content"] = post.Content,
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },  // no post ever pings (a handle like `@everyone` stays text)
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
                string? message = null, channel = null;
                try { (message, channel) = (JsonNode.Parse(body)?["id"]?.ToString(), JsonNode.Parse(body)?["channel_id"]?.ToString()); }
                // Without the message id, the post is not deleted from Discord when the player deletes the picture: the operator deletes such a message by hand when asked.
                catch (System.Text.Json.JsonException) { Console.Error.WriteLine("trophy feed: Discord accepted a post but its answer was no JSON: kept as posted without an id (no retry, no duplicate)"); }
                SetTrophyPosted(account, individual, photo, message, channel, feed.Webhook, now);
                if (post.Discord is { } discord && message is not null) await MentionAsync(feed, message, post, discord);
            }
            else if (code == 429)
            {
                PauseTrophies(reply, body, now);
            }
            else if (code is 401 or 403 or 404) StopTrophies(code);
            else if (code >= 500) Fail(account, individual, photo, tries, now, $"Discord answered {code}");
            else
            {
                SetTrophyState(account, individual, photo, "failed");
                Console.Error.WriteLine($"trophy feed: Discord refused the post ({code})");
            }
        }
        // Known: when Discord accepted the post but the answer timed out, the retry posts the shot a second time (Discord offers no way to ask whether it arrived; rare, accepted).
        // The first message's id is then lost, so deleting the picture probably leaves it on Discord.
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Fail(account, individual, photo, tries, now, e.GetType().Name);
        }
        return true;
    }

    /// <summary>The webhook's message `message`, keeping the webhook's query (`thread_id`): a bare suffix after the query would hit the webhook itself.</summary>
    internal static string MessageUrl(string webhook, string message)
    {
        var url = new UriBuilder(webhook);
        url.Path = url.Path.TrimEnd('/') + "/messages/" + message;
        return url.Uri.ToString();
    }

    /// <summary>Puts the owner's clickable mention in place of his handle. An edit never notifies, and allowing his id makes Discord carry the user in the message,
    /// so no reader sees "@unknown-user" (#2084). A failure keeps the plain-handle post.</summary>
    async Task MentionAsync(TrophyFeedConfig feed, string message, TrophyPost post, string discord)
    {
        var handle = post.Content.IndexOf(": ", StringComparison.Ordinal);
        var payload = new JsonObject
        {
            ["content"] = $"<@{discord}>{post.Content[handle..]}",
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray(), ["users"] = new JsonArray(discord) },
        };
        async Task<HttpResponseMessage> Edit() => await (TrophyHttp ?? Alerts.Shared).PatchAsync(MessageUrl(feed.Webhook, message), new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
        var mentionSent = false;
        try
        {
            using var reply = await Edit();
            if (!reply.IsSuccessStatusCode) { Console.Error.WriteLine($"trophy feed: the mention edit was refused ({(int)reply.StatusCode}); the post keeps the handle"); return; }
            mentionSent = true;
            // Discord resolves the mention only for a member it can load: otherwise readers see "@unknown-user", so the post goes back to the handle (also when the reply is not JSON)
            var body = await reply.Content.ReadAsStringAsync();
            JsonNode? json = null;
            try { json = JsonNode.Parse(body); } catch (System.Text.Json.JsonException) { }
            if (json?["mentions"] is JsonArray m && m.Any(u => (string?)u?["id"] == discord)) return;
            payload["content"] = post.Content;
            payload["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() };
            using var back = await Edit();
            if (!back.IsSuccessStatusCode) Console.Error.WriteLine($"trophy feed: the edit back to the handle was refused ({(int)back.StatusCode}); the post keeps the mention");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"trophy feed: the {(mentionSent ? "edit back to the handle" : "mention edit")} failed ({e.GetType().Name}); the post keeps the {(mentionSent ? "mention" : "handle")}");
        }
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
