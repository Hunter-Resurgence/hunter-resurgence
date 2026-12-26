// Private messages between friends (#1545) and the inbox they share with the restored conversations (#1555): docs/server.md#messages.
// The game cannot send one (its `Chat/message` is answered with an error): messages are written on the website and in the launcher only, and the game's inbox shows them.
using System.Text;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public sealed partial class State
{
    /// <summary>The longest message (UTF-16 units, as the page's `maxlength` counts); the send limit is <see cref="MessagesPerWindow"/> (ReadLimit.cs).</summary>
    public const int MessageMax = 1024;

    /// <summary>What became of a send: `Ok` also for a message a blocked sender wrote, which is dropped without telling him.</summary>
    public enum SendResult { Ok, Empty, TooLong, NoUser, Self, NotFriend, Rate }

    /// <summary>`POST /account/messages/send`: <paramref name="text"/> (trimmed, at most <see cref="MessageMax"/> characters) to the friend with this handle. Every try that gets past the text counts for the sender's rate limit
    /// (<see cref="MessagesPerWindow"/> in <see cref="MessageWindowSeconds"/> seconds), so a probe of handles is limited too. A recipient who blocked the sender gets nothing and the sender is told <see cref="SendResult.Ok"/>.
    /// Only a community server has messages: a local one has no other player.</summary>
    public SendResult SendMessage(long from, string handle, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return SendResult.Empty;
        if (text.Length > MessageMax) return SendResult.TooLong;
        if (!Online) return SendResult.NoUser;
        if (!MessageAllowed(from)) return SendResult.Rate;
        if (PublicAccount(handle.Trim()) is not { } to) return SendResult.NoUser;
        if (to == from) return SendResult.Self;
        if (!Store.FriendsOf(from, LocalAccount).Friends.Contains(to)) return SendResult.NotFriend;
        using var con = Store.Open();
        if (con.Scalar("SELECT 1 FROM message_blocks WHERE blocker = ? AND blocked = ?", to, from) is null)
            con.Exec("INSERT INTO private_messages (sender, recipient, content, ts) VALUES (?, ?, ?, ?)", from, to, text, (long)Clock());
        return SendResult.Ok;
    }

    /// <summary>The account blocks (or unblocks) a player: what he sends it is dropped. False for a handle that is no other player of this server.</summary>
    public bool BlockSender(long account, string handle, bool on)
    {
        if (!Online || PublicAccount(handle.Trim()) is not { } other || other == account) return false;
        using var con = Store.Open();
        if (on) con.Exec("INSERT OR IGNORE INTO message_blocks (blocker, blocked, ts) VALUES (?, ?, ?)", account, other, (long)Clock());
        else con.Exec("DELETE FROM message_blocks WHERE blocker = ? AND blocked = ?", account, other);
        return true;
    }

    /// <summary>The account reports a message it received (its id in `GET /account/messages/thread`): the text is kept for `review messages`, once per message. False for an id that is none of its received messages.</summary>
    public bool ReportMessage(long account, long id, string? reason)
    {
        using var con = Store.Open();
        if (con.Scalar("SELECT 1 FROM private_messages WHERE id = ? AND recipient = ?", id, account) is null) return false;
        if (reason is not ("spam" or "abuse" or "threat" or "other")) reason = null;  // the dialog's list (#1677); a code this server does not know never loses the report
        con.Exec("INSERT OR IGNORE INTO message_reports (ts, reporter, sender, message_id, content, sent_ts, reason) SELECT ?, recipient, sender, id, content, ts, ? FROM private_messages WHERE id = ?", (long)Clock(), reason, id);
        return true;
    }

    HashSet<long> BlockedBy(long account)
    {
        using var con = Store.Open();
        return [.. con.Rows("SELECT blocked FROM message_blocks WHERE blocker = ?", account).Select(r => (long)r[0])];
    }

    /// <summary>The unread messages players sent the account: only from senders <see cref="MessagePartners"/> lists (a banned sender's conversation is hidden, so it could never be read and would keep the dot on).</summary>
    long PrivateUnread(long account)
    {
        using var con = Store.Open();
        return (long)con.Scalar("SELECT COUNT(*) FROM private_messages m JOIN accounts a ON a.id = m.sender AND a.banned = 0 WHERE m.recipient = ? AND m.read = 0", account)!;
    }

    /// <summary>One conversation of the inbox: <see cref="Game"/> is its entry in `Chat/conversations`; <see cref="Partner"/> the notice sender's id, or the partner's account id
    /// (a restored partner who is a player here, as the account that holds their profile) or, on a local server, the restored one's own user id; <see cref="Archived"/> the saved user ids whose thread the backup held.</summary>
    sealed class Conv(long partner, JsonObject game, bool unread, List<long> archived)
    {
        public long Partner { get; } = partner;
        public JsonObject Game { get; } = game;
        public bool Unread { get; set; } = unread;
        public List<long> Archived { get; } = archived;
    }

    /// <summary>Who of the saved user ids is a player here now (`uid`: its account id and handle): an account with that id, else the account a zip of that user id was restored onto, else the account of a restored claim of that archived
    /// user id (<see cref="Store.Holder"/>, the same order: keep the two together); not a banned account and not the sample's. One query for the whole list.</summary>
    Dictionary<long, (long Account, string Handle)> HoldersOf(IEnumerable<long> uids)
    {
        using var con = Store.Open();
        return con.Rows("""
            SELECT u.value, a.id, a.handle FROM json_each(?1) u
            JOIN accounts a ON a.id = COALESCE(
                (SELECT id FROM accounts WHERE id = u.value),
                (SELECT account_id FROM restored_ids WHERE user_id = u.value),
                (SELECT account_id FROM claims WHERE archived_uid = u.value AND state = 'restored' ORDER BY id LIMIT 1))
            WHERE a.banned = 0 AND a.id IS NOT ?2
            """, "[" + string.Join(',', uids.Distinct()) + "]", LocalAccount).ToDictionary(r => (long)r[0], r => ((long)r[1], (string)r[2]));
    }

    /// <summary>The saved user ids that are <paramref name="player"/> now (<see cref="HoldersOf"/> of the ones that can be: its own, the ones restored onto it, the ones it claimed): what one conversation needs, in three lookups
    /// instead of one per saved conversation.</summary>
    Dictionary<long, (long Account, string Handle)> HoldersOfPlayer(long player)
    {
        List<long> uids;
        using (var con = Store.Open())
            uids = [.. con.Rows("SELECT ?1 UNION SELECT user_id FROM restored_ids WHERE account_id = ?1 UNION SELECT archived_uid FROM claims WHERE account_id = ?1 AND state = 'restored'", player).Select(r => (long)r[0])];
        return HoldersOf(uids).Where(h => h.Value.Account == player).ToDictionary(h => h.Key, h => h.Value);
    }

    /// <summary>The players the account exchanged messages with: id, handle, the newest message's time and text, and how many of theirs it has not read.</summary>
    List<(long Partner, string Handle, long Ts, string Preview, long Unread)> MessagePartners(long account)
    {
        using var con = Store.Open();
        return [.. con.Rows("""
            SELECT t.p, a.handle, m.ts, m.content, t.unread
            FROM (SELECT CASE WHEN sender = ?1 THEN recipient ELSE sender END AS p, MAX(id) AS mid, SUM(recipient = ?1 AND read = 0) AS unread
                  FROM private_messages WHERE sender = ?1 OR recipient = ?1 GROUP BY p) t
            JOIN private_messages m ON m.id = t.mid
            JOIN accounts a ON a.id = t.p AND a.banned = 0
            """, account).Select(r => ((long)r[0], (string)r[1], (long)r[2], (string)r[3], (long)r[4]))];
    }

    string PartnerAvatar(long partner) => AvatarUrl(partner, "", game: true) ?? ListedAvatarUrl(DefaultAvatar);

    /// <summary>The player's conversations: the notice sender's first (newest message as preview), then the others by time of their newest message. On a community server a restored conversation is listed only when
    /// its partner is a player here (<see cref="HoldersOf"/>) and not a `DeletedUser_` name; the others stay in the account's extras as saved and show again once their partner has an account (#1555). A restored
    /// partner is listed by the account's current user id and handle, one conversation together with the messages they exchanged here. <paramref name="only"/>: the one player a caller reads the conversation of
    /// (-1: none), so the restored ones are not each looked up; the list has the notice conversation and that player's.</summary>
    List<Conv> Inbox(long account, long? only = null)
    {
        object[]? newest;
        long unread;
        List<JsonNode?> restored;
        using (var con = Con(account))
        {
            newest = con.Rows("SELECT content, ts FROM messages WHERE account_id = $a AND sender = ? ORDER BY id DESC LIMIT 1", SYSTEM_SENDER).FirstOrDefault();
            unread = (long)con.Scalar("SELECT COUNT(*) FROM messages WHERE account_id = $a AND read = 0")!;
            restored = PlayerRows.RestoredConversations(con);
        }
        var notice = new List<Conv>();
        if (newest is not null)
        {
            var thread = Sender();
            thread["read"] = unread == 0 ? 1 : 0;
            thread["ts"] = Py.FromSql(newest[1]);
            thread["preview"] = Py.FromSql(newest[0]);
            notice.Add(new(SYSTEM_SENDER, thread, unread > 0, []));
        }
        var uids = restored.Select(c => long.TryParse(Plain(c?["user_id"]), out var uid) ? uid : 0).ToList();
        var holders = !Online ? [] : only is { } one ? HoldersOfPlayer(one) : HoldersOf(uids);
        Dictionary<long, Conv> others = [];
        List<Conv> order = [];  // the restored ones in their saved order, then the new ones
        for (var i = 0; i < restored.Count; i++)
        {
            if (restored[i] is not JsonObject saved) continue;
            var partner = uids[i];
            (long Account, string Handle) holder = default;
            if (Online && (!holders.TryGetValue(partner, out holder) || Plain(saved["handle"]).StartsWith("DeletedUser_", StringComparison.OrdinalIgnoreCase))) continue;  // hidden ones are not copied
            var game = (JsonObject)saved.DeepClone();
            if (Online) (partner, game["user_id"], game["handle"]) = (holder.Account, holder.Account, holder.Handle);
            if (others.TryGetValue(partner, out var twin))  // two saved user ids of one player: the newer entry, both threads
            {
                twin.Archived.Add(uids[i]);
                if (Time(game["ts"]) > Time(twin.Game["ts"])) foreach (var key in new[] { "ts", "preview", "read" }) twin.Game[key] = game[key]?.DeepClone();
            }
            // a restored conversation saved unread is listed as read on purpose: restored ones stay as saved, so nothing could mark it read and its orange dot would never go.
            // Only the notice thread and conversations with messages sent here can be unread.
            else order.Add(others[partner] = new(partner, game, false, [uids[i]]));
        }
        foreach (var (partner, handle, ts, preview, unreadFrom) in Online ? MessagePartners(account) : [])
            if (only is { } wanted && partner != wanted) continue;
            else if (others.TryGetValue(partner, out var c))
            {
                if (ts >= Time(c.Game["ts"])) (c.Game["ts"], c.Game["preview"]) = (ts, preview);
                (c.Game["read"], c.Unread) = (Py.Truthy(c.Game["read"]) && unreadFrom == 0 ? 1 : 0, unreadFrom > 0);
            }
            else
                order.Add(others[partner] = new(partner, new JsonObject { ["handle"] = handle, ["user_id"] = partner, ["avatar"] = PartnerAvatar(partner), ["read"] = unreadFrom == 0 ? 1 : 0, ["ts"] = ts, ["preview"] = preview }, unreadFrom > 0, []));
        return [.. notice, .. order.OrderByDescending(c => Time(c.Game["ts"]))];
    }

    JsonObject EmptyThread() => new() { ["total"] = 0, ["messages"] = new JsonArray() };

    /// <summary>The thread with a user id, newest first, as `{total, messages}`; a live message of the player's has its `id` (a message the player received: the one it can report), which the game's reply drops. The notice sender's
    /// (reading it marks it read); else that partner's: the thread the backup held as saved and the messages they exchanged here, merged by time (reading marks the messages received here read). A user id that is none of the
    /// conversations of <see cref="Inbox"/> has an empty thread. <paramref name="known"/>: the conversation, when the caller has it already.</summary>
    JsonObject ThreadOf(long account, string userId, bool markRead, Conv? known = null)
    {
        var sender = long.TryParse(userId, out var parsed) && Py.IsDigit(userId) ? parsed : -1;
        if (sender == SYSTEM_SENDER)
        {
            List<object[]> rows;
            using (var con = Con(account))
            {
                con.Begin();
                rows = con.Rows("SELECT content, ts FROM messages WHERE account_id = $a AND sender = ? ORDER BY id DESC", SYSTEM_SENDER);
                if (markRead) con.Exec("UPDATE messages SET read = 1 WHERE account_id = $a AND sender = ?", SYSTEM_SENDER);
                con.Commit();
            }
            return new JsonObject
            {
                ["total"] = rows.Count,
                ["messages"] = new JsonArray(rows.Select(r =>
                {
                    var m = Sender();
                    m["content"] = Py.FromSql(r[0]);
                    m["ts"] = Py.FromSql(r[1]);
                    return (JsonNode?)m;
                }).ToArray()),
            };
        }
        if ((known ?? Inbox(account, sender).FirstOrDefault(c => c.Partner == sender)) is not { } conv) return EmptyThread();
        List<JsonNode?> messages = [];
        JsonObject? only = null;  // a single saved thread and nothing said here: as saved
        using (var con = Con(account))
            foreach (var uid in conv.Archived)
                if (PlayerRows.RestoredThread(con, uid.ToString()) is JsonObject saved)
                {
                    only = only is null && messages.Count == 0 ? saved : null;
                    foreach (var m in saved["messages"] as JsonArray ?? [])
                    {
                        if (m is JsonObject kept && uid != sender && Plain(kept["user_id"]) == uid.ToString()) kept["user_id"] = sender;  // the partner's own messages: by the account that holds their profile now
                        messages.Add(m?.DeepClone());
                    }
                }
        List<object[]> live = [];
        if (Online)
        {
            using var shared = Store.Open();
            shared.Begin();
            live = shared.Rows("SELECT id, sender, content, ts FROM private_messages WHERE (sender = ?1 AND recipient = ?2) OR (sender = ?2 AND recipient = ?1) ORDER BY id DESC", account, sender);
            if (markRead) shared.Exec("UPDATE private_messages SET read = 1 WHERE recipient = ? AND sender = ? AND read = 0", account, sender);
            shared.Commit();
        }
        if (live.Count == 0 && only is not null) return only;
        var mine = Store.HandleOf(account) ?? "";
        var liveMessages = live.Select(r =>
        {
            var fromMe = (long)r[1] == account;
            var m = new JsonObject
            {
                ["handle"] = fromMe ? mine : Plain(conv.Game["handle"]), ["user_id"] = (long)r[1], ["avatar"] = PartnerAvatar((long)r[1]), ["content"] = (string)r[2], ["ts"] = (long)r[3],
            };
            if (!fromMe) m["id"] = (long)r[0];
            return (JsonNode?)m;
        });
        // stable: on the same second the messages sent here come first
        var all = new JsonArray([.. liveMessages.Concat(messages).OrderByDescending(m => Time(m?["ts"]))]);
        return new JsonObject { ["total"] = all.Count, ["messages"] = all };
    }

    /// <summary>Chat/conversation user_id=&lt;id&gt;: the thread, newest first.</summary>
    public byte[] ConversationReply(long account, byte[] formBody)
    {
        var thread = ThreadOf(account, Form1(Py.ParseQs(Encoding.UTF8.GetString(formBody)), "user_id"), true);
        foreach (var m in thread["messages"] as JsonArray ?? []) (m as JsonObject)?.Remove("id");
        return Py.DumpBytes(thread);
    }
}

/// <summary>The messages players reported (`review messages`): what `message_reports` keeps for the operator.</summary>
public static class MessageReports
{
    public sealed record Report(long Id, long Ts, long Reporter, string? ReporterHandle, long Sender, string? SenderHandle, long SentTs, string Content, string? Reason);

    /// <summary>Every report, newest first; the handles are null for an account that is gone.</summary>
    public static List<Report> List(Store store)
    {
        using var con = store.Open();
        return [.. con.Rows("SELECT r.id, r.ts, r.reporter, a.handle, r.sender, b.handle, r.sent_ts, r.content, r.reason FROM message_reports r LEFT JOIN accounts a ON a.id = r.reporter LEFT JOIN accounts b ON b.id = r.sender ORDER BY r.id DESC")
            .Select(r => new Report((long)r[0], (long)r[1], (long)r[2], r[3] as string, (long)r[4], r[5] as string, (long)r[6], (string)r[7], r[8] as string))];
    }

    /// <summary>Close a report (delete its row); false for an id that is none.</summary>
    public static bool Dismiss(Store store, long id)
    {
        using var con = store.Open();
        return con.Exec("DELETE FROM message_reports WHERE id = ?", id) > 0;
    }
}
