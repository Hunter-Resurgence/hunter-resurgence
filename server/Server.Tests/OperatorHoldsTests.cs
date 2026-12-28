using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Resurgence.Server;
using static Resurgence.Server.Replay;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>A fake archive.db of three made-up players: Alpha (3001, hunterscore 500), Bravo (3002, 12,000), Delta (3004, 300), each with one item.</summary>
static class HoldArchive
{
    public static void Make(string path)
    {
        using var con = new SqliteConnection($"Data Source={path};Pooling=False");
        con.Open();
        void Run(string sql)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        Run("CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT); INSERT INTO meta VALUES ('format', '1');"
            + "CREATE TABLE player(uid INTEGER PRIMARY KEY, handle TEXT NOT NULL, hostname TEXT NOT NULL, hunterscore INTEGER NOT NULL);"
            + "CREATE UNIQUE INDEX player_hostname ON player(hostname);"
            + "CREATE TABLE reply(uid INTEGER NOT NULL, path TEXT NOT NULL, endpoint TEXT NOT NULL, params TEXT NOT NULL, status INTEGER NOT NULL, body BLOB NOT NULL, PRIMARY KEY(uid, path));");
        foreach (var (uid, handle, score, item) in new[] { (3001, "Alpha", 500, 9001), (3002, "Bravo", 12000, 9501), (3004, "Delta", 300, 9401) })
            Run($"INSERT INTO player VALUES ({uid}, '{handle}', '{handle.ToLowerInvariant()}', {score});"
                + $"INSERT INTO reply VALUES ({uid}, 'Inventory_dict__user_id={uid}.json', '/v1/Inventory/dict', '{{\"user_id\": \"{uid}\"}}', 200, CAST('{{\"500\":[{{\"id\":{item},\"slot\":1,\"units\":1,\"metadata\":{{}}}}]}}' AS BLOB));");
    }
}

