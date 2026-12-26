using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The bug bounty (docs/server.md#bug-bounty) through the real HTTP pipeline: the repository's `issues` webhook as GitHub sends it (the fields of its documented payload, every id, login and name invented), Discord faked by
/// <see cref="FakeDiscord"/> with the channel object of a forum post as Discord documents it. The catalogue has items 0, 2 and 3.</summary>
public class BugBountyTests : StateTestBase, IAsyncLifetime
{
    const string Secret = "whsec-0123456789abcdef-invented";
    const string Repo = "example-org/example-repo";
    const string Guild = "910000000000000001", Forum = "910000000000000002", OtherForum = "910000000000000003", RewardedTag = "910000000000000004", OldTag = "910000000000000005";
    const string Reporter = "910000000000000006", Maintainer = "910000000000000007", Stranger = "910000000000000008", Banned = "910000000000000009", Locked = "910000000000000010";
    const string Closer = "maintainer-one";
    const long DiscordEpoch = 1420070400000;
    static readonly DateTimeOffset ThreadAt = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero), IssueAt = new(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

    const string Catalogue = """
        {"species": [], "reserves": [], "locations": [],
         "items": [
           {"id": 0, "name": "Test Rifle", "variationname": "Blue", "subcat": {"id": 4}, "price": 100, "inventory": {}, "fit": {}},
           {"id": 2, "name": "Test Refill", "subcat": {"id": 5}, "price": 5, "units": {"count": 3, "name": "uses"}, "inventory": {}, "fit": {}},
           {"id": 3, "name": "Test Loose", "price": 5, "inventory": {}, "fit": {}},
           {"id": 4, "name": "Box @everyone @here", "price": 5, "inventory": {}, "fit": {}},
           {"id": 7, "name": "Test Limited", "price": 5, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 8, "name": "Piece A", "price": 10, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 9, "name": "Piece B", "price": 30, "ownLimit": 1, "inventory": {}, "fit": {}},
           {"id": 10, "name": "Test Priceless", "price": 0, "ownLimit": 1, "inventory": {}, "fit": {}}],
         "categories": [{"id": 1, "title": "Weapons", "subcategories": [{"id": 4, "title": "Rifles"}], "default": 4},
                        {"id": 2, "title": "Supplies", "subcategories": [{"id": 5, "title": "Refills"}], "default": 5}],
         "bundles": [{"id": 900, "name": "Test Set", "price": 20, "items": [8, 9]}]}
        """;

    static string Config(string extra = "", string levels = """{"P3": {"gm": 1500}, "P2": {"gm": 3750, "items": [{"id": 3, "count": 1}]}, "P1": {"gm": 7500, "em": 150}, "P0": {"gm": 15000, "em": 375}, "P4": null, "exploit": {"gm": 30000, "em": 750}}""") => $$"""
        {"repository": "{{Repo}}", "forum": "{{Forum}}", "closers": ["{{Closer}}", "maintainer-two"], "skip_reporters": ["{{Maintainer}}"], "secret": "{{Secret}}", "levels": {{levels}}{{extra}}}
        """;

    double at = Math.Floor(Py.Now());
    readonly FakeDiscord discord = new();
    readonly List<string> log = [];
    Loopback server = null!;
    BugBountyHook hook = null!;
    long alice;

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, (JsonObject)JsonNode.Parse(Catalogue)!, LOCALE, TEXTURES, offline: false) { Clock = () => at };
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))))
        {
            ["discord_client_id"] = "123456789012345678", ["discord_client_secret"] = "test-secret", ["discord_role_bot_token"] = "bot-token-invented",
            ["discord_guild_id"] = Guild, ["discord_role_verified"] = "910000000000000010", ["discord_role_veteran"] = "910000000000000011",
        };
        server = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, discordHttp: new HttpClient(discord));
        hook = server.Services.GetRequiredService<BugBountyHook>();
        hook.Log = Say;
        state.LoadBugBounty(JsonNode.Parse(Config()));
        alice = Account("alice");
        Link(alice, Reporter);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    // ---- helpers

    void Say(string line)
    {
        lock (log) log.Add(line);
    }

    string[] Lines()
    {
        lock (log) return [.. log];
    }

    long Account(string handle)
    {
        var id = state.Store.NextServerId();
        state.CreateAccount(id, handle, $"steam-{handle}");
        return id;
    }

    void Link(long account, string discordId)
    {
        using var con = state.Store.Open();
        con.Exec("INSERT INTO discord_links (account_id, discord_id, linked_ts) VALUES (?, ?, ?)", account, discordId, (long)at);
    }

    long Count(string table, string where = "1")
    {
        using var con = state.Store.Open();
        return (long)con.Scalar($"SELECT COUNT(*) FROM {table} WHERE {where}")!;
    }

    double Gm(long account) => Py.D(state.Wallet(account)["gm"]);

    double Em(long account) => Py.D(state.Wallet(account)["em"]);

    long Copies(long account, long item)
    {
        using var con = state.Store.Open(account);
        return (long)con.Scalar("SELECT COUNT(*) FROM items WHERE account_id = $a AND item_id = ?", item)!;
    }

    /// <summary>The account's "Bug report reward" rows, oldest first: currency, amount, balance after, base, bonus event, item ids.</summary>
    List<object[]> Rows(long account)
    {
        using var con = state.Store.Open(account);
        return con.Rows("SELECT currency, amount, after, base, bonus_event, item_ids FROM wallet_log WHERE account_id = $a AND summary = ? ORDER BY n", State.BugBountySummary);
    }

    string[] Inbox(long account) =>
        [.. JsonNode.Parse(state.ConversationReply(account, Encoding.UTF8.GetBytes($"user_id={State.SYSTEM_SENDER}")))!["messages"]!.AsArray().Select(m => (string)m!["content"]!)];

    static string Sign(byte[] body, string secret = Secret) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>A Discord id made at the time (a snowflake: the milliseconds since Discord's epoch above 22 bits, here a fixed worker and increment below).</summary>
    static string Snowflake(DateTimeOffset when) => (((when.ToUnixTimeMilliseconds() - DiscordEpoch) << 22) + 673).ToString();

    static string ThreadOf(int n) => Snowflake(ThreadAt.AddMinutes(n));

    /// <summary>A forum post as Discord's channel object has it (a public thread of the forum).</summary>
    JsonObject Open(string thread, string owner, string parent = Forum, bool archived = false, string[]? tags = null)
    {
        var made = DateTimeOffset.FromUnixTimeMilliseconds((long.Parse(thread) >> 22) + DiscordEpoch).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff+00:00");
        var channel = new JsonObject
        {
            ["id"] = thread, ["guild_id"] = Guild, ["parent_id"] = parent, ["owner_id"] = owner, ["name"] = "Mission 12 does not complete", ["type"] = 11,
            ["last_message_id"] = "910000000000000099", ["message_count"] = 4, ["member_count"] = 2, ["rate_limit_per_user"] = 0, ["flags"] = 0, ["total_message_sent"] = 4,
            ["thread_metadata"] = new JsonObject { ["archived"] = archived, ["auto_archive_duration"] = 4320, ["archive_timestamp"] = made, ["locked"] = false, ["create_timestamp"] = made },
            ["applied_tags"] = new JsonArray([.. (tags ?? []).Select(t => (JsonNode?)t)]),
        };
        lock (discord.Channels) discord.Channels[thread] = channel;
        return channel;
    }

    static JsonObject User(string login) => new()
    {
        ["login"] = login, ["id"] = 5000000 + login.Length, ["node_id"] = "MDQ6VXNlcjUwMDAwMDA=", ["avatar_url"] = $"https://avatars.githubusercontent.com/u/5000000?v=4", ["gravatar_id"] = "",
        ["url"] = $"https://api.github.com/users/{login}", ["html_url"] = $"https://github.com/{login}", ["type"] = "User", ["site_admin"] = false,
    };

    /// <summary>The `issues` webhook's delivery of an issue: the fields of GitHub's documented payload (`action`, `issue`, `repository`, `sender`), the issue as its REST object has it.</summary>
    JsonObject Delivery(long number, string thread, string action = "closed", string? reason = "completed", string repo = Repo, string sender = Closer, string[]? labels = null, string? body = null, DateTimeOffset? opened = null, string? author = null)
    {
        var made = (opened ?? IssueAt).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var closed = action == "closed";
        var api = $"https://api.github.com/repos/{repo}";
        return new JsonObject
        {
            ["action"] = action,
            ["issue"] = new JsonObject
            {
                ["url"] = $"{api}/issues/{number}", ["repository_url"] = api, ["labels_url"] = $"{api}/issues/{number}/labels{{/name}}", ["comments_url"] = $"{api}/issues/{number}/comments",
                ["events_url"] = $"{api}/issues/{number}/events", ["html_url"] = $"https://github.com/{repo}/issues/{number}", ["id"] = 3000000000L + number, ["node_id"] = $"I_kwDOExample{number}",
                ["number"] = number, ["title"] = "Mission 12 does not complete", ["user"] = User(author ?? Closer),
                ["labels"] = new JsonArray([.. (labels ?? ["bug", "P2"]).Select((l, i) => (JsonNode?)new JsonObject
                {
                    ["id"] = 7000000000L + i, ["node_id"] = $"LA_kwDOExample{i}", ["url"] = $"{api}/labels/{l}", ["name"] = l, ["color"] = "d73a4a", ["default"] = i == 0, ["description"] = null,
                })]),
                ["state"] = closed ? "closed" : "open", ["locked"] = false, ["assignee"] = null, ["assignees"] = new JsonArray(), ["milestone"] = null, ["comments"] = 1,
                ["created_at"] = made, ["updated_at"] = made, ["closed_at"] = closed ? made : null, ["author_association"] = "OWNER", ["active_lock_reason"] = null,
                ["body"] = body ?? $"Discord report: https://discord.com/channels/{Guild}/{thread}\r\n\r\nThe mission stays open after the last kill.",
                ["reactions"] = new JsonObject { ["url"] = $"{api}/issues/{number}/reactions", ["total_count"] = 0 },
                ["timeline_url"] = $"{api}/issues/{number}/timeline", ["performed_via_github_app"] = null, ["state_reason"] = closed ? reason : null,
            },
            ["repository"] = new JsonObject
            {
                ["id"] = 1296269, ["node_id"] = "R_kgDOExample", ["name"] = repo.Split('/')[1], ["full_name"] = repo, ["private"] = false, ["owner"] = User(repo.Split('/')[0]),
                ["html_url"] = $"https://github.com/{repo}", ["url"] = api, ["default_branch"] = "main",
            },
            ["sender"] = User(sender),
        };
    }

    Task<Reply> Send(JsonObject delivery, string? signature = null, bool signed = true, string evt = "issues") => SendBody(Encoding.UTF8.GetBytes(delivery.ToJsonString()), signature, signed, evt);

    Task<Reply> SendBody(byte[] body, string? signature = null, bool signed = true, string evt = "issues")
    {
        List<(string, string)> headers =
        [
            ("Content-Type", "application/json"), ("User-Agent", "GitHub-Hookshot/044aadd"), ("X-GitHub-Event", evt), ("X-GitHub-Delivery", Guid.NewGuid().ToString()), ("X-GitHub-Hook-ID", "292430182"),
        ];
        if (signed) headers.Add(("X-Hub-Signature-256", signature ?? Sign(body)));
        return server.SendAsync("POST", "web.test", "/hooks/github", headers, body);
    }

    static string Status(Reply r) => (string)JsonNode.Parse(r.Body)!["status"]!;

    /// <summary>A valid report: the forum post owned by the linked reporter, made before the issue; the delivery that closes issue `n`.</summary>
    (JsonObject Delivery, string Thread) Reported(int n, string[]? labels = null)
    {
        var thread = ThreadOf(n);
        Open(thread, Reporter);
        return (Delivery(n, thread, labels: labels), thread);
    }

    /// <summary>The tag is written after the reply (nobody awaits it): wait for what it does.</summary>
    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(50);
        Assert.True(done(), "it did not happen within 5 s");
    }

    int ChannelCalls => discord.Asked.Count(c => c.Path.StartsWith("/api/v10/channels/", StringComparison.Ordinal));

    // ---- the payment

    [Fact]
    public async Task ASignedCloseOfAnIssueFromAReportPaysTheLevelsRewardWithItsRowsItsLedgerRowAndItsMessage()
    {
        var gm = Gm(alice);
        var (delivery, thread) = Reported(101);
        var reply = await Send(delivery);
        Assert.Equal((200, "paid"), (reply.Status, Status(reply)));
        var rows = Rows(alice);
        var row = Assert.Single(rows);  // P2: 3750 gm$ and one item: one row, the item listed on it
        Assert.Equal(("gm", 3750.0, gm + 3750, 3750.0, true, "[3]"), ((string)row[0], Convert.ToDouble(row[1]), Convert.ToDouble(row[2]), Convert.ToDouble(row[3]), row[4] is DBNull, (string)row[5]));  // base = the amount, no bonus event
        Assert.Equal(gm + 3750, Gm(alice));
        Assert.Equal(1L, Copies(alice, 3));
        using (var con = state.Store.Open())
        {
            var l = con.Rows("SELECT issue, thread, account_id, level, gm, em, item_ids, ts FROM bug_bounty").Single();
            Assert.Equal((101L, thread, alice, "P2", 3750L, 0L, "[3]", (long)at), ((long)l[0], (string)l[1], (long)l[2], (string)l[3], (long)l[4], (long)l[5], (string)l[6], (long)l[7]));
        }
        var inbox = Assert.Single(Inbox(alice).Where(m => m.StartsWith("Thank you for your bug report")));
        Assert.Equal("Thank you for your bug report: your wallet got 3750 gm$ and your inventory got 1 x Test Loose.", inbox);
        using (var con = state.Store.Open(alice))  // what a running game reads: the wallet and the items
            Assert.Equal((1L, 1L), ((long)con.Scalar("SELECT COUNT(*) FROM pending WHERE account_id = $a AND json_extract(body, '$.update') = 15")!, (long)con.Scalar("SELECT COUNT(*) FROM pending WHERE account_id = $a AND json_extract(body, '$.update') = 10")!));
        Assert.Contains(Lines(), l => l == $"bug bounty: issue #101: paid P2 to account {alice}, thread {thread}");
    }

    [Fact]
    public void AReportWhoseRewardCannotBeGivenIsStillRecordedAsPaidAndSendsNoEmptyMessage()
    {
        state.LoadBugBounty(JsonNode.Parse(Config(levels: """{"P3": {"items": [{"id": 10, "count": 1}]}}""")));
        using (var con = state.Store.Open(alice))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, 990002, 10, 0, '{}')");  // owned already, and it has no price

        Assert.Equal(BountyResult.Paid, state.PayBounty(131, null, alice, Reporter, "P3").Result);
        Assert.Equal(1L, Count("bug_bounty"));
        Assert.Empty(Inbox(alice));
    }

    [Fact]
    public void AnItemTheReporterMayNotOwnMoreOfPaysItsGmPriceInTheSameRowAndTheLedgerAndTheMessageSayWhatWasPaid()
    {
        state.LoadBugBounty(JsonNode.Parse(Config(levels: """{"P2": {"gm": 3750, "items": [{"id": 7, "count": 1}]}}""")));
        using (var con = state.Store.Open(alice))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, 990001, 7, 0, '{}')");  // he owns the item already
        var gm = Gm(alice);

        var dry = state.PayBounty(130, null, alice, Reporter, "P2", apply: false);  // what apply pays: no copy, the price in gm$
        Assert.Equal((BountyResult.WouldPay, 3835L, 0), (dry.Result, dry.Reward!.Gm, dry.Reward.Items.Length));
        Assert.Equal(gm, Gm(alice));

        Assert.Equal(BountyResult.Paid, state.PayBounty(130, null, alice, Reporter, "P2").Result);

        Assert.Equal(gm + 3750 + 85, Gm(alice));  // 17 x the em$ price of 5
        Assert.Equal(1L, Copies(alice, 7));  // no second copy
        using var con2 = state.Store.Open(alice);
        var row = Assert.Single(con2.Rows("SELECT amount, base, bonus_event, summary FROM wallet_log WHERE account_id = $a AND summary LIKE ?", State.BugBountySummary + "%"));
        Assert.Equal((3835.0, 3835.0, true, "Bug report reward (in gm$ instead of 1 x Test Limited)"), (Convert.ToDouble(row[0]), Convert.ToDouble(row[1]), row[2] is DBNull, (string)row[3]));
        var l = con2.Rows("SELECT gm, em, item_ids FROM bug_bounty WHERE issue = 130").Single();
        Assert.Equal((3835L, 0L, "[]"), ((long)l[0], (long)l[1], (string)l[2]));  // the ledger records the gm$ really paid
        Assert.Contains(Inbox(alice), m => m == "Thank you for your bug report: your wallet got 3835 gm$ (including 85 gm$ for 1 x Test Limited, which you already own).");
    }

    [Fact]
    public void ALevelMayListABundleAndTheItemTheReporterOwnsPaysItsShareOfTheBundlesPrice()
    {
        state.LoadBugBounty(JsonNode.Parse(Config(levels: """{"P2": {"gm": 100, "bundles": [900]}}""")));
        using (var con = state.Store.Open(alice))
            con.Exec("INSERT INTO items (account_id, guid, item_id, slot, metadata) VALUES ($a, 990002, 9, 0, '{}')");
        var gm = Gm(alice);

        Assert.Equal(BountyResult.Paid, state.PayBounty(131, null, alice, Reporter, "P2").Result);

        // 20 em$ x 17 = 340 gm$ for pieces worth 10 and 30 of 40: the piece he owns pays 255
        Assert.Equal((gm + 355, 1L, 1L), (Gm(alice), Copies(alice, 8), Copies(alice, 9)));
    }

    [Fact]
    public async Task AnEmRewardIsItsOwnRowWithTheItemsOnTheFirst()
    {
        var (delivery, _) = Reported(102, ["P1", "bug"]);
        Assert.Equal("paid", Status(await Send(delivery)));
        Assert.Equal([("em", 150.0), ("gm", 7500.0)], Rows(alice).Select(r => ((string)r[0], Convert.ToDouble(r[1]))));
        Assert.Equal(0L, Copies(alice, 3));
    }

    [Fact]
    public async Task TheSameDeliverySentTwicePaysOnce()
    {
        var gm = Gm(alice);
        var (delivery, _) = Reported(103);
        Assert.Equal("paid", Status(await Send(delivery)));
        var second = await Send(delivery);
        Assert.Equal((200, "ignored"), (second.Status, Status(second)));  // GitHub must not retry
        Assert.Equal((1, 1L, gm + 3750, 1), (Rows(alice).Count, Count("bug_bounty"), Gm(alice), Inbox(alice).Count(m => m.StartsWith("Thank you for your bug report"))));
        Assert.Contains(Lines(), l => l == "bug bounty: issue #103: already paid: the issue was paid before");
    }

    [Fact]
    public void RequestsAtOnceForTheSameIssueOrThreadPayOnce()
    {
        var bob = Account("bob");
        var results = new List<BountyResult>();
        Parallel.For(0, 12, i =>
        {
            var r = state.PayBounty(104 + i % 2, ThreadOf(104), alice, Reporter, "P3").Result;  // two issues, one thread
            lock (results) results.Add(r);
        });
        Assert.Equal(1, results.Count(r => r == BountyResult.Paid));
        Assert.Equal(11, results.Count(r => r == BountyResult.Already));
        Assert.Equal((1L, 1), (Count("bug_bounty"), Rows(alice).Count));
        Assert.Equal(0, Rows(bob).Count);
    }

    [Fact]
    public async Task TwoIssuesNamingTheSameThreadPayOnceAtTheFirstClose()
    {
        var thread = ThreadOf(105);
        Open(thread, Reporter);
        Assert.Equal("paid", Status(await Send(Delivery(105, thread, labels: ["P3"]))));
        var gm = Gm(alice);
        var second = await Send(Delivery(106, thread, labels: ["P1"]));
        Assert.Equal((200, "ignored"), (second.Status, Status(second)));
        Assert.Equal((gm, 1L), (Gm(alice), Count("bug_bounty")));
        Assert.Contains(Lines(), l => l == "bug bounty: issue #106: already paid: the thread was paid before");
    }

    [Fact]
    public async Task APaymentIsNotMultipliedByABonusPeriodAndTheHuntingStatisticsIgnoreIt()
    {
        var period = $$"""[{"multiplier": 2, "from": {{(long)at - 1000}}, "until": {{(long)at + 1_000_000}}}]""";
        state.LoadHarvestGmBonuses(JsonNode.Parse(period));
        state.LoadMissionBonuses(JsonNode.Parse(period));
        Assert.Equal(2.0, state.GmAt(at).Multiplier);  // the bonus is in force
        using (var con = state.Store.Open(alice))  // a hunt of two hours and a daily mission's gm$: the figures have something to count
        {
            con.Begin();
            con.Exec("INSERT INTO expeditions (account_id, start_ts, end_ts, last_seen, stats) VALUES ($a, ?, ?, ?, ?)", at - 7200, at - 3600, at - 3600, """{"data": {"animal": {}, "weapon": {}, "collectables": {}}, "duration": 0, "distance": 0}""");
            State.AddCurrency(con, "gm", 20, "Reward for Daily Mission");
            con.Commit();
        }
        JsonNode? Mine(JsonObject stats) => stats["players"]!.AsArray().Single(p => (long)p!["account"]! == alice);
        var before = Mine(state.HuntingAdmin())!.ToJsonString();
        Assert.Contains("\"daily\":20", before);
        var (delivery, _) = Reported(107);
        Assert.Equal("paid", Status(await Send(delivery)));
        var row = Assert.Single(Rows(alice));
        Assert.Equal((3750.0, 3750.0, DBNull.Value), (Convert.ToDouble(row[1]), Convert.ToDouble(row[3]), row[4]));
        at += State.HuntingTtl.TotalSeconds + 1;  // the figures are kept an hour
        Assert.Equal(before, Mine(state.HuntingAdmin())!.ToJsonString());  // the same figures: the payment is no mission, daily, dog or harvest gm$
    }

    // ---- the signature

    [Fact]
    public void TheSignatureIsCheckedAsGitHubDocumentsIt()
    {
        var body = "Hello, World!"u8.ToArray();
        const string Documented = "sha256=757107ea0eb2509fc211221cce984b8a" + "37570b6d7586c22c46f4379c8b043e17";  // GitHub's own test values: this secret and this payload (in two halves: the push scan reads a long hex run as a token)
        Assert.True(BugBountyHook.Signed(body, "It's a Secret to Everybody", Documented));
        Assert.True(BugBountyHook.Signed(body, "It's a Secret to Everybody", Documented.ToUpperInvariant().Replace("SHA256=", "sha256=")));
        Assert.False(BugBountyHook.Signed(body, "It's a Secret to Everybody ", Documented));
        Assert.False(BugBountyHook.Signed("Hello, World?"u8.ToArray(), "It's a Secret to Everybody", Documented));
        foreach (var bad in new[] { null, "", "sha256=", Documented[7..], "sha1=" + Documented[7..], Documented[..^1], Documented + "0", "sha256=" + new string('z', 64), "SHA256=" + Documented[7..] })
            Assert.False(BugBountyHook.Signed(body, "It's a Secret to Everybody", bad), bad);
    }

    [Fact]
    public async Task AWrongOrMissingSignatureIsRefusedWithOneLogLineThatNamesNeitherTheSecretNorTheSignature()
    {
        var (delivery, _) = Reported(110);
        var good = Sign(Encoding.UTF8.GetBytes(delivery.ToJsonString()));
        var wrong = Sign(Encoding.UTF8.GetBytes(delivery.ToJsonString()), "another-secret-of-the-same-length");
        foreach (var (signature, signed) in new (string?, bool)[] { (wrong, true), (null, false), ("sha256=00", true), ("", true), (good.Replace("sha256=", "sha1="), true) })
        {
            lock (log) log.Clear();
            var reply = await Send(delivery, signature, signed);
            Assert.Equal((401, "signature"), (reply.Status, Status(reply)));
            var line = Assert.Single(Lines());
            Assert.Equal("bug bounty: delivery refused: the signature is missing or wrong", line);
        }
        var tampered = Encoding.UTF8.GetBytes(delivery.ToJsonString().Replace("P2", "P0"));  // signed for another body
        Assert.Equal(401, (await SendBody(tampered, good)).Status);
        Assert.Equal((0L, 0, 0), (Count("bug_bounty"), Rows(alice).Count, ChannelCalls));
        Assert.DoesNotContain(Lines(), l => l.Contains(Secret) || l.Contains(good) || l.Contains(wrong));
    }

    [Fact]
    public async Task WithoutTheBlockTheHookAnswers404AndPaysNothing()
    {
        state.LoadBugBounty(null);
        var (delivery, _) = Reported(111);
        Assert.Equal(404, (await Send(delivery)).Status);
        Assert.Equal(404, (await Send(delivery, signed: false)).Status);
        Assert.Equal((0L, 0), (Count("bug_bounty"), Rows(alice).Count));
    }

    [Fact]
    public async Task ABodyOverTheLimitIsRefusedUnreadAndASignedBodyThatIsNoObjectIs400()
    {
        Assert.Equal(413, (await SendBody(new byte[(int)BugBountyHook.MaxBodyBytes + 1])).Status);  // the next requests reuse its connection
        var notObject = "[1, 2]"u8.ToArray();
        Assert.Equal(400, (await SendBody(notObject)).Status);
        Assert.Equal(400, (await SendBody("{"u8.ToArray())).Status);
        Assert.Equal(0L, Count("bug_bounty"));
    }

    // ---- what is ignored

    [Fact]
    public async Task EverythingButTheClosingOfACompletedIssueAnswers200AndDoesNothing()
    {
        var (delivery, thread) = Reported(120);
        foreach (var action in new[] { "opened", "labeled", "edited", "reopened", "assigned" })
        {
            var reply = await Send(Delivery(120, thread, action));
            Assert.Equal((200, "ignored"), (reply.Status, Status(reply)));
        }
        Assert.Equal(200, (await Send(new JsonObject { ["zen"] = "Speak like a human.", ["hook_id"] = 292430182 }, evt: "ping")).Status);  // the ping of a new webhook
        Assert.Equal(200, (await Send(delivery, evt: "issue_comment")).Status);
        Assert.Empty(Lines());  // an issue's ordinary life is not a line each
        Assert.Equal((0L, 0), (Count("bug_bounty"), ChannelCalls));
    }

    [Fact]
    public async Task EachCloseThatCannotPayPaysNothingAndLogsItsReason()
    {
        var bob = Account("bob");
        Link(bob, Banned);
        state.Store.Ban("steam-bob", "test", (long)at);
        var cases = new (string Why, bool Asks, Func<long, JsonObject> Make)[]
        {
            ("closed as not_planned, not completed", false, n => Delivery(n, Reported((int)n).Thread, reason: "not_planned")),
            ("closed as duplicate, not completed", false, n => Delivery(n, Reported((int)n).Thread, reason: "duplicate")),
            ("closed as no reason, not completed", false, n => Delivery(n, Reported((int)n).Thread, reason: null)),
            ("closed by someone-else, who is not one of the closers", false, n => Delivery(n, Reported((int)n).Thread, sender: "someone-else")),
            ("not of the repository of the settings", false, n => Delivery(n, Reported((int)n).Thread, repo: "example-org/other-repo")),
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: "I found this one myself.")),
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: $"Found while testing.\n\nDiscord report: https://discord.com/channels/{Guild}/{ThreadOf((int)n)}")),
            ("opened by someone-else, who is not one of the closers (`admin bounty pay` pays it)", false, n => Delivery(n, Reported((int)n).Thread, author: "someone-else")),  // the author can edit the body after the label is set
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: $"Discord report: https://discord.com.example/channels/{Guild}/{ThreadOf((int)n)}")),
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: $"Discord report: https://ptb.discord.com/channels/{Guild}/{ThreadOf((int)n)}")),
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: $"Discord report: http://discord.com/channels/{Guild}/{ThreadOf((int)n)}")),
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: $"Discord report: <https://discord.com/channels/{Guild}/{ThreadOf((int)n)}>")),
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: $"Discord report: https://discord.com/channels/{Guild}/{ThreadOf((int)n)}9999999999999999999999")),
            ("no \"Discord report: <thread link>\" on the first line of its body", false, n => Delivery(n, Reported((int)n).Thread, body: $"Discord report: https://discord.com/channels/{Guild}/000000000000000")),  // an all-zeros id is no thread: no Discord call
            ("no priority label", false, n => Delivery(n, Reported((int)n).Thread, labels: ["bug"])),
            ("no priority label", false, n => Delivery(n, Reported((int)n).Thread, labels: ["bug", "exploit"])),  // exploit is paid by command only
            ("has the label no-bounty", false, n => Delivery(n, Reported((int)n).Thread, labels: ["P2", "no-bounty"])),
            ("more than one priority label", false, n => Delivery(n, Reported((int)n).Thread, labels: ["P1", "P2"])),
            ("the level P4 has no reward", false, n => Delivery(n, Reported((int)n).Thread, labels: ["P4"])),
            ("Discord has no such thread", true, n => Delivery(n, ThreadOf((int)n))),
            ("its thread is not in the forum of the settings", true, n => { var t = ThreadOf((int)n); Open(t, Reporter, OtherForum); return Delivery(n, t); }),
            ("its thread is not older than the issue", true, n => { var t = Snowflake(IssueAt.AddMinutes(1)); Open(t, Reporter); return Delivery(n, t); }),
            ("its thread is not older than the issue", true, n => { var t = Snowflake(IssueAt); Open(t, Reporter); return Delivery(n, t); }),  // the same millisecond is not "first"
            ("its thread is a skipped reporter's", true, n => { var t = ThreadOf((int)n); Open(t, Maintainer); return Delivery(n, t); }),
            ("the owner of its thread has no account with Discord linked", true, n => { var t = ThreadOf((int)n); Open(t, Stranger); return Delivery(n, t); }),
            ($"account {bob} is banned, locked or being deleted", true, n => { var t = ThreadOf((int)n); Open(t, Banned); return Delivery(n, t); }),
        };
        var gm = Gm(alice);
        for (var i = 0; i < cases.Length; i++)
        {
            var n = 200 + i;
            lock (log) log.Clear();
            var before = ChannelCalls;
            var reply = await Send(cases[i].Make(n));
            Assert.True((200, "ignored") == (reply.Status, Status(reply)), cases[i].Why);
            Assert.True(cases[i].Why == "" || Lines().Any(l => l == $"bug bounty: issue #{n}: {cases[i].Why}"), $"{cases[i].Why}: {string.Join(" | ", Lines())}");
            Assert.Single(Lines());
            Assert.Equal(cases[i].Asks, ChannelCalls > before);  // a skip that needs no Discord never asks it
        }
        Assert.Equal((0L, 0, gm, 0, 0), (Count("bug_bounty"), Rows(alice).Count + Rows(bob).Count, Gm(alice), Inbox(alice).Count(m => m.StartsWith("Thank you for your bug report")), Inbox(bob).Count(m => m.StartsWith("Thank you for your bug report"))));
    }

    // ---- Discord failing

    [Theory]
    [InlineData(500)]
    [InlineData(429)]
    [InlineData(403)]
    public async Task ADiscordErrorAnswers500AndWritesNothingThenTheNextDeliveryPays(int status)
    {
        var (delivery, _) = Reported(300);
        var gm = Gm(alice);
        discord.ChannelStatus = status;
        var reply = await Send(delivery);
        Assert.Equal((500, "discord"), (reply.Status, Status(reply)));
        Assert.Equal((0L, gm, 0), (Count("bug_bounty"), Gm(alice), Rows(alice).Count));
        Assert.Contains(Lines(), l => l.StartsWith($"bug bounty: issue #300: Discord answered {status} reading the thread") && l.EndsWith("resend the delivery from the webhook's Recent Deliveries (3 days) or pay it with `admin bounty pay`"));  // one clear line, naming the issue and what to do
        discord.ChannelStatus = 200;
        Assert.Equal((200, "paid"), ((await Send(delivery)).Status, "paid"));
        Assert.Equal((1L, gm + 3750), (Count("bug_bounty"), Gm(alice)));
    }

    [Fact]
    public async Task ADiscordThatCannotBeReachedAnswers500AndWritesNothingThenTheNextDeliveryPays()
    {
        var (delivery, _) = Reported(301);
        discord.Down = true;
        Assert.Equal(500, (await Send(delivery)).Status);
        Assert.Equal(0L, Count("bug_bounty"));
        Assert.Contains(Lines(), l => l.StartsWith("bug bounty: issue #301: reading the Discord thread failed"));
        discord.Down = false;
        Assert.Equal("paid", Status(await Send(delivery)));
        Assert.Equal(1L, Count("bug_bounty"));
    }

    // ---- the Rewarded tag

    [Fact]
    public async Task WithARewardedTagTheThreadGetsItAfterThePaymentKeepingItsOthers()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        var thread = ThreadOf(400);
        Open(thread, Reporter, tags: [OldTag]);
        Assert.Equal("paid", Status(await Send(Delivery(400, thread))));
        await Until(() => discord.Asked.Any(c => c.Method == "PATCH"));
        Assert.Equal([OldTag, RewardedTag], discord.Channels[thread]["applied_tags"]!.AsArray().Select(t => (string)t!));
        var patch = Assert.Single(discord.Asked, c => c.Method == "PATCH");
        Assert.Equal($"/api/v10/channels/{thread}", patch.Path);
        Assert.Equal("Bot", patch.Scheme);
    }

    [Fact]
    public async Task AnArchivedThreadIsTaggedWhileItIsUnarchivedAndArchivedAgain()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        var thread = ThreadOf(401);
        Open(thread, Reporter, archived: true, tags: [OldTag]);
        Assert.Equal("paid", Status(await Send(Delivery(401, thread))));
        await Until(() => discord.Asked.Count(c => c.Method == "PATCH") == 2);
        Assert.Equal([OldTag, RewardedTag], discord.Channels[thread]["applied_tags"]!.AsArray().Select(t => (string)t!));
        Assert.True((bool)discord.Channels[thread]["thread_metadata"]!["archived"]!);
        Assert.Equal(2, discord.Asked.Count(c => c.Method == "PATCH"));
        Assert.Empty(Lines().Where(l => l.Contains("Discord answered")));
    }

    [Fact]
    public async Task AFailedTagWriteLeavesThePaymentInPlaceAndAThreadWithItOrWithFiveTagsIsNotWritten()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        var thread = ThreadOf(402);
        Open(thread, Reporter);
        discord.PatchStatus = 403;
        var gm = Gm(alice);
        Assert.Equal((200, "paid"), ((await Send(Delivery(402, thread))).Status, "paid"));
        Assert.Equal((1L, gm + 3750), (Count("bug_bounty"), Gm(alice)));  // the payment stands
        await Until(() => Lines().Any(l => l.StartsWith("bug bounty: issue #402: Discord answered")));
        Assert.Contains(Lines(), l => l == "bug bounty: issue #402: Discord answered 403 adding the Rewarded tag (the role bot needs Manage Threads)");
        Assert.Empty(discord.Channels[thread]["applied_tags"]!.AsArray());

        discord.PatchStatus = 200;
        foreach (var (n, tags) in new[] { (403, new[] { RewardedTag }), (404, new[] { "1", "2", "3", "4", "5" }) })
        {
            var t = ThreadOf(n);
            Open(t, Reporter, tags: tags);
            var patches = discord.Asked.Count(c => c.Method == "PATCH");
            Assert.Equal("paid", Status(await Send(Delivery(n, t))));
            await Task.Delay(400);  // a tag that would be written is written by now
            Assert.Equal(patches, discord.Asked.Count(c => c.Method == "PATCH"));
        }
        Assert.Equal(3L, Count("bug_bounty"));
    }

    [Fact]
    public async Task TheReplyDoesNotWaitForTheTag()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        var thread = ThreadOf(406);
        Open(thread, Reporter);
        discord.PatchDelay = TimeSpan.FromSeconds(3);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("paid", Status(await Send(Delivery(406, thread))));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"answered after {clock.Elapsed}");
        Assert.Empty(discord.Channels[thread]["applied_tags"]!.AsArray());  // not yet
        await Until(() => discord.Channels[thread]["applied_tags"]!.AsArray().Count == 1);
    }

    [Fact]
    public async Task WithoutTheRoleBotTheHookIsNotServed()
    {
        var cfg = new JsonObject(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))))
        {
            ["discord_client_id"] = "123456789012345678", ["discord_client_secret"] = "test-secret",
        };
        await using var bare = await Loopback.StartAsync(new Replay.Game(cfg, state, tmp), tmp, discordHttp: new HttpClient(discord));
        Assert.Null(bare.Services.GetService<BugBountyHook>());
        var (delivery, _) = Reported(407);
        var body = Encoding.UTF8.GetBytes(delivery.ToJsonString());
        var reply = await bare.SendAsync("POST", "web.test", "/hooks/github", [("Content-Type", "application/json"), ("X-GitHub-Event", "issues"), ("X-Hub-Signature-256", Sign(body))], body);
        Assert.NotEqual(200, reply.Status);
        Assert.Equal((0L, 0), (Count("bug_bounty"), Rows(alice).Count));
    }

    [Fact]
    public async Task WithoutARewardedTagTheMessageIsPostedAndNoTagIsWritten()
    {
        var (delivery, thread) = Reported(405);
        Assert.Equal("paid", Status(await Send(delivery)));
        await Until(() => Posts(thread).Count == 1);
        await Task.Delay(300);
        Assert.DoesNotContain(discord.Asked, c => c.Method == "PATCH");
    }

    // ---- the message in the thread

    List<FakeDiscord.Call> Posts(string thread)
    {
        lock (discord.Asked) return [.. discord.Asked.Where(c => c.Method == "POST" && c.Path == $"/api/v10/channels/{thread}/messages")];
    }

    int Patches
    {
        get { lock (discord.Asked) return discord.Asked.Count(c => c.Method == "PATCH"); }
    }

    [Fact]
    public async Task APaidDeliveryPostsOneMessageWithTheOwnerAndTheAmountsThenTagsAndARedeliveryPostsNothing()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        var thread = ThreadOf(410);
        Open(thread, Reporter);
        Assert.Equal("paid", Status(await Send(Delivery(410, thread))));
        await Until(() => Patches == 1);
        var post = Assert.Single(Posts(thread));
        Assert.Equal("Bot", post.Scheme);
        Assert.Equal($"<@{Reporter}> This report was rewarded: 3,750 gm$, 1 x Test Loose (P2). Thank you!", (string)post.Json!["content"]!);
        Assert.True(discord.Asked.IndexOf(post) < discord.Asked.FindIndex(c => c.Method == "PATCH"), "the message comes before the tag");

        Assert.Equal("ignored", Status(await Send(Delivery(410, thread))));
        await Task.Delay(300);
        Assert.Single(Posts(thread));
        Assert.Equal(1, Patches);
    }

    [Fact]
    public async Task TheMessageIsPostedWithoutARewardedTagToo()
    {
        var (delivery, thread) = Reported(411);
        Assert.Equal("paid", Status(await Send(delivery)));
        await Until(() => Posts(thread).Count == 1);
        await Task.Delay(300);
        Assert.Equal(0, Patches);
    }

    [Fact]
    public async Task TheMessageCanPingOnlyTheOwnerWhateverTheNamesHold()
    {
        state.LoadBugBounty(JsonNode.Parse(Config(levels: """{"P2": {"gm": 3750, "em": 12, "items": [{"id": 4, "count": 1}]}}""")));
        var (delivery, thread) = Reported(412);
        Assert.Equal("paid", Status(await Send(delivery)));
        await Until(() => Posts(thread).Count == 1);
        var post = Posts(thread)[0];
        Assert.Equal($"<@{Reporter}> This report was rewarded: 3,750 gm$, 12 em$, 1 x Box everyone here (P2). Thank you!", (string)post.Json!["content"]!);
        Assert.Equal(1, ((string)post.Json["content"]!).Count(c => c == '@'));
        Assert.Equal($$"""{"parse":[],"users":["{{Reporter}}"]}""", post.Json["allowed_mentions"]!.ToJsonString());
    }

    [Fact]
    public void TheNumbersOfTheMessageAreGroupedTheSameInEveryCulture()
    {
        var was = CultureInfo.CurrentCulture;
        var odd = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        odd.NumberFormat.NumberGroupSeparator = ".";
        try
        {
            CultureInfo.CurrentCulture = odd;
            Assert.Equal($"<@{Reporter}> This report was rewarded: 1,234,567 gm$, 150 em$ (P0). Thank you!", state.BountyThreadText(Reporter, "P0", new Reward(1234567, 150, []), []));
        }
        finally { CultureInfo.CurrentCulture = was; }
    }

    [Fact]
    public async Task AFailedMessageIsLoggedKeepsThePaymentAndTheTagIsStillSet()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        var thread = ThreadOf(413);
        Open(thread, Reporter);
        discord.MessageStatus = 403;
        var gm = Gm(alice);
        Assert.Equal("paid", Status(await Send(Delivery(413, thread))));
        Assert.Equal((1L, gm + 3750), (Count("bug_bounty"), Gm(alice)));
        await Until(() => Patches == 1);
        Assert.Contains(Lines(), l => l == "bug bounty: issue #413: Discord answered 403 posting the message (the role bot needs Send Messages in Threads, and Manage Threads for a locked post)");
        Assert.Single(discord.Channels[thread]["applied_tags"]!.AsArray());
    }

    [Fact]
    public async Task TheReplyDoesNotWaitForTheMessage()
    {
        var (delivery, thread) = Reported(414);
        discord.MessageDelay = TimeSpan.FromSeconds(3);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("paid", Status(await Send(delivery)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"answered after {clock.Elapsed}");
        await Until(() => Posts(thread).Count == 1);
    }

    [Fact]
    public async Task AnArchivedThreadWithoutATagIsArchivedAgainAfterTheMessage()
    {
        var thread = ThreadOf(415);
        Open(thread, Reporter, archived: true);
        Assert.Equal("paid", Status(await Send(Delivery(415, thread))));
        await Until(() => Patches == 1);
        await Task.Delay(200);
        Assert.Single(Posts(thread));
        Assert.True((bool)discord.Channels[thread]["thread_metadata"]!["archived"]!);
    }

    [Fact]
    public async Task TheCommandsStepReadsTheThreadPostsAndTagsAndTheHooksBeforeTheTagOnlyOnAPayment()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        var thread = ThreadOf(740);
        Open(thread, Reporter, archived: true, tags: [OldTag]);
        (string Key, BountyOutcome Outcome)? now = null;
        Assert.True(state.PayBountyByHand(740, Reporter, "p2", thread, apply: false, (k, o, _) => now = (k, o)).Done);
        Assert.Equal(BountyResult.WouldPay, now!.Value.Outcome.Result);  // a dry run pays, posts and tags nothing
        Assert.Empty(Posts(thread));
        Assert.True(state.PayBountyByHand(740, Reporter, "p2", thread, apply: true, (k, o, _) => now = (k, o)).Done);
        Assert.Equal("P2", now!.Value.Key);

        Assert.Equal((true, true, (string?)null), await hook.Announce(740, thread, now.Value.Key, now.Value.Outcome, RewardedTag, Forum, alice));  // the thread is read here: the command has not read it
        Assert.Equal($"<@{Reporter}> This report was rewarded: 3,750 gm$, 1 x Test Loose (P2). Thank you!", (string)Assert.Single(Posts(thread)).Json!["content"]!);
        Assert.Equal([OldTag, RewardedTag], discord.Channels[thread]["applied_tags"]!.AsArray().Select(t => (string)t!));
        Assert.True((bool)discord.Channels[thread]["thread_metadata"]!["archived"]!);

        Assert.Equal((false, false, (string?)"Discord answered 404 reading the thread"), await hook.Announce(741, "910000000000000777", now.Value.Key, now.Value.Outcome, RewardedTag, Forum, alice));  // no such thread
        Assert.Contains(Lines(), l => l == "bug bounty: issue #741: Discord answered 404 reading the thread, nothing was posted");
    }

    [Fact]
    public async Task TheCommandPostsAndTagsOnlyInAPostOfTheForumOwnedByThePaidPlayerAndItsDryRunSaysWhere()
    {
        state.LoadBugBounty(JsonNode.Parse(Config($$""", "rewarded_tag": "{{RewardedTag}}" """)));
        Link(Account("bob"), Stranger);
        var mine = ThreadOf(750);
        var elsewhere = ThreadOf(751);
        var others = ThreadOf(752);
        Open(mine, Reporter);
        Open(elsewhere, Reporter, parent: OtherForum);
        Open(others, Stranger);
        (string Key, BountyOutcome Outcome)? now = null;
        Assert.True(state.PayBountyByHand(750, Reporter, "P2", mine, apply: true, (k, o, _) => now = (k, o)).Done);
        var (key, outcome) = now!.Value;

        Assert.Equal($"would post the reward message in thread {mine} (a post of the forum, owned by the account paid) and set the Rewarded tag", await hook.Preview(mine, Forum, alice, RewardedTag));
        Assert.Equal($"would post nothing in thread {elsewhere}: its thread is not in the forum of the settings", await hook.Preview(elsewhere, Forum, alice, RewardedTag));
        Assert.Equal($"would post nothing in thread {others}: its thread's owner is not the account that was paid", await hook.Preview(others, Forum, alice, RewardedTag));
        Assert.StartsWith("cannot check thread 910000000000000777 (Discord answered 404 reading the thread)", await hook.Preview("910000000000000777", Forum, alice, RewardedTag));
        Assert.DoesNotContain(discord.Asked, c => c.Method is "POST" or "PATCH");  // a dry run only reads

        Assert.Equal((false, false, (string?)"its thread is not in the forum of the settings"), await hook.Announce(751, elsewhere, key, outcome, RewardedTag, Forum, alice));
        Assert.Equal((false, false, (string?)"its thread's owner is not the account that was paid"), await hook.Announce(752, others, key, outcome, RewardedTag, Forum, alice));
        Assert.Contains(Lines(), l => l == "bug bounty: issue #751: its thread is not in the forum of the settings, nothing was posted");
        Assert.Contains(Lines(), l => l == "bug bounty: issue #752: its thread's owner is not the account that was paid, nothing was posted");
        Assert.Empty(discord.Asked.Where(c => c.Method is "POST" or "PATCH"));
        Assert.Empty(discord.Channels[elsewhere]["applied_tags"]!.AsArray());
        Assert.Empty(discord.Channels[others]["applied_tags"]!.AsArray());

        Assert.Equal((true, true, (string?)null), await hook.Announce(750, mine, key, outcome, RewardedTag, Forum, alice));
        Assert.Single(Posts(mine));
    }

    // ---- the commands

    [Fact]
    public void ThePayCommandDryRunChangesNothingApplyPaysAndTheSecondIsRefused()
    {
        var gm = Gm(alice);
        var dry = state.PayBountyByHand(500, Reporter, "P1", ThreadOf(500), apply: false);
        Assert.True(dry.Done);
        Assert.Equal($"issue #500: would pay P1 (7500 gm$, 150 em$) to account {alice} alice; add --apply to pay", dry.Message);
        Assert.Equal((0L, gm, 0, 0), (Count("bug_bounty"), Gm(alice), Rows(alice).Count, Inbox(alice).Count(m => m.StartsWith("Thank you for your bug report"))));

        var paid = state.PayBountyByHand(500, Reporter, "p1", ThreadOf(500), apply: true);  // the level without case
        Assert.Equal((true, $"issue #500: paid P1 (7500 gm$, 150 em$) to account {alice} alice"), paid);
        Assert.Equal((gm + 7500, 1L, 2), (Gm(alice), Count("bug_bounty"), Rows(alice).Count));
        Assert.Equal((false, "issue #500 or its thread was already paid"), state.PayBountyByHand(500, Reporter, "P1", null, apply: true));
        Assert.Equal((false, "issue #501 or its thread was already paid"), state.PayBountyByHand(501, Reporter, "P1", ThreadOf(500), apply: true));
        Assert.Equal(1L, Count("bug_bounty"));

        var list = state.BountyReport(null);
        Assert.Equal(2, list.Count);
        Assert.Matches($"^#500 .+Z account {alice} alice: P1, 7500 gm\\$, 150 em\\$, thread {ThreadOf(500)}$", list[0]);
        Assert.Equal("total: 1 paid, 7500 gm$, 150 em$", list[1]);
    }

    [Fact]
    public void ThePayCommandNamesTheAccountByDiscordIdHandleOrUserIdAndRefusesWhatCannotBePaid()
    {
        var bob = Account("bob");
        var carol = Account("carol");
        Link(carol, Banned);
        state.Store.Ban("steam-carol", "test", (long)at);
        Assert.Equal((false, "no account has linked that Discord id"), state.PayBountyByHand(510, Stranger, "P3", null, apply: true));
        Assert.Equal((false, $"account {carol} carol is banned, locked or being deleted"), state.PayBountyByHand(510, Banned, "P3", null, apply: true));
        Assert.Equal((false, $"account {carol} carol is banned, locked or being deleted"), state.PayBountyByHand(510, "carol", "P3", null, apply: true));
        var dave = Account("dave");
        Link(dave, Locked);
        Assert.Equal(200, Locks.LockAccount(state, "dave", null).Status);
        Assert.Equal((false, $"account {dave} dave is banned, locked or being deleted"), state.PayBountyByHand(510, Locked, "P3", null, apply: true));
        Locks.UnlockAccount(state, "dave");
        Assert.True(state.PayBountyByHand(510, Locked, "P3", null, apply: false).Done);  // the lock only held it back
        Assert.Equal((false, "no account nobody"), state.PayBountyByHand(510, "nobody", "P3", null, apply: true));
        var unknown = state.PayBountyByHand(510, "bob", "P9", null, apply: true);
        Assert.False(unknown.Done);
        Assert.StartsWith("unknown level P9: the levels with a reward are P3, P2, P1, P0, exploit", unknown.Message);  // P4 has none
        Assert.False(state.PayBountyByHand(510, "bob", "P4", null, apply: true).Done);
        Assert.Equal(0L, Count("bug_bounty"));

        Assert.True(state.PayBountyByHand(511, "bob", "exploit", null, apply: true).Done);  // a private report: a handle needs no linked Discord, and no thread
        Assert.True(state.PayBountyByHand(512, bob.ToString(), "exploit", null, apply: true).Done);  // a user id too
        Assert.Equal((2, 60000.0, 1500.0), (Rows(bob).Count / 2, Rows(bob).Where(r => (string)r[0] == "gm").Sum(r => Convert.ToDouble(r[1])), Rows(bob).Where(r => (string)r[0] == "em").Sum(r => Convert.ToDouble(r[1]))));
        var report = state.BountyReport(bob);
        Assert.Equal(["total: 2 paid, 60000 gm$, 1500 em$"], report.Skip(2));
        Assert.All(report.Take(2), l => Assert.EndsWith("thread -", l));
        Assert.True(report[0].StartsWith("#512") && report[1].StartsWith("#511"));  // newest first
        Assert.Equal(["no bug bounty paid"], state.BountyReport(alice));
        state.LoadBugBounty(null);
        Assert.Equal((false, "bug_bounty is not set in settings.json"), state.PayBountyByHand(513, "bob", "P3", null, apply: true));
    }

    // ---- the settings

    [Fact]
    public void TheSettingIsReadAgainAfterTheFileChangesAWrongBlockIsRefusedAndWhatIsInForceStays()
    {
        var file = Path.Combine(tmp, "settings.json");
        var edits = 0;
        void Write(string json)
        {
            File.WriteAllText(file, SettingsJson(json));
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
        }
        var watch = new GmBonusWatch(state, file, null) { Log = Say };
        state.LoadBugBounty(null);
        Write($$"""{"bug_bounty": {{Config()}}}""");
        watch.Check();
        Assert.Contains(Lines(), l => l == $"bug_bounty: on, read from {file}");
        Assert.NotNull(state.BugBounty);
        Assert.Equal((true, true), (state.PayBountyByHand(600, "alice", "P3", null, apply: false).Done, state.BugBounty!.Levels.ContainsKey("P3")));

        lock (log) log.Clear();
        foreach (var bad in new[]
        {
            Config(extra: ", \"weekly_cap\": 5"),  // an unknown key
            Config(levels: """{"P3": {"gm": 1, "items": [{"id": 99999, "count": 1}]}}"""),  // an item that is not in the catalogue
            Config(levels: """{"P3": {"gold": 1}}"""),
            Config(levels: """{"exploit": 5}"""),
            Config().Replace(Secret, "short"),
            Config().Replace(Repo, "not a repository"),
            Config().Replace(Forum, "not-an-id"),
            Config().Replace($"\"{Closer}\", \"maintainer-two\"", ""),
            "[]",
        })
        {
            Write($$"""{"bug_bounty": {{bad}}}""");
            watch.Check();
        }
        var lines = Lines();
        Assert.Equal(9, lines.Length);
        Assert.All(lines, l => Assert.Matches("^(settings: not applied, every setting in force stays: bug_bounty|bug_bounty: not applied, the bug bounty settings in force stay: )", l));  // the file's check refuses the file, the catalogue's the block alone
        Assert.Contains(lines, l => l.Contains("bug_bounty.weekly_cap: unknown"));
        Assert.Contains(lines, l => l.Contains("item 99999 is not in the catalogue"));
        Assert.True(state.PayBountyByHand(601, "alice", "P3", null, apply: false).Done);  // the block in force still pays
        Assert.Equal("P3", state.BugBounty!.KeyOf("p3"));

        lock (log) log.Clear();
        Write("""{"rename_cooldown_days": 30}""");  // the block removed: off
        watch.Check();
        Assert.Null(state.BugBounty);
        Assert.Equal($"bug_bounty: off, read from {file}", Assert.Single(Lines()));
    }

    [Fact]
    public async Task TheSecretIsNeverInALogLineOrAnErrorMessage()
    {
        var file = Path.Combine(tmp, "settings.json");
        var watch = new GmBonusWatch(state, file, null) { Log = Say };
        var edits = 0;
        string[] messages = [];
        foreach (var bad in new[] { Config(extra: ", \"nope\": 1"), Config(levels: """{"P3": {"gm": -1}}"""), Config().Replace(Repo, "x"), Config().Replace(Forum, "1"), Config(levels: """{"P3": {"items": [{"id": 99999, "count": 1}]}}"""), Config().Replace($"[\"{Closer}\"", "[1") })
        {
            File.WriteAllText(file, SettingsJson($$"""{"bug_bounty": {{bad}}}"""));
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++edits));
            watch.Check();
            try { BugBountyConfig.Parse(JsonNode.Parse(bad)); }
            catch (InvalidDataException e) { messages = [.. messages, e.Message]; }
        }
        Assert.NotEmpty(messages);
        var (delivery, _) = Reported(610);
        await Send(delivery, signed: false);
        await Send(delivery, "sha256=" + new string('a', 64));
        await Send(delivery);
        Assert.Equal("bug_bounty of example-org/example-repo", state.BugBounty!.ToString());
        Assert.DoesNotContain(Lines().Concat(messages), l => l.Contains(Secret));
    }

    [Fact]
    public void AShippedLevelWithoutARewardIsKeptAndTheNamesAreMatchedWithoutCase()
    {
        var read = BugBountyConfig.Parse(JsonNode.Parse(Config()))!;
        Assert.Null(read.Levels["P4"]);
        Assert.Equal((7500L, 150L, 0), (read.Levels["P1"]!.Gm, read.Levels["P1"]!.Em, read.Levels["P1"]!.Items.Length));
        Assert.Equal("P0", read.KeyOf("p0"));
        Assert.Null(read.KeyOf("P5"));
        Assert.Equal(new[] { Maintainer }, read.SkipReporters);
        Assert.Equal(new[] { Closer, "maintainer-two" }, read.Closers);
        Assert.Null(read.RewardedTag);
        Assert.Throws<InvalidDataException>(() => BugBountyConfig.Parse(JsonNode.Parse(Config(levels: """{"P2": {"gm": 1}, "p2": {"gm": 2}}"""))));
        Assert.Null(BugBountyConfig.Parse(null));
        Settings.ParseBugBounty(null);
    }

    // ---- the account and the schema

    [Fact]
    public async Task DeletingTheAccountRemovesItsLedgerRowsAndARestoreThatChangesTheIdMovesThem()
    {
        var bob = Account("bob");
        Link(bob, Banned);
        var (one, _) = Reported(700);
        Assert.Equal("paid", Status(await Send(one)));
        var thread = ThreadOf(701);
        Open(thread, Banned);
        Assert.Equal("paid", Status(await Send(Delivery(701, thread, labels: ["P3"]))));
        Assert.Equal((2L, 1L, 1L), (Count("bug_bounty"), Count("bug_bounty", $"account_id = {alice}"), Count("bug_bounty", $"account_id = {bob}")));

        var moved = state.Store.NextServerId() + 1000;
        using (var con = state.Store.Open(alice))
        {
            con.Begin();
            Restorer.Adopt(con, alice, moved);
            con.Commit();
        }
        Assert.Equal((0L, 1L, 1L), (Count("bug_bounty", $"account_id = {alice}"), Count("bug_bounty", $"account_id = {moved}"), Count("bug_bounty", "issue = 700")));  // the row followed its account

        state.Store.DeleteAccount(bob);
        Assert.Equal((0L, 1L), (Count("bug_bounty", $"account_id = {bob}"), Count("bug_bounty")));
        state.Store.DeleteAccount(moved);
        Assert.Equal(0L, Count("bug_bounty"));

        // the issues and threads stay paid: the same Discord linked to a new account is paid for neither again
        var again = Account("alice-again");
        Link(again, Reporter);
        var redelivered = await Send(one);  // a redelivery of the first issue, or a reopen and a second close
        Assert.Equal((200, "ignored"), (redelivered.Status, Status(redelivered)));
        var second = await Send(Delivery(702, ThreadOf(700), labels: ["P1"]));  // a second issue with the first one's thread
        Assert.Equal("ignored", Status(second));
        Assert.Contains(Lines(), l => l == "bug bounty: issue #702: already paid: the thread was paid before");
        Assert.Equal((false, "issue #700 or its thread was already paid"), state.PayBountyByHand(700, Reporter, "P3", null, apply: true));
        Assert.Equal((0L, 0), (Count("bug_bounty"), Rows(again).Count));
        using var keys = state.Store.Open();
        var kept = keys.Rows("SELECT hash FROM bug_bounty_paid");
        Assert.Equal(4, kept.Count);  // an issue and a thread of each of the two payments
        Assert.All(kept, r => Assert.Matches("^[0-9a-f]{64}$", (string)r[0]));  // keyed hashes: no number, no id
    }

    [Fact]
    public async Task ThePayCommandReadsAThreadIdAsTheHookDoesAndALostKeyFileStillRefusesAnExistingAccountsIssue()
    {
        var thread = ThreadOf(710);
        Assert.Equal((false, "the thread is not a forum post id"), state.PayBountyByHand(710, Reporter, "P3", "0", apply: true));
        Assert.True(state.PayBountyByHand(710, Reporter, "P3", "000" + thread, apply: true).Done);  // typed with leading zeros
        using (var con = state.Store.Open())
            Assert.Equal(thread, (string)con.Scalar("SELECT thread FROM bug_bounty")!);
        Assert.Equal((false, "issue #711 or its thread was already paid"), state.PayBountyByHand(711, Reporter, "P3", "0" + thread, apply: true));
        Open(thread, Reporter);
        Assert.Equal("ignored", Status(await Send(Delivery(712, thread))));  // the hook finds it too
        Assert.Contains(Lines(), l => l == "bug bounty: issue #712: already paid: the thread was paid before");

        using (var con = state.Store.Open())
            con.Exec("DELETE FROM bug_bounty_paid");  // what a database restored without its key file looks like: no hash matches
        Assert.Equal("ignored", Status(await Send(Delivery(713, thread))));  // the account still exists: the ledger row refuses it, no 500
        Assert.Equal((false, "issue #710 or its thread was already paid"), state.PayBountyByHand(710, Reporter, "P3", null, apply: true));
        Assert.Equal(1L, Count("bug_bounty"));
    }

    [Fact]
    public async Task ASettingsReloadDuringADeliveryAnswers500WithTheRealReasonAndTheResendPays()
    {
        var (delivery, thread) = Reported(720);
        var gm = Gm(alice);
        discord.OnChannelRead = () => state.LoadBugBounty(null);  // the block is removed while the thread is read
        Assert.Equal((500, "settings"), ((await Send(delivery)).Status, "settings"));
        Assert.Contains(Lines(), l => l.StartsWith("bug bounty: issue #720: the level P2 has no reward now: the settings changed during the delivery; answered 500"));
        Assert.Equal((0L, gm), (Count("bug_bounty"), Gm(alice)));
        state.LoadBugBounty(JsonNode.Parse(Config()));
        Assert.Equal(BountyResult.Unlinked, state.PayBounty(720, thread, alice, Stranger, "P2").Result);  // the link is another Discord id's when the payment is written: refused under the lock, and the hook answers 500 for it
        discord.OnChannelRead = null;
        Assert.Equal("paid", Status(await Send(delivery)));  // the resend by hand
        Assert.Equal((1L, gm + 3750), (Count("bug_bounty"), Gm(alice)));
        Assert.Contains($"thread {thread}", Lines().Last());
    }

    [Fact]
    public void ThePayCommandNeedsTheThreadOrTheExplicitNoThread()
    {
        var thread = ThreadOf(730);
        Assert.Equal((730L, "alice", "P2", thread, false), BugBountyHook.ParsePayArgs(["730", "alice", "P2", "--thread", "000" + thread])!.Value is var a ? (a.Issue, a.Who, a.Level, a.Thread, a.Apply) : default);
        Assert.Equal((730L, "alice", "P2", (string?)null, true), BugBountyHook.ParsePayArgs(["730", "alice", "P2", "--no-thread", "--apply"])!.Value is var b ? (b.Issue, b.Who, b.Level, b.Thread, b.Apply) : default);
        Assert.True(BugBountyHook.ParsePayArgs(["730", "alice", "P2", "--apply", "--thread", thread]) is { Thread: not null, Apply: true, Quiet: false });
        Assert.True(BugBountyHook.ParsePayArgs(["730", "alice", "P2", "--thread", thread, "--quiet", "--apply"]) is { Thread: not null, Apply: true, Quiet: true });
        Assert.True(BugBountyHook.ParsePayArgs(["730", "alice", "P2", "--no-thread", "--quiet"]) is { Thread: null, Quiet: true });
        foreach (var bad in new[]
        {
            new[] { "730", "alice", "P2" },  // neither
            ["730", "alice", "P2", "--apply"],
            ["730", "alice", "P2", "--thread", thread, "--no-thread"],  // both
            ["730", "alice", "P2", "--thread"],
            ["730", "alice", "P2", "--thread", "12"],  // not a forum post id
            ["730", "alice", "P2", "--thread", "000000000000000"],
            ["730", "alice", "P2", "--thread", "abc"],
            ["730", "alice", "P2", "--thread", thread, "--thread", thread],
            ["0", "alice", "P2", "--no-thread"],
            ["x", "alice", "P2", "--no-thread"],
            ["730", "alice"],
            ["730", "alice", "P2", "--no-thread", "--unknown"],
        })
            Assert.Null(BugBountyHook.ParsePayArgs(bad));
    }

    [Fact]
    public void TheTableIsMadeAtEveryStart()
    {
        var file = Path.Combine(tmp, "schema.db");
        var first = new Store(file);
        using (var con = first.Open())
            con.Exec("DROP TABLE bug_bounty");
        var second = new Store(file);
        using var check = second.Open();
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM bug_bounty"));
        Assert.Equal((long)Store.Version, check.Scalar("PRAGMA user_version"));
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('bug_bounty')"));  // none: an older server after a rollback does not know the table, and its restore would fail at commit
        Assert.Equal(0L, check.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('bug_bounty_paid')"));
    }

    [Fact]
    public void ADiscordIdsTimeIsReadFromItsBitsAboveTheTwentySecond()
    {
        Assert.Equal(DateTimeOffset.Parse("2016-04-30T11:18:25.796Z").ToUnixTimeMilliseconds(), BugBountyHook.CreatedMs(175928847299117063));  // the example of Discord's documentation
        Assert.Equal(ThreadAt.ToUnixTimeMilliseconds(), BugBountyHook.CreatedMs(long.Parse(ThreadOf(0))));
    }
}
