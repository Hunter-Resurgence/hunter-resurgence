using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The inbox of a community server through the real HTTP pipeline (the website's `/account/messages` routes) and the game's own replies: the messages between friends (#1545) and the restored
/// conversations whose partner is not a player here (#1555).</summary>
public class PrivateMessageTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    const long Me = 100, Bob = 101, Cara = 102;
    Loopback server = null!;
    readonly Dictionary<long, string> cookies = [];
    double now = 1_800_000_000;

    public async ValueTask InitializeAsync() => await StartAsync(offline: false);

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    async Task StartAsync(bool offline)
    {
        if (server is not null) await server.DisposeAsync();
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: offline) { Clock = () => now };
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
        cookies.Clear();
        if (!offline)
            foreach (var (id, handle) in new[] { (Me, "Me_Hunter"), (Bob, "Bob"), (Cara, "Cara") }) state.CreateAccount(id, handle);
    }

    (string, string) Cookie(long account) => ("Cookie", "hr_session=" + (cookies.TryGetValue(account, out var c) ? c : cookies[account] = state.Store.CreateWebSession(account, TimeSpan.FromHours(1))));

    Task<Reply> Get(long account, string path) => server.SendAsync("GET", "web.test", path, [Cookie(account)]);

    Task<Reply> Post(long account, string path, string form) =>
        server.SendAsync("POST", "web.test", path, [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest"), Cookie(account)], Encoding.UTF8.GetBytes(form));

    Task<Reply> Send(long from, string to, string text) => Post(from, "/account/messages/send", $"handle={to}&text={Uri.EscapeDataString(text)}");

    static JsonNode Body(Reply r) => JsonNode.Parse(r.Body)!;

    /// <summary>The refusal a send got: its HTTP status and its `status` key.</summary>
    static (int, string) Refusal(Reply r) => (r.Status, (string)Body(r)["status"]!);

    /// <summary>The id of the first message of the thread that the reader received.</summary>
    async Task<string> ReceivedId(long reader, string handle) =>
        Body(await Get(reader, $"/account/messages/thread?handle={handle}"))["messages"]!.AsArray().First(m => !(bool)m!["mine"]!)!["id"]!.ToJsonString();

    void Friends(long a, long b)
    {
        state.Store.AddFriend(a, b);
        state.Store.AddFriend(b, a);
    }

    async Task<JsonArray> Conversations(long account) => Body(await Get(account, "/account/messages"))["conversations"]!.AsArray();

    static string Handles(JsonArray list) => string.Join(',', list.Select(c => (string)c!["handle"]!));

    long Rows(string table) { using var con = state.Store.Open(); return (long)con.Scalar($"SELECT COUNT(*) FROM {table}")!; }

    // ---- #1545: the messages between friends

    [Fact]
    public async Task TestFriendsMessageEachOtherAndItShowsInTheGamesInbox()
    {
        Friends(Me, Bob);
        Assert.Equal(200, (await Send(Me, "bob", "  Hello Bob  ")).Status);  // any case, the text trimmed
        now += 60;
        Assert.Equal(200, (await Send(Bob, "Me_Hunter", "Hi!")).Status);
        Assert.Equal(200, (await Send(Me, "Bob", "Are you coming?")).Status);

        // the website: Bob has one unread conversation, whose thread is newest first and has the ids of what he received (the ones he can report)
        var list = await Conversations(Bob);
        Eq("""[["Me_Hunter", "Are you coming?", true, true]]""", T(T(list[0]!["handle"], list[0]!["preview"], list[0]!["unread"], list[0]!["profile"])));
        Assert.Equal(2, state.Unread(Bob));  // Me/poll's unread_messages: the status bar's dot and the game's counter
        Assert.Equal(1, state.Unread(Me));
        var thread = Body(await Get(Bob, "/account/messages/thread?handle=me_hunter"))["messages"]!.AsArray();
        Eq("""[[false, "Are you coming?"], [true, "Hi!"], [false, "Hello Bob"]]""", new JsonArray([.. thread.Select(m => (JsonNode?)T(m!["mine"], m["content"]))]));
        Assert.Equal([true, false, true], thread.Select(m => m!["id"] is not null));  // the ids of the two messages Bob received, none for his own
        Assert.Equal(2, state.Unread(Bob));  // reading alone marks nothing
        Assert.Equal(200, (await Post(Bob, "/account/messages/read", "handle=Me_Hunter")).Status);
        Assert.Equal(0, state.Unread(Bob));
        Assert.False((bool)(await Conversations(Bob))[0]!["unread"]!);

        // the game's inbox lists the same conversation and reads the same thread (without the ids)
        var game = Reply(state.ConversationsReply(Bob)).AsArray();
        Eq("""[["Me_Hunter", 100, 1, "Are you coming?"]]""", T(T(game[0]!["handle"], game[0]!["user_id"], game[0]!["read"], game[0]!["preview"])));
        var gameThread = Reply(state.ConversationReply(Bob, "user_id=100"u8.ToArray()));
        Eq("3", gameThread["total"]);
        Assert.Equal([100L, 101L, 100L], gameThread["messages"]!.AsArray().Select(m => (long)m!["user_id"]!));
        Assert.Equal("Are you coming?", (string)gameThread["messages"]![0]!["content"]!);
        Assert.Equal(["avatar", "content", "handle", "ts", "user_id"], ((JsonObject)gameThread["messages"]![0]!).Select(p => p.Key).Order());  // the shape of every message of the game's inbox, with no `id` of ours

        // the sender reads its own and the one it received
        var mine = Body(await Get(Me, "/account/messages/thread?handle=Bob"))["messages"]!.AsArray();
        Eq("""[[true, "Are you coming?"], [false, "Hi!"], [true, "Hello Bob"]]""", new JsonArray([.. mine.Select(m => (JsonNode?)T(m!["mine"], m["content"]))]));
    }

    [Fact]
    public async Task TestAMessageToANonFriendAnOverlongOneAndAnEmptyOneAreRefused()
    {
        Assert.Equal((403, "not_friend"), Refusal(await Send(Me, "Bob", "hi")));
        state.Store.AddFriend(Me, Bob);  // a request only: not friends yet
        Assert.Equal((403, "not_friend"), Refusal(await Send(Me, "Bob", "hi")));
        Friends(Me, Bob);
        Assert.Equal((404, "no_user"), Refusal(await Send(Me, "nobody", "hi")));
        Assert.Equal((400, "self"), Refusal(await Send(Me, "me_hunter", "hi")));
        Assert.Equal((400, "empty"), Refusal(await Send(Me, "Bob", "  \n ")));
        Assert.Equal((400, "too_long"), Refusal(await Send(Me, "Bob", new string('x', 1025))));
        Assert.Equal(0, Rows("private_messages"));  // none of them was kept
        Assert.Equal(200, (await Send(Me, "Bob", new string('x', 1024))).Status);  // the cap is 1,024 characters
        Assert.Equal(200, (await Send(Me, "Bob", "  " + new string('y', 1024) + "  ")).Status);  // spaces around the text are not counted
        Assert.Equal(2, Rows("private_messages"));

        Assert.Equal(401, (await server.SendAsync("POST", "web.test", "/account/messages/send", [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "XMLHttpRequest")], "handle=Bob&text=hi"u8.ToArray())).Status);
        Assert.Equal(400, (await server.SendAsync("POST", "web.test", "/account/messages/send", [("Content-Type", "application/x-www-form-urlencoded"), Cookie(Me)], "handle=Bob&text=hi"u8.ToArray())).Status);  // not from a page of this server
        Assert.Equal(2, Rows("private_messages"));
    }

    [Fact]
    public async Task TestASenderIsLimitedPerWindowAndGetsHisRoomBack()
    {
        Friends(Me, Bob);
        for (var i = 0; i < State.MessagesPerWindow; i++) Assert.Equal(200, (await Send(Me, "Bob", $"message {i}")).Status);
        var refused = await Send(Me, "Bob", "one too many");
        Assert.Equal(429, refused.Status);
        Assert.Equal("rate_limited", (string)Body(refused)["status"]!);
        Assert.Equal(State.MessagesPerWindow, Rows("private_messages"));
        Assert.Equal(200, (await Send(Bob, "Me_Hunter", "the other player has his own count")).Status);
        now += State.MessageWindowSeconds;
        Assert.Equal(200, (await Send(Me, "Bob", "room again")).Status);
        // a try at a non-friend counts too: names cannot be probed for free
        for (var i = 0; i < State.MessagesPerWindow; i++) await Send(Cara, "Bob", "hi");
        Assert.Equal(429, (await Send(Cara, "Bob", "hi")).Status);
    }

    [Fact]
    public async Task TestABlockedSenderIsRefusedWithoutBeingToldAndALiftedBlockDelivers()
    {
        Friends(Me, Bob);
        await Send(Me, "Bob", "first");
        Assert.Equal(200, (await Post(Bob, "/account/messages/block", "handle=Me_Hunter")).Status);
        Assert.True((bool)(await Conversations(Bob))[0]!["blocked"]!);
        Assert.Null((await Conversations(Me))[0]!["blocked"]);  // the blocked one is not told
        Assert.Equal(200, (await Send(Me, "Bob", "second")).Status);  // he is told nothing: it is sent
        Assert.Equal(1, Rows("private_messages"));  // and dropped
        Assert.Equal(1, state.Unread(Bob));  // only the first one, from before the block
        Assert.Equal(200, (await Send(Bob, "Me_Hunter", "Bob can still write")).Status);  // a block refuses what the sender sends, not what the blocker sends

        Assert.Equal(200, (await Post(Bob, "/account/messages/block", "handle=Me_Hunter&on=0")).Status);
        Assert.Null((await Conversations(Bob))[0]!["blocked"]);
        Assert.Equal(200, (await Send(Me, "Bob", "third")).Status);
        Assert.Equal(3, Rows("private_messages"));
        Assert.Equal(404, (await Post(Bob, "/account/messages/block", "handle=nobody")).Status);
        Assert.Equal(404, (await Post(Bob, "/account/messages/block", "handle=Bob")).Status);
        Assert.Equal(401, (await server.SendAsync("POST", "web.test", "/account/messages/block", [("X-Requested-With", "XMLHttpRequest")], "handle=Me_Hunter"u8.ToArray())).Status);
    }

    [Theory]
    [InlineData("", null)]  // the page of a launcher before reasons
    [InlineData("&reason=spam", "spam")]
    [InlineData("&reason=abuse", "abuse")]
    [InlineData("&reason=threat", "threat")]
    [InlineData("&reason=other", "other")]
    [InlineData("&reason=rude+words", null)]  // a code this server does not know: the report goes through without one
    public async Task TestAReportKeepsAKnownReason(string form, string? kept)
    {
        Friends(Me, Bob);
        await Send(Me, "Bob", "rude words");
        Assert.Equal(200, (await Post(Bob, "/account/messages/report", $"id={await ReceivedId(Bob, "Me_Hunter")}{form}")).Status);
        Assert.Equal(kept, Assert.Single(MessageReports.List(state.Store)).Reason);
    }

    [Fact]
    public async Task TestAReportedMessageIsKeptForTheOperatorOnceAndGoesWithTheSender()
    {
        Friends(Me, Bob);
        await Send(Me, "Bob", "rude words");
        await Send(Bob, "Me_Hunter", "an answer");
        var rude = await ReceivedId(Bob, "Me_Hunter");
        Assert.Equal(404, (await Post(Me, "/account/messages/report", $"id={rude}")).Status);  // not the recipient
        Assert.Equal(404, (await Post(Bob, "/account/messages/report", "id=9999")).Status);
        Assert.Equal(404, (await Post(Bob, "/account/messages/report", "id=x")).Status);
        Assert.Equal(0, Rows("message_reports"));
        Assert.Equal(200, (await Post(Bob, "/account/messages/report", $"id={rude}")).Status);
        Assert.Equal(200, (await Post(Bob, "/account/messages/report", $"id={rude}")).Status);  // again: still one report

        var report = Assert.Single(MessageReports.List(state.Store));
        Assert.Equal((Bob, Me, "rude words", "Bob", "Me_Hunter"), (report.Reporter, report.Sender, report.Content, report.ReporterHandle, report.SenderHandle));
        Assert.Equal(1_800_000_000L, report.SentTs);
        Assert.False(MessageReports.Dismiss(state.Store, report.Id + 1));
        Assert.True(MessageReports.Dismiss(state.Store, report.Id));
        Assert.Empty(MessageReports.List(state.Store));

        await Post(Bob, "/account/messages/report", $"id={rude}");  // reported again after a dismiss: kept again
        Assert.Equal(1, Rows("message_reports"));
        state.Store.DeleteAccount(Me);  // the sender's account goes: his messages and the reports of them with it
        Assert.Equal(0, Rows("message_reports"));
    }

    [Fact]
    public async Task TestDeletingAnAccountRemovesItsMessagesBlocksAndReports()
    {
        Friends(Me, Bob);
        Friends(Me, Cara);
        Friends(Cara, Bob);
        await Send(Me, "Bob", "from me to Bob");
        await Send(Bob, "Me_Hunter", "from Bob to me");
        await Send(Cara, "Bob", "not mine");
        await Post(Bob, "/account/messages/block", "handle=Me_Hunter");
        await Post(Cara, "/account/messages/block", "handle=Me_Hunter");
        await Send(Cara, "Me_Hunter", "from Cara to me");
        await Post(Me, "/account/messages/report", $"id={await ReceivedId(Me, "Cara")}&reason=abuse");
        Assert.Equal(4, Rows("private_messages"));

        state.Store.DeleteAccount(Me);
        using var con = state.Store.Open();
        Assert.Equal(["not mine"], con.Rows("SELECT content FROM private_messages").Select(r => (string)r[0]));  // everything he sent or received is gone, the others' own stay
        Assert.Equal(0, Rows("message_blocks"));
        Assert.Equal(0, Rows("message_reports"));
        Assert.Equal("Cara", Handles(await Conversations(Bob)));  // nobody is left to write to Bob but Cara: the conversation with the deleted account is not listed
        Assert.Equal(1, state.Unread(Bob));
    }

    [Fact]
    public async Task TestAnAccountThatTakesAnotherUserIdKeepsItsMessages()
    {
        Friends(Me, Bob);
        await Send(Me, "Bob", "before the restore");
        await Send(Bob, "Me_Hunter", "an answer");
        await Post(Bob, "/account/messages/block", "handle=Me_Hunter");
        const long Moved = 5000;
        using (var con = state.Store.Open(Me))
        {
            con.Begin();
            Restorer.Adopt(con, Me, Moved);
            con.Commit();
        }
        Assert.Equal("Me_Hunter", Handles(await Conversations(Bob)));
        Assert.Equal(2, Body(await Get(Bob, "/account/messages/thread?handle=Me_Hunter"))["messages"]!.AsArray().Count);
        Assert.Equal(Moved, (long)Reply(state.ConversationsReply(Bob))[0]!["user_id"]!);  // the game's inbox names the account by its new user id
        Assert.True((bool)(await Conversations(Bob))[0]!["blocked"]!);
    }

    [Fact]
    public async Task TestUnreadMessagesOfABannedSenderAreNotCountedBecauseTheirConversationIsHidden()
    {
        Friends(Me, Bob);
        await Send(Me, "Bob", "hello");
        Assert.Equal(1, state.Unread(Bob));
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", Me);
        Assert.Equal(0, state.Unread(Bob));  // the dot and the game's unread_messages can go
        Assert.Empty(await Conversations(Bob));
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = 0 WHERE id = ?", Me);
        Assert.Equal(1, state.Unread(Bob));  // lifted: listed and counted again
    }

    // a player named like the notice sender (an account from before the name was reserved) is no notice thread, and the notices are still opened by their own key
    [Fact]
    public async Task TestAPlayerNamedDocHasHisOwnThreadAndTheNoticesAreAddressedByTheirKey()
    {
        state.CreateAccount(202, "DOC");
        Friends(Me, 202);
        await Send(Me, "doc", "from a player");
        using (var con = state.Store.Open(Me)) con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, 'a notice', 1)", State.SYSTEM_SENDER);

        var list = await Conversations(Me);
        Eq("""[["Doc", "@notice"], ["DOC", "DOC"]]""", new JsonArray([.. list.OrderBy(c => (string)c!["key"]! == "@notice" ? 0 : 1).Select(c => (JsonNode?)T(c!["handle"], c["key"]))]));
        Eq("""{"messages": [{"mine": false, "content": "a notice", "ts": 1}]}""", Body(await Get(Me, "/account/messages/thread?handle=@notice")));
        Eq($$"""{"messages": [{"mine": true, "content": "from a player", "ts": 1800000000}]}""", Body(await Get(Me, "/account/messages/thread?handle=doc")));
        Assert.Equal(1, state.Unread(Me));
        Assert.Equal(200, (await Post(Me, "/account/messages/read", "handle=doc")).Status);
        Assert.Equal(1, state.Unread(Me));  // the player's thread does not read the notices
        Assert.Equal(200, (await Post(Me, "/account/messages/read", "handle=@notice")).Status);
        Assert.Equal(0, state.Unread(Me));
    }

    // launchers released before the key ask for the notices as `handle=Doc`
    [Fact]
    public async Task TestTheHandleDocStillOpensTheNoticesUnlessAListedPlayerHasThatName()
    {
        using (var con = state.Store.Open(Me)) con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, 'a notice', 1)", State.SYSTEM_SENDER);
        const string Notices = """{"messages": [{"mine": false, "content": "a notice", "ts": 1}]}""";
        foreach (var spelling in new[] { "Doc", "doc", "DOC", "Server", "server" })
            Eq(Notices, Body(await Get(Me, $"/account/messages/thread?handle={spelling}")));
        Assert.Equal(1, state.Unread(Me));
        Assert.Equal(200, (await Post(Me, "/account/messages/read", "handle=Doc")).Status);
        Assert.Equal(0, state.Unread(Me));
        using (var con = state.Store.Open(Me)) con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, 'another', 2)", State.SYSTEM_SENDER);
        Assert.Equal(1, state.Unread(Me));
        Assert.Equal(200, (await Post(Me, "/account/messages/read", "handle=Server")).Status);  // a link or launcher from before #1608
        Assert.Equal(0, state.Unread(Me));
        using (var con = state.Store.Open(Me)) con.Exec("DELETE FROM messages WHERE account_id = $a AND ts = 2");
        Assert.Equal(404, (await Get(Me, "/account/messages/thread?handle=Docs")).Status);

        // a player named Doc, listed (a friend who wrote): the handle is his
        state.CreateAccount(202, "DOC");
        Friends(Me, 202);
        await Send(202, "Me_Hunter", "from a player");
        Eq("""{"messages": [{"mine": false, "content": "from a player", "ts": 1800000000, "id": 1}]}""", Body(await Get(Me, "/account/messages/thread?handle=Doc")));
        Eq(Notices, Body(await Get(Me, "/account/messages/thread?handle=@notice")));
    }

    [Theory]
    [InlineData("Doc")]
    [InlineData("doc")]
    [InlineData("DOC")]
    [InlineData("Server")]
    [InlineData("server")]
    [InlineData("SERVER")]
    public void TestTheNoticeSendersNameCannotBeTaken(string handle)
    {
        Assert.NotNull(Resurgence.Server.Handles.Problem(handle));  // sign-up, the player's own rename and the operator's rename all ask this
        Assert.Equal("invalid", Resurgence.Server.Handles.Own(state, Me, handle, apply: true).Status);
        Assert.Equal("Me_Hunter", state.Store.HandleOf(Me));
        Assert.Equal(400, AdminApi.Rename(state, Me.ToString(), handle, apply: true).Status);
    }

    [Fact]
    public async Task TestALocalServerHasNoPrivateMessages()
    {
        await StartAsync(offline: true);
        Assert.Equal(State.SendResult.NoUser, state.SendMessage(Me, "Bob", "hi"));
        Assert.False(state.BlockSender(Me, "Bob", true));
    }

    // ---- #1555: restored conversations whose partner is not on the server

    const string Saved = """
        [{"handle": "Alive", "user_id": 201, "read": 0, "ts": 1700000500, "preview": "own account"},
         {"handle": "OldName", "user_id": 600, "read": 1, "ts": 1700000400, "preview": "claimed by another account id"},
         {"handle": "Unclaimed", "user_id": 602, "read": 1, "ts": 1700000300, "preview": "nobody came back"},
         {"handle": "DeletedUser_603", "user_id": 603, "read": 1, "ts": 1700000200, "preview": "deleted"}]
        """;

    void RestoreInbox()
    {
        state.CreateAccount(201, "Alive");
        state.CreateAccount(300, "NewName");
        using var shared = state.Store.Open();
        shared.Exec("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (300, 600, 'OldName', 0, 'restored', 1, '', 0)");  // the profile of user id 600 is the account 300's
        using var con = state.Store.Open(Me);
        PlayerRows.SetExtra(con, "Chat_conversations.json", JsonNode.Parse(Saved));
        PlayerRows.SetExtra(con, "Chat_conversation__user_id=201.json", O("""{"total": 1, "messages": [{"handle": "Alive", "user_id": 201, "content": "hello from Alive", "ts": 1700000500}]}"""));
        PlayerRows.SetExtra(con, "Chat_conversation__user_id=600.json", O("""{"total": 2, "messages": [{"handle": "OldName", "user_id": 600, "content": "from the old id", "ts": 1700000400}, {"handle": "Me", "user_id": 7, "content": "mine", "ts": 1700000390}]}"""));
        PlayerRows.SetExtra(con, "Chat_conversation__user_id=602.json", O("""{"total": 1, "messages": [{"handle": "Unclaimed", "user_id": 602, "content": "nobody reads it", "ts": 1700000300}]}"""));
        PlayerRows.SetExtra(con, "Chat_conversation__user_id=603.json", O("""{"total": 1, "messages": [{"handle": "DeletedUser_603", "user_id": 603, "content": "gone", "ts": 1700000200}]}"""));
        con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, 'welcome', 1)", State.SYSTEM_SENDER);
    }

    [Fact]
    public async Task TestOnlyConversationsWithAPlayerOfTheServerAreListedOnBothRoutesAndTheOthersAre404()
    {
        RestoreInbox();
        // the website: the notice thread, the partner who has an account, the one whose profile account 300 holds (by its current name); not the unclaimed one nor DeletedUser_
        Assert.Equal("Doc,Alive,NewName", Handles(await Conversations(Me)));
        // the game: the same conversations, the claimed one under the account's user id
        var game = Reply(state.ConversationsReply(Me)).AsArray();
        Eq("""[["Doc", 1024], ["Alive", 201], ["NewName", 300]]""", new JsonArray([.. game.Select(c => (JsonNode?)T(c!["handle"], c["user_id"]))]));

        Assert.Equal(200, (await Get(Me, "/account/messages/thread?handle=@notice")).Status);
        Eq("""{"messages": [{"mine": false, "content": "hello from Alive", "ts": 1700000500}]}""", Body(await Get(Me, "/account/messages/thread?handle=alive")));
        // the claimed partner's messages are theirs under the account's id, whatever id the backup saved them under
        Eq("""{"messages": [{"mine": false, "content": "from the old id", "ts": 1700000400}, {"mine": true, "content": "mine", "ts": 1700000390}]}""", Body(await Get(Me, "/account/messages/thread?handle=NewName")));
        foreach (var hidden in new[] { "Unclaimed", "DeletedUser_603", "OldName" })  // the saved name of a claimed partner is not theirs any more
        {
            Assert.Equal(404, (await Get(Me, $"/account/messages/thread?handle={hidden}")).Status);
            Assert.Equal(404, (await Post(Me, "/account/messages/read", $"handle={hidden}")).Status);
        }
        Eq("""{"total": 0, "messages": []}""", Reply(state.ConversationReply(Me, "user_id=602"u8.ToArray())));
        Eq("""{"total": 0, "messages": []}""", Reply(state.ConversationReply(Me, "user_id=603"u8.ToArray())));
        Eq("2", Reply(state.ConversationReply(Me, "user_id=300"u8.ToArray()))["total"]);
        Assert.Equal(1, state.Unread(Me));  // only the notice thread counts as unread, as before
    }

    [Fact]
    public async Task TestAHiddenConversationIsKeptAndShowsAgainOnceItsPartnerClaimsTheProfile()
    {
        RestoreInbox();
        Assert.Equal("Doc,Alive,NewName", Handles(await Conversations(Me)));
        string Saved1()
        {
            using var con = state.Store.Open(Me);
            return (string)con.Scalar("SELECT body FROM extras WHERE account_id = $a AND path = 'Chat_conversations.json'")!;
        }
        var before = Saved1();

        state.CreateAccount(400, "Latecomer");
        using (var shared = state.Store.Open()) shared.Exec("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (400, 602, 'Unclaimed', 0, 'waiting', 1, '', 0)");
        Assert.Equal("Doc,Alive,NewName", Handles(await Conversations(Me)));  // a claim waiting for the operator is no player yet
        using (var shared = state.Store.Open()) shared.Exec("UPDATE claims SET state = 'restored' WHERE account_id = 400");

        Assert.Equal("Doc,Alive,NewName,Latecomer", Handles(await Conversations(Me)));
        Eq("""{"messages": [{"mine": false, "content": "nobody reads it", "ts": 1700000300}]}""", Body(await Get(Me, "/account/messages/thread?handle=Latecomer")));
        Assert.Equal(404, (await Get(Me, "/account/messages/thread?handle=Unclaimed")).Status);
        Assert.Equal(before, Saved1());  // hidden, never deleted: the saved list is as it was
        Assert.Equal("[]", Encoding.ASCII.GetString(state.ConversationsReply(Bob)));  // another account sees none of them
    }

    [Fact]
    public async Task TestARestoredAndANewConversationOfOnePlayerAreOne()
    {
        RestoreInbox();
        Friends(Me, 201);
        await Send(201, "Me_Hunter", "a new one");  // the player who had a restored conversation writes
        var list = await Conversations(Me);
        Assert.Equal("Doc,Alive,NewName", Handles(list));  // Alive is listed once, with the others by their newest message
        Eq("""["Alive", "a new one", true]""", T(list[1]!["handle"], list[1]!["preview"], list[1]!["unread"]));
        var thread = Body(await Get(Me, "/account/messages/thread?handle=Alive"))["messages"]!.AsArray();
        Eq("""[[false, "a new one"], [false, "hello from Alive"]]""", new JsonArray([.. thread.Select(m => (JsonNode?)T(m!["mine"], m["content"]))]));
        Assert.Equal(2, state.Unread(Me));  // the notice and the new message
        Assert.Equal(200, (await Post(Me, "/account/messages/read", "handle=Alive")).Status);
        Assert.Equal(1, state.Unread(Me));
    }

    [Fact]
    public async Task TestALocalServerListsTheRestoredConversationsAsSaved()
    {
        await StartAsync(offline: true);
        var me = state.LocalAccount;
        using (var con = state.Store.Open(me)) PlayerRows.SetExtra(con, "Chat_conversations.json", JsonNode.Parse(Saved));
        Eq("""["Alive", "OldName", "Unclaimed", "DeletedUser_603"]""", new JsonArray([.. Reply(state.ConversationsReply(me)).AsArray().Select(c => c!["handle"]!.DeepClone())]));
    }
}