/// <summary>The operator's holds (#1760): a held archived profile and a held account make claims, renames, uploads and shots wait, the replies are those of any waiting item, and a held account is watched in the alert channel.</summary>
public class OperatorHoldsTests : StateTestBase, IAsyncLifetime
{
    const string Host = "web.test";
    static readonly JsonObject Cfg = new(HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test")))) { ["upload_min_free_bytes"] = 0L };
    Loopback server = null!;
    int accounts;
    readonly FakeSteam fake = new();
    double now;
    DateTimeOffset clock = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync()
    {
        var app = APP;
        RestoreKeepTests.AddStoreItems(app);
        now = (double)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        state = new State(Db, Py.DumpBytes(Fixtures.CONNECT), BASE, ICON, app, LOCALE, TEXTURES, offline: false) { Clock = () => now };
        HoldArchive.Make(Path.Combine(tmp, "archive.db"));
        server = await Loopback.StartAsync(new Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    /// <summary>An account the way the first sign-in makes it, with a Steam id of its own.</summary>
    (long Id, string Steam, string Cookie) Account(string handle, string? steam = null)
    {
        var id = state.Store.NextServerId();
        steam ??= "7656119000000200" + accounts++;
        state.CreateAccount(id, handle, steam);
        return (id, steam, state.Store.CreateWebSession(id, TimeSpan.FromDays(1)));
    }

    Claims Make(List<string>? alerts = null) =>
        new(state, new Archive(Path.Combine(tmp, "archive.db")), tmp) { Alert = alerts is null ? _ => { } : alerts.Add };

    bool Owns(long account, long guid) => state.Inventory(account).Any(i => (string)i!["guid"]! == guid.ToString(CultureInfo.InvariantCulture));

    List<string> Notices(long account)
    {
        using var con = state.Store.Open(account);
        return con.Rows("SELECT content FROM messages WHERE account_id = $a AND sender = ? ORDER BY id", State.SYSTEM_SENDER).Select(r => (string)r[0]).ToList();
    }

    void HoldAccount(string who) => state.Store.HoldAccount(Holds.Target(state, who).Steam!, "evidence");

    [Fact]
    public void TestAClaimOfAHeldProfileWaitsWhateverItsScoreAndTheOperatorDecidesAsUsual()
    {
        var claims = Make();
        Assert.Equal("Alpha", claims.HoldProfile("ALPHA", "tries to take a profile")!.Handle);
        var (first, _, _) = Account("first");
        var (second, _, _) = Account("second");
        var done = claims.Claim(first, "alpha", useOldName: true, confirmOverwrite: false);  // hunterscore 500, a fresh account: restored at once without the hold
        Assert.Equal((200, "review"), (done.Status, done.Kind));
        Assert.False(Owns(first, 9001));
        var waiting = Assert.Single(claims.Waiting());
        Assert.Equal("waiting for the operator: held", waiting.Note);
        Assert.Equal("review", claims.Claim(second, "alpha", false, false).Kind);  // whichever account claims it
        Assert.Equal("restored", claims.Approve(waiting.Id).Kind);  // approve as usual
        Assert.True(Owns(first, 9001));
        Assert.True(claims.Reject(claims.Waiting().Single().Id, "not yours"));
        Assert.Contains("not yours", Notices(second).Last());
    }

    [Fact]
    public void TestAHeldProfileAtOrOverTenThousandKeepsTheHeldNoteAndTheSamePlayerNotice()
    {
        var claims = Make();
        var (plain, _, _) = Account("plain");
        var (taker, _, _) = Account("taker");
        Assert.Equal("review", claims.Claim(plain, "bravo", true, false).Kind);  // 12,000 and not held
        claims.HoldProfile("bravo", null);
        var done = claims.Claim(taker, "bravo", true, false);
        Assert.Equal((200, "review"), (done.Status, done.Kind));
        Assert.Equal("waiting for the operator: hunterscore 10000 or more", claims.Waiting().Single(w => w.Account == plain).Note);
        Assert.Equal("waiting for the operator: held", claims.Waiting().Single(w => w.Account == taker).Note);
        Assert.Equal(Notices(plain), Notices(taker));
    }

    [Fact]
    public void TestAfterUnholdANewClaimRestoresItselfAgainAndTheHoldIsFoundByNameOrByUserId()
    {
        var claims = Make();
        Assert.Equal(3004, claims.HoldProfile("3004", null)!.Uid);  // by user id
        Assert.Null(claims.HoldProfile("nobody", null));
        Assert.StartsWith("held profile\tarchived 3004\thandle Delta\t", Assert.Single(state.Store.Lines()));
        Assert.Equal("Delta", state.Store.UnholdProfile("DELTA"));  // by name, any case
        Assert.Null(state.Store.UnholdProfile("delta"));  // not held any more
        var (fresh, _, _) = Account("fresh");
        Assert.Equal("restored", claims.Claim(fresh, "delta", true, false).Kind);
        Assert.True(Owns(fresh, 9401));
        claims.HoldProfile("delta", null);
        Assert.Equal("Delta", state.Store.UnholdProfile("3004"));  // lifted by user id too, without the archive
    }

    [Fact]
    public void TestAnOperatorClaimOfAHeldProfileStillWorks()
    {
        var claims = Make();
        claims.HoldProfile("alpha", null);
        var (account, _, _) = Account("target");
        Assert.Equal("restored", claims.Claim(account, "alpha", true, false, byOperator: true).Kind);
        Assert.True(Owns(account, 9001));
    }

    [Fact]
    public void TestAHeldProfileAndAHeldAccountAnswerAsAnOrdinaryWaitingClaimAndTheSearchIsUnchanged()
    {
        var claims = Make();
        var (ordinary, _, _) = Account("ordinary");
        var (profile, _, _) = Account("profile");
        var (watched, _, _) = Account("watched");
        var (searcher, _, _) = Account("searcher");
        var (searcher2, _, _) = Account("searcher2");
        var before = claims.Lookup(searcher, "alpha");
        claims.HoldProfile("alpha", null);
        HoldAccount("watched");
        Assert.Equal(before, claims.Lookup(searcher2, "alpha"));  // the archive search answers as for any other profile
        var normal = claims.Claim(ordinary, "bravo", true, false);  // the ordinary wait: 12,000
        Assert.Equal((200, "review"), (normal.Status, normal.Kind));
        Assert.Equal(normal, claims.Claim(profile, "alpha", true, false));
        Assert.Equal(normal, claims.Claim(watched, "delta", true, false));
        Assert.Equal(Notices(ordinary), Notices(profile));
        Assert.Equal(Notices(ordinary), Notices(watched));
        Assert.Equal(("waiting", "waiting"), (claims.Of(profile)!.State, claims.Of(watched)!.State));
        Assert.Equal(claims.Of(ordinary)!.State, claims.Of(profile)!.State);
    }

    [Fact]
    public async Task TestTheRepliesOfTheRoutesAreTheSameForAHeldPlayerAndAnOrdinaryOne()
    {
        async Task<(Reply Reply, string Body)> Call(string method, string path, string cookie, string? form = null, byte[]? body = null, string type = "application/x-www-form-urlencoded")
        {
            var reply = await server.SendAsync(method, Host, path, [("Content-Type", type), ("Cookie", "hr_session=" + cookie), ("X-Requested-With", "x")], body ?? (form is null ? null : Encoding.UTF8.GetBytes(form)));
            return (reply, Encoding.UTF8.GetString(reply.Body));
        }
        static JsonNode Without(string json, params string[] keys)
        {
            var o = JsonNode.Parse(json)!.AsObject();
            foreach (var k in keys) o.Remove(k);
            return o;
        }
        var claims = Make();
        claims.HoldProfile("alpha", null);
        var (ordinary, _, cookieO) = Account("ordinary");
        var (profile, _, cookieP) = Account("profile");
        var (watched, _, cookieW) = Account("watched");
        HoldAccount("watched");
        // a claim, and what the account page then says of it
        var (normal, normalBody) = await Call("POST", "/account/archive/claim", cookieO, "name=bravo&old_name=1");
        Assert.Equal((200, "review"), (normal.Status, (string)JsonNode.Parse(normalBody)!["status"]!));
        foreach (var (cookie, name) in new[] { (cookieP, "alpha"), (cookieW, "delta") })
        {
            var (reply, body) = await Call("POST", "/account/archive/claim", cookie, $"name={name}&old_name=1");
            Assert.Equal((normal.Status, normalBody), (reply.Status, body));
        }
        var own = await Call("GET", "/account/archive", cookieO);
        Assert.Equal("waiting", (string?)JsonNode.Parse(own.Body)!["claimed"]!["state"]);
        foreach (var cookie in new[] { cookieP, cookieW })
        {
            var page = await Call("GET", "/account/archive", cookie);
            Assert.Equal(own.Reply.Status, page.Reply.Status);
            Assert.Equal("waiting", (string?)JsonNode.Parse(page.Body)!["claimed"]!["state"]);
            Assert.Equal(JsonNode.Parse(own.Body)!["enabled"]!.ToJsonString(), JsonNode.Parse(page.Body)!["enabled"]!.ToJsonString());
        }
        // a rename: done for the player in both cases
        var (ordinary2, _, cookieO2) = Account("ordinary2");
        var (watched2, _, cookieW2) = Account("watched2");
        HoldAccount("watched2");
        var renamed = await Call("POST", "/account/rename", cookieO2, "handle=Renamed_one");
        var renamedHeld = await Call("POST", "/account/rename", cookieW2, "handle=Renamed_two");
        Assert.Equal(200, renamedHeld.Reply.Status);
        Assert.Equal(renamed.Reply.Status, renamedHeld.Reply.Status);
        Assert.Equal(Without(renamed.Body, "handle").ToJsonString(), Without(renamedHeld.Body, "handle").ToJsonString());
        Assert.Equal("Renamed_one", state.Store.HandleOf(ordinary2));
        Assert.Equal("watched2", state.Store.HandleOf(watched2));  // but it waits
        Assert.Equal("Renamed_two", Assert.Single(state.Store.WaitingRenames()).New);
        // what he reads next: the cooldown as if applied (the name itself is the one accepted difference)
        var readO = JsonNode.Parse((await Call("GET", "/account/rename", cookieO2)).Body)!;
        var readW = JsonNode.Parse((await Call("GET", "/account/rename", cookieW2)).Body)!;
        Assert.NotNull(readW["nextAt"]);
        foreach (var key in new[] { "cooldownDays", "nextAt", "blocked" }) Assert.Equal(readO[key]?.ToJsonString(), readW[key]?.ToJsonString());
        // a second rename answers a cooldown, with the same time, as after a real one
        var again = await Call("POST", "/account/rename", cookieO2, "handle=Renamed_three");
        var againHeld = await Call("POST", "/account/rename", cookieW2, "handle=Renamed_four");
        Assert.Equal((409, againHeld.Reply.Status), (again.Reply.Status, againHeld.Reply.Status));
        Assert.Equal("cooldown", (string?)JsonNode.Parse(againHeld.Body)!["status"]);
        Assert.Equal(JsonNode.Parse(again.Body)!.ToJsonString(), JsonNode.Parse(againHeld.Body)!.ToJsonString());
        Assert.Equal("Renamed_two", Assert.Single(state.Store.WaitingRenames()).New);  // the first request stays
        // an upload
        var zip = File.ReadAllBytes(TestZip.Own().Write(tmp, "mine.zip"));
        var (ordinary3, _, cookieO3) = Account("ordinary3");
        var (watched3, _, cookieW3) = Account("watched3");
        HoldAccount("watched3");
        var upload = await Call("POST", "/account/restore", cookieO3, body: zip, type: "application/zip");
        var uploadHeld = await Call("POST", "/account/restore", cookieW3, body: zip, type: "application/zip");
        Assert.Equal((200, "review"), (upload.Reply.Status, (string)JsonNode.Parse(upload.Body)!["status"]!));
        Assert.Equal((upload.Reply.Status, upload.Body), (uploadHeld.Reply.Status, uploadHeld.Body));
        // a trophy shot
        var jpeg = LocalShotTests.Jpeg();
        const string ShotName = "2026-11-29 1852 - Logger's Point - Cottontail Rabbit (38.0).jpg";
        var shot = state.AddLocalShot(ordinary3, ShotName, jpeg);
        Assert.Equal("review", shot.Kind);
        Assert.Equal(shot, state.AddLocalShot(watched3, ShotName, jpeg));
    }

    [Fact]
    public void TestAHeldAccountRenameWaitsAsItsLastRenameAndOneRequestWaitsAtATime()
    {
        var claims = Make();
        var (account, steam, _) = Account("watched");
        Account("holder", "7656119000000299");
        HoldAccount(steam);
        Assert.Equal(("taken", 0), Handles.Own(state, account, "holder", apply: true, claims));  // a name another account has is refused as for anyone
        Assert.Equal(("ok", 0), Handles.Own(state, account, "Other", apply: false, claims));  // a check writes nothing
        Assert.Empty(state.Store.WaitingRenames());
        Assert.Equal(("ok", 0), Handles.Own(state, account, "Other", apply: true, claims));
        Assert.Equal("watched", state.Store.HandleOf(account));
        var request = Assert.Single(state.Store.WaitingRenames());
        Assert.Equal(("Other", (long)now), (request.New, request.Ts));
        var until = (long)now + 30 * 86400L;
        Assert.Equal(until, state.Store.LastSelfRename(account) + 30 * 86400L);  // the wait is the account's last own rename
        Assert.Equal(("cooldown", until), Handles.Own(state, account, "Second", apply: true, claims));  // as after a real rename
        Assert.Equal(("same", 0), Handles.Own(state, account, "Other", apply: true, claims));  // the name he asked is his, to him
        Assert.Equal(request.Id, Assert.Single(state.Store.WaitingRenames()).Id);

        // unhold leaves the request waiting and the cooldown running: nothing overwrites it
        Assert.True(state.Store.UnholdAccount(steam));
        Assert.Equal(("cooldown", until), Handles.Own(state, account, "Second", apply: true, claims));
        Assert.Equal("watched", state.Store.HandleOf(account));
    }

    [Fact]
    public void TestApprovingARenameAppliesOnlyTheReviewedNameWithTheCooldownFromTheRequestAndRechecksTheRules()
    {
        var claims = Make();
        var (account, steam, _) = Account("watched");
        var (other, otherSteam, _) = Account("other");
        HoldAccount(steam);
        HoldAccount(otherSteam);
        string Decide(Holds.WaitingRename w) => Handles.Decide(state, w.Account, w.New, w.Ts, con => Holds.Take(con, w.Id, w.New), claims);

        Handles.Own(state, account, "Wanted", apply: true, claims);
        var first = Assert.Single(state.Store.WaitingRenames());
        now += 5 * 86400L;  // the operator decides days later
        Assert.Equal("ok", Decide(first));
        Assert.Equal("Wanted", state.Store.HandleOf(account));
        Assert.Empty(state.Store.WaitingRenames());
        Assert.Equal(first.Ts, state.Store.LastSelfRename(account));  // the cooldown started at the request
        Assert.Equal(("cooldown", first.Ts + 30 * 86400L), Handles.Own(state, account, "Again", apply: true, claims));
        Assert.Equal("stale", Decide(first with { New = "Wanted_again" }));  // decided already: nothing happens twice
        Assert.Equal("Wanted", state.Store.HandleOf(account));

        // a name another account took while it waited
        Handles.Own(state, other, "Taken_later", apply: true, claims);
        var second = Assert.Single(state.Store.WaitingRenames());
        state.CreateAccount(state.Store.NextServerId(), "Taken_later", "76561190000000888");
        Assert.Equal("taken", Decide(second));
        Assert.Equal("other", state.Store.HandleOf(other));
        Assert.Single(state.Store.WaitingRenames());  // still waiting, untouched

        // a request replaced after its rejection is a new request: the old number decides nothing
        Assert.True(state.Store.RejectRename(second.Id));
        Assert.False(state.Store.RejectRename(second.Id));
        Assert.Contains("Your rename was not made.", Notices(other));
        now += 31 * 86400L;
        Handles.Own(state, other, "Fresh_name", apply: true, claims);
        var third = Assert.Single(state.Store.WaitingRenames());
        Assert.NotEqual(second.Id, third.Id);  // numbers are never reused
        Assert.Equal("stale", Decide(second with { New = "Fresh_name" }));  // the old number never decides the new request
        Assert.Equal("other", state.Store.HandleOf(other));
        Assert.Equal("ok", Decide(third));
        Assert.Equal("Fresh_name", state.Store.HandleOf(other));

        // a request the rules no longer allow stays waiting for the operator to reject
        var (blocked, blockedSteam, _) = Account("blocked_one");
        HoldAccount(blockedSteam);
        Handles.Own(state, blocked, "Blocked_new", apply: true, claims);
        var request = Assert.Single(state.Store.WaitingRenames());
        using (var con = state.Store.Open()) con.Exec("UPDATE accounts SET banned = 1 WHERE id = ?", blocked);
        Assert.Equal("banned", Decide(request));
        Assert.Equal("blocked_one", state.Store.HandleOf(blocked));
        Assert.Single(state.Store.WaitingRenames());
    }

    [Fact]
    public void TestAWaitingRenameGoesWithADeletedAccountAndMovesWithAnAdoptedUserId()
    {
        var claims = Make();
        var (gone, goneSteam, _) = Account("gone");
        HoldAccount(goneSteam);
        Handles.Own(state, gone, "Gone_new", apply: true, claims);
        var request = Assert.Single(state.Store.WaitingRenames());
        state.Store.DeleteAccount(gone);
        using (var con = state.Store.Open())
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM held_renames"));  // not even a row the join hides
        // the user id given to an account again does not inherit the request
        state.CreateAccount(gone, "reborn", "76561190000000987");
        Assert.Empty(state.Store.WaitingRenames());
        Assert.False(state.Store.RejectRename(request.Id));
        Assert.Null(state.Store.LastSelfRename(gone));

        // a backup approved onto an unplayed account gives it the zip's user id: the request moves with it
        var (mover, moverSteam, _) = Account("mover", "76561190000000000");
        HoldAccount(moverSteam);
        Handles.Own(state, mover, "Mover_new", apply: true, claims);
        var asked = Assert.Single(state.Store.WaitingRenames());
        var uploads = new Uploads(state, tmp) { MinFreeBytes = 0 };
        var kept = uploads.Start(mover)!;
        uploads.Part(mover, kept, 0, new MemoryStream(File.ReadAllBytes(TestZip.Own().Write(tmp, "mine.zip")))).GetAwaiter().GetResult();
        Assert.Equal("review", uploads.Finish(mover, kept).GetAwaiter().GetResult().Kind);
        long id;
        using (var con = state.Store.Open(mover)) id = (long)con.Scalar("SELECT MAX(id) FROM uploads WHERE account_id = $a")!;
        Assert.Equal("restored", uploads.Approve(id).Kind);
        Assert.False(state.Store.AccountExists(mover));  // the account is 1001 now
        var moved = Assert.Single(state.Store.WaitingRenames());
        Assert.Equal((asked.Id, 1001L, "Mover_new"), (moved.Id, moved.Account, moved.New));
        Assert.Equal(moverSteam, state.Store.SteamId64(1001));  // and the Steam hold follows it
        Assert.True(state.Store.AccountHeld(1001));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    public void TestARenameAfterTheCooldownReplacesTheRequestNobodyDecidedAndTheOldNumberIsStale(int days)
    {
        state.RenameCooldownDays = days;
        var alerts = new List<string>();
        var claims = Make(alerts);
        var (account, steam, _) = Account("watched");
        HoldAccount(steam);
        Assert.Equal(("ok", 0), Handles.Own(state, account, "First_wish", apply: true, claims));
        var old = Assert.Single(state.Store.WaitingRenames());
        alerts.Clear();
        if (days > 0) Assert.Equal("cooldown", Handles.Own(state, account, "Second_wish", apply: true, claims).Status);  // inside the cooldown nothing replaces it
        Assert.Equal(old.Id, Assert.Single(state.Store.WaitingRenames()).Id);
        now += days * 86400L;
        var lines = ConsoleLines(() => Assert.Equal(("ok", 0), Handles.Own(state, account, "Second_wish", apply: true, claims)), mayBeEmpty: true);  // the cooldown has run out: a newer rename
        var fresh = Assert.Single(state.Store.WaitingRenames());
        Assert.Equal(("Second_wish", true), (fresh.New, fresh.Id > old.Id));
        Assert.Contains($"holds: rename request n{old.Id} of account {account} was never decided and is replaced by a newer one", lines);
        Assert.Contains("\nwants: `Second_wish`", Assert.Single(alerts));  // the operator hears of the new wish
        Assert.False(state.Store.RejectRename(old.Id));
        Assert.Equal("stale", Handles.Decide(state, account, old.New, old.Ts, con => Holds.Take(con, old.Id, old.New), claims));
        Assert.Equal("watched", state.Store.HandleOf(account));

        // released before the second rename: it applies for real and the request nobody decided goes
        var (other, otherSteam, _) = Account("other");
        HoldAccount(otherSteam);
        Handles.Own(state, other, "Old_wish", apply: true, claims);
        var stale = Assert.Single(state.Store.WaitingRenames(), w => w.Account == other);
        Assert.True(state.Store.UnholdAccount(otherSteam));
        now += days * 86400L;
        Assert.Equal(("ok", 0), Handles.Own(state, other, "New_wish", apply: true, claims));
        Assert.Equal("New_wish", state.Store.HandleOf(other));
        Assert.DoesNotContain(state.Store.WaitingRenames(), w => w.Account == other);
        Assert.Equal("stale", Handles.Decide(state, other, "Old_wish", stale.Ts, con => Holds.Take(con, stale.Id, stale.New), claims));  // never undoes his newer rename
        Assert.Equal("New_wish", state.Store.HandleOf(other));
    }

    [Fact]
    public void TestARequestIsQueuedOnlyWhileTheAccountExistsAndItsSteamIdIsHeld()
    {
        var (gone, goneSteam, _) = Account("gone");
        HoldAccount(goneSteam);
        state.Store.DeleteAccount(gone);  // the delete finished between the player's check and the insert
        Assert.False(state.Store.WaitRename(gone, "Late_wish", (long)now, 30));
        using (var con = state.Store.Open()) Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM held_renames"));
        var (released, releasedSteam, _) = Account("released");
        Assert.False(state.Store.WaitRename(released, "Late_wish", (long)now, 30));  // not held (any more): nothing queued
        HoldAccount(releasedSteam);
        Assert.True(state.Store.WaitRename(released, "Late_wish", (long)now, 30));
        Assert.False(state.Store.WaitRename(released, "Another", (long)now, 30));  // still inside the cooldown
        Assert.Single(state.Store.WaitingRenames());
        // through the player's route a lost insert is no success
        var claims = Make();
        Assert.Equal(("cooldown", (long)now + 30 * 86400L), Handles.Own(state, released, "Third", apply: true, claims));  // as the request waits
    }

    [Fact]
    public void TestADelayedApprovalReservesTheOldHandleFromTheApprovalNotFromTheRequest()
    {
        var claims = Make();
        var (account, steam, _) = Account("watched");
        var (rival, _, _) = Account("rival");
        HoldAccount(steam);
        Handles.Own(state, account, "Wanted", apply: true, claims);
        var request = Assert.Single(state.Store.WaitingRenames());
        now += 31 * 86400L;  // approved after the cooldown that began at the request
        Assert.Equal("ok", Handles.Decide(state, account, request.New, request.Ts, con => Holds.Take(con, request.Id, request.New), claims));
        Assert.Equal(("taken", 0), Handles.Own(state, rival, "watched", apply: true, claims));  // the handle just left is reserved for 30 days from now
        Assert.True(state.Store.Reserved("watched", null, (long)now + 29 * 86400L, 30));
        Assert.False(state.Store.Reserved("watched", null, (long)now + 31 * 86400L, 30));
        Assert.Equal(request.Ts, state.Store.LastAppliedSelfRename(account));  // and his cooldown still runs from the request
    }

    [Fact]
    public void TestAHeldAccountClaimWaitsAndAfterUnholdRestoresAtOnce()
    {
        var claims = Make();
        var (a, steamA, _) = Account("held_claimer");
        var (b, steamB, _) = Account("held_then_free");
        HoldAccount(steamA);
        HoldAccount(steamB);
        Assert.Equal("review", claims.Claim(a, "delta", true, false).Kind);
        Assert.False(Owns(a, 9401));
        Assert.True(state.Store.UnholdAccount(steamB));
        Assert.Equal("restored", claims.Claim(b, "alpha", true, false).Kind);  // not held now: restored at once
        Assert.True(Owns(b, 9001));
    }

    [Fact]
    public void TestAHeldSteamIdStaysHeldOnANewAccountAndBySteamIdOrHandleOrUserId()
    {
        const string Steam = "76561190000000777";
        Assert.Null(Holds.Target(state, "nobody").Steam);
        Assert.Equal(404, Holds.Target(state, "nobody").Status);
        Assert.Equal(Steam, Holds.Target(state, Steam).Steam);  // a Steam id with no account yet
        state.Store.HoldAccount(Steam, "evidence");
        var (first, _, _) = Account("first", Steam);
        Assert.True(state.Store.AccountHeld(first));
        state.Store.DeleteAccount(first);  // a delete of the account does not lift it
        var (second, _, _) = Account("second", Steam);
        Assert.True(state.Store.AccountHeld(second));
        var (other, _, _) = Account("other");
        Assert.False(state.Store.AccountHeld(other));
        Assert.Equal(Steam, Holds.Target(state, "second").Steam);  // by handle
        Assert.Equal(Steam, Holds.Target(state, second.ToString(CultureInfo.InvariantCulture)).Steam);  // by user id
        Assert.True(state.Store.UnholdAccount(Steam));
        Assert.False(state.Store.AccountHeld(second));
        Assert.False(state.Store.UnholdAccount(Steam));
    }

    static Req Rq(string method, string path, string? cookie = null, string query = "", string body = "") => new(method, Host, path, query,
        k => k == "Origin" ? "https://" + Host : k == "Cookie" ? cookie : null, Encoding.UTF8.GetBytes(body), true, "192.0.2.7");

    [Fact]
    public async Task TestEachSignInStartAndLookupOfAHeldAccountPostsOneAlertLineAndNothingForOthers()
    {
        var alerts = new List<string>();
        var claims = Make(alerts);
        var signIn = new SignIn(state, new SteamOpenId(new HttpClient(fake), () => clock), () => clock, claims: claims);
        var (watched, steam, cookie) = Account("watched");
        var (plain, plainSteam, plainCookie) = Account("plain");
        HoldAccount(steam);

        async Task SignInOf(string steamId)
        {
            var start = signIn.Start(Rq("GET", "/auth/steam/login"));
            var login = start.Headers.Single(h => h.Name == "Set-Cookie" && h.Value.StartsWith("hr_login=")).Value.Split(';')[0]["hr_login=".Length..];
            var returnTo = $"https://{Host}/auth/steam/return?login={login}";
            var nonce = clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") + "x" + Guid.NewGuid().ToString("N");
            var done = await signIn.Return(Rq("GET", "/auth/steam/return", $"hr_login={login}", $"login={login}&" + FakeSteam.Assertion(returnTo, steamId, nonce)));
            Assert.Equal(302, done.Status);
        }
        await SignInOf(plainSteam);
        Assert.Empty(alerts);
        await SignInOf(steam);
        var line = Assert.Single(alerts);
        Assert.StartsWith($"\U0001F441 **Held account**\nhandle: `watched`\naccount: {watched}\naction: sign-in\ntime: 20", line);
        Assert.EndsWith("\naddress: `192.0.2.7`", line);
        alerts.Clear();

        var tokens = new GameTokens(state.Store, Host);
        Assert.Equal(200, (await signIn.LaunchAsync(Rq("POST", "/auth/launch", $"hr_session={cookie}"), tokens)).Status);  // Start game
        Assert.Contains("\naction: start game\n", Assert.Single(alerts));
        alerts.Clear();
        Assert.Equal(200, (await signIn.LaunchAsync(Rq("POST", "/auth/launch", $"hr_session={plainCookie}"), tokens)).Status);
        Assert.Empty(alerts);

        claims.Lookup(plain, "alpha", "192.0.2.9");
        Assert.Empty(alerts);
        claims.Lookup(watched, "alpha", "192.0.2.9");
        Assert.Contains("\naction: claim lookup\n", Assert.Single(alerts));
        Assert.EndsWith("\naddress: `192.0.2.9`", alerts[0]);
        alerts.Clear();
        claims.Lookup(watched, "alpha", "192.0.2.10");  // each counted lookup posts its own line, with its own address
        Assert.EndsWith("\naddress: `192.0.2.10`", Assert.Single(alerts));
        alerts.Clear();
        claims.Lookup(watched, "alpha");  // no address known: no address line
        Assert.DoesNotContain("address:", Assert.Single(alerts));
        alerts.Clear();

        // only what passed its checks is alerted: a launch that is refused and a lookup past the day's cap post nothing
        Assert.Equal(400, (await signIn.LaunchAsync(Rq("POST", "/auth/launch", $"hr_session={cookie}", body: "reserve=x"), tokens)).Status);
        Assert.Empty(alerts);
        for (var i = 0; i < 2; i++) claims.Lookup(watched, "nobody");  // the day's 5th is this one: 4 counted so far
        alerts.Clear();
        Assert.True(claims.Lookup(watched, "alpha").Limited);
        Assert.Empty(alerts);

        // a watch, not a ban: the hunt and the store work as for anyone, and say nothing
        state.ConnectReply(watched);
        Assert.True(state.Store.Played(watched));
        Assert.Empty(alerts);
        Assert.True(state.Store.UnholdAccount(steam));
        claims.Lookup(watched, "alpha");
        Assert.Empty(alerts);  // after unhold nothing is posted
    }

    [Fact]
    public void TestAHeldProfilesClaimAlertSaysSoToTheOperatorOnly()
    {
        var alerts = new List<string>();
        var claims = Make(alerts);
        claims.HoldProfile("alpha", null);
        var (a, _, _) = Account("claimer");
        var done = claims.Claim(a, "alpha", false, false);
        Assert.Contains("\nheld: profile", Assert.Single(alerts));
        Assert.DoesNotContain("held", done.Message);
        Assert.DoesNotContain("held", string.Concat(Notices(a)));
    }

    [Fact]
    public void TestThePlaceholderClaimRowsBecomeProfileHoldsOnceAndRealClaimsStay()
    {
        var file = Path.Combine(tmp, "migrate.db");
        var store = new Store(file);
        var (placeholder, real) = (store.NextServerId(), store.NextServerId());
        long steam = 0;
        foreach (var id in new[] { placeholder, real })
            using (var con = store.Open(id))
            {
                con.Exec("INSERT INTO accounts (id, steam_id64, handle, created_ts, account) VALUES (?, ?, ?, 0, '{}')", id, "7656119000001" + steam++ + "000", "h" + id);
                con.Exec("INSERT INTO claims (account_id, archived_uid, handle, hunterscore, state, ts, note, keep_handle) VALUES (?, ?, 'Alpha', 0, ?, 5, ?, 0)",
                         id, id == placeholder ? 3001L : 3004L, id == placeholder ? "held" : "waiting", id == placeholder ? "taker" : "");
            }
        Assert.False(store.ProfileHeld(3001));
        Store? migrated = null;
        var lines = ConsoleLines(() => migrated = new Store(file), mayBeEmpty: true);  // the start
        Assert.Equal([$"holds: placeholder claim of account {placeholder} became a hold of archived profile 3001 (Alpha)"], lines.Where(l => l.StartsWith("holds:")));  // the account id of the row is not lost
        migrated = migrated!;
        Assert.True(migrated.ProfileHeld(3001));
        Assert.False(migrated.ProfileHeld(3004));
        using (var con = migrated.Open())
        {
            Assert.Equal(0L, con.Scalar("SELECT COUNT(*) FROM claims WHERE state = 'held'"));
            Assert.Equal(["waiting"], con.Rows("SELECT state FROM claims").Select(r => (string)r[0]).ToList());  // the real claim stays
            Assert.Equal(("taker", 5L), con.Rows("SELECT reason, ts FROM held_profiles").Select(r => ((string)r[0], (long)r[1])).Single());
        }
        Store? again = null;
        Assert.DoesNotContain(ConsoleLines(() => again = new Store(file), mayBeEmpty: true), l => l.StartsWith("holds:"));  // another start: nothing changes, nothing doubles, nothing is logged
        again = again!;
        using (var con = again.Open())
            Assert.Equal(1L, con.Scalar("SELECT COUNT(*) FROM held_profiles"));
        Assert.Single(again.Lines());
        // a database at the current version without the tables gets them at the start
        using (var con = again.Open())
            con.Exec("DROP TABLE held_profiles; DROP TABLE held_accounts; DROP TABLE held_renames");
        Assert.Empty(new Store(file).Lines());
        using (var con = new Store(file).Open())
            Assert.Equal((long)Store.Version, con.Scalar("PRAGMA user_version"));
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void TestTheHoldsAreListedWithTheirTargetTimeAndReason()
    {
        var claims = Make();
        claims.HoldProfile("alpha", "  proof of a taker  ");
        var (account, steam, _) = Account("watched");
        state.Store.HoldAccount(steam, new string('x', 300));
        state.Store.HoldAccount("76561190000000555", "");
        using (var con = state.Store.Open())  // the same second for both, whenever the clock ticks between the two holds (#1830)
            con.Exec("UPDATE held_accounts SET ts = (SELECT MIN(ts) FROM held_accounts)");
        var lines = state.Store.Lines();
        Assert.Equal(3, lines.Count);
        Assert.StartsWith("held profile\tarchived 3001\thandle Alpha\t20", lines[0]);
        Assert.EndsWith("\tproof of a taker", lines[0]);
        Assert.StartsWith("held account\tsteam id 76561190000000555\taccount none\t20", lines[1]);  // oldest first, then by Steam id
        Assert.StartsWith($"held account\tsteam id {steam}\taccount {account}\t20", lines[2]);
        Assert.EndsWith("\t" + new string('x', Holds.MaxReason), lines[2]);  // the reason is cut
    }
}

/// <summary>`admin hold-profile`, `hold-account`, `unhold-…`, `hold --list` and the review list and decisions of a held account's rename, through the real entry point.</summary>
[Collection("ProcessState")]  // the entry point swaps the console, the exit hook and Scoring's config
public class OperatorHoldsCommandTests : IDisposable
{
    const long Alice = 2000000001, Bob = 2000000002;
    const string AliceSteam = "76561190000000011", BobSteam = "76561190000000012";
    readonly ProgramHost host = new();
    string Archive => Path.Combine(host.Root, "archive.db");

    public OperatorHoldsCommandTests()
    {
        HoldArchive.Make(Archive);
        host.Config["archive_db"] = Archive;
        var state = host.Open();
        state.CreateAccount(Alice, "alice", AliceSteam);
        state.CreateAccount(Bob, "bob", BobSteam);
    }

    public void Dispose() => host.Dispose();

    List<string> Ok(params string[] words)
    {
        var (code, output, err) = host.Run(words);
        Assert.True(code == 0, $"exit {code}: {err}{output}");
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => !l.StartsWith("read ahead: ") && !l.StartsWith("bests: ") && !l.StartsWith("event_counts: ") && !l.StartsWith("daily missions: "))];
    }

    string Fails(params string[] words)
    {
        var (code, output, err) = host.Run(words);
        Assert.True(code == 1, $"exit {code}: {err}{output}");
        return err.Trim();
    }

    [Fact]
    public void TestHoldNoteAndHoldReportRunOnAHeldAccountOnly()
    {
        Assert.Equal($"Steam id {AliceSteam} is not held", Fails("admin", "hold-note", "alice", "evidence"));
        Assert.Equal($"account {Alice} is not held", Fails("admin", "hold", "--report", "alice"));
        Ok("admin", "hold-account", "alice", "radar");
        Assert.Equal([$"noted on the hold of Steam id {AliceSteam}"], Ok("admin", "hold-note", "alice", "message 1"));
        Assert.Contains("message 1", Assert.Single(Ok("admin", "hold", "--list")));
        Assert.Contains(Ok("admin", "hold", "--report", "alice", "--days", "7"), l => l == "no hunt in the last 7 days");
        Fails("admin", "hold", "--report", "alice", "--days", "0");
        using (var con = host.Open().Store.Open()) con.Script("DROP TABLE held_notes");  // a database from before the notes
        Assert.StartsWith("the database has no held_notes.", Fails("admin", "hold-note", "alice", "message 2"));
        Assert.StartsWith("the database has no held_notes.", Fails("admin", "hold", "--report", "alice"));
    }

    [Fact]
    public void TestHoldsAreSetListedInTheReviewListAndLiftedByTheCommands()
    {
        Assert.Equal(["nothing is held"], Ok("admin", "hold", "--list"));
        Assert.Equal(["held the archived profile Alpha (user id 3001): every claim of it waits for the operator"], Ok("admin", "hold-profile", "alpha", "proof", "of", "a", "taker"));
        Assert.StartsWith($"held Steam id {AliceSteam} and its account {Alice}:", Ok("admin", "hold-account", "alice", "watching", "him")[0]);
        Assert.StartsWith("held Steam id 76561190000000099 (it has no account):", Ok("admin", "hold-account", "76561190000000099")[0]);
        var list = Ok("admin", "hold", "--list");
        Assert.Equal(3, list.Count);
        Assert.StartsWith("held profile\tarchived 3001\thandle Alpha\t20", list[0]);
        Assert.EndsWith("\tproof of a taker", list[0]);
        Assert.StartsWith($"held account\tsteam id {AliceSteam}\taccount {Alice}\t20", list[1]);
        Assert.EndsWith("\twatching him", list[1]);
        Assert.Equal(list, Ok("review", "list"));  // nothing else waits: the review list shows the holds
        Assert.Equal(["lifted the hold of the archived profile Alpha"], Ok("admin", "unhold-profile", "3001"));
        Assert.Equal($"lifted the hold of Steam id {AliceSteam} and its account {Alice}", Ok("admin", "unhold-account", "alice")[0]);
        Assert.Equal("the archived profile alpha is not held", Fails("admin", "unhold-profile", "alpha"));
        Assert.Equal($"Steam id {AliceSteam} is not held", Fails("admin", "unhold-account", AliceSteam));
        Assert.Equal("no archived player nobody", Fails("admin", "hold-profile", "nobody"));
        Assert.Equal("no account nobody", Fails("admin", "hold-account", "nobody"));
        Assert.Single(Ok("admin", "hold", "--list"));  // the Steam id with no account is still held
        Ok("admin", "unhold-account", "76561190000000099");
        Assert.Equal(["nothing waits for review"], Ok("review", "list"));
    }

    [Fact]
    public void TestAHeldAccountsRenameIsListedAndApprovedOrRejectedByTheOperatorByItsRequestNumber()
    {
        Ok("admin", "hold-account", "alice");
        Ok("admin", "hold-account", "bob");
        var state = host.Open();
        var claims = new Claims(state, new Archive(Archive), host.Data);
        Assert.Equal(("ok", 0), Handles.Own(state, Alice, "Alicia", true, claims));
        Assert.Equal(("ok", 0), Handles.Own(state, Bob, "Bobby", true, claims));
        Assert.Equal("alice", state.Store.HandleOf(Alice));
        var (a, b) = (state.Store.WaitingRenames().Single(w => w.Account == Alice), state.Store.WaitingRenames().Single(w => w.Account == Bob));
        var list = Ok("review", "list");
        Assert.Contains(list, l => l.StartsWith($"n{a.Id}\trename\taccount {Alice}\thandle alice -> Alicia\t20"));
        Assert.Contains(list, l => l.StartsWith($"n{b.Id}\trename\taccount {Bob}\thandle bob -> Bobby\t20"));
        Assert.Equal($"no waiting rename n{Alice}", Fails("review", "approve", $"n{Alice}"));  // an account number is not a request number
        Assert.StartsWith($"approved n{a.Id}: account {Alice} is now Alicia", Ok("review", "approve", $"n{a.Id}")[^1]);
        Assert.Equal([$"rejected n{b.Id}: the account keeps its name and may rename again"], Ok("review", "reject", $"n{b.Id}"));
        state = host.Open();
        Assert.Equal(("Alicia", "bob"), (state.Store.HandleOf(Alice), state.Store.HandleOf(Bob)));
        Assert.Empty(state.Store.WaitingRenames());
        Assert.Equal(a.Ts, state.Store.LastSelfRename(Alice));  // his cooldown runs from his request
        Assert.Null(state.Store.LastSelfRename(Bob));
        Assert.Equal($"no waiting rename n{a.Id}", Fails("review", "approve", $"n{a.Id}"));
        Assert.Equal($"no waiting rename n{b.Id}", Fails("review", "reject", $"n{b.Id}"));
        using var con = state.Store.Open(Bob);
        Assert.Equal("Your rename was not made.", con.Rows("SELECT content FROM messages WHERE account_id = $a AND sender = ?", State.SYSTEM_SENDER).Select(r => (string)r[0]).Last());
    }
}
