using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Resurgence.Server;
using static Resurgence.Server.Tests.Fixtures;

namespace Resurgence.Server.Tests;

/// <summary>The evidence archive of a held or banned account's delete (#1792) and `admin evidence`.</summary>
public class EvidenceTests : StateTestBase, IAsyncLifetime
{
    static readonly JsonObject Cfg = new(Replay.HostKeys.Select(k => KeyValuePair.Create(k, (JsonNode?)(k[..^"_host".Length] + ".test"))));
    Loopback server = null!;
    int accounts;
    readonly List<string> alerts = [], logs = [];

    public async ValueTask InitializeAsync()
    {
        state = new State(Db, Py.DumpBytes(CONNECT), BASE, ICON, APP, LOCALE, TEXTURES, offline: false);
        server = await Loopback.StartAsync(new Replay.Game(Cfg, state, tmp), tmp);
    }

    protected override ValueTask StopServersAsync() => server.DisposeAsync();

    string EvidenceDir => Path.Combine(tmp, "evidence");
    Uploads Make() => new(state, tmp) { Alert = alerts.Add, Log = logs.Add };

    /// <summary>An account with two events, a photo file and a session, and its Steam id.</summary>
    (long Id, string Steam, string Cookie) Player()
    {
        var id = state.Store.NextServerId();
        var steam = "7656119000000200" + accounts++;
        state.CreateAccount(id, "player" + id, steam);
        using (var con = state.Store.Open(id))
            con.Exec("INSERT INTO events (account_id, event, body, ts) VALUES ($a, 7, '{\"n\": 1}', 100), ($a, 8, '{\"n\": 2}', 101)");
        Directory.CreateDirectory(Path.Combine(tmp, "photos", id.ToString()));
        File.WriteAllText(Path.Combine(tmp, "photos", id.ToString(), "a.jpg"), "picture");
        return (id, steam, state.Store.CreateWebSession(id, TimeSpan.FromDays(1)));
    }

    (JsonNode Db, List<string> Entries) Open(string file)
    {
        using var zip = ZipFile.OpenRead(Path.Combine(EvidenceDir, file));
        using var json = zip.GetEntry("db.json")!.Open();
        return (JsonNode.Parse(json)!, zip.Entries.Select(e => e.FullName).ToList());
    }

    string Only() => Path.GetFileName(Assert.Single(Directory.GetFiles(EvidenceDir, "*.zip")));

