using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Resurgence.Server;
using SkiaSharp;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The trophy feed (#2053): trophy shots queued at upload, judged and posted to a fake webhook. The players, kills and pictures are invented.</summary>
[Collection("CardDraws")]  // its posts draw cards through HarvestCardPainter's process-wide turns, which ShareCardTests takes and limits
public class TrophyFeedTests : SeasonTestBase
{
    const string Hook = "https://hooks.test/api/webhooks/1/secret";
    static readonly long Now = Second + 100 * 86400;
    long clock = Now;
    readonly Webhook hook = new();

    /// <summary>The fake Discord: records each request and answers with the next scripted reply (default 200 with a message id).</summary>
    sealed class Webhook : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, byte[] Body)> Sent = [];
        public readonly Queue<Func<HttpResponseMessage>> Replies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.Method, request.RequestUri!.ToString(), request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken)));
            // an edit that mentions a user is answered as Discord does for a member it knows: the user is in `mentions`
            var mention = request.Method == HttpMethod.Patch && JsonNode.Parse(Sent[^1].Body)!["allowed_mentions"]?["users"]?[0] is { } u ? $$""", "mentions": [{"id": "{{(string)u!}}"}]""" : "";
            return Replies.Count > 0 ? Replies.Dequeue()() : request.Method == HttpMethod.Delete ? new(HttpStatusCode.NoContent) : Json(HttpStatusCode.OK, $$"""{"id": "m{{Sent.Count}}"{{mention}}}""");
        }
    }

    static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static byte[] Picture()
    {
        using var bitmap = new SKBitmap(1600, 900);
        bitmap.Erase(new SKColor(200, 200, 200));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }

    void Feed(int delay = 15, int top = 100, bool rare = true)
    {
        state.TrophyLoopOff = true;  // the loop of this test's own server would otherwise post on its 5 s real-time tick, on this clock: a load that stretches a test past 5 s made it a second poster
        state.Clock = () => clock;
        state.TrophyFeed = new(Hook, delay, top, rare);
        state.TrophyHttp = new HttpClient(hook);
    }

    /// <summary>An account with a kill of the species (score, coat), at the current season's time.</summary>
    void Hunter(long id, long kill, long species, string score, long coat = 0, long? at = null, string? handle = null)
    {
        using (var known = state.Store.Open())
            if (known.Scalar("SELECT 1 FROM accounts WHERE id = ?", id) is null) state.CreateAccount(id, handle ?? $"hunter{id}");
        Harvest(id, kill, species, score, at ?? Now - 3600);
        using var con = state.Store.Open(id);
        con.Exec("UPDATE harvests SET body = json_set(body, '$.texture_id', ?) WHERE account_id = $a AND kill_id = ?", coat, kill);
    }

    /// <summary>A trophy shot (type 2) of the kill `kill`, uploaded as the game does: the row first, then the file through UploadReply. `by` is the account that uploads (another member than the owner for a harvest linked to the shooter).</summary>
    long Shot(long owner, long kill, int type = 2, bool restored = false, long? by = null, bool individual = true)
    {
        long id;
        using (var con = state.Store.Open(owner))
            id = con.Insert("INSERT INTO photos (account_id, hash, photo_type, individual, kill_id, taker, ts, saved) VALUES ($a, 1, ?, ?, ?, ?, ?, ?)", type, individual ? kill : null, kill, by, (double)clock,
                            restored ? """{"animal": "Test Deer", "label": "1"}""" : null);
        Assert.Equal(200, state.UploadReply(by ?? owner, $"uploadType=resumable&upload_id={id}", Picture()).Status);
        return id;
    }

    List<object[]> Posts()
    {
        using var con = state.Store.Open();
        return con.Rows("SELECT account_id, individual, photo_id, state, tries, message_id FROM trophy_posts ORDER BY account_id, photo_id");
    }

    long lastSpawnShot = 100;  // the game's photo ids are never handed out twice, also after a delete

    /// <summary>A trophy shot of account 20 as a heartbeat makes it: the animal's `individual` and its latest spawn (event 7), no kill id; then the upload.</summary>
    long Snap(long individual)
    {
        long id;
        using (var all = state.Store.Open())
            id = lastSpawnShot = Math.Max(lastSpawnShot, all.Scalar("SELECT MAX(id) FROM main.photos") as long? ?? 0) + 1;
        using (var con = state.Store.Open(20))
            con.Exec("INSERT INTO photos (id, account_id, hash, photo_type, individual, spawn, ts) VALUES (?1, $a, 1, 2, ?2, (SELECT MAX(id) FROM events WHERE account_id = $a AND event = 7 AND individual = ?2), ?3)",
                     id, individual, (double)clock);
        Assert.Equal(200, state.UploadReply(20, $"uploadType=resumable&upload_id={id}", Picture()).Status);
        return id;
    }

    /// <summary>A rare coat's kill `kill` of the animal the game numbers `individual` (spawned, event 7, then harvested, event 3, both received now), and a trophy shot of it.</summary>
    long Trophy(long kill, long individual, string score = "50.0000", bool spawned = true)
    {
        Hunter(20, kill, Deer, score, coat: 2);
        using (var con = state.Store.Open(20))
        {
            var harvest = $$"""{"event": 3, "individual": {{individual}}, "extended_species": {{Deer}}, "of": {{kill}}}""";
            if (spawned) con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 7, ?, ?)", $$"""{"event": 7, "individual": {{individual}}}""", (double)clock);
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 3, ?, ?)", harvest, (double)clock);
            con.Exec("UPDATE kills SET individual = ?, harvest = ? WHERE account_id = $a AND kill_id = ?", individual, harvest, kill);
        }
        return Snap(individual);
    }

    List<string> Deleted() => [.. hook.Sent.Where(s => s.Method == HttpMethod.Delete).Select(s => s.Url)];

    int PostCount() => hook.Sent.Count(s => s.Method == HttpMethod.Post);

    // cut off between Discord's answer and the row that says so, the next start would post the shot a second time
    [Fact]
    public async Task TheStopWaitsForThePostUnderWay()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        clock += 16 * 60;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var answer = new ManualResetEventSlim();
        hook.Replies.Enqueue(() =>
        {
            asked.SetResult();
            answer.Wait(TimeSpan.FromSeconds(90));
            return Json(HttpStatusCode.OK, """{"id": "m1"}""");
        });
        server.Service<Loops>().Wait = TimeSpan.FromMinutes(1);  // the limit is not this test's: the post is held while the stop runs
        state.TrophyLoopOff = false;  // the server's own loop posts at its next tick
        try
        {
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            var host = server.Service<IHost>();
            var stop = Task.Run(() => host.StopAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);  // the live server's stop; the test server's own waits longer
            Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)));  // held by the post
            answer.Set();
            await stop;
        }
        finally
        {
            answer.Set();
        }
        Assert.Equal("posted", StateOf(Assert.Single(Posts())));
    }

    [Theory]
    [InlineData("posted")]
    [InlineData("deleting")]
    [InlineData("deleted")]
    public async Task ALaterAnimalWithTheSameNumberIsPostedBesideTheFirstOne(string first)
    {
        Feed();
        var old = Trophy(1, 5);
        await Drain();
        if (first != "posted") Assert.True(state.DeletePhoto(20, old));
        if (first == "deleted") await Drain();
        Assert.Equal([first], Posts().Select(StateOf));
        var later = Trophy(2, 5);
        Assert.Equal([first, "waiting"], Posts().Select(StateOf));
        Assert.Equal(first == "deleted" ? DBNull.Value : "m1", Posts()[0][5]);  // the first post keeps its message id
        await Drain();
        var rows = Posts();
        Assert.Equal([first == "posted" ? "posted" : "deleted", "posted"], rows.Select(StateOf));
        Assert.Equal(later, (long)rows[1][2]);
        Assert.Equal(first == "posted" ? "m2" : "m3", rows[1][5]);
        Assert.Equal(first == "posted" ? [] : [Hook + "/messages/m1"], Deleted());
        Snap(5);  // a newer shot of a posted animal
        await Drain();
        Assert.Equal(2, PostCount());
        Assert.Equal(2, Posts().Count);
    }

    [Fact]
    public async Task DeletingOneOfTwoAnimalsOfANumberDeletesItsMessageOnly()
    {
        Feed();
        var one = Trophy(1, 5);
        await Drain();
        var two = Trophy(2, 5);
        await Drain();
        Assert.True(state.DeletePhoto(20, one));
        await Drain();
        Assert.Equal([Hook + "/messages/m1"], Deleted());
        Assert.True(state.DeletePhoto(20, two));
        await Drain();
        Assert.Equal([Hook + "/messages/m1", Hook + "/messages/m2"], Deleted());
    }

    [Fact]
    public async Task ASecondAnimalWithoutASpawnOfItsOwnIsPostedWithItsOwnKill()
    {
        Feed();
        Trophy(1, 5);
        await Drain();
        Trophy(2, 5, score: "60.0000", spawned: false);  // the first animal's spawn matches both kills
        await Drain();
        var last = Parts(hook.Sent.Last(s => s.Method == HttpMethod.Post).Body).Json;
        Assert.Contains("score 60.0000", (string)last["content"]!);
        Assert.Equal(2, PostCount());
    }

    List<string> PostTexts() => [.. hook.Sent.Where(s => s.Method == HttpMethod.Post).Select(s => (string)Parts(s.Body).Json["content"]!)];

    /// <summary>A row of account 20's `trophy_posts` as an earlier server left it.</summary>
    void Row(long key, long photo, string status, string? message = null)
    {
        using var con = state.Store.Open();
        con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state, message_id, webhook_id) VALUES (20, ?, ?, 0, ?, ?, '1')", key, photo, status, message);
    }

    List<(long, string, string?)> Keys() => [.. Posts().Select(r => ((long)r[1], StateOf(r), r[5] as string))];

    [Fact]
    public async Task TwoWaitingShotsOfTwoAnimalsWithOneNumberAndSpawnMakeOnePostEach()
    {
        Feed();
        Trophy(1, 5);
        clock += 60;
        Trophy(2, 5, score: "60.0000", spawned: false);  // the first animal's spawn matches both kills
        var gallery = state.PublicGallery(20, 1, "https://web.test", 20)["rows"]!.AsArray();
        Assert.Equal([2L, 1L], gallery.Select(r => (long)r!["kill"]!));
        Assert.All(gallery, r => Assert.Equal((string)r!["url"]!, (string?)state.PublicSheet(20, (long)r["kill"]!, 20, "https://web.test")!["photo"]));
        await Drain();
        var texts = PostTexts();
        Assert.Equal(2, texts.Count);
        Assert.Single(texts, t => t.Contains("score 50.0000"));
        Assert.Single(texts, t => t.Contains("score 60.0000"));
    }

    [Fact]
    public async Task AShotStoredBeforeItsKillIsStillThatKillsShot()
    {
        Feed();
        Trophy(1, 5);
        clock -= 5;
        var early = Snap(5);
        var row = Assert.Single(Posts());
        Assert.Equal((-1L, early), ((long)row[1], (long)row[2]));
        await Drain();
        Assert.Contains("score 50.0000", Assert.Single(PostTexts()));
    }

    [Theory]
    [InlineData(-2)]  // keyed by the newer kill by an earlier start
    [InlineData(5)]  // still keyed by the game's number
    public async Task AfterTheStartAnOldPostedRowDoesNotBlockTheShotOfTheNewerAnimal(long key)
    {
        Feed();
        state.TrophyFeed = null;  // the row below is an earlier server's
        var first = Trophy(1, 5);
        clock += 60;
        Trophy(2, 5, score: "60.0000", spawned: false);
        Row(key, first, "posted", "old");
        _ = new Store(Db);  // a start
        Assert.Equal([(-1L, "posted", "old")], Keys());
        Feed();
        Snap(5);  // of the newer animal
        await Drain();
        Assert.Contains("score 60.0000", Assert.Single(PostTexts()));
        var keys = Keys();
        _ = new Store(Db);
        Assert.Equal(keys, Keys());
        Assert.Equal([-1L, -2L], keys.Select(k => k.Item1));
    }

    [Theory]
    [InlineData("posted", "waiting")]
    [InlineData("waiting", "posted")]
    [InlineData("deleted", "failed")]
    public async Task TheStartLeavesOneRowOfAKillThatHadTwoAndPostsNothingAgain(string keyed, string numbered)
    {
        Feed();
        state.TrophyFeed = null;
        var shot = Trophy(1, 5);
        Row(-1, shot, keyed, keyed == "posted" ? "old" : null);
        Row(5, shot, numbered, numbered == "posted" ? "old" : null);  // an older server's after a rollback
        _ = new Store(Db);
        var kept = keyed == "deleted" ? (-1L, "deleted", null) : (-1L, "posted", (string?)"old");
        Assert.Equal([kept], Keys());
        Feed();
        await Drain();
        Assert.Equal(0, PostCount());
    }

    [Fact]
    public void OfTwoWaitingRowsOfOneKillTheStartKeepsTheNewerShots()
    {
        Feed();
        state.TrophyFeed = null;
        var older = Trophy(1, 5);
        clock += 60;
        var newer = Snap(5);
        Row(-1, older, "waiting");
        Row(5, newer, "waiting");  // an older server's after a rollback
        _ = new Store(Db);
        var row = Assert.Single(Posts());
        Assert.Equal((-1L, newer), ((long)row[1], (long)row[2]));
    }

    [Fact]
    public void OfTwoWaitingRowsOfOneKillTheStartKeepsTheOneWhosePictureExists()
    {
        Feed();
        state.TrophyFeed = null;
        var kept = Trophy(1, 5);
        clock += 60;
        var gone = Snap(5);
        Row(-1, gone, "waiting");  // the newer shot, but its picture was deleted
        Row(5, kept, "waiting");
        using (var con = state.Store.Open(20))
            con.Exec("DELETE FROM photos WHERE account_id = $a AND id = ?", gone);
        _ = new Store(Db);
        var row = Assert.Single(Posts());
        Assert.Equal((-1L, kept), ((long)row[1], (long)row[2]));
    }

    [Fact]
    public void TheNewestKillGoesByTheHarvestsTimeNotByItsId()
    {
        Feed();
        state.TrophyFeed = null;
        Trophy(1, 5);
        Trophy(2, 5, spawned: false);
        using (var con = state.Store.Open(20))  // as `admin mp-harvests` leaves a moved kill: the higher id, the older time
            con.Exec("UPDATE events SET ts = ? WHERE account_id = $a AND event = 3 AND json_extract(body, '$.of') = 2", (double)(clock - 60));
        clock -= 600;
        Snap(5);  // before both harvests: the older one, by time
        Assert.Equal([1L, 1L, 2L], state.PublicGallery(20, 1, "https://web.test", 20)["rows"]!.AsArray().Select(r => (long)r!["kill"]!));  // newest shot first
    }

    [Fact]
    public void ASecondRowWithAMessageMovesToASpareNumberNoAnimalHasAndStaysThere()
    {
        Feed();
        state.TrophyFeed = null;
        var one = Trophy(1, 5);
        clock += 60;
        Trophy(2, 5, spawned: false);
        Row(-1, one, "posted", "a");
        Row(-2, one, "posted", "b");  // the first animal's shot under the second's key
        _ = new Store(Db);
        Assert.Equal([1L << 40, -1L], Posts().Select(r => (long)r[1]).Order().Reverse());
        var keys = Keys();
        _ = new Store(Db);
        Assert.Equal(keys, Keys());
    }

    [Fact]
    public void AHarvestWithoutATimeCountsAsNotNewerThanAShot()
    {
        Feed();
        state.TrophyFeed = null;
        Trophy(1, 5);
        clock += 60;
        Snap(5);  // between the two harvests
        clock += 60;
        Trophy(2, 5, spawned: false);
        IEnumerable<long> Kills() => state.PublicGallery(20, 1, "https://web.test", 20)["rows"]!.AsArray().Select(r => (long)r!["kill"]!);  // newest shot first
        void Untimed(long kill)
        {
            using var con = state.Store.Open(20);
            con.Exec("UPDATE events SET ts = NULL WHERE account_id = $a AND event = 3 AND json_extract(body, '$.of') = ?", kill);
        }
        Untimed(1);
        Assert.Equal([2L, 1L, 1L], Kills());
        Untimed(2);  // both from before events had a time: the newest
        Assert.Equal([2L, 2L, 2L], Kills());
    }

    [Fact]
    public void TheStartMovesARowOutOfAnothersWayBeforeItTakesTheKey()
    {
        Feed();
        state.TrophyFeed = null;
        var one = Trophy(1, 5);
        clock += 60;
        var two = Trophy(2, 5, spawned: false);
        clock += 60;
        Trophy(3, 5, spawned: false);
        Row(-2, one, "posted", "a");  // each keyed by the animal after its own
        Row(-3, two, "posted", "b");
        _ = new Store(Db);
        Assert.Equal([(-1L, "posted", "a"), (-2L, "posted", "b")], Keys());
    }

    [Fact]
    public async Task ANewerShotOfAWaitingAnimalReplacesIt()
    {
        Feed();
        Trophy(1, 5);
        clock += 600;
        var newer = Snap(5);
        var row = Assert.Single(Posts());
        Assert.Equal(("waiting", newer), (StateOf(row), (long)row[2]));
        await Drain();
        Assert.Equal(1, PostCount());
    }

    [Fact]
    public async Task TheStartKeysTheRowsOfAnEarlierServerByTheirKillsAndPostsNothingTwice()
    {
        Feed();
        state.TrophyFeed = null;  // nothing queued: the rows below are an earlier server's, keyed by the game's number
        var states = new[] { "waiting", "posted", "skipped", "deleting", "deleted" };
        var shots = Enumerable.Range(0, 5).Select(i => Trophy(i + 1, 11 + i)).ToList();
        Hunter(20, 6, Deer, "10.0000");
        var credited = Shot(20, 6);  // another member took it: the shot has its kill's id and no spawn
        using (var con = state.Store.Open())
        {
            for (var i = 0; i < 5; i++)
                con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state, message_id, webhook_id) VALUES (20, ?, ?, 0, ?, ?, '1')",
                         11 + i, shots[i], states[i], states[i] is "posted" or "deleting" ? $"old{i}" : null);
        }
        using (var con = state.Store.Open(20))
            con.Exec("DELETE FROM photos WHERE account_id = $a AND id IN (?, ?)", shots[3], shots[4]);  // the pictures of the last two were deleted
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state) VALUES (20, 106, ?, 0, 'skipped')", credited);
        _ = new Store(Db);  // a start
        var rows = Posts();
        Assert.Equal([-1L, -2L, -3L, 14L, 15L, -6L], rows.Select(r => (long)r[1]));
        Assert.Equal([.. states, "skipped"], rows.Select(StateOf));
        Assert.Equal([DBNull.Value, "old1", DBNull.Value, "old3", DBNull.Value, DBNull.Value], rows.Select(r => r[5]));
        Feed();
        await Drain();
        Assert.Equal(1, PostCount());  // the waiting one
        Assert.Equal([Hook + "/messages/old3"], Deleted());
        Snap(11);
        Snap(12);
        await Drain();
        Assert.Equal(1, PostCount());
        Assert.Equal(6, Posts().Count);
        // after a rollback the older server adds a row by the number for a kill that already has one: the next start leaves it
        var again = Snap(12);
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state, message_id) VALUES (20, 12, ?, 0, 'posted', 'back')", again);
        _ = new Store(Db);
        Assert.Equal([(-2L, "old1"), (12L, "back")], Posts().Where(r => (long)r[1] is -2 or 12).Select(r => ((long)r[1], (string)r[5])));
    }

    [Fact]
    public async Task WithoutADelayAShotIsPostedAtTheNextTick()
    {
        var parsed = Settings.ParseTrophyFeed(JsonNode.Parse($$"""{"webhook": "{{Hook}}"}"""))!;
        Feed(delay: (int)parsed["delay_minutes"]!);
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        Assert.True(await state.PostTrophiesAsync());
        Assert.Equal(1, PostCount());
    }

    static string StateOf(object[] row) => (string)row[3];

    [Fact]
    public async Task APostAlreadySentIsRemovedWhenItsHuntIsShadowed()
    {
        Feed();
        Trophy(1, 5);
        await Drain();
        Assert.Equal("posted", StateOf(Posts().Single()));
        using (var con = state.Store.Open(20))
        {
            con.Exec("INSERT INTO expeditions (account_id, id, start_ts, shadowed) VALUES ($a, 77, ?, 1)", (double)clock);
            con.Exec("UPDATE harvests SET body = json_set(body, '$.expedition_id', 77) WHERE account_id = $a");
        }
        state.Store.Filter(true);
        await Drain();
        Assert.Equal("deleted", StateOf(Posts().Single()));
        Assert.Equal([Hook + "/messages/m1"], Deleted());
    }

    [Theory]
    [InlineData(0, "posted", 1)]
    [InlineData(1, "skipped", 0)]
    public async Task AHeldHuntsTrophyPostWaitsForTheDecision(long decided, string outcome, int posts)
    {
        Feed();
        Trophy(1, 5);
        using (var con = state.Store.Open(20))
        {
            con.Exec("INSERT INTO expeditions (account_id, id, start_ts, shadowed) VALUES ($a, 77, ?, 2)", (double)clock);
            con.Exec("UPDATE harvests SET body = json_set(body, '$.expedition_id', 77) WHERE account_id = $a");
        }
        state.Store.Filter(true);
        await Drain();
        Assert.Equal(("waiting", 0), (StateOf(Posts().Single()), PostCount()));
        using (var con = state.Store.Open(20))
            con.Exec("UPDATE expeditions SET shadowed = ? WHERE account_id = $a AND id = 77", decided);
        state.Store.Filter(true);
        await Drain();
        Assert.Equal((outcome, posts), (StateOf(Posts().Single()), PostCount()));
    }

    async Task Drain()
    {
        clock += 15 * 60 + 1;
        while (await state.PostTrophiesAsync()) { }
    }

    /// <summary>The parts of the one post sent: its JSON and its picture.</summary>
    static (JsonNode Json, byte[] Picture) Parts(byte[] body)
    {
        var raw = Encoding.Latin1.GetString(body);  // one char a byte: its indexes are the bytes'
        var start = raw.IndexOf("name=payload_json", StringComparison.Ordinal);
        start = raw.IndexOf("\r\n\r\n", start, StringComparison.Ordinal) + 4;
        var json = JsonNode.Parse(Encoding.UTF8.GetString(body, start, raw.IndexOf("\r\n--", start, StringComparison.Ordinal) - start))!;
        var file = raw.IndexOf("\r\n\r\n", raw.IndexOf("name=\"files[0]\"", StringComparison.Ordinal), StringComparison.Ordinal) + 4;
        return (json, body[file..raw.LastIndexOf("\r\n--", StringComparison.Ordinal)]);
    }

    JsonNode Only() => Parts(Assert.Single(hook.Sent, s => s.Method == HttpMethod.Post).Body).Json;

    [Fact]
    public async Task ATrophyShotIsQueuedAtUploadAndPostedOnceAfterTheDelayAndOtherPicturesNeverQueue()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1, type: 1);  // a camera photo
        Shot(20, 1, type: 9);  // the game's own picture
        Shot(20, 1, restored: true);  // unpacked by a restore
        Shot(20, 1, individual: false);  // not a shot of a hunt's animal
        Snap(99);  // an animal with no spawn and no kill: not queued, but counted
        Assert.Equal(1, state.TrophySkips["no kill"]);
        Assert.Empty(Posts());
        var shot = Shot(20, 1);
        Assert.Equal("waiting", StateOf(Assert.Single(Posts())));
        Assert.False(await state.PostTrophiesAsync());  // not due yet
        Assert.Empty(hook.Sent);
        await Drain();
        var post = Assert.Single(Posts());
        Assert.Equal(("posted", shot, "m1"), (StateOf(post), (long)post[2], (string)post[5]!));
        var sent = Assert.Single(hook.Sent);
        Assert.StartsWith(Hook + "?wait=true", sent.Url);
        Assert.Equal(0, hook.Sent.Count(s => s.Method == HttpMethod.Post) - 1);
        await Drain();
        Assert.Single(hook.Sent);  // posted: no second post
    }

    [Fact]
    public async Task ThreeShotsOfOneAnimalGiveOnePostOfTheNewest()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        clock += 600;
        Shot(20, 1);
        clock += 600;
        var last = Shot(20, 1);
        clock += 15 * 60 - 100;  // 15 minutes after the first shot's upload, 5 after the last: nothing is due
        Assert.False(await state.PostTrophiesAsync());
        await Drain();
        Assert.Equal(last, (long)Assert.Single(Posts())[2]);
        Assert.Single(hook.Sent);
        var (json, picture) = Parts(hook.Sent[0].Body);
        Assert.Equal("trophy.jpg", (string)json["attachments"]![0]!["filename"]!);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, picture[..2]);
    }

    [Fact]
    public async Task ThePostedPictureIsTheOneTheShareLinkDrawsForTheOwnerAndTheLanguage()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        await Drain();
        var picture = Parts(Assert.Single(hook.Sent).Body).Picture;
        using var con = state.Store.Open(20);
        var file = (string)con.Scalar("SELECT file FROM photos WHERE account_id = $a AND id = ?", shot)!;
        var link = state.PublicGallery(20, 1, "https://web.test", 20)["rows"]!.AsArray().Single(r => (long)r!["id"]! == shot)!["cardShare"]!.ToString();
        var reply = await state.CardPictureAsync(20, Path.GetFileName(link));
        Assert.Equal(200, reply.Status);
        Assert.Equal(reply.Body, picture);
        Assert.NotEqual(state.Photos.Read(20, file), picture);  // the card is on it
    }

    [Fact]
    public async Task ThePostedCardNamesTheShotsPlaceWhenTheOwnersCardAsks()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        using (var con = state.Store.Open(20))
            con.Exec("UPDATE kills SET harvest = json_set(harvest, '$.player_x', 1238, '$.player_z', 5678) WHERE account_id = $a AND kill_id = 1");
        Assert.EndsWith("(1238, 5678)", (string)state.PublicSheet(20, 1)!["shotLocation"]!);
        var card = HarvestCardSettings.Default with { Fields = ["reserve"] };
        state.Store.SetHarvestCard(20, card with { ReservePosition = true });
        var shot = Shot(20, 1);
        await Drain();
        var picture = Parts(Assert.Single(hook.Sent).Body).Picture;

        async Task<byte[]> Shared()
        {
            var link = state.PublicGallery(20, 1, "https://web.test", 20)["rows"]!.AsArray().Single(r => (long)r!["id"]! == shot)!["cardShare"]!.ToString();
            return (await state.CardPictureAsync(20, Path.GetFileName(link))).Body!;
        }
        Assert.Equal(await Shared(), picture);
        state.Store.SetHarvestCard(20, card);
        Assert.NotEqual(await Shared(), picture);  // without the tick the card says less
    }

    [Fact]
    public async Task AShotOfAHarvestLinkedToTheShooterPostsWithTheShootersCardAndMention()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2, handle: "photographer");
        Hunter(21, 1, Deer, "60.0000", coat: 2, handle: "shooter");
        Link(21, "2100000000000021");
        Shot(21, 1, by: 20);  // the shooter's row, uploaded by the member whose game took the shot
        Assert.Equal(21L, (long)Assert.Single(Posts())[0]);
        await Drain();
        Assert.StartsWith("`shooter`:", (string)Only()["content"]!);
        Assert.StartsWith("<@2100000000000021>:", (string)JsonNode.Parse(Assert.Single(hook.Sent, s => s.Method == HttpMethod.Patch).Body)!["content"]!);
    }

    [Fact]
    public async Task AMentionDiscordDoesNotResolveGoesBackToThePlainHandle()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2, handle: "gone");
        Link(20, "2100000000000020");
        Shot(20, 1);
        hook.Replies.Enqueue(() => Json(HttpStatusCode.OK, """{"id": "m1"}"""));
        hook.Replies.Enqueue(() => Json(HttpStatusCode.OK, """{"id": "m1", "mentions": []}"""));
        await Drain();
        var edits = hook.Sent.Where(s => s.Method == HttpMethod.Patch).Select(s => JsonNode.Parse(s.Body)!).ToList();
        Assert.Equal(2, edits.Count);
        Assert.StartsWith("<@2100000000000020>:", (string)edits[0]["content"]!);
        Assert.StartsWith("`gone`:", (string)edits[1]["content"]!);
        Assert.Empty(edits[1]["allowed_mentions"]!["parse"]!.AsArray());
        Assert.Null(edits[1]["allowed_mentions"]!["users"]);
    }

    [Fact]
    public async Task AMentionEditAnsweredWithoutJsonIsUndoneToo()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2, handle: "gone");
        Link(20, "2100000000000020");
        Shot(20, 1);
        hook.Replies.Enqueue(() => Json(HttpStatusCode.OK, """{"id": "m1"}"""));
        hook.Replies.Enqueue(() => Json(HttpStatusCode.OK, "not json"));
        await Drain();
        var edits = hook.Sent.Where(s => s.Method == HttpMethod.Patch).Select(s => JsonNode.Parse(s.Body)!).ToList();
        Assert.Equal(2, edits.Count);
        Assert.StartsWith("`gone`:", (string)edits[1]["content"]!);
    }

    [Fact]
    public async Task ARareCoatIsNamedAsTheHarvestSheetNamesIt()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 4);  // species 1's coat 4 is a rare one; the fixture's texture 4 is tset13_evergreen
        Shot(20, 1);
        await Drain();
        Assert.Contains("Rare coat: Cross Evergreen", (string)Only()["content"]!);
    }

    void Link(long account, string discord)
    {
        using var con = state.Store.Open(account);
        con.Exec("INSERT INTO discord_links (account_id, discord_id, access_token, refresh_token, expires_ts, pushed_score, linked_ts) VALUES ($a, ?, 'a', 'r', 0, NULL, 0)", discord);
    }

    // a message's edit and delete go to the message, also on a webhook that posts into a thread (its query kept)
    [Theory]
    [InlineData("https://discord.com/api/webhooks/1/t", "https://discord.com/api/webhooks/1/t/messages/9")]
    [InlineData("https://discord.com/api/webhooks/1/t/", "https://discord.com/api/webhooks/1/t/messages/9")]
    [InlineData("https://discord.com/api/webhooks/1/t?thread_id=5", "https://discord.com/api/webhooks/1/t/messages/9?thread_id=5")]
    public void AMessageUrlKeepsTheWebhooksQuery(string webhook, string url) => Assert.Equal(url, State.MessageUrl(webhook, "9"));

    [Fact]
    // a linked hunter's handle becomes his clickable mention by an edit (edits never notify), which lets only him be mentioned; an unlinked one keeps his handle
    public async Task ALinkedUserGetsHisMentionByAnEditAndNoPostEverPings()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2, handle: "linked");
        Link(20, "123456789");
        Hunter(21, 1, Deer, "50.0000", coat: 2, handle: "@everyone");
        Shot(20, 1);
        Shot(21, 1);
        await Drain();
        var posts = hook.Sent.Where(s => s.Method == HttpMethod.Post).Select(s => Parts(s.Body).Json).ToList();
        Assert.Equal(2, posts.Count);
        var linked = posts.Single(p => ((string)p["content"]!).StartsWith("`linked`:"));
        Assert.Empty(linked["allowed_mentions"]!["parse"]!.AsArray());
        Assert.Null(linked["allowed_mentions"]!["users"]);
        var plain = posts.Single(p => p != linked);
        Assert.DoesNotContain("@everyone", (string)plain["content"]!);
        Assert.Empty(plain["allowed_mentions"]!["parse"]!.AsArray());
        Assert.Null(plain["allowed_mentions"]!["users"]);
        var edit = Assert.Single(hook.Sent, s => s.Method == HttpMethod.Patch);
        var mentioned = JsonNode.Parse(edit.Body)!;
        Assert.Contains("/messages/m", edit.Url);
        Assert.Equal("<@123456789>" + ((string)linked["content"]!)["`linked`".Length..], (string)mentioned["content"]!);
        Assert.Empty(mentioned["allowed_mentions"]!["parse"]!.AsArray());
        Assert.Equal("123456789", (string)Assert.Single(mentioned["allowed_mentions"]!["users"]!.AsArray())!);
    }

    [Theory]
    [InlineData("hidden or banned")]
    [InlineData("held")]
    [InlineData("disqualified")]
    [InlineData("deleted")]
    [InlineData("opted out")]
    public async Task ASkippedShotIsCountedAndNeverPostedOrQueuedForLater(string why)
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        using (var con = state.Store.Open())
            switch (why)
            {
                case "hidden or banned": con.Exec("UPDATE accounts SET banned = 1 WHERE id = 20"); break;
                case "held":
                    con.Exec("UPDATE accounts SET steam_id64 = '76561190000000020' WHERE id = 20");
                    con.Exec("INSERT INTO held_accounts (steam_id64, ts, reason) VALUES ('76561190000000020', 0, 'test')");
                    break;
                case "disqualified":
                    using (var owner = state.Store.Open(20)) owner.Exec("UPDATE harvests SET body = json_set(body, '$.score', -1) WHERE account_id = $a");
                    break;
                case "deleted": Assert.True(state.DeletePhoto(20, shot)); break;
                case "opted out": state.Store.SetTrophyFeed(20, false); break;
            }
        await Drain();
        Assert.Empty(hook.Sent);
        Assert.Equal("skipped", StateOf(Assert.Single(Posts())));
        Assert.Equal(1, state.TrophySkips[why]);
        await Drain();
        Assert.Equal(1, state.TrophySkips[why]);  // not tried again
    }

    [Fact]
    public async Task RuleOneARareCoatAPlaceInTheTopAndNothingElse()
    {
        Feed(top: 1);
        // species 1's coat 77 is Halloween's possessed one (an event coat), its coat 2 is albino, its coat 0 is none of the rare ones
        Hunter(20, 1, Deer, "50.0000", coat: 77);
        Hunter(21, 2, Deer, "50.0000", coat: 2);
        Hunter(22, 3, Deer, "10.0000", coat: 0);
        Shot(20, 1);
        Shot(21, 2);
        Shot(22, 3);  // a first harvest of the species, the board's third place under the top 1: none of the rules
        await Drain();
        Assert.Equal(2, hook.Sent.Count);
        var texts = hook.Sent.Select(s => (string)Parts(s.Body).Json["content"]!).ToList();
        Assert.Contains(texts, t => t.Contains("Rare coat: Possessed"));
        Assert.Contains(texts, t => t.Contains("Rare coat: Albino"));
        Assert.Equal(1, state.TrophySkips["not notable"]);
    }

    [Fact]
    public async Task APlaceOf25PostsAndOf26DoesNot()
    {
        Feed(top: 25);
        for (var i = 1; i <= 24; i++) Hunter(100 + i, 100 + i, Deer, (200 - i) + ".0000");  // 24 hunters above
        Hunter(20, 1, Deer, "50.0000");  // place 25
        Hunter(21, 2, Deer, "49.0000");  // place 26
        Shot(20, 1);
        Shot(21, 2);
        await Drain();
        var content = (string)Only()["content"]!;
        Assert.StartsWith("`hunter20`:", content);
        Assert.Contains("#25 on the", content);
        Assert.Equal(1, state.TrophySkips["not notable"]);
    }

    [Fact]
    public async Task TheTextNamesEveryReasonThatApplies()
    {
        Feed();
        Hunter(20, 1, Deer, "20.0000");
        Hunter(20, 2, Deer, "80.0000", coat: 2, at: Now - 60);
        Shot(20, 2);
        await Drain();
        var content = (string)Only()["content"]!;
        Assert.Contains("Rare coat: Albino", content);
        Assert.Contains("#1 on the", content);
        Assert.Contains("score 80.0000", content);
    }

    [Fact]
    public async Task A429WaitsRetryAfterAndPostsAfter()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        hook.Replies.Enqueue(() => Json((HttpStatusCode)429, """{"retry_after": 7.5}"""));
        await Drain();
        Assert.Equal("waiting", StateOf(Assert.Single(Posts())));
        clock += 7;
        Assert.False(await state.PostTrophiesAsync());
        Assert.Single(hook.Sent);
        clock += 1;
        Assert.True(await state.PostTrophiesAsync());
        Assert.Equal("posted", StateOf(Assert.Single(Posts())));
    }

    [Fact]
    public async Task FiveServerErrorsLeaveTheRowFailedAndTheServerRunning()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        for (var i = 0; i < 5; i++) hook.Replies.Enqueue(() => new(HttpStatusCode.InternalServerError));
        clock += 15 * 60 + 1;
        for (var i = 0; i < 5; i++)
        {
            Assert.True(await state.PostTrophiesAsync());
            clock += 100;  // past the backoff
        }
        var row = Assert.Single(Posts());
        Assert.Equal(("failed", 5L), (StateOf(row), (long)row[4]));
        Assert.False(await state.PostTrophiesAsync());
        Assert.Equal(5, hook.Sent.Count);
    }

    [Fact]
    public async Task A404StopsTheFeedWithOneReviewAlert()
    {
        Feed();
        var alerts = new List<string>();
        state.TrophyAlert = alerts.Add;
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Hunter(21, 2, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        Shot(21, 2);
        hook.Replies.Enqueue(() => new(HttpStatusCode.NotFound));
        await Drain();
        Assert.Single(hook.Sent);
        Assert.Single(alerts);
        Assert.DoesNotContain("secret", alerts[0]);
        await Drain();
        Assert.Single(hook.Sent);  // stopped
        state.TrophyFeed = new("https://hooks.test/api/webhooks/2/other", 15, 100);  // a new webhook starts it again
        await Drain();
        Assert.Equal(3, hook.Sent.Count);
    }

    [Fact]
    public async Task DeletingAPostedPhotoDeletesTheDiscordMessageWithTheStoredId()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        await Drain();
        Assert.True(state.DeletePhoto(20, shot));
        await Drain();
        Assert.Equal(Hook + "/messages/m1", hook.Sent.Single(s => s.Method == HttpMethod.Delete).Url);
        Assert.Equal(["deleted"], Posts().Select(StateOf));
        Assert.IsNotType<string>(Assert.Single(Posts())[5]);  // the id is gone
    }

    [Fact]
    public async Task AFailedDeleteKeepsTheIdAndIsRetriedAndWithoutAWebhookTheIdWaitsForOne()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        await Drain();
        state.TrophyFeed = null;
        Assert.True(state.DeletePhoto(20, shot));
        await Drain();
        Assert.Equal(["deleting"], Posts().Select(StateOf));  // no webhook: nothing sent, the id is kept
        Assert.DoesNotContain(hook.Sent, s => s.Method == HttpMethod.Delete);
        Feed();
        hook.Replies.Enqueue(() => new(HttpStatusCode.InternalServerError));
        await Drain();
        Assert.Equal(["deleting"], Posts().Select(StateOf));  // Discord answered 500: kept, tried again
        Assert.Equal("m1", Assert.Single(Posts())[5]);
        await Drain();
        Assert.Equal(2, hook.Sent.Count(s => s.Method == HttpMethod.Delete));
        Assert.Equal(["deleted"], Posts().Select(StateOf));
    }

    [Fact]
    public async Task DeletingTheAccountDeletesItsPostsOnDiscordAndThenTheRows()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Hunter(20, 2, Deer, "10.0000");
        Shot(20, 1);
        await Drain();
        Shot(20, 2);  // waiting, never posted: its row goes with the account
        Assert.Single(hook.Sent, s => s.Method == HttpMethod.Post);
        state.Store.DeleteAccount(20);
        Assert.Equal(["deleting"], Posts().Select(StateOf));
        await Drain();
        Assert.Equal(Hook + "/messages/m1", hook.Sent.Single(s => s.Method == HttpMethod.Delete).Url);
        Assert.Empty(Posts());
    }

    [Fact]
    public async Task ANewerShotWhilePostingNeitherLosesTheMessageIdNorPostsAgain()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        long newer = 0;
        hook.Replies.Enqueue(() => { newer = Shot(20, 1); return Json(HttpStatusCode.OK, """{"id": "mid"}"""); });
        await Drain();
        var row = Assert.Single(Posts());
        Assert.Equal(("posted", "mid"), (StateOf(row), row[5] as string));
        Assert.NotEqual(newer, (long)row[2]);  // the row says the shot that was posted
        await Drain();
        Assert.Single(hook.Sent, s => s.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task ADeleteWhilePostingDeletesTheMessageRightAfter()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        hook.Replies.Enqueue(() => { Assert.True(state.DeletePhoto(20, shot)); return Json(HttpStatusCode.OK, """{"id": "mid"}"""); });
        await Drain();
        Assert.Equal(Hook + "/messages/mid", hook.Sent.Single(s => s.Method == HttpMethod.Delete).Url);
    }

    [Fact]
    public void AnErrorWhileQueuingNeverFailsTheUpload()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        using (var con = state.Store.Open()) con.Exec("DROP TABLE trophy_posts");
        Shot(20, 1);  // asserts the upload's 200
    }

    // #2168: the regular Yule Cat wears a coat the game already had (14, "Mythical"), so no table of added coats names it: the shipped facts must
    [Fact]
    public async Task TheRegularYuleCatIsARareCoat()
    {
        var app = APP;
        app["species"]!.AsArray().Add(JsonNode.Parse("""{"id": 49, "name": "Test Lynx", "define": "LYNX"}"""));
        var facts = Facts.Default;
        state = new State(Path.Combine(tmp, "lynx.db"), Py.DumpBytes(CONNECT), BASE, ICON, app, facts.Labels, facts.Textures, offline: false, facts: facts);
        Feed(top: 0);
        Hunter(20, 1, 49, "50.0000", coat: 14);
        Shot(20, 1);
        await Drain();
        Assert.Contains("Rare coat: Mythical", (string)Only()["content"]!);
    }

    [Theory]
    [InlineData(0, true, "Rare coat", "board")]
    [InlineData(25, false, "board", "Rare coat")]
    public async Task TopZeroAndRareFalseTurnOneRuleOffEach(int top, bool rare, string posts, string never)
    {
        Feed(top: top, rare: rare);
        Hunter(20, 1, Deer, "50.0000", coat: 2);  // albino, first of the board
        Shot(20, 1);
        await Drain();
        var content = (string)Only()["content"]!;
        Assert.Contains(posts, content);
        Assert.DoesNotContain(never, content);
    }

    [Fact]
    public async Task BothRulesOffPostNothing()
    {
        Feed(top: 0, rare: false);
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        await Drain();
        Assert.Empty(hook.Sent);
    }

    [Theory]
    [InlineData(404, 10008, true, false)]  // Unknown Message: gone
    [InlineData(404, 0, false, false)]  // some other 404: kept, tried again
    [InlineData(404, 10015, false, true)]  // Unknown Webhook: kept, the feed stops
    [InlineData(401, 0, false, true)]
    [InlineData(403, 0, false, true)]
    public async Task OnlyUnknownMessageOr2xxMeansTheMessageIsGone(int status, int code, bool gone, bool stops)
    {
        Feed();
        var alerts = new List<string>();
        state.TrophyAlert = alerts.Add;
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        await Drain();
        hook.Replies.Enqueue(() => Json((HttpStatusCode)status, $$"""{"message": "x", "code": {{code}}}"""));
        Assert.True(state.DeletePhoto(20, shot));
        await Drain();
        var row = Assert.Single(Posts());
        Assert.Equal(gone ? "deleted" : "deleting", StateOf(row));
        Assert.Equal(!gone, row[5] is string);
        Assert.Equal(stops ? 1 : 0, alerts.Count);
    }

    [Fact]
    public async Task APostOfAnOlderWebhookIsKeptForTheOperatorAndNeverSentToTheNewOne()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        await Drain();
        state.TrophyFeed = new("https://hooks.test/api/webhooks/2/other", 15, 25);
        Assert.True(state.DeletePhoto(20, shot));
        await Drain();
        Assert.DoesNotContain(hook.Sent, s => s.Method == HttpMethod.Delete);
        var row = Assert.Single(Posts());
        Assert.Equal(("deleting", "m1"), (StateOf(row), row[5] as string));
        var alerts = new List<string>();
        state.TrophyAlert = alerts.Add;
        state.TrophyFeed = new("https://hooks.test/api/webhooks/3/third", 15, 25);  // another webhook: one alert with the count
        Assert.Contains("1", Assert.Single(alerts));
        state.TrophyFeed = new(Hook, 15, 25);  // its own webhook again: deleted
        await Drain();
        Assert.Equal(["deleted"], Posts().Select(StateOf));
    }

    [Fact]
    public async Task TheStartListsThePostsOfAnOlderWebhookOnceTheAlertIsWired()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        var shot = Shot(20, 1);
        await Drain();
        state.TrophyFeed = null;
        Assert.True(state.DeletePhoto(20, shot));
        state.TrophyAlert = null;  // a start: the settings are applied before the server wires the alert
        state.TrophyFeed = new("https://hooks.test/api/webhooks/2/other", 15, 25);
        var alerts = new List<string>();
        state.TrophyAlert = alerts.Add;
        Assert.Empty(alerts);
        state.ListStrayTrophyPosts();
        Assert.Single(alerts);
    }

    [Fact]
    public async Task AnAcceptedPostWithAnAnswerThatIsNoJsonIsPostedWithoutAnIdAndNeverRetried()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        hook.Replies.Enqueue(() => new(HttpStatusCode.OK) { Content = new StringContent("<html>", Encoding.UTF8, "text/html") });
        await Drain();
        await Drain();
        Assert.Single(hook.Sent);
        Assert.Equal(["posted"], Posts().Select(StateOf));
    }

    [Fact]
    public async Task TheStartUpCleanupDeletesThePostsOfGoneAccountsOnDiscordAndDropsTheirOtherRows()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        await Drain();
        using (var con = state.Store.Open())
        {
            con.Exec("PRAGMA foreign_keys = OFF");
            con.Exec("DELETE FROM accounts WHERE id = 20");  // an account that went without DeleteAccount
            con.Exec("INSERT INTO trophy_posts (account_id, individual, photo_id, due_ts, state) VALUES (20, 9, 9, 0, 'waiting')");
            Resurgence.Server.Store.DropTrophyRowsOfGoneAccounts(con);
        }
        Assert.Equal(["deleting"], Posts().Select(StateOf));
        await Drain();
        Assert.Equal(Hook + "/messages/m1", hook.Sent.Single(s => s.Method == HttpMethod.Delete).Url);
        Assert.Empty(Posts());
    }

    [Fact]
    public async Task DeletingTheAccountWhileItsPostIsSendingDeletesTheMessageRightAfter()
    {
        Feed();
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        hook.Replies.Enqueue(() => { state.Store.DeleteAccount(20); return Json(HttpStatusCode.OK, """{"id": "mid", "channel_id": "5"}"""); });
        await Drain();
        Assert.Equal(Hook + "/messages/mid", hook.Sent.Single(s => s.Method == HttpMethod.Delete).Url);
        Assert.Empty(Posts());
    }

    [Fact]
    public async Task A403StopsTheFeedLikeA404()
    {
        Feed();
        var alerts = new List<string>();
        state.TrophyAlert = alerts.Add;
        hook.Replies.Enqueue(() => new(HttpStatusCode.Forbidden));
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        await Drain();
        await Drain();
        Assert.Single(hook.Sent);
        Assert.Single(alerts);
    }

    [Fact]
    public async Task WithoutAWebhookNothingIsQueuedAndNothingIsSent()
    {
        state.Clock = () => clock;
        state.TrophyHttp = new HttpClient(hook);
        Hunter(20, 1, Deer, "50.0000", coat: 2);
        Shot(20, 1);
        Assert.Empty(Posts());
        await Drain();
        Assert.Empty(hook.Sent);
    }

    [Fact]
    public void TheSettingTakesAnHttpsWebhookAndDefaultsTheRest()
    {
        Assert.Null(Settings.ParseTrophyFeed(null));
        Assert.Null(Settings.ParseTrophyFeed(JsonNode.Parse("{}")));
        var feed = Settings.ParseTrophyFeed(JsonNode.Parse($$"""{"webhook": "{{Hook}}"}"""))!;
        Assert.Equal((0, 25, true), ((int)feed["delay_minutes"]!, (int)feed["top"]!, (bool)feed["rare"]!));
        var off = Settings.ParseTrophyFeed(JsonNode.Parse($$"""{"webhook": "{{Hook}}", "top": 0, "rare": false}"""))!;
        Assert.Equal((0, false), ((int)off["top"]!, (bool)off["rare"]!));
        Assert.Throws<InvalidDataException>(() => Settings.ParseTrophyFeed(JsonNode.Parse($$"""{"webhook": "{{Hook}}", "rare": "no"}""")));
        Assert.Throws<InvalidDataException>(() => Settings.ParseTrophyFeed(JsonNode.Parse("""{"webhook": "http://hooks.test/x"}""")));
        Assert.Throws<InvalidDataException>(() => Settings.ParseTrophyFeed(JsonNode.Parse($$"""{"webhook": "{{Hook}}", "top": -1}""")));
        Assert.Throws<InvalidDataException>(() => Settings.ParseTrophyFeed(JsonNode.Parse($$"""{"webhook": "{{Hook}}", "delay": 5}""")));
    }

    [Fact]
    public void ThePlayerCanTurnTheFeedOffAndOn()
    {
        state.CreateAccount(20, "a");
        Assert.True(state.Store.TrophyFeedOn(20));
        state.Store.SetTrophyFeed(20, false);
        Assert.False(state.Store.TrophyFeedOn(20));
        state.Store.SetTrophyFeed(20, true);
        Assert.True(state.Store.TrophyFeedOn(20));
    }
}