    [Fact]
    public void TestAHeldAccountsDeleteKeepsItsRowsAndPhotosFirst()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, "watched");
        using (var con = state.Store.Open(id))
        {
            con.Begin();
            con.Exec("INSERT INTO tokens (hash, account_id, created_ts) VALUES ('secret-token-hash', ?, 1)", id);
            con.Commit();
        }
        Make().Delete(id);
        var file = Only();
        Assert.Matches($@"\A{id}-\d{{8}}T\d{{6}}Z\.zip\z", file);
        var (db, entries) = Open(file);
        Assert.Contains("photos/a.jpg", entries);
        Assert.Equal((id, steam), ((long)db["account"]!, (string)db["steam_id64"]!));
        var events = db["tables"]!["events"]!;
        Assert.Contains("body", events["columns"]!.AsArray().Select(c => (string)c!));
        Assert.Equal(2, events["rows"]!.AsArray().Count);
        Assert.NotNull(db["tables"]!["held_accounts"]);  // by its Steam id
        Assert.NotNull(db["tables"]!["web_sessions"]);
        Assert.DoesNotContain("hash", db["tables"]!["web_sessions"]!["columns"]!.AsArray().Select(c => (string)c!));
        Assert.Null(db["tables"]!["tokens"]);
        Assert.DoesNotContain("secret-token-hash", db.ToJsonString());
        Assert.False(state.Store.AccountExists(id));
        Assert.False(Directory.Exists(Path.Combine(tmp, "photos", id.ToString())));
        Assert.Equal([$"\U0001F5C2 Evidence kept: account {id} deleted while held"], alerts);
    }

    /// <summary>Send a trophy shot that waits for review; the path of its kept file.</summary>
    string WaitingShot(long account, byte fill = 1)
    {
        var sent = state.AddLocalShot(account, $"2026-01-02 120{fill} - Whitehart Island - Red Deer (123.4).jpg", LocalShotTests.Jpeg(fill: fill));
        Assert.Equal("review", sent.Kind);
        return state.ShotPath(state.ListShots(null).Last().Id)!;
    }

    static byte[] Bytes(string zip, string entry)
    {
        using var archive = ZipFile.OpenRead(zip);
        using var from = archive.GetEntry(entry)!.Open();
        using var to = new MemoryStream();
        from.CopyTo(to);
        return to.ToArray();
    }

    [Fact]
    public void TestTheWaitingShotsOfAHeldAccountAreKeptThoughAnotherAccountSharesTheFile()
    {
        var (id, steam, _) = Player();
        var (other, _, _) = Player();
        string own = WaitingShot(id), shared = WaitingShot(id, fill: 2);
        WaitingShot(other, fill: 2);
        byte[] ownBytes = File.ReadAllBytes(own), sharedBytes = File.ReadAllBytes(shared);
        state.Store.HoldAccount(steam, "watched");
        Make().Delete(id);
        var zip = Path.Combine(EvidenceDir, Only());
        Assert.Equal(ownBytes, Bytes(zip, "shots/" + Path.GetFileName(own)));
        Assert.Equal(sharedBytes, Bytes(zip, "shots/" + Path.GetFileName(shared)));
        Assert.False(File.Exists(own));
        Assert.True(File.Exists(shared));  // the other account's shot still waits
    }

    [Fact]
    public void TestAWaitingShotThatCannotBeReadRefusesTheDeleteAndAlerts()
    {
        var (id, steam, _) = Player();
        var readable = WaitingShot(id);
        var locked = WaitingShot(id, fill: 2);
        state.Store.HoldAccount(steam, null);
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<EvidenceException>(() => Make().Delete(id));
        Assert.True(state.Store.AccountExists(id));
        Assert.True(File.Exists(readable));
        Assert.True(File.Exists(locked));
        Assert.True(File.Exists(Path.Combine(tmp, "photos", id.ToString(), "a.jpg")));
        Assert.Empty(Directory.GetFiles(EvidenceDir));  // no archive and no `.part` left
        Assert.Equal([$"\u26A0\uFE0F **Evidence archive not written**\naccount: {id}"], alerts);
    }

    [Fact]
    public void TestTheEvidenceAlertsComeOnceAnHourForEachKind()
    {
        var now = 1_000_000.0;
        state.Clock = () => now;
        var (id, steam, _) = Player();
        var gone = WaitingShot(id);
        state.Store.HoldAccount(steam, null);
        File.Delete(gone);
        var photo = Path.Combine(tmp, "photos", id.ToString(), "a.jpg");
        void Refused()
        {
            using (new FileStream(photo, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<EvidenceException>(() => Make().Delete(id));
        }
        var refused = $"\u26A0\uFE0F **Evidence archive not written**\naccount: {id}";
        var lost = $"\u26A0\uFE0F **Evidence archive incomplete**\naccount: {id}\nfiles: 1";

        Refused();
        Refused();
        Assert.Equal([refused], alerts);
        Make().KeepEvidence(id);  // the other kind is counted on its own
        now++;  // an archive is named by its second
        Make().KeepEvidence(id);
        Assert.Equal([refused, lost], alerts);
        Assert.Equal(2, logs.Count(l => l.Contains("not written, delete refused")));  // the console line stays for every try
        now += 3600;
        Refused();
        Assert.Equal([refused, lost, refused], alerts);
        foreach (var (text, title) in new[] { (refused, "Evidence archive not written"), (lost, "Evidence archive incomplete") })
        {
            var sent = Alerts.Event(text);  // one group per kind in the error tracking, the account as a tag
            Assert.Equal((title, $"{id}"), (sent.Message!.Message, sent.Tags["account"]));
        }
    }

    [Fact]
    public void TestAWaitingShotWithNoFileIsListedAndAlertedAndTheDeleteGoesOn()
    {
        var (id, steam, _) = Player();
        var readable = WaitingShot(id);
        var gone = WaitingShot(id, fill: 2);
        var lost = state.ListShots(null).Last().Id;
        state.Store.HoldAccount(steam, null);
        File.Delete(gone);
        Make().Delete(id);
        Assert.False(state.Store.AccountExists(id));
        var zip = Path.Combine(EvidenceDir, Only());
        Assert.Equal($"{{\"{lost}\":\"missing\"}}", Encoding.UTF8.GetString(Bytes(zip, "shot_problems.json")));
        Assert.Contains("shots/" + Path.GetFileName(readable), Open(Only()).Entries);
        Assert.Equal([$"\u26A0\uFE0F **Evidence archive incomplete**\naccount: {id}\nfiles: 1", $"\U0001F5C2 Evidence kept: account {id} deleted while held"], alerts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void TestAnEmptyOrCutShortShotIsKeptAsItIsAndNamedDamaged(int length)
    {
        var (id, steam, _) = Player();
        var file = WaitingShot(id);
        var shot = state.ListShots(null).Last().Id;
        state.Store.HoldAccount(steam, null);
        using (var cut = File.OpenWrite(file))
            cut.SetLength(length);
        Make().Delete(id);
        var zip = Path.Combine(EvidenceDir, Only());
        Assert.Equal(length, Bytes(zip, "shots/" + Path.GetFileName(file)).Length);
        Assert.Equal($"{{\"{shot}\":\"damaged\"}}", Encoding.UTF8.GetString(Bytes(zip, "shot_problems.json")));
        Assert.Contains($"\u26A0\uFE0F **Evidence archive incomplete**\naccount: {id}\nfiles: 1", alerts);
    }

    [Fact]
    public void TestAShotSentBetweenTheArchiveAndTheDeleteIsKeptInASecondArchive()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, null);
        var up = Make();
        var decided = up.KeepEvidence(id);  // before the Discord unlink
        var sent = WaitingShot(id);
        up.Delete(id, decided);
        var files = Directory.GetFiles(EvidenceDir, "*.zip");
        Assert.Equal(2, files.Length);
        Assert.Single(files, f => ZipFile.OpenRead(f) is var zip && Holds(zip, "shots/" + Path.GetFileName(sent)));
        Assert.False(File.Exists(sent));
    }

    [Fact]
    public void TestABackupZipSentBetweenTheArchiveAndTheDeleteIsKeptInASecondArchive()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, null);
        var up = Make();
        var decided = up.KeepEvidence(id);
        var folder = Directory.CreateDirectory(Path.Combine(tmp, "restores", id.ToString())).FullName;
        File.WriteAllText(Path.Combine(folder, "late.zip"), "a backup");
        up.Delete(id, decided);
        var files = Directory.GetFiles(EvidenceDir, "*.zip");
        Assert.Equal(2, files.Length);
        Assert.Single(files, f => ZipFile.OpenRead(f) is var zip && Holds(zip, "restores/late.zip"));
    }

    [Fact]
    public void TestNoLineSaysNotDeletedWhenAnotherDeleteCameFirst()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, null);
        var up = Make();
        var decided = up.KeepEvidence(id);  // the player's request
        Make().Delete(id);  // the operator's
        alerts.Clear();
        Assert.Throws<AccountBusyException>(() => up.Delete(id, decided, request: true));
        up.TellNotDeleted(id, decided);
        Assert.Empty(alerts);
    }

    [Fact]
    public void TestAPartFileOfAnEndedArchiveGoesAtTheNextArchiveOfTheAccount()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, null);
        Directory.CreateDirectory(EvidenceDir);
        string stale = Path.Combine(EvidenceDir, $"{id}-20200101T000000Z.zip.part"), other = Path.Combine(EvidenceDir, $"{id}0-20200101T000000Z.zip.part");
        File.WriteAllText(stale, "half");
        File.WriteAllText(other, "another account's");
        Make().KeepEvidence(id);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(other));
    }

    static bool Holds(ZipArchive zip, string entry)
    {
        using (zip) return zip.GetEntry(entry) is not null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestTheFileADecisionCouldNotRemoveIsArchivedAndDeletedWithTheAccount(bool held)
    {
        var (id, steam, _) = Player();
        var file = WaitingShot(id);
        var shot = state.ListShots(null).Last().Id;
        state.ShotBeforeDelete = () => throw new IOException("in use");
        Assert.Null(state.RemoveShot(shot));
        state.ShotBeforeDelete = null;
        Assert.True(File.Exists(file));  // no record waits for it
        if (held) state.Store.HoldAccount(steam, null);
        Make().Delete(id);
        Assert.False(File.Exists(file));
        if (held) Assert.Contains("shots/" + Path.GetFileName(file), Open(Only()).Entries);
        else Assert.False(Directory.Exists(EvidenceDir));
        Assert.DoesNotContain(alerts, a => a.Contains("incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public void TestAShotFileThatCannotBeDeletedAfterTheArchiveAlertsOnce()
    {
        var (id, steam, _) = Player();
        WaitingShot(id);
        state.Store.HoldAccount(steam, null);
        var now = 1_000_000.0;
        state.Clock = () => now;
        state.ShotBeforeDelete = () => throw new IOException("in use");
        for (var i = 0; i < 2; i++, now++)
            Assert.Throws<DeleteRefusedException>(() => Make().Delete(id));
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal([$"\u26A0\uFE0F **Evidence kept but the account not deleted**\naccount: {id}"], alerts);
    }

    [Fact]
    public void TestRowsThatCannotBeDeletedAfterTheArchiveAlert()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, null);
        using (var con = state.Store.Open())
            con.Exec("CREATE TRIGGER keep_accounts BEFORE DELETE ON accounts BEGIN SELECT RAISE(ABORT, 'kept'); END");
        Assert.ThrowsAny<Exception>(() => Make().Delete(id));
        Assert.True(state.Store.AccountExists(id));
        Assert.Equal([$"\u26A0\uFE0F **Evidence kept but the account not deleted**\naccount: {id}"], alerts);
    }

    [Fact]
    public void TestAFolderThatCannotBeDeletedIsLoggedAndTheEvidenceLineStillGoes()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, null);
        var folder = Path.Combine(tmp, "restores", id.ToString());
        Directory.CreateDirectory(folder);
        var zip = Path.Combine(folder, "a.zip");
        File.WriteAllText(zip, "kept");
        // Windows refuses the delete of an open file, Linux that of a file in a folder without write permission
        using (var open = OperatingSystem.IsWindows() ? new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { Assert.ThrowsAny<Exception>(() => Make().Delete(id)); }
            finally { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }
        Assert.False(state.Store.AccountExists(id));
        Assert.Equal([$"\U0001F5C2 Evidence kept: account {id} deleted while held"], alerts);
        Assert.Contains(logs, l => l.Contains($"folder restores/{id} remains", StringComparison.Ordinal));
    }

    [Fact]
    public void TestAShotFileDatedBefore1980IsKept()
    {
        var (id, steam, _) = Player();
        var file = WaitingShot(id);
        File.SetLastWriteTimeUtc(file, new DateTime(1970, 1, 2));
        state.Store.HoldAccount(steam, null);
        Make().Delete(id);
        Assert.False(state.Store.AccountExists(id));
        Assert.Contains("shots/" + Path.GetFileName(file), Open(Only()).Entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TestAShotDecidedWhileTheArchiveIsWrittenIsNotCountedAsLost(bool approved)
    {
        var (id, _, _) = Player();
        var file = WaitingShot(id);
        var waiting = Evidence.ShotRecords(state.Store, id);
        var shot = Assert.Single(waiting).Id;
        if (approved) Assert.Null(state.AttachShot(shot, null, true));
        else Assert.Null(state.RemoveShot(shot));
        Assert.False(File.Exists(file));
        using var zip = new ZipArchive(new MemoryStream(), ZipArchiveMode.Create);
        Assert.Empty(Evidence.AddShots(zip, state.Store, tmp, id, waiting));
    }

    [Fact]
    public void TestAPictureThatCameAfterTheArchiveGetsIntoASecondOne()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, "watched");
        var uploads = Make();
        var kept = uploads.KeepEvidence(id);  // as the web delete does before Discord's unlink
        File.WriteAllText(Path.Combine(tmp, "photos", id.ToString(), "late.jpg"), "late");
        uploads.Delete(id, kept);
        var archives = Directory.GetFiles(EvidenceDir).Select(f => Open(Path.GetFileName(f)).Entries).ToList();
        Assert.Equal(2, archives.Count);
        Assert.Single(archives, entries => entries.Contains("photos/late.jpg"));
    }

    [Fact]
    public void TestAPictureWriterWaitsForTheWholeDelete()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, "watched");
        var writer = new Thread(() =>
        {
            lock (state.PhotoLock(id))  // as every writer of a picture
                if (state.Store.AccountExists(id)) state.Photos.Write(id, "late.jpg", [1]);
        });
        void OnLine(string line)
        {
            if (!line.StartsWith("evidence kept", StringComparison.Ordinal)) return;
            writer.Start();  // the archive is written, the delete not done yet
            Assert.False(writer.Join(TimeSpan.FromMilliseconds(300)));
        }
        new Uploads(state, tmp) { Alert = alerts.Add, Log = OnLine }.Delete(id);
        Assert.True(writer.Join(TimeSpan.FromSeconds(30)));
        Assert.Empty(state.Photos.List(id));
    }

    [Fact]
    public void TestABannedAccountsDeleteKeepsItsRowsAndTheRowsABanMoved()
    {
        var (id, steam, _) = Player();
        Assert.Equal(200, AdminApi.Ban(state, steam, "cheating").Status);
        using (var con = state.Store.Open())
            con.Exec("INSERT INTO account_ips (account_id, ip, first_ts, last_ts, steam_id64) VALUES (?, '192.0.2.1', 1, 2, ?)", -id, steam);
        Make().Delete(id);
        var (db, entries) = Open(Only());
        Assert.Contains("photos/a.jpg", entries);
        Assert.Equal(2, db["tables"]!["events"]!["rows"]!.AsArray().Count);
        Assert.Equal("cheating", (string)db["tables"]!["banned_steam"]!["rows"]![0]![2]!);
        Assert.Single(db["tables"]!["account_ips"]!["rows"]!.AsArray());  // under the negative id
        Assert.False(state.Store.AccountExists(id));
        Assert.Equal([$"\U0001F5C2 Evidence kept: account {id} deleted while banned"], alerts);
    }

    [Fact]
    public void TestTheRowsOfAnotherMemberThatNameTheDeletedAccountAsOwnerOrTakerAreKept()
    {
        var (id, steam, _) = Player();
        var (other, _, _) = Player();
        state.Store.HoldAccount(steam, null);
        using (var con = state.Store.Open(other))
        {
            con.Exec("INSERT INTO harvest_links (account_id, individual, spawn, owner, kill_id) VALUES ($a, 5, 6, ?, 7)", id);  // the other member harvested the deleted account's kill
            con.Exec("INSERT INTO photos (account_id, file, taker) VALUES ($a, 'shot.jpg', ?)", id);  // the deleted account took a shot of the other member's kill
        }
        Make().Delete(id);
        var tables = Open(Only()).Db["tables"]!;
        Assert.Single(tables["harvest_links"]!["rows"]!.AsArray());
        Assert.Single(tables["photos"]!["rows"]!.AsArray());
        Assert.True(state.Store.AccountExists(other));

        var (third, thirdSteam, _) = Player();  // a third account's rows name neither
        state.Store.HoldAccount(thirdSteam, null);
        Make().Delete(third);
        var thirdTables = Open(Directory.GetFiles(EvidenceDir, $"{third}-*.zip").Select(Path.GetFileName).Single()!).Db["tables"]!;
        Assert.Null(thirdTables["harvest_links"]);
    }

    [Fact]
    public void TestTheNoticeSenderOfMessagesIsNotAnAccountEvenWhenTheArchivedIdIsTheSame()
    {
        var (bystander, _, _) = Player();
        using (var con = state.Store.Open(bystander))
            con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, ?, 'notice for someone else', 1)", State.SYSTEM_SENDER);
        var id = State.SYSTEM_SENDER;  // a restored account may hold the id the server gives its notices
        state.CreateAccount(id, "restored", "76561190000003000");
        state.Store.HoldAccount("76561190000003000", null);
        using (var con = state.Store.Open(id))
            con.Exec("INSERT INTO messages (account_id, sender, content, ts) VALUES ($a, 5, 'own message', 2)");
        Make().Delete(id);
        var messages = Open(Directory.GetFiles(EvidenceDir, $"{id}-*.zip").Select(Path.GetFileName).Single()!).Db["tables"]!["messages"]!["rows"]!.AsArray();
        Assert.Contains("own message", messages.Select(r => r!.ToJsonString()).Single());
        Assert.DoesNotContain("notice for someone else", messages.ToJsonString());
    }

    [Fact]
    public void TestAHoldPlacedAfterTheDecisionWritesNothingMore()
    {
        var (id, steam, _) = Player();
        var up = Make();
        var decided = up.KeepEvidence(id);  // before the Discord unlink: not held, no archive
        Assert.Null(decided.Kind);
        state.Store.HoldAccount(steam, null);  // the operator holds it while Discord is asked
        File.WriteAllText(EvidenceDir, "a file where the folder goes");  // a second write would fail, after the revocation
        up.Delete(id, decided);
        Assert.False(state.Store.AccountExists(id));
        Assert.Empty(alerts);

        var (held, heldSteam, _) = Player();
        state.Store.HoldAccount(heldSteam, null);
        File.Delete(EvidenceDir);
        var kept = up.KeepEvidence(held);
        state.Store.UnholdAccount(heldSteam);  // lifted meanwhile: the archive stays decided and written once
        up.Delete(held, kept);
        Assert.Single(Directory.GetFiles(EvidenceDir, "*.zip"));
        Assert.Equal([$"\U0001F5C2 Evidence kept: account {held} deleted while held"], alerts);
    }

    [Fact]
    public void TestAnAccountNeitherHeldNorBannedLeavesNoArchive()
    {
        var (id, _, _) = Player();
        var shot = WaitingShot(id);
        Make().Delete(id);
        Assert.False(File.Exists(shot));
        Assert.False(Directory.Exists(EvidenceDir));
        Assert.False(state.Store.AccountExists(id));
        Assert.Empty(alerts);
    }

    [Fact]
    public void TestALiftedBanAndALockLeaveNoArchive()
    {
        var (lifted, steam, _) = Player();
        AdminApi.Ban(state, steam, "x");
        AdminApi.Unban(state, steam);
        using (var con = state.Store.Open())
            con.Exec("UPDATE accounts SET banned = 0 WHERE id = ?", lifted);
        Make().Delete(lifted);
        var (locked, lockedSteam, _) = Player();
        Assert.NotNull(state.Store.LockSteam(lockedSteam, "dispute", 1));
        Assert.True(state.Store.AccountLocked(locked));
        Make().Delete(locked);
        Assert.False(Directory.Exists(EvidenceDir));
    }

    [Fact]
    public async Task TestWhenTheArchiveCannotBeWrittenTheDeleteIsRefusedWith500AndTheAccountStays()
    {
        var (id, steam, cookie) = Player();
        state.Store.HoldAccount(steam, null);
        File.WriteAllText(EvidenceDir, "a file where the folder goes");
        Task<Reply> Delete() => server.SendAsync("POST", "web.test", "/account/delete",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + cookie)], "confirm=delete"u8.ToArray());
        Assert.Equal(500, (await Delete()).Status);
        Assert.True(state.Store.AccountExists(id));
        Assert.True(File.Exists(Path.Combine(tmp, "photos", id.ToString(), "a.jpg")));
        var failing = Make();
        Assert.Throws<EvidenceException>(() => failing.Delete(id));
        Assert.Contains(logs, l => l.Contains($"account {id}") && l.Contains("not written"));
        Assert.True(state.Store.AccountExists(id));

        File.Delete(EvidenceDir);
        var done = await Delete();
        Assert.Equal(200, done.Status);
        Assert.Equal("deleted", (string)JsonNode.Parse(done.Body)!["status"]!);
        Assert.False(state.Store.AccountExists(id));
        Assert.Contains("photos/a.jpg", Open(Only()).Entries);
    }

    [Fact]
    public async Task TestTheWebsitesDeleteOfAHeldAccountWritesTheArchive()
    {
        var (id, steam, cookie) = Player();
        state.Store.HoldAccount(steam, null);
        var reply = await server.SendAsync("POST", "web.test", "/account/delete",
            [("Content-Type", "application/x-www-form-urlencoded"), ("X-Requested-With", "x"), ("Cookie", "hr_session=" + cookie)], "confirm=delete"u8.ToArray());
        Assert.Equal(200, reply.Status);
        Assert.Equal("Your account was deleted.", (string)JsonNode.Parse(reply.Body)!["message"]!);
        Assert.Equal(2, Open(Only()).Db["tables"]!["events"]!["rows"]!.AsArray().Count);
        Assert.False(state.Store.AccountExists(id));
    }

    [Fact]
    public void TestEvidenceListAndDeleteTakeABareFileNameOnly()
    {
        var (id, steam, _) = Player();
        state.Store.HoldAccount(steam, null);
        Make().Delete(id);
        var file = Only();
        File.WriteAllText(Path.Combine(tmp, "state-keep.txt"), "x");

        (int Code, string Out, string Err) Run(params string[] args)
        {
            StringWriter o = new(), e = new();
            return (Evidence.Run(args, tmp, o, e), o.ToString(), e.ToString());
        }
        var list = Run("list");
        Assert.Equal(0, list.Code);
        Assert.StartsWith($"{file}\t", list.Out);
        Assert.Contains(" bytes\t", list.Out);
        foreach (var bad in new[] { "../state-keep.txt", "..\\state-keep.txt", "..", ".", "", "C:evil.zip", Path.Combine(EvidenceDir, file), "nothere.zip" })
            Assert.Equal(1, Run("delete", bad).Code);
        Assert.True(File.Exists(Path.Combine(tmp, "state-keep.txt")));
        Assert.True(File.Exists(Path.Combine(EvidenceDir, file)));
        Assert.Equal(0, Run("delete", file).Code);
        Assert.False(File.Exists(Path.Combine(EvidenceDir, file)));
        Assert.Equal("no evidence archives\n", Run("list").Out.ReplaceLineEndings("\n"));
        Assert.Equal(1, Run("purge").Code);
    }

    // The archive reads the tables from the schema; it finds an account by the column names of Evidence.AccountColumns and `steam_id64`. A new table that names an account in another way
    // fails here: add its column name there. A table with no account at all joins this list, and so do the anti-cheat decision tables without an account id: they hold only keyed hashes, kept for a bounded time after a delete (docs/server.md#anti-cheat-service).
    static readonly string[] NoAccount =
        ["aggregate_marks", "banned_ips", "brought_decisions", "bug_bounty_paid", "bundle_shares", "content_days", "decision_deletions", "events_log", "held_profiles", "id_counter", "ip_ban_meta", "maintenance", "news", "news_texts", "own_limit_pass",
         "photo_counter", "referral_release", "restore_keep", "schema_marks", "seasons", "solo_players", "stats_markers", "store_sale_picks", "taxidermy_grace"];

    [Fact]
    public void TestEveryTableIsReadByAnAccountColumnOrIsKnownToNameNoAccount()
    {
        using var con = state.Store.Open();
        var unread = new List<string>();
        foreach (var table in con.UncheckedRows("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name").Select(r => (string)r[0]))
        {
            var columns = con.UncheckedRows($"SELECT name FROM pragma_table_info('{table}')").Select(r => (string)r[0]).ToList();
            if (Evidence.NamedBy(table, columns).Count == 0 && !columns.Contains("steam_id64") && table != "tokens" && !NoAccount.Contains(table)) unread.Add(table + "(" + string.Join(", ", columns) + ")");
        }
        Assert.Empty(unread);

        // every foreign key to accounts is read too: the harvest owner and the photo taker name an account in rows that carry another one in account_id
        var unreadKeys = new List<string>();
        foreach (var table in con.UncheckedRows("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name").Select(r => (string)r[0]))
        {
            var columns = con.UncheckedRows($"SELECT name FROM pragma_table_info('{table}')").Select(r => (string)r[0]).ToList();
            var read = Evidence.NamedBy(table, columns);
            foreach (var key in con.UncheckedRows($"SELECT \"from\" FROM pragma_foreign_key_list('{table}') WHERE \"table\" = 'accounts'").Select(r => (string)r[0]))
                if (table != "tokens" && !read.Contains(key)) unreadKeys.Add($"{table}.{key}");
        }
        Assert.Empty(unreadKeys);
    }

    [Fact]
    public async Task TestDeletesOfAHeldAccountAtTheSameTimeWriteOneArchive()
    {
        var (id, steam, cookie) = Player();
        state.Store.HoldAccount(steam, null);
        async Task<int> Delete()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "http://web.test/account/delete") { Content = new FormUrlEncodedContent([new("confirm", "delete")]) };
            request.Headers.Add("X-Requested-With", "x");
            request.Headers.Add("Cookie", "hr_session=" + cookie);
            using var response = await server.Http.SendAsync(request, TestContext.Current.CancellationToken);
            return (int)response.StatusCode;
        }
        var statuses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Delete()));
        Assert.Single(statuses, s => s == 200);
        Assert.All(statuses, s => Assert.Contains(s, (int[])[200, 401, 429]));  // one too late finds itself signed out
        Only();
        Assert.False(state.Store.AccountExists(id));
    }
}
